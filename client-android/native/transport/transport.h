// PyrolinkVR client transport: the receive side of the bring-up wire format.
//
// This must match the PC's SessionCrypto / DatagramHeader / BringUpHandshake byte for
// byte. The constants and layout below are transcribed from those sources; the crypto
// is libsodium (X25519, HKDF-SHA256, AES-256-GCM). A PC-side test vector pins the
// derivation so a transcription error fails a test rather than the stream.
#pragma once

#include <cstdint>
#include <cstddef>
#include <array>
#include <atomic>
#include <mutex>
#include <vector>
#include <string>

namespace pyrolinkvr {

// ---- Wire constants (DatagramHeader.cs, BringUpHandshake.cs, SessionCrypto.cs) ----

constexpr uint8_t kDatagramMagic = 0xA7;
constexpr uint8_t kDatagramVersion = 1;
constexpr int kDatagramHeaderSize = 20;
constexpr int kSafePayloadSize = 1400;
constexpr int kMaxPayloadSize = 1436;
constexpr size_t kMaxFramedTcpPayloadSize = 49152; // 48 KB super-frames (Direct USB TCP only)
constexpr size_t kMaxFramedTcpDatagramSize = kMaxFramedTcpPayloadSize + 128;

constexpr uint8_t kHandshakeMagic = 0xB7;
constexpr uint8_t kHandshakeVersion = 1;
constexpr uint8_t kRoleClientHello = 1;
constexpr uint8_t kRoleHostReply = 2;
constexpr uint8_t kRolePairingPending = 3;
constexpr int kKeySize = 32;
// magic + version + role + key + width + height + layout. The layout byte tells the client
// whether the canvas is one image for both eyes or side-by-side stereo; inferring it from the
// aspect ratio would misread a 2:1 desktop as stereo.
constexpr int kHandshakeSize = 1 + 1 + 1 + kKeySize + 4 + 4 + 1; // 44
constexpr int kHandshakeFoveatedExtra = 5; // focusX%, focusY%, periph%, focusMult%, chroma444
constexpr uint32_t kClientOpticsMagic = 0x3154504Fu; // 'OPT1' little-endian
constexpr int kHandshakeOpticsExtra = 76;            // magic + fov0(4) + fov1(4) + rel_rot0(4) + rel_rot1(4) + ipd + hz
constexpr uint32_t kClientDeviceMagic = 0x31564544u; // 'DEV1' little-endian
constexpr int kHandshakeDeviceExtra = 216;           // magic(4)+family(1)+stage(1)+pad(2)+mf(32)+mdl(48)+dev(32)+rt(48)+ip(48)
constexpr uint8_t kClientCapMotionReprojection = 0x02; // DEV1 reserved capability byte (+6) bit 1
constexpr uint8_t kClientCapYCoCg = 0x04;              // DEV1 reserved capability byte (+6) bit 2
constexpr uint8_t kClientCapHostVersion = 0x08;        // DEV1 reserved capability byte (+6) bit 3 ('VER1' reply trailer)
constexpr uint8_t kClientCapHeaderYCoCg = 0x10;        // DEV1 reserved capability byte (+6) bit 4 (per-frame YCoCg flag in FoveatedViewHeader.coded_width)
constexpr uint8_t kClientCapLogQuantCompact1 = 0x20;        // DEV1 reserved capability byte (+6) bit 5 (Fast 128-way LogQuant + Compact1)
constexpr uint8_t kClientCapWiredEthernet = 0x40;      // DEV1 reserved capability byte (+6) bit 6 (client connected via wired Ethernet adapter)
constexpr uint8_t kClientCapHybridHevc = 0x80;         // DEV1 reserved capability byte (+6) bit 7 (client supports Hybrid HEVC + PyroWave)
constexpr uint8_t kClientCap2HybridFocusYCoCg = 0x01;  // DEV1 reserved capability byte 2 (+7) bit 0 (client supports independent YCoCg-R on Hybrid Focus views)
constexpr uint8_t kClientCap2HybridSkipFrames = 0x02;  // DEV1 reserved capability byte 2 (+7) bit 1 (client supports 3-view Tier-1 skip frames in Hybrid mode)
constexpr uint32_t kHostVersionMagic = 0x31524556u;    // 'VER1' little-endian (4B magic + 1B len + UTF-8)
constexpr size_t kMaxHostVersionBytes = 32;
constexpr uint32_t kHostCodecMagic = 0x31444F43u;      // 'COD1' little-endian (4B magic + 1B VideoCodecId)
constexpr size_t kHostCodecTrailerSize = 5;
constexpr uint8_t kHostFlagLogQuantCompact1 = 0x02;         // RoleHostReply extra_flags bit 1 (host uses LogQuant + Compact1)
constexpr uint8_t kHostFlagYCoCg = 0x80;               // RoleHostReply extra_flags bit 7
constexpr int kHandshakeIdn1Extra = 100;             // 'IDN1'(4) + ed25519_pk(32) + sig(64)
constexpr uint32_t kClientMaxRectMagic = 0x3158414Du; // 'MAX1' little-endian
constexpr int kHandshakeMaxRectExtra = 12;           // 'MAX1'(4) + max_w(4) + max_h(4)

void AppendIdn1Trailer(std::vector<uint8_t>& hello_buf,
                       const uint8_t ephemeral_x25519_pk[32],
                       const uint8_t ed25519_pk[32],
                       const uint8_t ed25519_sk[64]);

bool LoadOrCreateIdentityKeypair(const std::string& key_path,
                                 uint8_t pub_out[32],
                                 uint8_t sec_out[64]);

constexpr uint8_t kLayoutMono = 0;
constexpr uint8_t kLayoutSideBySide = 1;
constexpr uint8_t kLayoutFoveated = 2;
constexpr int kDefaultHandshakePort = 40221;

struct FoveatedViewHeader {
    uint16_t offset_x = 0;
    uint16_t offset_y = 0;
    uint16_t width = 0;
    uint16_t height = 0;
    uint16_t coded_width = 0;
    uint16_t coded_height = 0;
};
constexpr int kFoveatedViewHeaderSize = 12;

constexpr int kNonceSize = 12;
constexpr int kNoncePrefixSize = 4;
constexpr int kTagSize = 16;
constexpr uint32_t kSessionId = 1;
constexpr uint8_t kProtocolVersion = 1;

enum class Channel : uint8_t {
    Control = 0, Tracking = 1, Video = 2, Feedback = 3, Audio = 4, Ping = 5,
};

constexpr uint8_t kFlagFragment = 1 << 0;
constexpr uint8_t kFlagLastFragment = 1 << 1;
constexpr uint8_t kFlagParity = 1 << 2;
constexpr uint8_t kFlagKeyEpoch = 1 << 3;
constexpr uint8_t kFlagFecBurst = 1 << 4;
constexpr uint8_t kReservedMask = 0b11100000;
constexpr uint32_t kKeyRotationSequenceThreshold = 1u << 30;

// ---- Datagram header ----

struct DatagramHeader {
    uint8_t version = 0;
    Channel channel = Channel::Control;
    uint8_t flags = 0;
    uint32_t session_id = 0;
    uint32_t sequence = 0;
    uint32_t frame_index = 0;
    uint16_t fragment_index = 0;
    uint16_t fragment_count = 0; // low 12 bits
    uint8_t view_index = 0;      // top 4 bits of the packed u16

