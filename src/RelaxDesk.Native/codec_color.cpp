#include "codec_internal.h"
#include "codec_vs.h"
#include "codec_encode_y.h"
#include "codec_encode_uv.h"
#include "codec_decode_bgra.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <emmintrin.h>

namespace rd_codec {
namespace {

uint8_t clamp_byte(int v) { return static_cast<uint8_t>(std::clamp(v, 0, 255)); }
uint8_t clamp_round(float v) { return static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(v)), 0, 255)); }

__m128i round_color(__m128 channels) {
    const auto clipped = _mm_min_ps(_mm_max_ps(channels, _mm_setzero_ps()), _mm_set1_ps(255.0f));
    const auto whole = _mm_cvttps_epi32(clipped);
    const auto fraction = _mm_sub_ps(clipped, _mm_cvtepi32_ps(whole));
    // A separate fraction comparison preserves rounding at values just below a half.
    const auto half_or_more = _mm_castps_si128(_mm_cmpge_ps(fraction, _mm_set1_ps(0.5f)));
    return _mm_sub_epi32(whole, half_or_more);
}

void store_four_channels(uint8_t* dest, __m128 channels) {
    const auto rounded = round_color(channels);
    const auto words = _mm_packs_epi32(rounded, rounded);
    const uint32_t bytes = static_cast<uint32_t>(_mm_cvtsi128_si32(_mm_packus_epi16(words, words)));
    memcpy(dest, &bytes, sizeof(bytes));
}

struct encode_chroma_row {
    float* cb;
    float* cr;
    float* magnitude;
};

void prepare_encode_chroma_row(const uint8_t* src, uint8_t* y, const encode_chroma_row& row, int width) {
    const auto mask = _mm_set1_epi32(255);
    int x = 0;
    for (; x + 3 < width; x += 4) {
        const auto bgra = _mm_loadu_si128(reinterpret_cast<const __m128i*>(src + x * 4));
        const auto b = _mm_cvtepi32_ps(_mm_and_si128(bgra, mask));
        const auto g = _mm_cvtepi32_ps(_mm_and_si128(_mm_srli_epi32(bgra, 8), mask));
        const auto r = _mm_cvtepi32_ps(_mm_and_si128(_mm_srli_epi32(bgra, 16), mask));
        const auto luma = _mm_add_ps(_mm_add_ps(_mm_mul_ps(_mm_set1_ps(0.2126f), r), _mm_mul_ps(_mm_set1_ps(0.7152f), g)),
            _mm_mul_ps(_mm_set1_ps(0.0722f), b));
        store_four_channels(y + x, _mm_add_ps(_mm_set1_ps(16.0f), _mm_mul_ps(_mm_set1_ps(219.0f / 255.0f), luma)));
        const auto cb = _mm_mul_ps(_mm_sub_ps(b, luma), _mm_set1_ps(1.0f / (1.8556f * 255.0f)));
        const auto cr = _mm_mul_ps(_mm_sub_ps(r, luma), _mm_set1_ps(1.0f / (1.5748f * 255.0f)));
        _mm_storeu_ps(row.cb + x, cb);
        _mm_storeu_ps(row.cr + x, cr);
        _mm_storeu_ps(row.magnitude + x, _mm_sqrt_ps(_mm_add_ps(_mm_mul_ps(cb, cb), _mm_mul_ps(cr, cr))));
    }
    for (; x < width; ++x) {
        const auto* p = src + x * 4;
        float y0 = 0.2126f * p[2] + 0.7152f * p[1] + 0.0722f * p[0];
        y[x] = clamp_round(16.0f + (219.0f / 255.0f) * y0);
        const float cb = (p[0] - y0) * (1.0f / (1.8556f * 255.0f));
        const float cr = (p[2] - y0) * (1.0f / (1.5748f * 255.0f));
        row.cb[x] = cb;
        row.cr[x] = cr;
        row.magnitude[x] = std::sqrt(cb * cb + cr * cr);
    }
    // Reuse the edge pixels in place of checking bounds for each of the five taps.
    for (float* values : {row.cb, row.cr, row.magnitude}) {
        values[-2] = values[-1] = values[0];
        values[width] = values[width + 1] = values[width - 1];
    }
}

__m128 horizontal_chroma_sum(const float* values, __m128 center) {
    auto sum = _mm_add_ps(_mm_loadu_ps(values - 2), _mm_loadu_ps(values - 1));
    sum = _mm_add_ps(sum, center);
    sum = _mm_add_ps(sum, _mm_loadu_ps(values + 1));
    return _mm_add_ps(sum, _mm_loadu_ps(values + 2));
}

struct encode_chroma_weights {
    __m128 u, v, weight;
};

