// SHA-1 (FIPS 180-4), for the recorder's keys and the Linux layer's HMAC: nothing is linked and no lock is taken.
#pragma once
#include <cstddef>
#include <cstdint>

struct Sha1 {
    uint32_t h[5] = {0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476, 0xc3d2e1f0};
    unsigned char block[64];
    uint64_t length = 0;
    static uint32_t rol(uint32_t x, int n) { return x << n | x >> (32 - n); }
    void compress() {
        uint32_t w[80];
        for (int i = 0; i < 16; ++i) w[i] = (uint32_t)block[4 * i] << 24 | block[4 * i + 1] << 16 | block[4 * i + 2] << 8 | block[4 * i + 3];
        for (int i = 16; i < 80; ++i) w[i] = rol(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
        uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4];
        for (int i = 0; i < 80; ++i) {
            const uint32_t f = i < 20 ? (b & c) | (~b & d) : i < 40 ? b ^ c ^ d : i < 60 ? (b & c) | (b & d) | (c & d) : b ^ c ^ d;
            const uint32_t k = i < 20 ? 0x5a827999 : i < 40 ? 0x6ed9eba1 : i < 60 ? 0x8f1bbcdc : 0xca62c1d6;
            const uint32_t t = rol(a, 5) + f + e + k + w[i];
            e = d, d = c, c = rol(b, 30), b = a, a = t;
        }
        h[0] += a, h[1] += b, h[2] += c, h[3] += d, h[4] += e;
    }
    void add(const void* p, size_t n) {
        for (const unsigned char* s = (const unsigned char*)p; n--; ++s) {
            block[length++ % 64] = *s;
            if (length % 64 == 0) compress();
        }
    }
    void done(unsigned char out[20]) {
        const uint64_t bits = length * 8;
        const unsigned char one = 0x80, zero = 0;
        add(&one, 1);
        while (length % 64 != 56) add(&zero, 1);
        for (int i = 7; i >= 0; --i) {
            const unsigned char b = (unsigned char)(bits >> (8 * i));
            add(&b, 1);
        }
        for (int i = 0; i < 20; ++i) out[i] = (unsigned char)(h[i / 4] >> (24 - 8 * (i % 4)));
    }
};