    bool IsFragment() const { return (flags & kFlagFragment) != 0; }

    // Parses without allocating; false for anything that must be dropped silently.
    static bool TryRead(const uint8_t* data, size_t len, DatagramHeader& out);
    void WriteTo(uint8_t* dest) const;
};

// ---- Session keys and crypto ----

struct DirectionKeyState {
    std::array<uint8_t, kKeySize> key{};
    std::array<uint8_t, kNoncePrefixSize> nonce_prefix{};
    alignas(16) std::array<uint8_t, 512> state{};
    bool state_ready = false;
    uint32_t epoch = 0;
    bool valid = false;
    void Clear() noexcept;
};

struct SessionKeys {
    std::array<uint8_t, kKeySize> send_key{};
    std::array<uint8_t, kNoncePrefixSize> send_nonce_prefix{};
    std::array<uint8_t, kKeySize> recv_key{};
    std::array<uint8_t, kNoncePrefixSize> recv_nonce_prefix{};
    // Precomputed 16-byte aligned libsodium crypto_aead_aes256gcm_state buffers (512 bytes each).
    alignas(16) std::array<uint8_t, 512> send_state_{};
    alignas(16) std::array<uint8_t, 512> recv_state_{};
    bool send_state_ready_ = false; // protected by send_mutex_
    bool recv_state_ready_ = false; // owned by RX thread

