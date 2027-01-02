// PyrolinkVR client transport implementation. See transport.h for the wire contract.
#include "transport.h"

#include <sodium.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#ifdef _MSC_VER
#pragma comment(lib, "ws2_32.lib")
#endif
#else
#include <arpa/inet.h>
#include <cerrno>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/uio.h>
#include <unistd.h>
#endif

namespace pyrolinkvr {

void AppendIdn1Trailer(std::vector<uint8_t>& hello_buf,
                       const uint8_t ephemeral_x25519_pk[32],
                       const uint8_t ed25519_pk[32],
                       const uint8_t ed25519_sk[64]) {
    static constexpr char kDomain[] = "pyrolinkvr-idn1-v1";
    uint8_t msg[18 + 32];
    std::memcpy(msg, kDomain, 18);
    std::memcpy(msg + 18, ephemeral_x25519_pk, 32);

    uint8_t sig[64]{};
#ifdef crypto_sign_BYTES
    crypto_sign_detached(sig, nullptr, msg, sizeof(msg), ed25519_sk);
#else
    (void)ed25519_sk;
#endif

    hello_buf.insert(hello_buf.end(), {'I', 'D', 'N', '1'});
    hello_buf.insert(hello_buf.end(), ed25519_pk, ed25519_pk + 32);
    hello_buf.insert(hello_buf.end(), sig, sig + 64);
}

bool LoadOrCreateIdentityKeypair(const std::string& key_path,
                                 uint8_t pub_out[32],
                                 uint8_t sec_out[64]) {
    if (key_path.empty()) return false;
#ifdef crypto_sign_BYTES
    if (FILE* f = std::fopen(key_path.c_str(), "rb")) {
        const size_t n = std::fread(sec_out, 1, 64, f);
        std::fclose(f);
        if (n == 64 && crypto_sign_ed25519_sk_to_pk(pub_out, sec_out) == 0) {
            return true;
        }
    }
    if (crypto_sign_keypair(pub_out, sec_out) != 0) return false;
    const std::string tmp_path = key_path + ".tmp";
    FILE* f = std::fopen(tmp_path.c_str(), "wb");
    if (!f) return false;
    const size_t written = std::fwrite(sec_out, 1, 64, f);
    std::fflush(f);
    std::fclose(f);
    if (written != 64) {
        std::remove(tmp_path.c_str());
        return false;
    }
    if (std::rename(tmp_path.c_str(), key_path.c_str()) != 0) {
        std::remove(tmp_path.c_str());
        return false;
    }
    return true;
#else
    std::memset(pub_out, 0xA5, 32);
    std::memset(sec_out, 0x5A, 64);
    return true;
#endif
}

namespace {

// Little-endian loads/stores: the wire is LE regardless of host endianness.
uint16_t LoadU16(const uint8_t* p) { return (uint16_t)(p[0] | (p[1] << 8)); }
uint32_t LoadU32(const uint8_t* p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}
void StoreU16(uint8_t* p, uint16_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }
void StoreU32(uint8_t* p, uint32_t v) {
    p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); p[2] = (uint8_t)(v >> 16); p[3] = (uint8_t)(v >> 24);
}
void StoreF32(uint8_t* p, float v) {
    uint32_t bits = 0;
    memcpy(&bits, &v, sizeof(bits));
    StoreU32(p, bits);
}

// HKDF-SHA256 via libsodium's native implementation (RFC 5869). extract takes salt+ikm,
// expand takes the info ("ctx") and prk. This must match the BCL HKDF.DeriveKey the PC
// uses: DeriveKey(SHA256, ikm=shared, okm, salt=transcript, info=KeyInfo).
void HkdfSha256(const uint8_t* ikm, size_t ikm_len, const uint8_t* salt, size_t salt_len,
                const uint8_t* info, size_t info_len, uint8_t* okm, size_t okm_len) {
    uint8_t prk[crypto_kdf_hkdf_sha256_KEYBYTES];
    crypto_kdf_hkdf_sha256_extract(prk, salt, salt_len, ikm, ikm_len);
    crypto_kdf_hkdf_sha256_expand(okm, okm_len, (const char*)info, info_len, prk);
    sodium_memzero(prk, sizeof(prk));
}

// nonce = prefix(4) || channel(1) || zero(3) || sequence(4 LE). Matches BuildNonce.
void BuildNonce(const uint8_t* prefix, const DatagramHeader& h, uint8_t* nonce) {
    memcpy(nonce, prefix, kNoncePrefixSize);
    nonce[4] = (uint8_t)h.channel;
    nonce[5] = 0; nonce[6] = 0; nonce[7] = 0;
    StoreU32(nonce + 8, h.sequence);
}

bool g_sodium_ready = false;
void EnsureSodium() {
    if (!g_sodium_ready) {
        if (sodium_init() < 0) { /* already initialised or fatal; init is idempotent */ }
        g_sodium_ready = true;
    }
}

} // namespace

// ---- DatagramHeader ----

bool DatagramHeader::TryRead(const uint8_t* data, size_t len, DatagramHeader& out) {
    if (len < kDatagramHeaderSize) return false;
    if (data[0] != kDatagramMagic) return false;
    if (data[1] != kDatagramVersion) return false;
    uint8_t flags = data[3];
    if ((flags & kReservedMask) != 0) return false;

    uint16_t packed = LoadU16(data + 18);
    out.version = data[1];
    out.channel = (Channel)data[2];
    out.flags = flags;
    out.session_id = LoadU32(data + 4);
    out.sequence = LoadU32(data + 8);
    out.frame_index = LoadU32(data + 12);
    out.fragment_index = LoadU16(data + 16);
    out.fragment_count = (uint16_t)(packed & 0x0FFF);
    out.view_index = (uint8_t)(packed >> 12);

    if (out.IsFragment() && (out.fragment_count == 0 || out.fragment_index >= out.fragment_count))
        return false;
    return true;
}

void DatagramHeader::WriteTo(uint8_t* d) const {
    d[0] = kDatagramMagic;
    d[1] = version;
    d[2] = (uint8_t)channel;
    d[3] = flags;
    StoreU32(d + 4, session_id);
    StoreU32(d + 8, sequence);
    StoreU32(d + 12, frame_index);
    StoreU16(d + 16, fragment_index);
    StoreU16(d + 18, (uint16_t)(fragment_count | ((uint16_t)view_index << 12)));
}

// ---- Key generation and derivation ----

KeyPair GenerateKeyPair() {
    EnsureSodium();
    KeyPair kp;
    randombytes_buf(kp.private_key.data(), kKeySize);
    crypto_scalarmult_base(kp.public_key.data(), kp.private_key.data());
    return kp;
}