encode_chroma_weights weight_four_chroma_pixels(const encode_chroma_row& row, int x) {
    const auto cb = _mm_loadu_ps(row.cb + x);
    const auto cr = _mm_loadu_ps(row.cr + x);
    const auto magnitude = _mm_loadu_ps(row.magnitude + x);
    const auto total_magnitude = horizontal_chroma_sum(row.magnitude + x, magnitude);
    const auto has_color = _mm_cmpgt_ps(total_magnitude, _mm_set1_ps(3.0f / 255.0f));
    const auto one = _mm_set1_ps(1.0f);
    auto keep = one;
    if (_mm_movemask_ps(has_color) != 0) {
        const auto net_cb = horizontal_chroma_sum(row.cb + x, cb);
        const auto net_cr = horizontal_chroma_sum(row.cr + x, cr);
        // Neutral lanes keep their chroma and use a nonzero divisor.
        const auto divisor = _mm_or_ps(_mm_and_ps(has_color, total_magnitude), _mm_andnot_ps(has_color, one));
        const auto net = _mm_sqrt_ps(_mm_add_ps(_mm_mul_ps(net_cb, net_cb), _mm_mul_ps(net_cr, net_cr)));
        const auto coherence = _mm_div_ps(net, divisor);
        const auto scaled = _mm_mul_ps(_mm_sub_ps(coherence, _mm_set1_ps(0.28f)), _mm_set1_ps(1.0f / (0.62f - 0.28f)));
        const auto filtered = _mm_min_ps(one, _mm_max_ps(_mm_setzero_ps(), scaled));
        keep = _mm_or_ps(_mm_and_ps(has_color, filtered), _mm_andnot_ps(has_color, one));
    }
    const auto mag = _mm_mul_ps(magnitude, keep);
    const auto weight = _mm_add_ps(one, _mm_mul_ps(keep, _mm_mul_ps(mag, _mm_set1_ps(20.0f))));
    const auto scale = _mm_set1_ps(224.0f), center = _mm_set1_ps(128.0f);
    const auto u = _mm_add_ps(center, _mm_mul_ps(scale, _mm_mul_ps(cb, keep)));
    const auto v = _mm_add_ps(center, _mm_mul_ps(scale, _mm_mul_ps(cr, keep)));
    return {_mm_mul_ps(u, weight), _mm_mul_ps(v, weight), weight};
}

__m128 sum_chroma_pairs(__m128 top, __m128 bottom) {
    // Lanes 0 and 2 accumulate in the original top-left to bottom-right order.
    const auto first_two = _mm_add_ps(top, _mm_shuffle_ps(top, top, _MM_SHUFFLE(3, 3, 1, 1)));
    const auto first_three = _mm_add_ps(first_two, bottom);
    return _mm_add_ps(first_three, _mm_shuffle_ps(bottom, bottom, _MM_SHUFFLE(3, 3, 1, 1)));
}

// Each decoded luma is a byte and a chroma block covers four luma bytes.
// Their difference is therefore an exact multiple of a quarter of a luma step.
constexpr auto chroma_range_weights = [] {
    std::array<float, 1021> weights{};
    for (size_t i = 0; i < weights.size(); ++i) {
        const float dy = static_cast<float>(i) * 0.25f;
        weights[i] = 1.0f / (1.0f + (dy * dy) * (1.0f / (14.0f * 14.0f)));
    }
    return weights;
}();

void store_bgra_pixel(uint8_t* dest, float blue, float green, float red) {
    const auto rounded = round_color(_mm_set_ps(255.0f, red, green, blue));
    const auto words = _mm_packs_epi32(rounded, rounded);
    const uint32_t pixel = static_cast<uint32_t>(_mm_cvtsi128_si32(_mm_packus_epi16(words, words)));
    memcpy(dest, &pixel, sizeof(pixel));
}

__m128i load_four_words(const void* source) {
    uint64_t packed;
    memcpy(&packed, source, sizeof(packed));
    const auto words = _mm_cvtsi64_si128(static_cast<int64_t>(packed));
    return _mm_unpacklo_epi16(words, _mm_setzero_si128());
}

struct chroma_accumulator {
    __m128 u = _mm_setzero_ps(), v = _mm_setzero_ps(), weight = _mm_setzero_ps();