    // Bidirectional KeyEpoch rotation state (send protected by send_mutex_; recv owned by RX thread).
    mutable std::mutex send_mutex_;
    uint32_t send_epoch_ = 0;
    uint32_t send_seq_[8]{};
    uint32_t rotation_threshold_ = kKeyRotationSequenceThreshold;
    uint32_t recv_epoch_ = 0;
    DirectionKeyState recv_next_{};
    DirectionKeyState recv_prev_{};

    void InitEpochState() noexcept;
    void ClearCryptoStates() noexcept;
};

// X25519 keypair. The private key is the caller's to zero when done.
struct KeyPair {
    std::array<uint8_t, kKeySize> private_key{};
    std::array<uint8_t, kKeySize> public_key{};
};

KeyPair GenerateKeyPair();

// Derives per-direction keys exactly as SessionCrypto.DeriveKeys does. role_is_client
// selects which okm half is send vs recv (client sends with the second half).
bool DeriveKeys(const uint8_t* own_private, const uint8_t* peer_public,
                const uint8_t* own_public, uint32_t session_id, bool role_is_client,
                SessionKeys& out);

// Opens one datagram payload (ciphertext = payload + 16-byte tag). The 20-byte header is
// the AAD. Returns false on any tampering/key mismatch/truncation; plaintext is zeroed on
// failure. plaintext must hold at least ciphertext_len - kTagSize bytes.
bool OpenDatagram(const SessionKeys& keys, const DatagramHeader& header,
                  const uint8_t* ciphertext, size_t ciphertext_len,
                  uint8_t* plaintext, size_t& plaintext_len);

// Zero-serialization variant using the already-received 20-byte wire header as AAD directly.
bool OpenDatagramRawAad(const SessionKeys& keys, const uint8_t* raw_aad20,
                        const DatagramHeader& header, const uint8_t* ciphertext,
                        size_t ciphertext_len, uint8_t* plaintext, size_t& plaintext_len);

// Protects one datagram payload into dest (payload_len + kTagSize bytes). Used by the
// tracking uplink and by the interop test.
void ProtectDatagram(const SessionKeys& keys, const DatagramHeader& header,
                     const uint8_t* plaintext, size_t plaintext_len, uint8_t* dest);

// Derives the next key epoch's per-direction AES-256-GCM key and 4-byte nonce prefix
// using HKDF-SHA256. Byte-for-byte identical to SessionCrypto.RatchetDirectionKey.
void RatchetDirectionKey(const uint8_t current_key[kKeySize],
                         const uint8_t current_nonce_prefix[kNoncePrefixSize],
                         uint32_t next_epoch,
                         uint8_t next_key_out[kKeySize],
                         uint8_t next_nonce_prefix_out[kNoncePrefixSize]);

// Epoch-aware AEAD open: authenticates under current recv epoch, advances to recv_next_ when
// the opposite KeyEpoch parity authenticates, and still accepts reordered tail packets from recv_prev_.
bool OpenDatagramRawAadWithEpoch(SessionKeys& keys, const uint8_t* raw_aad20,
                                 const DatagramHeader& header, const uint8_t* ciphertext,
                                 size_t ciphertext_len, uint8_t* plaintext, size_t& plaintext_len,
                                 uint32_t* out_epoch = nullptr);

bool OpenDatagramWithEpoch(SessionKeys& keys, const DatagramHeader& header,
                           const uint8_t* ciphertext, size_t ciphertext_len,
                           uint8_t* plaintext, size_t& plaintext_len,
                           uint32_t* out_epoch = nullptr);

// Thread-safe epoch-aware protect: allocates the next per-channel sequence (rotating send_epoch_
// before crossing rotation_threshold_), stamps kFlagKeyEpoch, writes the 20-byte header at
// out_wire_dgram[0..20), and seals plaintext+tag at out_wire_dgram[20..].
void ProtectDatagramWithEpoch(SessionKeys& keys, DatagramHeader& header,
                              const uint8_t* plaintext, size_t plaintext_len,
                              uint8_t* out_wire_dgram);

// ---- Handshake ----

struct HandshakeOptics {
    float fov0[4]{};     // left eye: left, right, up, down (radians)
    float fov1[4]{};     // right eye: left, right, up, down (radians)
    float rel_rot0[4]{1.0f, 0.0f, 0.0f, 0.0f}; // w, x, y, z
    float rel_rot1[4]{1.0f, 0.0f, 0.0f, 0.0f}; // w, x, y, z
    float ipd_meters = 0.0f;
    float refresh_hz = 0.0f;
    bool valid = false;
};

struct HandshakeDeviceProfile {
    uint8_t family = 0; // Matches ControllerFamily in pyrolinkvr.fbs
    bool prefer_stage_space = false;
    bool is_wired_ethernet = false;
    bool supports_hybrid_hevc = false;
    char manufacturer[32]{};
    char model[48]{};
    char device[32]{};
    char runtime_name[48]{};
    char interaction_profile[48]{};
};

void WriteHandshake(uint8_t* dest, uint8_t role, const uint8_t* public_key,
                    int width, int height, uint8_t layout = kLayoutMono);
void WriteHandshakeWithOptics(uint8_t* dest, const uint8_t* public_key,
                              int req_refresh_hz, int req_height,
                              const HandshakeOptics& optics);
void WriteHandshakeWithDevice(uint8_t* dest, const uint8_t* public_key,
                              int req_refresh_hz, int req_height,
                              const HandshakeDeviceProfile& profile);
void WriteHandshakeWithOpticsAndDevice(uint8_t* dest, const uint8_t* public_key,
                                       int req_refresh_hz, int req_height,
                                       const HandshakeOptics& optics,
                                       const HandshakeDeviceProfile& profile);
// Normalizes a version string for comparison (trims whitespace, strips leading 'v'/'V' and '+build' suffix).
std::string NormalizeVersionString(const std::string& raw);

bool ReadHandshake(const uint8_t* data, size_t len, uint8_t& role,
                   uint8_t* public_key, int& width, int& height, uint8_t& layout,
                   uint8_t* focus_x_pct = nullptr, uint8_t* focus_y_pct = nullptr,
                   uint8_t* periph_pct = nullptr, uint8_t* focus_mult_pct = nullptr,
                   bool* chroma444 = nullptr, uint8_t* extra_flags = nullptr,
                   std::string* streamer_version = nullptr,
                   uint8_t* video_codec_id = nullptr);

// ---- Frame reassembly ----

// Reassembles one view of one frame from fragments. The bring-up streamer sends view 0
// only; foveated streaming waits on all four. Fragments are placed by index; the view is
// complete when every slot [0, fragment_count) has arrived.
class FrameAssembler {
public:
    static constexpr uint16_t kFecGroupSize = 10;
    static constexpr uint16_t kBurstFecGroupSize = 5;

