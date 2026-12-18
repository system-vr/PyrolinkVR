#pragma once
#include <cstddef>
#include <cstdint>
inline int sodium_init() { return 0; }
inline void sodium_memzero(void* p, size_t n) { volatile uint8_t* b = (volatile uint8_t*)p; while (n--) *b++ = 0; }
inline int sodium_is_zero(const uint8_t* p, size_t n) { for (size_t i = 0; i < n; ++i) if (p[i]) return 0; return 1; }
inline void randombytes_buf(void*, size_t) {}
constexpr size_t crypto_kdf_hkdf_sha256_KEYBYTES = 32;
inline int crypto_scalarmult_base(uint8_t*, const uint8_t*) { return 0; }
inline int crypto_scalarmult(uint8_t*, const uint8_t*, const uint8_t*) { return -1; }
inline int crypto_kdf_hkdf_sha256_extract(uint8_t*, const uint8_t*, size_t, const uint8_t*, size_t) { return 0; }
inline int crypto_kdf_hkdf_sha256_expand(uint8_t*, size_t, const char*, size_t, const uint8_t*) { return 0; }
inline int crypto_aead_aes256gcm_is_available() { return 1; }
struct crypto_aead_aes256gcm_state { alignas(16) uint8_t opaque[512]; };
inline int crypto_aead_aes256gcm_beforenm(crypto_aead_aes256gcm_state*, const uint8_t*) { return 0; }
inline int crypto_aead_aes256gcm_decrypt(uint8_t*, unsigned long long*, uint8_t*, const uint8_t*, unsigned long long, const uint8_t*, unsigned long long, const uint8_t*, const uint8_t*) { return -1; }
inline int crypto_aead_aes256gcm_decrypt_afternm(uint8_t*, unsigned long long*, uint8_t*, const uint8_t*, unsigned long long, const uint8_t*, unsigned long long, const uint8_t*, const crypto_aead_aes256gcm_state*) { return -1; }
inline int crypto_aead_aes256gcm_encrypt(uint8_t*, unsigned long long*, const uint8_t*, unsigned long long, const uint8_t*, unsigned long long, const uint8_t*, const uint8_t*, const uint8_t*) { return -1; }
inline int crypto_aead_aes256gcm_encrypt_afternm(uint8_t*, unsigned long long*, const uint8_t*, unsigned long long, const uint8_t*, unsigned long long, const uint8_t*, const uint8_t*, const crypto_aead_aes256gcm_state*) { return -1; }