    void add(__m128i pixel_luma, __m128i block_luma, __m128i uv, __m128 spatial) {
        const auto difference = _mm_sub_epi32(pixel_luma, block_luma);
        const auto distance = _mm_mul_ps(_mm_cvtepi32_ps(difference), _mm_set1_ps(0.25f));
        const auto variance = _mm_mul_ps(_mm_mul_ps(distance, distance), _mm_set1_ps(1.0f / (14.0f * 14.0f)));
        const auto one = _mm_set1_ps(1.0f);
        const auto range = _mm_div_ps(one, _mm_add_ps(one, variance));
        const auto tap_weight = _mm_add_ps(_mm_mul_ps(spatial, range), _mm_set1_ps(1e-5f));
        const auto tap_u = _mm_cvtepi32_ps(_mm_and_si128(uv, _mm_set1_epi32(255)));
        const auto tap_v = _mm_cvtepi32_ps(_mm_srli_epi32(uv, 8));
        u = _mm_add_ps(u, _mm_mul_ps(tap_u, tap_weight));
        v = _mm_add_ps(v, _mm_mul_ps(tap_v, tap_weight));
        weight = _mm_add_ps(weight, tap_weight);
    }
};

void reconstruct_four_bgra(uint8_t* dest, const uint8_t* y_row, const uint16_t* const luma_rows[2],
    const uint8_t* const uv_rows[2], int x, const __m128 spatial[4]) {
    uint32_t y_bytes;
    memcpy(&y_bytes, y_row + x, sizeof(y_bytes));
    const auto zero = _mm_setzero_si128();
    const auto y_words = _mm_unpacklo_epi8(_mm_cvtsi32_si128(static_cast<int>(y_bytes)), zero);
    const auto y_values = _mm_unpacklo_epi16(y_words, zero);
    const auto pixel_luma = _mm_slli_epi32(y_values, 2);
    // Four interior pixels share four adjacent chroma blocks. Each lane selects
    // its left and right neighbors from the same load.
    const int column = x / 2 - 1;
    chroma_accumulator chroma;
    for (int row = 0; row < 2; ++row) {
        const auto luma = load_four_words(luma_rows[row] + column);
        const auto uv = load_four_words(uv_rows[row] + column * 2);
        chroma.add(pixel_luma, _mm_shuffle_epi32(luma, _MM_SHUFFLE(2, 1, 1, 0)),
            _mm_shuffle_epi32(uv, _MM_SHUFFLE(2, 1, 1, 0)), spatial[row * 2]);
        chroma.add(pixel_luma, _mm_shuffle_epi32(luma, _MM_SHUFFLE(3, 2, 2, 1)),
            _mm_shuffle_epi32(uv, _MM_SHUFFLE(3, 2, 2, 1)), spatial[row * 2 + 1]);
    }

    const auto center = _mm_set1_ps(128.0f);
    const auto chroma_scale = _mm_set1_ps(255.0f / 224.0f);
    const auto cb = _mm_mul_ps(_mm_sub_ps(_mm_div_ps(chroma.u, chroma.weight), center), chroma_scale);
    const auto cr = _mm_mul_ps(_mm_sub_ps(_mm_div_ps(chroma.v, chroma.weight), center), chroma_scale);
    const auto y = _mm_mul_ps(_mm_sub_ps(_mm_cvtepi32_ps(y_values), _mm_set1_ps(16.0f)), _mm_set1_ps(255.0f / 219.0f));
    const auto blue = round_color(_mm_add_ps(y, _mm_mul_ps(_mm_set1_ps(1.8556f), cb)));
    const auto green = round_color(_mm_sub_ps(_mm_sub_ps(y, _mm_mul_ps(_mm_set1_ps(0.187324f), cb)), _mm_mul_ps(_mm_set1_ps(0.468124f), cr)));
    const auto red = round_color(_mm_add_ps(y, _mm_mul_ps(_mm_set1_ps(1.5748f), cr)));
    const auto blue_green = _mm_packus_epi16(_mm_packs_epi32(blue, green), zero);
    const auto red_alpha = _mm_packus_epi16(_mm_packs_epi32(red, _mm_set1_epi32(255)), zero);
    const auto bg = _mm_unpacklo_epi8(blue_green, _mm_srli_si128(blue_green, 4));
    const auto ra = _mm_unpacklo_epi8(red_alpha, _mm_srli_si128(red_alpha, 4));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(dest), _mm_unpacklo_epi16(bg, ra));
}

} // namespace