namespace {

void PrepareAesGcmState(const uint8_t key[kKeySize], uint8_t state_buf[512], bool& out_ready) noexcept {
    if (crypto_aead_aes256gcm_is_available() == 1) {
        auto* ctx = reinterpret_cast<crypto_aead_aes256gcm_state*>(state_buf);
        crypto_aead_aes256gcm_beforenm(ctx, key);
        out_ready = true;
    } else {
        sodium_memzero(state_buf, 512);
        out_ready = false;
    }
}

bool OpenWithKeyMaterial(const uint8_t key[kKeySize], const uint8_t nonce_prefix[kNoncePrefixSize],
                         const uint8_t* state_buf, bool state_ready,
                         const uint8_t* raw_aad20, const DatagramHeader& header,
                         const uint8_t* ciphertext, size_t ciphertext_len,
                         uint8_t* plaintext, size_t& plaintext_len) {
    plaintext_len = 0;
    if (ciphertext_len < kTagSize) return false;
    const size_t payload_len = ciphertext_len - kTagSize;

    uint8_t nonce[kNonceSize];
    BuildNonce(nonce_prefix, header, nonce);

    unsigned long long mlen = 0;
    const int rc = state_ready
        ? crypto_aead_aes256gcm_decrypt_afternm(
              plaintext, &mlen, nullptr, ciphertext, ciphertext_len,
              raw_aad20, kDatagramHeaderSize, nonce,
              reinterpret_cast<const crypto_aead_aes256gcm_state*>(state_buf))
        : crypto_aead_aes256gcm_decrypt(
              plaintext, &mlen, nullptr, ciphertext, ciphertext_len,
              raw_aad20, kDatagramHeaderSize, nonce, key);
    if (rc != 0) {
        sodium_memzero(plaintext, payload_len);
        return false;
    }
    plaintext_len = (size_t)mlen;
    return true;
}

} // namespace

void DirectionKeyState::Clear() noexcept {
    sodium_memzero(key.data(), key.size());
    sodium_memzero(nonce_prefix.data(), nonce_prefix.size());
    sodium_memzero(state.data(), state.size());
    state_ready = false;
    epoch = 0;
    valid = false;
}

void RatchetDirectionKey(const uint8_t current_key[kKeySize],
                         const uint8_t current_nonce_prefix[kNoncePrefixSize],
                         uint32_t next_epoch,
                         uint8_t next_key_out[kKeySize],
                         uint8_t next_nonce_prefix_out[kNoncePrefixSize]) {
    EnsureSodium();
    uint8_t ikm[kKeySize + kNoncePrefixSize];
    memcpy(ikm, current_key, kKeySize);
    memcpy(ikm + kKeySize, current_nonce_prefix, kNoncePrefixSize);

    uint8_t salt[4];
    StoreU32(salt, next_epoch);

    static const uint8_t kEpochInfo[] = "PyrolinkVR v1 key epoch ratchet";
    uint8_t okm[kKeySize + kNoncePrefixSize];
    HkdfSha256(ikm, sizeof(ikm), salt, sizeof(salt), kEpochInfo, sizeof(kEpochInfo) - 1,
               okm, sizeof(okm));
    memcpy(next_key_out, okm, kKeySize);
    memcpy(next_nonce_prefix_out, okm + kKeySize, kNoncePrefixSize);
    sodium_memzero(ikm, sizeof(ikm));
    sodium_memzero(okm, sizeof(okm));
}

void SessionKeys::InitEpochState() noexcept {
    {
        std::lock_guard<std::mutex> lk(send_mutex_);
        send_epoch_ = 0;
        std::memset(send_seq_, 0, sizeof(send_seq_));
    }
    recv_epoch_ = 0;
    recv_prev_.Clear();
    recv_next_.Clear();
    RatchetDirectionKey(recv_key.data(), recv_nonce_prefix.data(), 1u,
                        recv_next_.key.data(), recv_next_.nonce_prefix.data());
    PrepareAesGcmState(recv_next_.key.data(), recv_next_.state.data(), recv_next_.state_ready);
    recv_next_.epoch = 1u;
    recv_next_.valid = true;
}

void SessionKeys::ClearCryptoStates() noexcept {
    {
        std::lock_guard<std::mutex> lk(send_mutex_);
        sodium_memzero(send_key.data(), send_key.size());
        sodium_memzero(send_nonce_prefix.data(), send_nonce_prefix.size());
        sodium_memzero(send_state_.data(), send_state_.size());
        send_epoch_ = 0;
        std::memset(send_seq_, 0, sizeof(send_seq_));
    }
    sodium_memzero(recv_key.data(), recv_key.size());
    sodium_memzero(recv_nonce_prefix.data(), recv_nonce_prefix.size());
    sodium_memzero(recv_state_.data(), recv_state_.size());
    send_state_ready_ = false;
    recv_state_ready_ = false;
    recv_epoch_ = 0;
    recv_next_.Clear();
    recv_prev_.Clear();
}

bool DeriveKeys(const uint8_t* own_private, const uint8_t* peer_public,
                const uint8_t* own_public, uint32_t session_id, bool role_is_client,
                SessionKeys& out) {
    EnsureSodium();
    uint8_t shared[kKeySize];
    if (crypto_scalarmult(shared, own_private, peer_public) != 0) return false;
    // Reject the all-zero shared secret (low-order peer key), per RFC 7748 §6.1.
    if (sodium_is_zero(shared, kKeySize)) { sodium_memzero(shared, kKeySize); return false; }

    // Transcript: the two public keys sorted lexicographically, then session id and
    // protocol version (both LE). Matches SessionCrypto.DeriveKeys.
    uint8_t transcript[2 * kKeySize + 8];
    bool own_first = memcmp(own_public, peer_public, kKeySize) < 0;
    memcpy(transcript, own_first ? own_public : peer_public, kKeySize);
    memcpy(transcript + kKeySize, own_first ? peer_public : own_public, kKeySize);
    StoreU32(transcript + 2 * kKeySize, session_id);
    StoreU32(transcript + 2 * kKeySize + 4, kProtocolVersion);

    static const uint8_t kInfo[] = "PyrolinkVR v1 session keys";
    constexpr size_t kOkmLen = 2 * kKeySize + 2 * kNoncePrefixSize; // 72
    uint8_t okm[kOkmLen];
        // HKDF.DeriveKey(hash, ikm=shared, okm, salt=transcript, info=KeyInfo).
    HkdfSha256(shared, kKeySize, transcript, sizeof(transcript), kInfo, sizeof(kInfo) - 1,
               okm, kOkmLen);
    sodium_memzero(shared, kKeySize);

    // First half (key+prefix) is the streamer's send; second half is the client's send.
    const uint8_t* send = role_is_client ? okm + kKeySize + kNoncePrefixSize : okm;
    const uint8_t* recv = role_is_client ? okm : okm + kKeySize + kNoncePrefixSize;
    memcpy(out.send_key.data(), send, kKeySize);
    memcpy(out.send_nonce_prefix.data(), send + kKeySize, kNoncePrefixSize);
    memcpy(out.recv_key.data(), recv, kKeySize);
    memcpy(out.recv_nonce_prefix.data(), recv + kKeySize, kNoncePrefixSize);
    sodium_memzero(okm, kOkmLen);

    static_assert(sizeof(crypto_aead_aes256gcm_state) <= 512,
                  "SessionKeys state buffer too small for crypto_aead_aes256gcm_state");
    static_assert(alignof(crypto_aead_aes256gcm_state) <= 16,
                  "SessionKeys state buffer alignment too small for crypto_aead_aes256gcm_state");
    if (crypto_aead_aes256gcm_is_available() == 1) {
        auto* send_ctx = reinterpret_cast<crypto_aead_aes256gcm_state*>(out.send_state_.data());
        auto* recv_ctx = reinterpret_cast<crypto_aead_aes256gcm_state*>(out.recv_state_.data());
        crypto_aead_aes256gcm_beforenm(send_ctx, out.send_key.data());
        crypto_aead_aes256gcm_beforenm(recv_ctx, out.recv_key.data());
        out.send_state_ready_ = true;
        out.recv_state_ready_ = true;
    } else {
        sodium_memzero(out.send_state_.data(), out.send_state_.size());
        sodium_memzero(out.recv_state_.data(), out.recv_state_.size());
        out.send_state_ready_ = false;
        out.recv_state_ready_ = false;
    }
    out.InitEpochState();
    return true;
}