    void Reset(uint32_t frame_index, uint16_t fragment_count,
               uint16_t fec_group_size = kFecGroupSize,
               size_t max_payload_size = kMaxPayloadSize);
    void Add(uint16_t fragment_index, const uint8_t* data, size_t len);
    void AddParity(uint16_t group_index, const uint8_t* data, size_t len);
    // Returns the destination slab buffer so AEAD decryption can write directly in-place
    // without an intermediate stack copy (nullptr if duplicate or out of range).
    uint8_t* PrepareDirectSlot(bool is_parity, uint16_t index, size_t payload_capacity) const;
    void CommitDirectData(uint16_t fragment_index, size_t len);
    void CommitDirectParity(uint16_t group_index, size_t len);
    bool IsComplete() const;
    uint16_t FragmentCount() const { return fragment_count_; }
    uint16_t ContiguousPrefixCount() const;
    size_t ContiguousPrefixBytes() const;
    bool CopyContiguousPrefix(uint8_t* out, size_t& out_bytes) const;
    uint16_t MaxMissingRun() const;
    size_t ReceivedBytes() const { return received_bytes_; }
    // Copies the reassembled bitstream into out (must hold ReceivedBytes()).
    bool CopyTo(uint8_t* out) const;
    // Swaps out the already-contiguous reassembled slab in O(1) with zero memcpy when
    // all fragments shared a uniform payload stride. Returns false if non-contiguous
    // (caller should fall back to CopyTo). On true, out_bytes == ReceivedBytes() and
    // the previous contents of out_slab are recycled as the assembler's reusable slab.
    bool TakeContiguous(std::vector<uint8_t>& out_slab, size_t& out_bytes);
    uint32_t frame_index() const { return frame_index_; }
    uint32_t fec_repairs() const { return fec_repairs_; }
    uint16_t fec_group_size() const { return fec_group_size_; }
    // Completeness of the frame in flight, for diagnosing "not ready" drops: a frame with
    // most bytes but one missing fragment is packet loss, while one that is complete but
    // still not ready is a streamer-side fault. The client cannot tell them apart otherwise.
    uint16_t fragment_count() const { return fragment_count_; }
    uint16_t received_count() const { return received_count_; }

private:
    void TryRepairGroup(uint16_t group_index);
    size_t SlotStride() const { return contiguous_ ? (size_t)slot_stride_ : max_payload_size_; }
    void BreakContiguity();