// Baseline CPU conversions preserved for deterministic A/B testing in rd_color_convert_nv12_roundtrip.
void bgra_nv12_legacy(const uint8_t* src, uint8_t* dst, UINT w, UINT h) {
    for (UINT y = 0; y < h; ++y) {
        for (UINT x = 0; x < w; ++x) {
            auto p = src + (static_cast<size_t>(y) * w + x) * 4;
            dst[static_cast<size_t>(y) * w + x] = clamp_byte(((47 * p[2] + 157 * p[1] + 16 * p[0] + 128) >> 8) + 16);
        }
    }
    auto uv = dst + static_cast<size_t>(w) * h;
    for (UINT y = 0; y < h; y += 2) {
        for (UINT x = 0; x < w; x += 2) {
            int r = 0, g = 0, b = 0;
            for (UINT dy = 0; dy < 2; ++dy) {
                for (UINT dx = 0; dx < 2; ++dx) {
                    auto p = src + (static_cast<size_t>(y + dy) * w + x + dx) * 4;
                    r += p[2]; g += p[1]; b += p[0];
                }
            }
            r /= 4; g /= 4; b /= 4;
            uv[static_cast<size_t>(y / 2) * w + x] = clamp_byte(((-26 * r - 87 * g + 112 * b + 128) >> 8) + 128);
            uv[static_cast<size_t>(y / 2) * w + x + 1] = clamp_byte(((112 * r - 102 * g - 10 * b + 128) >> 8) + 128);
        }
    }
}

void nv12_bgra_legacy(const uint8_t* src, LONG stride, uint8_t* dst, UINT w, UINT h, UINT coded_height) {
    if (stride < static_cast<LONG>(w)) check(MF_E_INVALIDMEDIATYPE, "unsupported NV12 stride");
    auto uv = src + static_cast<size_t>(stride) * coded_height;
    for (UINT y = 0; y < h; ++y) {
        for (UINT x = 0; x < w; ++x) {
            int c = src[static_cast<size_t>(y) * stride + x] - 16;
            int d = uv[static_cast<size_t>(y / 2) * stride + (x & ~1u)] - 128;
            int e = uv[static_cast<size_t>(y / 2) * stride + (x & ~1u) + 1] - 128;
            auto p = dst + (static_cast<size_t>(y) * w + x) * 4;
            p[2] = clamp_byte((298 * c + 459 * e + 128) >> 8);
            p[1] = clamp_byte((298 * c - 55 * d - 136 * e + 128) >> 8);
            p[0] = clamp_byte((298 * c + 541 * d + 128) >> 8);
            p[3] = 255;
        }
    }
}

// Explicit CPU fallback: limited-range BT.709 4:2:0 with 5-tap horizontal ClearType dipole cancellation
// and foreground saturation weighting so neutral strokes stay neutral and 1px colored text stays vivid.
void bgra_nv12(const uint8_t* src, uint8_t* dst, UINT w, UINT h, std::vector<float>& scratch) {
    auto uv = dst + static_cast<size_t>(w) * h;
    const int iw = static_cast<int>(w), ih = static_cast<int>(h);
    const size_t row_stride = static_cast<size_t>(w) + 4;
    scratch.resize(6 * row_stride);
    const auto row_view = [&](size_t row) {
        auto* cb = scratch.data() + 3 * row * row_stride + 2;
        return encode_chroma_row{cb, cb + row_stride, cb + 2 * row_stride};
    };
    const encode_chroma_row rows[] = {row_view(0), row_view(1)};
    for (int y = 0; y < ih; y += 2) {
        auto* y_pair = dst + static_cast<size_t>(y) * w;
        const auto* src_pair = src + static_cast<size_t>(y) * w * 4;
        prepare_encode_chroma_row(src_pair, y_pair, rows[0], iw);
        prepare_encode_chroma_row(src_pair + static_cast<size_t>(w) * 4, y_pair + w, rows[1], iw);
        auto* uv_row = uv + static_cast<size_t>(y / 2) * w;
        int x = 0;
        for (; x + 3 < iw; x += 4) {
            const auto top = weight_four_chroma_pixels(rows[0], x);
            const auto bottom = weight_four_chroma_pixels(rows[1], x);
            const auto weight = sum_chroma_pairs(top.weight, bottom.weight);
            const auto u = _mm_div_ps(sum_chroma_pairs(top.u, bottom.u), weight);
            const auto v = _mm_div_ps(sum_chroma_pairs(top.v, bottom.v), weight);
            const auto u_pairs = _mm_shuffle_ps(u, u, _MM_SHUFFLE(2, 0, 2, 0));
            const auto v_pairs = _mm_shuffle_ps(v, v, _MM_SHUFFLE(2, 0, 2, 0));
            store_four_channels(uv_row + x, _mm_unpacklo_ps(u_pairs, v_pairs));
        }
        for (; x < iw; x += 2) {
            float u_sum = 0.0f, v_sum = 0.0f, w_sum = 0.0f;
            for (const auto& row : rows) {
                const auto* cb_row = row.cb + x - 2;
                const auto* cr_row = row.cr + x - 2;
                const auto* mag_row = row.magnitude + x - 2;
                for (int dx = 0; dx < 2; ++dx) {
                    float net_cb = cb_row[dx] + cb_row[dx + 1] + cb_row[dx + 2] + cb_row[dx + 3] + cb_row[dx + 4];
                    float net_cr = cr_row[dx] + cr_row[dx + 1] + cr_row[dx + 2] + cr_row[dx + 3] + cr_row[dx + 4];
                    float abs5 = mag_row[dx] + mag_row[dx + 1] + mag_row[dx + 2] + mag_row[dx + 3] + mag_row[dx + 4];
                    float coh = abs5 > (3.0f / 255.0f) ? std::sqrt(net_cb * net_cb + net_cr * net_cr) / abs5 : 1.0f;
                    float keep = std::clamp((coh - 0.28f) * (1.0f / (0.62f - 0.28f)), 0.0f, 1.0f);
                    float cb = cb_row[2 + dx] * keep, cr = cr_row[2 + dx] * keep;
                    float mag = mag_row[2 + dx] * keep;
                    float weight = 1.0f + keep * (mag * 20.0f);
                    u_sum += (128.0f + 224.0f * cb) * weight;
                    v_sum += (128.0f + 224.0f * cr) * weight;
                    w_sum += weight;
                }
            }
            uv_row[x] = clamp_round(u_sum / w_sum);
            uv_row[x + 1] = clamp_round(v_sum / w_sum);
        }
    }
}