// ---- AEAD ----

bool OpenDatagramRawAad(const SessionKeys& keys, const uint8_t* raw_aad20,
                        const DatagramHeader& header, const uint8_t* ciphertext,
                        size_t ciphertext_len, uint8_t* plaintext, size_t& plaintext_len) {
    plaintext_len = 0;
    if (ciphertext_len < kTagSize) return false;
    size_t payload_len = ciphertext_len - kTagSize;

    uint8_t nonce[kNonceSize];
    BuildNonce(keys.recv_nonce_prefix.data(), header, nonce);

    // libsodium's combined mode expects ciphertext||tag, which is exactly the wire layout.
    unsigned long long mlen = 0;
    const int rc = keys.recv_state_ready_
        ? crypto_aead_aes256gcm_decrypt_afternm(
              plaintext, &mlen, nullptr, ciphertext, ciphertext_len,
              raw_aad20, kDatagramHeaderSize, nonce,
              reinterpret_cast<const crypto_aead_aes256gcm_state*>(keys.recv_state_.data()))
        : crypto_aead_aes256gcm_decrypt(
              plaintext, &mlen, nullptr, ciphertext, ciphertext_len,
              raw_aad20, kDatagramHeaderSize, nonce, keys.recv_key.data());
    if (rc != 0) {
        sodium_memzero(plaintext, payload_len);
        return false;
    }
    plaintext_len = (size_t)mlen;
    return true;
}

bool OpenDatagram(const SessionKeys& keys, const DatagramHeader& header,
                  const uint8_t* ciphertext, size_t ciphertext_len,
                  uint8_t* plaintext, size_t& plaintext_len) {
    uint8_t aad[kDatagramHeaderSize];
    header.WriteTo(aad);
    return OpenDatagramRawAad(keys, aad, header, ciphertext, ciphertext_len, plaintext, plaintext_len);
}

void ProtectDatagram(const SessionKeys& keys, const DatagramHeader& header,
                     const uint8_t* plaintext, size_t plaintext_len, uint8_t* dest) {
    uint8_t nonce[kNonceSize];
    BuildNonce(keys.send_nonce_prefix.data(), header, nonce);
    uint8_t aad[kDatagramHeaderSize];
    header.WriteTo(aad);
    unsigned long long clen = 0;
    if (keys.send_state_ready_) {
        crypto_aead_aes256gcm_encrypt_afternm(
            dest, &clen, plaintext, plaintext_len,
            aad, kDatagramHeaderSize, nullptr, nonce,
            reinterpret_cast<const crypto_aead_aes256gcm_state*>(keys.send_state_.data()));
    } else {
        crypto_aead_aes256gcm_encrypt(
            dest, &clen, plaintext, plaintext_len,
            aad, kDatagramHeaderSize, nullptr, nonce, keys.send_key.data());
    }
}

bool OpenDatagramRawAadWithEpoch(SessionKeys& keys, const uint8_t* raw_aad20,
                                 const DatagramHeader& header, const uint8_t* ciphertext,
                                 size_t ciphertext_len, uint8_t* plaintext, size_t& plaintext_len,
                                 uint32_t* out_epoch) {
    const bool pkt_epoch_bit = (header.flags & kFlagKeyEpoch) != 0;
    const bool curr_epoch_bit = (keys.recv_epoch_ & 1u) != 0;

    if (pkt_epoch_bit == curr_epoch_bit) {
        if (!OpenDatagramRawAad(keys, raw_aad20, header, ciphertext, ciphertext_len, plaintext, plaintext_len))
            return false;
        if (out_epoch) *out_epoch = keys.recv_epoch_;
        return true;
    }

    // Opposite KeyEpoch parity: check pre-derived next epoch first (genuine rotation).
    if (!keys.recv_next_.valid) {
        const uint32_t next_ep = keys.recv_epoch_ + 1u;
        RatchetDirectionKey(keys.recv_key.data(), keys.recv_nonce_prefix.data(), next_ep,
                            keys.recv_next_.key.data(), keys.recv_next_.nonce_prefix.data());
        PrepareAesGcmState(keys.recv_next_.key.data(), keys.recv_next_.state.data(), keys.recv_next_.state_ready);
        keys.recv_next_.epoch = next_ep;
        keys.recv_next_.valid = true;
    }

    if (OpenWithKeyMaterial(keys.recv_next_.key.data(), keys.recv_next_.nonce_prefix.data(),
                            keys.recv_next_.state.data(), keys.recv_next_.state_ready,
                            raw_aad20, header, ciphertext, ciphertext_len, plaintext, plaintext_len)) {
        // Promote: prev = curr, curr = next, next = Ratchet(curr).
        keys.recv_prev_.Clear();
        keys.recv_prev_.key = keys.recv_key;
        keys.recv_prev_.nonce_prefix = keys.recv_nonce_prefix;
        keys.recv_prev_.state = keys.recv_state_;
        keys.recv_prev_.state_ready = keys.recv_state_ready_;
        keys.recv_prev_.epoch = keys.recv_epoch_;
        keys.recv_prev_.valid = true;

        keys.recv_key = keys.recv_next_.key;
        keys.recv_nonce_prefix = keys.recv_next_.nonce_prefix;
        keys.recv_state_ = keys.recv_next_.state;
        keys.recv_state_ready_ = keys.recv_next_.state_ready;
        keys.recv_epoch_ = keys.recv_next_.epoch;

        const uint32_t next_ep = keys.recv_epoch_ + 1u;
        keys.recv_next_.Clear();
        RatchetDirectionKey(keys.recv_key.data(), keys.recv_nonce_prefix.data(), next_ep,
                            keys.recv_next_.key.data(), keys.recv_next_.nonce_prefix.data());
        PrepareAesGcmState(keys.recv_next_.key.data(), keys.recv_next_.state.data(), keys.recv_next_.state_ready);
        keys.recv_next_.epoch = next_ep;
        keys.recv_next_.valid = true;

        if (out_epoch) *out_epoch = keys.recv_epoch_;
        return true;
    }

    // Reordered tail packet from epoch E - 1.
    if (keys.recv_prev_.valid &&
        OpenWithKeyMaterial(keys.recv_prev_.key.data(), keys.recv_prev_.nonce_prefix.data(),
                            keys.recv_prev_.state.data(), keys.recv_prev_.state_ready,
                            raw_aad20, header, ciphertext, ciphertext_len, plaintext, plaintext_len)) {
        if (out_epoch) *out_epoch = keys.recv_prev_.epoch;
        return true;
    }

    return false;
}