    uint32_t frame_index_ = 0;
    uint16_t fragment_count_ = 0;
    uint16_t fec_group_size_ = kFecGroupSize;
    size_t max_payload_size_ = kMaxPayloadSize;
    uint16_t slot_stride_ = kSafePayloadSize;
    bool contiguous_ = true;
    uint16_t received_count_ = 0;
    size_t received_bytes_ = 0;
    uint32_t fec_repairs_ = 0;
    // Contiguous reusable slab indexed by fragment_index * kMaxPayloadSize so
    // ReceiveLoop does zero per-packet or per-frame heap allocations in steady state.
    std::vector<uint8_t> slab_;
    std::vector<uint16_t> frag_lens_;
    std::vector<uint8_t> have_;
    uint16_t parity_count_ = 0;
    std::vector<uint8_t> parity_slab_;
    std::vector<uint16_t> parity_lens_;
    std::vector<uint16_t> parity_xor_lens_;
    std::vector<uint8_t> have_parity_;
};

// Trims a truncated PyroWave bitstream prefix to the end of the last complete
// 8-byte-header-delimited wavelet block so pyrowave_decoder_push_packet() accepts
// it cleanly with zero parse errors and treats missing tail HF bands as zero.
size_t TrimPyrowaveBitstreamToCompleteBlocks(const uint8_t* data, size_t len);

class ReplayWindow {
public:
    void Reset() noexcept {
        initialized_ = false;
        max_seq_ = 0;
        bitmap_ = 0;
    }

    // Returns true if seq has already been seen or is older than the 64-packet window.
    bool IsReplay(uint64_t seq) const noexcept {
        if (!initialized_) return false;
        if (seq > max_seq_) return false;
        const uint64_t delta = max_seq_ - seq;
        if (delta >= 64) return true;
        return (bitmap_ & (1ULL << delta)) != 0;
    }

    // MUST be called ONLY AFTER AEAD authentication succeeds.
    void Commit(uint64_t seq) noexcept {
        if (!initialized_) {
            initialized_ = true;
            max_seq_ = seq;
            bitmap_ = 1ULL;
            return;
        }
        if (seq > max_seq_) {
            const uint64_t shift = seq - max_seq_;
            bitmap_ = (shift >= 64) ? 1ULL : ((bitmap_ << shift) | 1ULL);
            max_seq_ = seq;
        } else {
            const uint64_t delta = max_seq_ - seq;
            if (delta < 64) {
                bitmap_ |= (1ULL << delta);
            }
        }
    }

private:
    bool initialized_ = false;
    uint64_t max_seq_ = 0;
    uint64_t bitmap_ = 0;
};

// Two-epoch replay window allowing sequence numbers to reset cleanly on KeyEpoch transitions
// while still preventing replays of delayed tail packets from epoch E - 1.
class EpochReplayWindow {
public:
    void Reset() noexcept {
        curr_epoch_ = 0;
        has_prev_ = false;
        prev_epoch_ = 0;
        curr_.Reset();
        prev_.Reset();
    }