// CPU NV12 -> BGRA with luma-guided bilateral chroma reconstruction.
void nv12_bgra(const uint8_t* src, LONG stride, uint8_t* dst, UINT w, UINT h, UINT coded_height, std::vector<uint16_t>& luma_sums) {
    if (stride < static_cast<LONG>(w)) check(MF_E_INVALIDMEDIATYPE, "unsupported NV12 stride");
    auto uv = src + static_cast<size_t>(stride) * coded_height;
    const int uv_w = static_cast<int>(w / 2), uv_h = static_cast<int>(h / 2);
    luma_sums.resize(static_cast<size_t>(uv_w) * uv_h);
    for (int cy = 0; cy < uv_h; ++cy) {
        const uint8_t* r0 = src + static_cast<size_t>(cy * 2) * stride;
        const uint8_t* r1 = src + static_cast<size_t>(cy * 2 + 1) * stride;
        for (int cx = 0; cx < uv_w; ++cx) {
            luma_sums[static_cast<size_t>(cy) * uv_w + cx] = static_cast<uint16_t>(r0[cx * 2] + r0[cx * 2 + 1] + r1[cx * 2] + r1[cx * 2 + 1]);
        }
    }
    for (int y = 0; y < static_cast<int>(h); ++y) {
        // Center-sited 4:2:0 falls on the 1/4 or 3/4 position according to pixel parity.
        const int cy0 = y / 2 - (y % 2 == 0);
        const float fy = y % 2 == 0 ? 0.75f : 0.25f;
        const int py0 = std::max(cy0, 0), py1 = std::min(cy0 + 1, uv_h - 1);
        const uint16_t* luma_rows[2] = {luma_sums.data() + static_cast<size_t>(py0) * uv_w, luma_sums.data() + static_cast<size_t>(py1) * uv_w};
        const uint8_t* uv_rows[2] = {uv + static_cast<size_t>(py0) * stride, uv + static_cast<size_t>(py1) * stride};
        const auto* y_row = src + static_cast<size_t>(y) * stride;
        auto* dest_row = dst + static_cast<size_t>(y) * w * 4;
        const __m128 spatial[4] = {
            _mm_setr_ps(0.25f * (1.0f - fy), 0.75f * (1.0f - fy), 0.25f * (1.0f - fy), 0.75f * (1.0f - fy)),
            _mm_setr_ps(0.75f * (1.0f - fy), 0.25f * (1.0f - fy), 0.75f * (1.0f - fy), 0.25f * (1.0f - fy)),
            _mm_setr_ps(0.25f * fy, 0.75f * fy, 0.25f * fy, 0.75f * fy),
            _mm_setr_ps(0.75f * fy, 0.25f * fy, 0.75f * fy, 0.25f * fy)
        };
        const auto reconstruct_edge_pixel = [&](int x) {
            const int cur_y = y_row[x];
            const int cx0 = x / 2 - (x % 2 == 0);
            const float fx = x % 2 == 0 ? 0.75f : 0.25f;
            const int pts_x[2] = {std::max(cx0, 0), std::min(cx0 + 1, uv_w - 1)};
            const float sw[4] = {(1.0f - fx) * (1.0f - fy), fx * (1.0f - fy), (1.0f - fx) * fy, fx * fy};
            float u_sum = 0.0f, v_sum = 0.0f, w_sum = 0.0f;
            for (int k = 0; k < 4; ++k) {
                const int column = pts_x[k % 2], row = k / 2;
                const int delta = std::abs(cur_y * 4 - luma_rows[row][column]);
                const float wk = sw[k] * chroma_range_weights[delta] + 1e-5f;
                const uint8_t* uvp = uv_rows[row] + column * 2;
                u_sum += uvp[0] * wk;
                v_sum += uvp[1] * wk;
                w_sum += wk;
            }
            float y_lin = (static_cast<float>(cur_y) - 16.0f) * (255.0f / 219.0f);
            float cb = (u_sum / w_sum - 128.0f) * (255.0f / 224.0f);
            float cr = (v_sum / w_sum - 128.0f) * (255.0f / 224.0f);
            store_bgra_pixel(dest_row + x * 4, y_lin + 1.8556f * cb, y_lin - 0.187324f * cb - 0.468124f * cr, y_lin + 1.5748f * cr);
        };
        reconstruct_edge_pixel(0);
        reconstruct_edge_pixel(1);
        int x = 2;
        // Leave room for the rightmost chroma block of the last SIMD lane.
        for (; x + 5 < static_cast<int>(w); x += 4) reconstruct_four_bgra(dest_row + x * 4, y_row, luma_rows, uv_rows, x, spatial);
        for (; x < static_cast<int>(w); ++x) reconstruct_edge_pixel(x);
    }
}

} // namespace rd_codec