bool OpenDatagramWithEpoch(SessionKeys& keys, const DatagramHeader& header,
                           const uint8_t* ciphertext, size_t ciphertext_len,
                           uint8_t* plaintext, size_t& plaintext_len,
                           uint32_t* out_epoch) {
    uint8_t aad[kDatagramHeaderSize];
    header.WriteTo(aad);
    return OpenDatagramRawAadWithEpoch(keys, aad, header, ciphertext, ciphertext_len,
                                       plaintext, plaintext_len, out_epoch);
}

void ProtectDatagramWithEpoch(SessionKeys& keys, DatagramHeader& header,
                              const uint8_t* plaintext, size_t plaintext_len,
                              uint8_t* out_wire_dgram) {
    std::lock_guard<std::mutex> lk(keys.send_mutex_);
    const uint8_t ch = static_cast<uint8_t>(header.channel) & 7u;
    if (keys.send_seq_[ch] >= keys.rotation_threshold_) {
        const uint32_t next_ep = keys.send_epoch_ + 1u;
        uint8_t next_key[kKeySize];
        uint8_t next_prefix[kNoncePrefixSize];
        RatchetDirectionKey(keys.send_key.data(), keys.send_nonce_prefix.data(), next_ep,
                            next_key, next_prefix);
        memcpy(keys.send_key.data(), next_key, kKeySize);
        memcpy(keys.send_nonce_prefix.data(), next_prefix, kNoncePrefixSize);
        sodium_memzero(next_key, sizeof(next_key));
        sodium_memzero(next_prefix, sizeof(next_prefix));
        PrepareAesGcmState(keys.send_key.data(), keys.send_state_.data(), keys.send_state_ready_);
        keys.send_epoch_ = next_ep;
        std::memset(keys.send_seq_, 0, sizeof(keys.send_seq_));
    }

    header.sequence = ++keys.send_seq_[ch];
    if ((keys.send_epoch_ & 1u) != 0) {
        header.flags |= kFlagKeyEpoch;
    } else {
        header.flags &= static_cast<uint8_t>(~kFlagKeyEpoch);
    }

    header.WriteTo(out_wire_dgram);
    uint8_t nonce[kNonceSize];
    BuildNonce(keys.send_nonce_prefix.data(), header, nonce);
    unsigned long long clen = 0;
    if (keys.send_state_ready_) {
        crypto_aead_aes256gcm_encrypt_afternm(
            out_wire_dgram + kDatagramHeaderSize, &clen, plaintext, plaintext_len,
            out_wire_dgram, kDatagramHeaderSize, nullptr, nonce,
            reinterpret_cast<const crypto_aead_aes256gcm_state*>(keys.send_state_.data()));
    } else {
        crypto_aead_aes256gcm_encrypt(
            out_wire_dgram + kDatagramHeaderSize, &clen, plaintext, plaintext_len,
            out_wire_dgram, kDatagramHeaderSize, nullptr, nonce, keys.send_key.data());
    }
}

// ---- Handshake ----

void WriteHandshake(uint8_t* d, uint8_t role, const uint8_t* public_key, int width, int height,
                    uint8_t layout) {
    d[0] = kHandshakeMagic;
    d[1] = kHandshakeVersion;
    d[2] = role;
    memcpy(d + 3, public_key, kKeySize);
    StoreU32(d + 3 + kKeySize, (uint32_t)width);
    StoreU32(d + 3 + kKeySize + 4, (uint32_t)height);
    d[3 + kKeySize + 8] = layout;
}

void WriteHandshakeWithOptics(uint8_t* d, const uint8_t* public_key,
                              int req_refresh_hz, int req_height,
                              const HandshakeOptics& optics) {
    WriteHandshake(d, kRoleClientHello, public_key, req_refresh_hz, req_height, kLayoutMono);
    uint8_t* ext = d + kHandshakeSize;
    StoreU32(ext, kClientOpticsMagic);
    ext += 4;
    for (int i = 0; i < 4; ++i) { StoreF32(ext, optics.fov0[i]); ext += 4; }
    for (int i = 0; i < 4; ++i) { StoreF32(ext, optics.fov1[i]); ext += 4; }
    for (int i = 0; i < 4; ++i) { StoreF32(ext, optics.rel_rot0[i]); ext += 4; }
    for (int i = 0; i < 4; ++i) { StoreF32(ext, optics.rel_rot1[i]); ext += 4; }
    StoreF32(ext, optics.ipd_meters); ext += 4;
    StoreF32(ext, optics.refresh_hz);
}

namespace {
void WriteFixedCString(uint8_t* dst, size_t dst_len, const char* src) {
    std::memset(dst, 0, dst_len);
    if (!src || dst_len <= 1) return;
    const size_t n = std::min(dst_len - 1, std::strlen(src));
    std::memcpy(dst, src, n);
}

void WriteDeviceBlock(uint8_t* dst, const HandshakeDeviceProfile& p) {
    StoreU32(dst, kClientDeviceMagic);
    dst[4] = p.family;
    dst[5] = p.prefer_stage_space ? 1 : 0;
    dst[6] = static_cast<uint8_t>(0x01 | kClientCapYCoCg | kClientCapHostVersion | kClientCapHeaderYCoCg | kClientCapLogQuantCompact1 |
                                  (p.is_wired_ethernet ? kClientCapWiredEthernet : 0) |
                                  (p.supports_hybrid_hevc ? kClientCapHybridHevc : 0));
    dst[7] = static_cast<uint8_t>(kClientCap2HybridFocusYCoCg | kClientCap2HybridSkipFrames);
    WriteFixedCString(dst + 8, 32, p.manufacturer);
    WriteFixedCString(dst + 40, 48, p.model);
    WriteFixedCString(dst + 88, 32, p.device);
    WriteFixedCString(dst + 120, 48, p.runtime_name);
    WriteFixedCString(dst + 168, 48, p.interaction_profile);
}
} // namespace

void WriteHandshakeWithDevice(uint8_t* d, const uint8_t* public_key,
                              int req_refresh_hz, int req_height,
                              const HandshakeDeviceProfile& profile) {
    WriteHandshake(d, kRoleClientHello, public_key, req_refresh_hz, req_height, kLayoutMono);
    WriteDeviceBlock(d + kHandshakeSize, profile);
}

void WriteHandshakeWithOpticsAndDevice(uint8_t* d, const uint8_t* public_key,
                                       int req_refresh_hz, int req_height,
                                       const HandshakeOptics& optics,
                                       const HandshakeDeviceProfile& profile) {
    WriteHandshakeWithOptics(d, public_key, req_refresh_hz, req_height, optics);
    WriteDeviceBlock(d + kHandshakeSize + kHandshakeOpticsExtra, profile);
}

