#ifndef WFINFO_HDR_CAPTURE_HPP
#define WFINFO_HDR_CAPTURE_HPP

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>

// CPU equivalent of hdr-convert.comp. Keep the reference white, transfer
// functions and gamut matrix in sync with the shader.
inline void pq_to_bgra8888(uint32_t *pixels, uint32_t count, bool red_in_low_bits)
{
    static const auto linear_pq_table = [] {
        std::array<float, 1024> table{};
        for (uint32_t i = 0; i < table.size(); ++i) {
            const float np = std::pow(i / 1023.0f, 1.0f / 78.84375f);
            const float num = std::max(np - 0.8359375f, 0.0f);
            const float den = std::max(18.8515625f - 18.6875f * np, 1e-12f);
            table[i] = std::pow(num / den, 1.0f / 0.1593017578125f) * 10000.0f;
        }
        return table;
    }();
    const auto encode = [](float nits) {
        const float v = std::clamp(nits / 203.0f, 0.0f, 1.0f);
        const float srgb = v <= 0.0031308f
            ? v * 12.92f : 1.055f * std::pow(v, 1.0f / 2.4f) - 0.055f;
        return static_cast<uint32_t>(srgb * 255.0f + 0.5f);
    };
    for (uint32_t i = 0; i < count; ++i) {
        const uint32_t pixel = pixels[i];
        const float low = linear_pq_table[pixel & 0x3ff];
        const float green = linear_pq_table[(pixel >> 10) & 0x3ff];
        const float high = linear_pq_table[(pixel >> 20) & 0x3ff];
        const float red = red_in_low_bits ? low : high;
        const float blue = red_in_low_bits ? high : low;
        const uint32_t r = encode( 1.6605f * red - 0.5876f * green - 0.0728f * blue);
        const uint32_t g = encode(-0.1246f * red + 1.1329f * green - 0.0083f * blue);
        const uint32_t b = encode(-0.0182f * red - 0.1006f * green + 1.1187f * blue);
        pixels[i] = 0xff000000u | (r << 16) | (g << 8) | b;
    }
}

#endif