RD int32_t rd_color_convert_nv12_roundtrip(const uint8_t* src_bgra, uint32_t width, uint32_t height, int hardware, int optimized,
    uint8_t* nv12_out, uint32_t nv12_capacity, uint8_t* recon_bgra_out, uint32_t bgra_capacity) {
    if (!src_bgra || !nv12_out || !recon_bgra_out || !width || !height || (width & 1) || (height & 1) || static_cast<uint64_t>(width) * height > 33177600)
        return E_INVALIDARG;
    const uint64_t expected_nv12 = static_cast<uint64_t>(width) * height * 3 / 2;
    const uint64_t expected_bgra = static_cast<uint64_t>(width) * height * 4;
    if (nv12_capacity != expected_nv12 || bgra_capacity != expected_bgra) return E_INVALIDARG;
    return guarded([&] {
        runtime rt;
        if (!hardware) {
            if (optimized) {
                std::vector<float> chroma_scratch;
                std::vector<uint16_t> luma_sums;
                rd_codec::bgra_nv12(src_bgra, nv12_out, width, height, chroma_scratch);
                rd_codec::nv12_bgra(nv12_out, static_cast<LONG>(width), recon_bgra_out, width, height, height, luma_sums);
            } else {
                rd_codec::bgra_nv12_legacy(src_bgra, nv12_out, width, height);
                rd_codec::nv12_bgra_legacy(nv12_out, static_cast<LONG>(width), recon_bgra_out, width, height, height);
            }
            return;
        }
        gpu graphics;
        graphics.create();
        auto* dev = graphics.device.Get();
        auto* ctx = graphics.commands.Get();
        D3D11_TEXTURE2D_DESC bd{};
        bd.Width = width; bd.Height = height; bd.MipLevels = bd.ArraySize = 1;
        bd.Format = DXGI_FORMAT_B8G8R8A8_UNORM; bd.SampleDesc.Count = 1;
        bd.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init{src_bgra, width * 4, 0};
        ComPtr<ID3D11Texture2D> src_tex, dst_tex;
        check(dev->CreateTexture2D(&bd, &init, &src_tex), "roundtrip src BGRA");
        check(dev->CreateTexture2D(&bd, nullptr, &dst_tex), "roundtrip dst BGRA");
        D3D11_TEXTURE2D_DESC nd{};
        nd.Width = width; nd.Height = height; nd.MipLevels = nd.ArraySize = 1;
        nd.Format = DXGI_FORMAT_NV12; nd.SampleDesc.Count = 1;
        nd.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        ComPtr<ID3D11Texture2D> nv_tex;
        check(dev->CreateTexture2D(&nd, nullptr, &nv_tex), "roundtrip NV12");
        if (optimized) {
            ComPtr<ID3D11VertexShader> vs;
            ComPtr<ID3D11PixelShader> psy, psuv, psd;
            check(dev->CreateVertexShader(codec_vs_bytecode, sizeof(codec_vs_bytecode), nullptr, &vs), "roundtrip VS");
            check(dev->CreatePixelShader(codec_encode_y_bytecode, sizeof(codec_encode_y_bytecode), nullptr, &psy), "roundtrip PSY");
            check(dev->CreatePixelShader(codec_encode_uv_bytecode, sizeof(codec_encode_uv_bytecode), nullptr, &psuv), "roundtrip PSUV");
            check(dev->CreatePixelShader(codec_decode_bgra_bytecode, sizeof(codec_decode_bgra_bytecode), nullptr, &psd), "roundtrip PSD");
            int cb_data[4] = {static_cast<int>(width), static_cast<int>(height), 0, 0};
            D3D11_BUFFER_DESC cbd{};
            cbd.ByteWidth = 16; cbd.Usage = D3D11_USAGE_IMMUTABLE; cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            D3D11_SUBRESOURCE_DATA cbi{cb_data, 0, 0};
            ComPtr<ID3D11Buffer> cb;
            check(dev->CreateBuffer(&cbd, &cbi, &cb), "roundtrip CB");
            ComPtr<ID3D11ShaderResourceView> src_srv, y_srv, uv_srv;
            check(dev->CreateShaderResourceView(src_tex.Get(), nullptr, &src_srv), "roundtrip src SRV");
            D3D11_RENDER_TARGET_VIEW_DESC ry{}, ruv{};
            ry.Format = DXGI_FORMAT_R8_UNORM; ry.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
            ruv.Format = DXGI_FORMAT_R8G8_UNORM; ruv.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11RenderTargetView> y_rtv, uv_rtv, dst_rtv;
            check(dev->CreateRenderTargetView(nv_tex.Get(), &ry, &y_rtv), "roundtrip Y RTV");
            check(dev->CreateRenderTargetView(nv_tex.Get(), &ruv, &uv_rtv), "roundtrip UV RTV");
            check(dev->CreateRenderTargetView(dst_tex.Get(), nullptr, &dst_rtv), "roundtrip dst RTV");
            D3D11_SHADER_RESOURCE_VIEW_DESC sy{}, suv{};
            sy.Format = DXGI_FORMAT_R8_UNORM; sy.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sy.Texture2D.MipLevels = 1;
            suv.Format = DXGI_FORMAT_R8G8_UNORM; suv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; suv.Texture2D.MipLevels = 1;
            check(dev->CreateShaderResourceView(nv_tex.Get(), &sy, &y_srv), "roundtrip Y SRV");
            check(dev->CreateShaderResourceView(nv_tex.Get(), &suv, &uv_srv), "roundtrip UV SRV");
            ctx->IASetInputLayout(nullptr);
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(vs.Get(), nullptr, 0);
            ID3D11Buffer* cbp = cb.Get();
            ctx->PSSetConstantBuffers(0, 1, &cbp);
            ID3D11ShaderResourceView* s0 = src_srv.Get();
            ID3D11RenderTargetView* rtv = y_rtv.Get();
            ctx->OMSetRenderTargets(1, &rtv, nullptr);
            ctx->PSSetShaderResources(0, 1, &s0);
            ctx->PSSetShader(psy.Get(), nullptr, 0);
            D3D11_VIEWPORT vpy{0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height), 0.0f, 1.0f};
            ctx->RSSetViewports(1, &vpy);
            ctx->Draw(3, 0);
            rtv = uv_rtv.Get();
            ctx->OMSetRenderTargets(1, &rtv, nullptr);
            ctx->PSSetShader(psuv.Get(), nullptr, 0);
            D3D11_VIEWPORT vpuv{0.0f, 0.0f, static_cast<float>(width / 2), static_cast<float>(height / 2), 0.0f, 1.0f};
            ctx->RSSetViewports(1, &vpuv);
            ctx->Draw(3, 0);
            ctx->OMSetRenderTargets(0, nullptr, nullptr);
            rtv = dst_rtv.Get();
            ctx->OMSetRenderTargets(1, &rtv, nullptr);
            ID3D11ShaderResourceView* nvs[2] = {y_srv.Get(), uv_srv.Get()};
            ctx->PSSetShaderResources(0, 2, nvs);
            ctx->PSSetShader(psd.Get(), nullptr, 0);
            ctx->RSSetViewports(1, &vpy);
            ctx->Draw(3, 0);
            ID3D11ShaderResourceView* empty[2] = {nullptr, nullptr};
            ctx->PSSetShaderResources(0, 2, empty);
            ctx->OMSetRenderTargets(0, nullptr, nullptr);
        } else {
            ComPtr<ID3D11VideoDevice> vdev;
            check(graphics.device.As(&vdev), "roundtrip video device");
            ComPtr<ID3D11VideoContext> vctx;
            check(graphics.commands.As(&vctx), "roundtrip video ctx");
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
            cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            cd.InputWidth = cd.OutputWidth = width;
            cd.InputHeight = cd.OutputHeight = height;
            cd.InputFrameRate = cd.OutputFrameRate = {30, 1};
            cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            ComPtr<ID3D11VideoProcessorEnumerator> vpe;
            ComPtr<ID3D11VideoProcessor> vp;
            check(vdev->CreateVideoProcessorEnumerator(&cd, &vpe), "roundtrip VP enum");
            check(vdev->CreateVideoProcessor(vpe.Get(), 0, &vp), "roundtrip VP");
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
            ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11VideoProcessorInputView> in_b, in_n;
            ComPtr<ID3D11VideoProcessorOutputView> out_n, out_b;
            check(vdev->CreateVideoProcessorInputView(src_tex.Get(), vpe.Get(), &ivd, &in_b), "VP in BGRA");
            check(vdev->CreateVideoProcessorOutputView(nv_tex.Get(), vpe.Get(), &ovd, &out_n), "VP out NV12");
            check(vdev->CreateVideoProcessorInputView(nv_tex.Get(), vpe.Get(), &ivd, &in_n), "VP in NV12");
            check(vdev->CreateVideoProcessorOutputView(dst_tex.Get(), vpe.Get(), &ovd, &out_b), "VP out BGRA");
            RECT rc{0, 0, static_cast<LONG>(width), static_cast<LONG>(height)};
            vctx->VideoProcessorSetStreamSourceRect(vp.Get(), 0, TRUE, &rc);
            vctx->VideoProcessorSetStreamDestRect(vp.Get(), 0, TRUE, &rc);
            vctx->VideoProcessorSetOutputTargetRect(vp.Get(), TRUE, &rc);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE cs_rgb{}, cs_yuv{};
            cs_rgb.YCbCr_Matrix = 1; cs_rgb.Nominal_Range = 2;
            cs_yuv.YCbCr_Matrix = 1; cs_yuv.Nominal_Range = 1;
            vctx->VideoProcessorSetStreamColorSpace(vp.Get(), 0, &cs_rgb);
            vctx->VideoProcessorSetOutputColorSpace(vp.Get(), &cs_yuv);
            D3D11_VIDEO_PROCESSOR_STREAM st{};
            st.Enable = TRUE; st.pInputSurface = in_b.Get();
            check(vctx->VideoProcessorBlt(vp.Get(), out_n.Get(), 0, 1, &st), "VP BGRA->NV12");
            vctx->VideoProcessorSetStreamColorSpace(vp.Get(), 0, &cs_yuv);
            vctx->VideoProcessorSetOutputColorSpace(vp.Get(), &cs_rgb);
            st.pInputSurface = in_n.Get();
            check(vctx->VideoProcessorBlt(vp.Get(), out_b.Get(), 0, 1, &st), "VP NV12->BGRA");
        }
        D3D11_TEXTURE2D_DESC sn = nd;
        sn.BindFlags = 0; sn.Usage = D3D11_USAGE_STAGING; sn.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stage_nv;
        check(dev->CreateTexture2D(&sn, nullptr, &stage_nv), "stage NV12");
        ctx->CopyResource(stage_nv.Get(), nv_tex.Get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check(ctx->Map(stage_nv.Get(), 0, D3D11_MAP_READ, 0, &map), "map NV12");
        const auto* base_p = static_cast<const uint8_t*>(map.pData);
        for (UINT y = 0; y < height; ++y)
            memcpy(nv12_out + static_cast<size_t>(y) * width, base_p + static_cast<size_t>(y) * map.RowPitch, width);
        const auto* uv_src = base_p + static_cast<size_t>(height) * map.RowPitch;
        auto* uv_dst = nv12_out + static_cast<size_t>(width) * height;
        for (UINT y = 0; y < height / 2; ++y)
            memcpy(uv_dst + static_cast<size_t>(y) * width, uv_src + static_cast<size_t>(y) * map.RowPitch, width);
        ctx->Unmap(stage_nv.Get(), 0);

        D3D11_TEXTURE2D_DESC sb = bd;
        sb.BindFlags = 0; sb.Usage = D3D11_USAGE_STAGING; sb.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stage_b;
        check(dev->CreateTexture2D(&sb, nullptr, &stage_b), "stage BGRA");
        ctx->CopyResource(stage_b.Get(), dst_tex.Get());
        check(ctx->Map(stage_b.Get(), 0, D3D11_MAP_READ, 0, &map), "map BGRA");
        base_p = static_cast<const uint8_t*>(map.pData);
        for (UINT y = 0; y < height; ++y)
            memcpy(recon_bgra_out + static_cast<size_t>(y) * width * 4, base_p + static_cast<size_t>(y) * map.RowPitch, width * 4);
        ctx->Unmap(stage_b.Get(), 0);
    });
}