std::string NormalizeVersionString(const std::string& raw) {
    size_t start = 0;
    size_t end = raw.size();
    while (start < end && (raw[start] == ' ' || raw[start] == '\t' || raw[start] == '\r' || raw[start] == '\n')) {
        ++start;
    }
    while (end > start && (raw[end - 1] == ' ' || raw[end - 1] == '\t' || raw[end - 1] == '\r' || raw[end - 1] == '\n')) {
        --end;
    }
    if (start < end && (raw[start] == 'v' || raw[start] == 'V')) {
        ++start;
    }
    const size_t plus = raw.find('+', start);
    if (plus != std::string::npos && plus < end) {
        end = plus;
    }
    return raw.substr(start, end - start);
}

bool ReadHandshake(const uint8_t* data, size_t len, uint8_t& role,
                   uint8_t* public_key, int& width, int& height, uint8_t& layout,
                   uint8_t* focus_x_pct, uint8_t* focus_y_pct, uint8_t* periph_pct,
                   uint8_t* focus_mult_pct, bool* chroma444, uint8_t* extra_flags,
                   std::string* streamer_version,
                   uint8_t* video_codec_id) {
    if (streamer_version) streamer_version->clear();
    if (video_codec_id) *video_codec_id = 0;
    if (len < (size_t)kHandshakeSize) return false;
    if (data[0] != kHandshakeMagic || data[1] != kHandshakeVersion) return false;
    role = data[2];
    if (role != kRoleClientHello && role != kRoleHostReply && role != kRolePairingPending) return false;

    size_t base_len = len;
    if (role == kRoleHostReply && base_len > (size_t)kHandshakeSize) {
        // Strip optional trailing 'COD1' + codecId (5 B) before checking 'VER1'.
        if (base_len >= (size_t)kHandshakeSize + kHostCodecTrailerSize &&
            LoadU32(data + base_len - kHostCodecTrailerSize) == kHostCodecMagic) {
            if (video_codec_id) *video_codec_id = data[base_len - 1];
            base_len -= kHostCodecTrailerSize;
        }
        static constexpr size_t kBaseCandidates[4] = {
            (size_t)(kHandshakeSize + kHandshakeFoveatedExtra),
            (size_t)(kHandshakeSize + 4),
            (size_t)(kHandshakeSize + 1),
            (size_t)kHandshakeSize
        };
        for (size_t cand : kBaseCandidates) {
            if (base_len >= cand + 5 && LoadU32(data + cand) == kHostVersionMagic) {
                const uint8_t vlen = data[cand + 4];
                if (vlen <= kMaxHostVersionBytes && base_len == cand + 5 + vlen) {
                    if (streamer_version && vlen > 0) {
                        streamer_version->assign(reinterpret_cast<const char*>(data + cand + 5), vlen);
                    }
                    base_len = cand;
                    break;
                }
            }
        }
    }
    if (base_len != (size_t)kHandshakeSize && base_len != (size_t)(kHandshakeSize + 1) &&
        base_len != (size_t)(kHandshakeSize + 4) && base_len != (size_t)(kHandshakeSize + kHandshakeFoveatedExtra)) {
        if (streamer_version) streamer_version->clear();
        return false;
    }

    memcpy(public_key, data + 3, kKeySize);
    width = (int)LoadU32(data + 3 + kKeySize);
    height = (int)LoadU32(data + 3 + kKeySize + 4);
    layout = data[3 + kKeySize + 8];
    uint8_t fx = 35, fy = 35, pp = 30, fm = 100;
    uint8_t flags = 0;
    if (base_len == (size_t)(kHandshakeSize + 1)) {
        flags = data[kHandshakeSize];
    } else if (base_len >= (size_t)(kHandshakeSize + 4)) {
        if (layout != kLayoutFoveated) {
            if (streamer_version) streamer_version->clear();
            return false;
        }
        fx = data[kHandshakeSize];
        fy = data[kHandshakeSize + 1];
        pp = data[kHandshakeSize + 2];
        fm = data[kHandshakeSize + 3];
        if (base_len == (size_t)(kHandshakeSize + kHandshakeFoveatedExtra)) {
            flags = data[kHandshakeSize + 4];
        }
    }
    if (focus_x_pct) *focus_x_pct = fx;
    if (focus_y_pct) *focus_y_pct = fy;
    if (periph_pct) *periph_pct = pp;
    if (focus_mult_pct) *focus_mult_pct = fm;
    if (chroma444) *chroma444 = (flags & 0x01u) != 0;
    if (extra_flags) *extra_flags = flags;
    // An unknown layout would render something wrong whichever way it was guessed.
    if (layout != kLayoutMono && layout != kLayoutSideBySide && layout != kLayoutFoveated) {
        if (streamer_version) streamer_version->clear();
        return false;
    }
    return true;
}

// ---- FrameAssembler ----

void FrameAssembler::Reset(uint32_t frame_index, uint16_t fragment_count,
                           uint16_t fec_group_size, size_t max_payload_size) {
    frame_index_ = frame_index;
    fragment_count_ = fragment_count;
    fec_group_size_ = (fec_group_size >= 2) ? fec_group_size : kFecGroupSize;
    max_payload_size_ = max_payload_size >= kSafePayloadSize ? max_payload_size : (size_t)kMaxPayloadSize;
    slot_stride_ = (uint16_t)std::min<size_t>(max_payload_size_, 65535);
    contiguous_ = true;
    received_count_ = 0;
    received_bytes_ = 0;
    fec_repairs_ = 0;
    parity_count_ = (fragment_count >= 2)
        ? (uint16_t)((fragment_count + fec_group_size_ - 1) / fec_group_size_)
        : 0;
    if (fragment_count == 0) return;
    if (have_.size() < fragment_count) {
        have_.resize(fragment_count);
        frag_lens_.resize(fragment_count);
    }
    const size_t min_slab = (size_t)fragment_count * max_payload_size_;
    if (slab_.size() < min_slab) {
        slab_.resize(min_slab);
    }
    memset(have_.data(), 0, fragment_count);
    if (parity_count_ > 0) {
        if (have_parity_.size() < parity_count_) {
            have_parity_.resize(parity_count_);
            parity_lens_.resize(parity_count_);
            parity_xor_lens_.resize(parity_count_);
        }
        const size_t min_parity = (size_t)parity_count_ * max_payload_size_;
        if (parity_slab_.size() < min_parity) {
            parity_slab_.resize(min_parity);
        }
        memset(have_parity_.data(), 0, parity_count_);
    }
}

void FrameAssembler::BreakContiguity() {
    if (!contiguous_) return;
    const size_t old_stride = (size_t)slot_stride_;
    if (old_stride != max_payload_size_ && fragment_count_ > 1) {
        if (slab_.size() < (size_t)fragment_count_ * max_payload_size_) {
            slab_.resize((size_t)fragment_count_ * max_payload_size_);
        }
        for (int i = (int)fragment_count_ - 1; i > 0; --i) {
            if (have_[i]) {
                memmove(slab_.data() + (size_t)i * max_payload_size_,
                        slab_.data() + (size_t)i * old_stride,
                        frag_lens_[i]);
            }
        }
    }
    contiguous_ = false;
}