    // MUST be called ONLY AFTER AEAD authentication succeeds.
    bool TryAccept(uint32_t epoch, uint32_t seq) noexcept {
        if (epoch == curr_epoch_) {
            if (curr_.IsReplay(seq)) return false;
            curr_.Commit(seq);
            return true;
        }
        if (epoch == curr_epoch_ + 1u) {
            prev_ = curr_;
            prev_epoch_ = curr_epoch_;
            has_prev_ = true;
            curr_epoch_ = epoch;
            curr_.Reset();
            curr_.Commit(seq);
            return true;
        }
        if (has_prev_ && epoch == prev_epoch_) {
            if (prev_.IsReplay(seq)) return false;
            prev_.Commit(seq);
            return true;
        }
        return false;
    }

    uint32_t curr_epoch() const noexcept { return curr_epoch_; }

private:
    uint32_t curr_epoch_ = 0;
    bool has_prev_ = false;
    uint32_t prev_epoch_ = 0;
    ReplayWindow curr_;
    ReplayWindow prev_;
};

// ---- Length-prefixed TCP datagram framing (direct USB 3 via adb reverse) ----

class FramedTcpSocket {
public:
    static constexpr size_t kMaxFrameSize = 65507;

    ~FramedTcpSocket() { Close(); }

    bool Connect(const char* ip, uint16_t port, int timeout_ms = 2000);
    void Close();
    bool IsOpen() const { return fd_.load(std::memory_order_acquire) >= 0; }
    bool HasBufferedData() const { return rx_tail_ > rx_head_; }
    // True ONLY when at least one complete [uint16_le len][payload] frame is buffered,
    // preventing ReceiveLoop from busy-spinning on partial 48 KB TCP chunks.
    bool HasCompleteFrame() const {
        const size_t avail = rx_tail_ - rx_head_;
        if (avail < 2) return false;
        const uint16_t frame_len = static_cast<uint16_t>(
            static_cast<uint16_t>(rx_buf_[rx_head_]) |
            (static_cast<uint16_t>(rx_buf_[rx_head_ + 1]) << 8));
        return avail >= (2u + static_cast<size_t>(frame_len));
    }
    int NativeFd() const { return fd_.load(std::memory_order_acquire); }

    // Sends [uint16_le len][data] in a single syscall where supported. Thread-safe via send_mu_.
    bool SendDatagram(const uint8_t* data, size_t len);

    // Waits up to timeout_ms for one complete framed datagram.
    // Returns > 0 (bytes read), 0 (timeout), or -1 (closed/error).
    int RecvDatagram(uint8_t* out_buf, size_t max_len, int timeout_ms);

private:
    bool RefillRxBuffer(int timeout_ms, bool& timed_out);
    bool WriteAll(int fd, const uint8_t* src, size_t len);

    static constexpr size_t kRxBufSize = 512 * 1024;
    std::atomic<int> fd_{-1};
    std::mutex send_mu_;
    std::mutex rx_mu_;
    std::vector<uint8_t> rx_buf_;
    size_t rx_head_ = 0;
    size_t rx_tail_ = 0;
};

inline std::string FormatNoVideoTimeoutError(
    bool aes256gcm_hw_available,
    uint64_t rx_rejected_pkts,
    uint64_t rx_video_dgrams,
    uint64_t rx_ctrl_pkts)
{
    if (!aes256gcm_hw_available) {
        return "Client crypto error: AES-256-GCM unavailable in this build (aes256gcm_hw=0). Please update client.";
    }
    if (rx_rejected_pkts > 0 && rx_video_dgrams == 0) {
        return "Packets reached headset (" + std::to_string(rx_rejected_pkts) +
               " rejected) but failed decryption - crypto/session key mismatch (not a firewall issue).";
    }
    if (rx_ctrl_pkts > 0 && rx_video_dgrams == 0) {
        return "Connected to host control channel, but no video UDP packets arrived (check PC firewall / UDP port 40221).";
    }
    return "No video packets received from host (check PC firewall or network connection).";
}

} // namespace pyrolinkvr