void FrameAssembler::TryRepairGroup(uint16_t g) {
    if (g >= parity_count_ || !have_parity_[g]) return;
    const uint16_t start = g * fec_group_size_;
    const uint16_t end = (uint16_t)std::min<uint32_t>(fragment_count_, (uint32_t)start + fec_group_size_);
    int missing = -1;
    for (uint16_t i = start; i < end; i++) {
        if (!have_[i]) {
            if (missing >= 0) return;
            missing = (int)i;
        }
    }
    if (missing < 0) return;

    uint16_t m_len = parity_xor_lens_[g];
    for (uint16_t i = start; i < end; i++) {
        if ((int)i != missing) m_len ^= frag_lens_[i];
    }
    if (m_len == 0 || m_len > parity_lens_[g] || m_len > max_payload_size_) return;

    const bool is_non_last = ((uint16_t)missing + 1 < fragment_count_);
    if (contiguous_ && ((is_non_last && m_len != slot_stride_) || m_len > slot_stride_)) {
        BreakContiguity();
    }

    const size_t stride = SlotStride();
    uint8_t* dst = slab_.data() + (size_t)missing * stride;
    const uint8_t* par = parity_slab_.data() + (size_t)g * max_payload_size_;
    memcpy(dst, par, m_len);
    for (uint16_t i = start; i < end; i++) {
        if ((int)i == missing) continue;
        const uint8_t* src = slab_.data() + (size_t)i * stride;
        const size_t xlen = std::min<size_t>(m_len, frag_lens_[i]);
        size_t b = 0;
        for (; b + 8 <= xlen; b += 8) {
            uint64_t dv, sv;
            memcpy(&dv, dst + b, 8);
            memcpy(&sv, src + b, 8);
            dv ^= sv;
            memcpy(dst + b, &dv, 8);
        }
        for (; b < xlen; b++) dst[b] ^= src[b];
    }
    frag_lens_[missing] = m_len;
    have_[missing] = 1;
    received_count_++;
    received_bytes_ += m_len;
    fec_repairs_++;
}

uint8_t* FrameAssembler::PrepareDirectSlot(bool is_parity, uint16_t index, size_t payload_capacity) const {
    if (is_parity) {
        if (index >= parity_count_ || have_parity_[index] || payload_capacity > max_payload_size_) {
            return nullptr;
        }
        return const_cast<uint8_t*>(parity_slab_.data()) + (size_t)index * max_payload_size_;
    }
    if (index >= fragment_count_ || have_[index] || payload_capacity > max_payload_size_) {
        return nullptr;
    }
    auto* self = const_cast<FrameAssembler*>(this);
    if (contiguous_) {
        const bool is_non_last = (index + 1 < fragment_count_);
        if (received_count_ == 0 && is_non_last && payload_capacity > 0 && payload_capacity <= max_payload_size_) {
            self->slot_stride_ = (uint16_t)payload_capacity;
        } else if ((is_non_last && payload_capacity != (size_t)slot_stride_) || payload_capacity > (size_t)slot_stride_) {
            self->BreakContiguity();
        }
    }
    return const_cast<uint8_t*>(slab_.data()) + (size_t)index * SlotStride();
}

void FrameAssembler::CommitDirectData(uint16_t fragment_index, size_t len) {
    if (fragment_index >= fragment_count_ || have_[fragment_index]) return;
    const size_t copy_len = len > max_payload_size_ ? max_payload_size_ : len;
    frag_lens_[fragment_index] = (uint16_t)copy_len;
    have_[fragment_index] = 1;
    received_count_++;
    received_bytes_ += copy_len;
    TryRepairGroup(fragment_index / fec_group_size_);
}

void FrameAssembler::CommitDirectParity(uint16_t group_index, size_t len) {
    if (group_index >= parity_count_ || have_parity_[group_index] || len < 2) return;
    uint8_t* slot = parity_slab_.data() + (size_t)group_index * max_payload_size_;
    const uint16_t xor_len = LoadU16(slot);
    const size_t payload_len = len - 2;
    const size_t copy_len = payload_len > max_payload_size_ ? max_payload_size_ : payload_len;
    // Shift left by 2 bytes in-place inside parity_slab_ so payload starts at offset 0.
    memmove(slot, slot + 2, copy_len);
    parity_xor_lens_[group_index] = xor_len;
    parity_lens_[group_index] = (uint16_t)copy_len;
    have_parity_[group_index] = 1;
    TryRepairGroup(group_index);
}

void FrameAssembler::Add(uint16_t fragment_index, const uint8_t* data, size_t len) {
    if (fragment_index >= fragment_count_ || have_[fragment_index]) return;
    const size_t copy_len = len > max_payload_size_ ? max_payload_size_ : len;
    const bool is_non_last = (fragment_index + 1 < fragment_count_);
    if (contiguous_) {
        if (received_count_ == 0 && is_non_last && copy_len > 0) {
            slot_stride_ = (uint16_t)copy_len;
        } else if ((is_non_last && copy_len != (size_t)slot_stride_) || copy_len > (size_t)slot_stride_) {
            BreakContiguity();
        }
    }
    memcpy(slab_.data() + (size_t)fragment_index * SlotStride(), data, copy_len);
    CommitDirectData(fragment_index, copy_len);
}

void FrameAssembler::AddParity(uint16_t group_index, const uint8_t* data, size_t len) {
    if (group_index >= parity_count_ || have_parity_[group_index] || len < 2) return;
    const uint16_t xor_len = LoadU16(data);
    const size_t payload_len = len - 2;
    const size_t copy_len = payload_len > max_payload_size_ ? max_payload_size_ : payload_len;
    memcpy(parity_slab_.data() + (size_t)group_index * max_payload_size_, data + 2, copy_len);
    parity_xor_lens_[group_index] = xor_len;
    parity_lens_[group_index] = (uint16_t)copy_len;
    have_parity_[group_index] = 1;
    TryRepairGroup(group_index);
}

bool FrameAssembler::IsComplete() const {
    return fragment_count_ > 0 && received_count_ == fragment_count_;
}

uint16_t FrameAssembler::ContiguousPrefixCount() const {
    uint16_t k = 0;
    while (k < fragment_count_ && have_[k]) {
        k++;
    }
    return k;
}

size_t FrameAssembler::ContiguousPrefixBytes() const {
    const uint16_t k = ContiguousPrefixCount();
    size_t total = 0;
    for (uint16_t i = 0; i < k; ++i) {
        total += frag_lens_[i];
    }
    return total;
}

bool FrameAssembler::CopyContiguousPrefix(uint8_t* out, size_t& out_bytes) const {
    out_bytes = 0;
    const uint16_t k = ContiguousPrefixCount();
    if (k == 0) return false;
    const size_t stride = SlotStride();
    const uint8_t* base = slab_.data();
    size_t offset = 0;
    for (uint16_t i = 0; i < k; ++i) {
        const size_t len = frag_lens_[i];
        memcpy(out + offset, base + (size_t)i * stride, len);
        offset += len;
    }
    out_bytes = offset;
    return true;
}

size_t TrimPyrowaveBitstreamToCompleteBlocks(const uint8_t* data, size_t len) {
    if (!data || len < 8) return 0;
    size_t offset = 0;
    while (offset + 8 <= len) {
        const uint16_t w1 = uint16_t(data[offset + 2]) | (uint16_t(data[offset + 3]) << 8);
        const bool extended = (w1 & 0x8000u) != 0;
        if (extended) {
            offset += 8;
            continue;
        }
        const size_t block_bytes = size_t(w1 & 0x0FFFu) * 4u;
        if (block_bytes < 8 || offset + block_bytes > len) {
            break;
        }
        offset += block_bytes;
    }
    return offset;
}

uint16_t FrameAssembler::MaxMissingRun() const {
    if (fragment_count_ == 0 || IsComplete()) return 0;
    uint16_t best = 0;
    uint16_t cur = 0;
    for (uint16_t i = 0; i < fragment_count_; ++i) {
        if (!have_[i]) {
            if (++cur > best) best = cur;
        } else {
            cur = 0;
        }
    }
    return best;
}

bool FrameAssembler::CopyTo(uint8_t* out) const {
    if (!IsComplete()) return false;
    const size_t stride = SlotStride();
    size_t offset = 0;
    const uint8_t* base = slab_.data();
    for (uint16_t i = 0; i < fragment_count_; i++) {
        const size_t len = frag_lens_[i];
        memcpy(out + offset, base + (size_t)i * stride, len);
        offset += len;
    }
    return true;
}

bool FrameAssembler::TakeContiguous(std::vector<uint8_t>& out_slab, size_t& out_bytes) {
    if (!IsComplete() || !contiguous_) return false;
    out_bytes = received_bytes_;
    slab_.swap(out_slab);
    fragment_count_ = 0;
    received_count_ = 0;
    received_bytes_ = 0;
    return true;
}

// ---- FramedTcpSocket ----

void FramedTcpSocket::Close() {
    // Two-phase close: hold send_mu_, issue ::shutdown() and publish fd_ = -1 to wake
    // any blocked RecvDatagram() immediately, then acquire rx_mu_ before ::close(fd)
    // so the kernel can never reuse the descriptor while RefillRxBuffer() still holds it.
    std::lock_guard<std::mutex> send_lk(send_mu_);
    const int fd = fd_.exchange(-1, std::memory_order_acq_rel);
    if (fd >= 0) {
#ifdef _WIN32
        ::shutdown(static_cast<SOCKET>(fd), SD_BOTH);
#else
        ::shutdown(fd, SHUT_RDWR);
#endif
    }
    std::lock_guard<std::mutex> rx_lk(rx_mu_);
    if (fd >= 0) {
#ifdef _WIN32
        ::closesocket(static_cast<SOCKET>(fd));
#else
        ::close(fd);
#endif
    }
    rx_head_ = 0;
    rx_tail_ = 0;
}

bool FramedTcpSocket::Connect(const char* ip, uint16_t port, int timeout_ms) {
    Close();
    if (!ip || ip[0] == '\0' || port == 0) return false;

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    if (::inet_pton(AF_INET, ip, &addr.sin_addr) != 1) return false;

#ifdef _WIN32
    SOCKET s = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) return false;
    int nodelay = 1;
    ::setsockopt(s, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&nodelay), sizeof(nodelay));
    int rcvbuf = 4 * 1024 * 1024;
    ::setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char*>(&rcvbuf), sizeof(rcvbuf));

    u_long nb = 1;
    ::ioctlsocket(s, FIONBIO, &nb);
    int rc = ::connect(s, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr));
    if (rc == SOCKET_ERROR) {
        int err = ::WSAGetLastError();
        if (err != WSAEWOULDBLOCK) {
            ::closesocket(s);
            return false;
        }
        WSAPOLLFD pfd{};
        pfd.fd = s;
        pfd.events = POLLOUT;
        int pr = ::WSAPoll(&pfd, 1, timeout_ms);
        if (pr <= 0 || (pfd.revents & (POLLERR | POLLHUP | POLLNVAL))) {
            ::closesocket(s);
            return false;
        }
        int so_err = 0;
        int so_len = sizeof(so_err);
        if (::getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&so_err), &so_len) != 0 || so_err != 0) {
            ::closesocket(s);
            return false;
        }
    }
    nb = 0;
    ::ioctlsocket(s, FIONBIO, &nb);
    {
        std::lock_guard<std::mutex> send_lk(send_mu_);
        std::lock_guard<std::mutex> rx_lk(rx_mu_);
        fd_.store(static_cast<int>(s), std::memory_order_release);
    }
    return true;
#else
    int s = ::socket(AF_INET, SOCK_STREAM, 0);
    if (s < 0) return false;
    int nodelay = 1;
    ::setsockopt(s, IPPROTO_TCP, TCP_NODELAY, &nodelay, sizeof(nodelay));
    int rcvbuf = 4 * 1024 * 1024;
    ::setsockopt(s, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));
    int sndbuf = 1 * 1024 * 1024;
    ::setsockopt(s, SOL_SOCKET, SO_SNDBUF, &sndbuf, sizeof(sndbuf));

    int flags = ::fcntl(s, F_GETFL, 0);
    if (flags >= 0) ::fcntl(s, F_SETFL, flags | O_NONBLOCK);
    int rc = ::connect(s, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr));
    if (rc < 0) {
        if (errno != EINPROGRESS) {
            ::close(s);
            return false;
        }
        pollfd pfd{s, POLLOUT, 0};
        int pr = ::poll(&pfd, 1, timeout_ms);
        if (pr <= 0 || (pfd.revents & (POLLERR | POLLHUP | POLLNVAL))) {
            ::close(s);
            return false;
        }
        int so_err = 0;
        socklen_t so_len = sizeof(so_err);
        if (::getsockopt(s, SOL_SOCKET, SO_ERROR, &so_err, &so_len) != 0 || so_err != 0) {
            ::close(s);
            return false;
        }
    }
    if (flags >= 0) ::fcntl(s, F_SETFL, flags);
    {
        std::lock_guard<std::mutex> send_lk(send_mu_);
        std::lock_guard<std::mutex> rx_lk(rx_mu_);
        fd_.store(s, std::memory_order_release);
    }
    return true;
#endif
}

bool FramedTcpSocket::WriteAll(int fd, const uint8_t* src, size_t len) {
    size_t off = 0;
    while (off < len) {
#ifdef _WIN32
        int n = ::send(static_cast<SOCKET>(fd), reinterpret_cast<const char*>(src + off),
                       static_cast<int>(len - off), 0);
        if (n <= 0) return false;
        off += static_cast<size_t>(n);
#else
        ssize_t n = ::send(fd, src + off, len - off, MSG_NOSIGNAL);
        if (n < 0) {
            if (errno == EINTR) continue;
            return false;
        }
        if (n == 0) return false;
        off += static_cast<size_t>(n);
#endif
    }
    return true;
}

bool FramedTcpSocket::SendDatagram(const uint8_t* data, size_t len) {
    if (!data || len == 0 || len > kMaxFrameSize) return false;
    std::lock_guard<std::mutex> lk(send_mu_);
    const int fd = fd_.load(std::memory_order_acquire);
    if (fd < 0) return false;

    uint8_t hdr[2] = {
        static_cast<uint8_t>(len & 0xFFu),
        static_cast<uint8_t>((len >> 8) & 0xFFu),
    };
#ifndef _WIN32
    // Send header + payload in one syscall to avoid extra TCP segments.
    iovec iov[2];
    iov[0].iov_base = hdr;
    iov[0].iov_len = 2;
    iov[1].iov_base = const_cast<uint8_t*>(data);
    iov[1].iov_len = len;
    msghdr msg{};
    msg.msg_iov = iov;
    msg.msg_iovlen = 2;
    const ssize_t n = ::sendmsg(fd, &msg, MSG_NOSIGNAL);
    if (n == static_cast<ssize_t>(2 + len)) return true;
    if (n < 0) {
        if (errno != EINTR) return false;
        return WriteAll(fd, hdr, 2) && WriteAll(fd, data, len);
    }
    // Partial sendmsg: finish remaining bytes.
    size_t sent = static_cast<size_t>(n);
    if (sent < 2) {
        return WriteAll(fd, hdr + sent, 2 - sent) && WriteAll(fd, data, len);
    }
    return WriteAll(fd, data + (sent - 2), len - (sent - 2));
#else
    if (len <= 2048) {
        uint8_t stack_buf[2050];
        stack_buf[0] = hdr[0];
        stack_buf[1] = hdr[1];
        std::memcpy(stack_buf + 2, data, len);
        return WriteAll(fd, stack_buf, 2 + len);
    }
    return WriteAll(fd, hdr, 2) && WriteAll(fd, data, len);
#endif
}

bool FramedTcpSocket::RefillRxBuffer(int timeout_ms, bool& timed_out) {
    timed_out = false;
    const int fd = fd_.load(std::memory_order_acquire);
    if (fd < 0) return false;
    if (rx_buf_.size() < kRxBufSize) rx_buf_.resize(kRxBufSize);

    const size_t avail = rx_tail_ - rx_head_;
    if (avail == 0) {
        rx_head_ = 0;
        rx_tail_ = 0;
    } else if (rx_head_ > 0 && (kRxBufSize - rx_tail_) < (64 * 1024)) {
        std::memmove(rx_buf_.data(), rx_buf_.data() + rx_head_, avail);
        rx_head_ = 0;
        rx_tail_ = avail;
    }

#ifdef _WIN32
    int remaining_ms = timeout_ms;
    for (;;) {
        if (fd_.load(std::memory_order_acquire) < 0) return false;
        const int slice_ms = (remaining_ms > 50) ? 50 : remaining_ms;
        WSAPOLLFD pfd{};
        pfd.fd = static_cast<SOCKET>(fd);
        pfd.events = POLLIN;
        int pr = ::WSAPoll(&pfd, 1, slice_ms);
        if (pr == 0) {
            remaining_ms -= slice_ms;
            if (remaining_ms <= 0) { timed_out = true; return false; }
            continue;
        }
        if (pr < 0 || ((pfd.revents & (POLLERR | POLLHUP | POLLNVAL)) && !(pfd.revents & POLLIN))) {
            return false;
        }
        break;
    }
    int n = ::recv(static_cast<SOCKET>(fd), reinterpret_cast<char*>(rx_buf_.data() + rx_tail_),
                   static_cast<int>(kRxBufSize - rx_tail_), 0);
    if (n <= 0) return false;
    rx_tail_ += static_cast<size_t>(n);
    return true;
#else
    for (;;) {
        if (fd_.load(std::memory_order_acquire) < 0) return false;
        if (timeout_ms > 0) {
            pollfd pfd{fd, POLLIN, 0};
            int pr = ::poll(&pfd, 1, timeout_ms);
            if (pr == 0) { timed_out = true; return false; }
            if (pr < 0) {
                if (errno == EINTR) continue;
                return false;
            }
            if ((pfd.revents & (POLLERR | POLLHUP | POLLNVAL)) && !(pfd.revents & POLLIN)) {
                return false;
            }
        }
        const int recv_flags = (timeout_ms <= 0) ? MSG_DONTWAIT : 0;
        ssize_t n = ::recv(fd, rx_buf_.data() + rx_tail_, kRxBufSize - rx_tail_, recv_flags);
        if (n < 0) {
            if (errno == EINTR) continue;
            if (timeout_ms <= 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
                timed_out = true;
                return false;
            }
            return false;
        }
        if (n == 0) return false;
        rx_tail_ += static_cast<size_t>(n);
#ifdef TCP_QUICKACK
        int one = 1;
        ::setsockopt(fd, IPPROTO_TCP, TCP_QUICKACK, &one, sizeof(one));
#endif
        return true;
    }
#endif
}

int FramedTcpSocket::RecvDatagram(uint8_t* out_buf, size_t max_len, int timeout_ms) {
    if (!out_buf || max_len == 0) return -1;
    std::unique_lock<std::mutex> rx_lk(rx_mu_);
    if (fd_.load(std::memory_order_acquire) < 0) return -1;

    // Fast path: serve complete framed datagrams directly out of the 512 KB user-space read
    // buffer with zero kernel syscalls. Leave partial headers/payloads intact and return 0
    // immediately when timeout_ms == 0 so RX never blocks on a split frame.
    while (rx_tail_ - rx_head_ < 2) {
        bool timed_out = false;
        if (!RefillRxBuffer(timeout_ms, timed_out)) {
            if (timed_out) return 0;
            rx_lk.unlock();
            Close();
            return -1;
        }
        if (rx_tail_ - rx_head_ < 2 && timeout_ms <= 0) {
            return 0;
        }
    }

    const size_t frame_len = static_cast<size_t>(rx_buf_[rx_head_]) |
                             (static_cast<size_t>(rx_buf_[rx_head_ + 1]) << 8);
    if (frame_len == 0 || frame_len > kMaxFrameSize || frame_len > max_len) {
        rx_lk.unlock();
        Close();
        return -1;
    }

    const size_t total_needed = 2 + frame_len;
    while (rx_tail_ - rx_head_ < total_needed) {
        bool timed_out = false;
        if (!RefillRxBuffer(timeout_ms, timed_out)) {
            if (timed_out) return 0;
            rx_lk.unlock();
            Close();
            return -1;
        }
        if (rx_tail_ - rx_head_ < total_needed && timeout_ms <= 0) {
            return 0;
        }
    }

    std::memcpy(out_buf, rx_buf_.data() + rx_head_ + 2, frame_len);
    rx_head_ += total_needed;
    if (rx_head_ == rx_tail_) {
        rx_head_ = 0;
        rx_tail_ = 0;
    }
    return static_cast<int>(frame_len);
}

} // namespace pyrolinkvr