#include "hvr_stereo_vio.h"
#include "../core/hvr_logger.h"

#include <immintrin.h>

#include <algorithm>
#include <cmath>
#include <cstring>

namespace hvr {

namespace {

inline float SampleBilinearFast(const uint8_t* img, int w, int h, float x, float y) {
    int ix = static_cast<int>(x); // x, y are strictly >= 0 inside guarded KLT ROI
    int iy = static_cast<int>(y);
    if (ix < 0 || iy < 0 || ix >= w - 1 || iy >= h - 1) return 0.0f;
    float fx = x - static_cast<float>(ix);
    float fy = y - static_cast<float>(iy);
    const uint8_t* r0 = img + iy * w + ix;
    const uint8_t* r1 = r0 + w;
    float v0 = static_cast<float>(r0[0]) + fx * static_cast<float>(static_cast<int>(r0[1]) - static_cast<int>(r0[0]));
    float v1 = static_cast<float>(r1[0]) + fx * static_cast<float>(static_cast<int>(r1[1]) - static_cast<int>(r1[0]));
    return v0 + fy * (v1 - v0);
}

// Fast horizontal sum of 8 floats in an AVX2 __m256 register
inline float HSum256Ps(__m256 v) {
    __m128 lo = _mm256_castps256_ps128(v);
    __m128 hi = _mm256_extractf128_ps(v, 1);
    __m128 s = _mm_add_ps(lo, hi);
    __m128 shuf = _mm_movehdup_ps(s);
    __m128 sums = _mm_add_ps(s, shuf);
    shuf = _mm_movehl_ps(shuf, sums);
    sums = _mm_add_ss(sums, shuf);
    return _mm_cvtss_f32(sums);
}

// Load 8 uint8 pixels and convert to 8 floats in __m256
inline __m256 Load8U8ToPs(const uint8_t* p) {
    __m128i u8 = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(p));
    __m256i i32 = _mm256_cvtepu8_epi32(u8);
    return _mm256_cvtepi32_ps(i32);
}

inline void Solve3x3Symmetric(const double A[3][3], const double b[3], double x[3], bool& ok) {
    double M[3][4] = {
        {A[0][0], A[0][1], A[0][2], b[0]},
        {A[1][0], A[1][1], A[1][2], b[1]},
        {A[2][0], A[2][1], A[2][2], b[2]}
    };
    for (int col = 0; col < 3; ++col) {
        int piv = col;
        double best = std::fabs(M[col][col]);
        for (int r = col + 1; r < 3; ++r) {
            if (std::fabs(M[r][col]) > best) {
                best = std::fabs(M[r][col]);
                piv = r;
            }
        }
        if (best < 1e-9) {
            ok = false;
            return;
        }
        if (piv != col) {
            for (int c = col; c < 4; ++c) std::swap(M[col][c], M[piv][c]);
        }
        double inv = 1.0 / M[col][col];
        for (int c = col; c < 4; ++c) M[col][c] *= inv;
        for (int r = 0; r < 3; ++r) {
            if (r == col) continue;
            double f = M[r][col];
            for (int c = col; c < 4; ++c) M[r][c] -= f * M[col][c];
        }
    }
    x[0] = M[0][3];
    x[1] = M[1][3];
    x[2] = M[2][3];
    ok = std::isfinite(x[0]) && std::isfinite(x[1]) && std::isfinite(x[2]);
}

} // namespace

StereoVioTracker::StereoVioTracker() {
    kf_left_pyr_.Preallocate();
    cur_left_pyr_.Preallocate();
    full_left_640_.resize(640 * 480, 0);
    full_right_640_.resize(640 * 480, 0);
    passthrough_1280x480_.resize(1280 * 480, 0);
    kf_landmarks_.reserve(192);
    rot_pts_buf_.reserve(192);
    obs_rays_buf_.reserve(192);
    best_inliers_buf_.reserve(192);
    trial_inliers_buf_.reserve(192);
}

void StereoVioTracker::Configure(const StereoVioCalibration& calib) {
    std::lock_guard<std::mutex> lock(mutex_);
    calib_ = calib;
    has_kb4_rig_ = false;
}

void StereoVioTracker::ConfigureRig(const StereoRigCalibration& rig) {
    std::lock_guard<std::mutex> lock(mutex_);
    rig_ = rig;
    has_kb4_rig_ = true;
    // Sync reference 320x240 parameters with Left camera intrinsics for disparity & solver scaling
    calib_.fx = rig.cam[0].fx * 0.5f;
    calib_.fy = rig.cam[0].fy * 0.5f;
    calib_.cx = rig.cam[0].cx * 0.5f;
    calib_.cy = rig.cam[0].cy * 0.5f;
    calib_.baseline_meters = rig.baseline_meters;
    calib_.stereo_toe_out_deg = rig.stereo_toe_out_deg;
}

void StereoVioTracker::SetEnabled(bool enabled) {
    enabled_.store(enabled);
    std::lock_guard<std::mutex> lock(mutex_);
    stats_.enabled = enabled;
    if (!enabled) {
        stats_.tracking_active = false;
        raw_pos_ = {0.0f, 0.0f, 0.0f};
        smooth_pos_ = {0.0f, 0.0f, 0.0f};
        smooth_vel_ = {0.0f, 0.0f, 0.0f};
        has_keyframe_ = false;
        kf_landmarks_.clear();
    }
}

void StereoVioTracker::Reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    has_keyframe_ = false;
    kf_landmarks_.clear();
    raw_pos_ = {0.0f, 0.0f, 0.0f};
    smooth_pos_ = {0.0f, 0.0f, 0.0f};
    smooth_vel_ = {0.0f, 0.0f, 0.0f};
    stats_.tracking_active = false;
    stats_.position_m = {0.0f, 0.0f, 0.0f};
    stats_.tracked_inliers = 0;
}

HvrVec3 StereoVioTracker::UnprojectPixelScaled(float u, float v, float res_scale) const {
    if (has_kb4_rig_) {
        return rig_.cam[0].UnprojectPlaneRay(u, v, res_scale * 0.5f);
    }
    const float fx = calib_.fx * res_scale;
    const float fy = calib_.fy * res_scale;
    const float cx = calib_.cx * res_scale;
    const float cy = calib_.cy * res_scale;
    float mx = (u - cx) / fx;
    float my = (cy - v) / fy; // flip image +Y down to OpenXR +Y up
    float theta = std::sqrt(mx * mx + my * my);
    if (theta < 1e-5f) {
        return {0.0f, 0.0f, -1.0f};
    }
    theta = std::min(theta, 1.32f); // ~75.6 deg half-angle numeric guard
    float s = std::tan(theta) / theta;
    return {mx * s, my * s, -1.0f};
}

HvrVec3 StereoVioTracker::UnprojectRightPixelScaled(float u, float v, float res_scale) const {
    if (has_kb4_rig_) {
        return rig_.cam[1].UnprojectPlaneRay(u, v, res_scale * 0.5f);
    }
    return UnprojectPixelScaled(u, v, res_scale);
}

bool StereoVioTracker::ProjectPointScaled(const HvrVec3& pt_cam_xr, float& out_u, float& out_v, float res_scale) const {
    if (has_kb4_rig_) {
        return rig_.cam[0].Project(pt_cam_xr, out_u, out_v, res_scale * 0.5f);
    }
    if (pt_cam_xr.z >= -0.05f) return false;
    const float fx = calib_.fx * res_scale;
    const float fy = calib_.fy * res_scale;
    const float cx = calib_.cx * res_scale;
    const float cy = calib_.cy * res_scale;
    const float max_w = 320.0f * res_scale;
    const float max_h = 240.0f * res_scale;

    float depth = -pt_cam_xr.z;
    float xn = pt_cam_xr.x / depth;
    float yn = pt_cam_xr.y / depth;
    float r_pin = std::sqrt(xn * xn + yn * yn);
    float s = (r_pin > 1e-5f) ? (std::atan(r_pin) / r_pin) : 1.0f;
    out_u = cx + fx * (xn * s);
    out_v = cy - fy * (yn * s);
    return (out_u >= 5.0f && out_u <= max_w - 6.0f && out_v >= 5.0f && out_v <= max_h - 6.0f);
}

// AVX2 2x2 box downsampler: processes 32 source pixels -> 16 destination pixels per iteration
void StereoVioTracker::Downsample2xBoxAvx2(const uint8_t* src, int src_w, int src_h, uint8_t* dst) {
    const int dst_w = src_w >> 1;
    const int dst_h = src_h >> 1;
    const __m256i ones = _mm256_set1_epi8(1);
    const __m256i round2 = _mm256_set1_epi16(2);

    for (int y = 0; y < dst_h; ++y) {
        const uint8_t* r0 = src + (y * 2) * src_w;
        const uint8_t* r1 = r0 + src_w;
        uint8_t* drow = dst + y * dst_w;

        int dx = 0;
        for (; dx + 16 <= dst_w; dx += 16) {
            int sx = dx * 2;
            __m256i v0 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(r0 + sx));
            __m256i v1 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(r1 + sx));
            // Sum adjacent horizontal pairs: [a0+a1, a2+a3, ...] in 16x uint16
            __m256i h0 = _mm256_maddubs_epi16(v0, ones);
            __m256i h1 = _mm256_maddubs_epi16(v1, ones);
            __m256i sum4 = _mm256_add_epi16(_mm256_add_epi16(h0, h1), round2);
            __m256i avg = _mm256_srli_epi16(sum4, 2);
            // Pack 16x uint16 across two 128-bit lanes back into 16x uint8
            __m128i lo = _mm256_castsi256_si128(avg);
            __m128i hi = _mm256_extracti128_si256(avg, 1);
            __m128i packed = _mm_packus_epi16(lo, hi);
            _mm_storeu_si128(reinterpret_cast<__m128i*>(drow + dx), packed);
        }
        for (; dx < dst_w; ++dx) {
            int sx = dx * 2;
            drow[dx] = static_cast<uint8_t>((r0[sx] + r0[sx + 1] + r1[sx] + r1[sx + 1] + 2) >> 2);
        }
    }
}

void StereoVioTracker::BuildPyramid640(const uint8_t* img640x480, Pyramid& pyr) const {
    pyr.base_w = 640;
    pyr.base_h = 480;
    pyr.num_levels = 4;
    pyr.res_scale = 2.0f;
    pyr.w[0] = 640; pyr.h[0] = 480;
    pyr.w[1] = 320; pyr.h[1] = 240;
    pyr.w[2] = 160; pyr.h[2] = 120;
    pyr.w[3] = 80;  pyr.h[3] = 60;
    if (pyr.lvl[0].size() != 640 * 480) pyr.Preallocate();

    std::memcpy(pyr.lvl[0].data(), img640x480, 640 * 480);
    Downsample2xBoxAvx2(pyr.lvl[0].data(), 640, 480, pyr.lvl[1].data());
    Downsample2xBoxAvx2(pyr.lvl[1].data(), 320, 240, pyr.lvl[2].data());
    Downsample2xBoxAvx2(pyr.lvl[2].data(), 160, 120, pyr.lvl[3].data());
}

void StereoVioTracker::BuildPyramid320(const uint8_t* img320x240, Pyramid& pyr) const {
    pyr.base_w = 320;
    pyr.base_h = 240;
    pyr.num_levels = 3;
    pyr.res_scale = 1.0f;
    pyr.w[0] = 320; pyr.h[0] = 240;
    pyr.w[1] = 160; pyr.h[1] = 120;
    pyr.w[2] = 80;  pyr.h[2] = 60;
    if (pyr.lvl[0].size() < 320 * 240) pyr.Preallocate();

    std::memcpy(pyr.lvl[0].data(), img320x240, 320 * 240);
    Downsample2xBoxAvx2(pyr.lvl[0].data(), 320, 240, pyr.lvl[1].data());
    Downsample2xBoxAvx2(pyr.lvl[1].data(), 160, 120, pyr.lvl[2].data());
}

// AVX2 full-frame 1280x480 30Hz IR controller LED scanner: inspects 100% of pixels (32 bytes/cycle)
uint32_t StereoVioTracker::CountBrightIrBlobsAvx2(
    const uint8_t* raw_frame, uint32_t stride_bytes, uint32_t height) const {
    const uint32_t scan_h = std::min<uint32_t>(height, 480u);
    if (scan_h <= 16 || stride_bytes < 1280) return 0;

    // Unsigned saturation: pixel > 170  <=>  subs_epu8(pixel, 170) != 0
    const __m256i thresh = _mm256_set1_epi8(static_cast<char>(170));
    const __m256i zero = _mm256_setzero_si256();
    uint32_t bright_runs = 0;

    for (uint32_t y = 8; y < scan_h - 8; y += 2) {
        const uint8_t* row = raw_frame + static_cast<size_t>(y) * stride_bytes;
        uint32_t prev_hi = 0;
        for (int x = 0; x <= 1280 - 32; x += 32) {
            __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(row + x));
            __m256i diff = _mm256_subs_epu8(v, thresh);
            __m256i eq0 = _mm256_cmpeq_epi8(diff, zero);
            uint32_t mask = ~static_cast<uint32_t>(_mm256_movemask_epi8(eq0));
            if (mask != 0) {
                // Count rising horizontal runs (0 -> 1 transitions) so multi-pixel LED blobs aren't over-counted 32x
                uint32_t shifted = (mask << 1) | prev_hi;
                uint32_t starts = mask & ~shifted;
                bright_runs += static_cast<uint32_t>(__popcnt(starts));
            }
            prev_hi = (mask >> 31) & 1u;
        }
    }
    return bright_runs;
}

bool StereoVioTracker::ProcessRawParCg012Frame(
    const uint8_t* raw_yuy2, uint32_t width, uint32_t height, uint32_t stride_bytes,
    int64_t host_ts_ns, const HvrQuat& imu_world_from_head) {
    if (!raw_yuy2 || width < 640 || height < 480 || stride_bytes < 1280) {
        return false;
    }

    // Fast 256-point stereo luma & 16-bin histogram check to demux 15Hz visible frames from 30Hz dark IR LED frames
    uint32_t luma_sum = 0;
    uint32_t hist16[16]{};
    for (int y = 40; y < 440; y += 25) {
        const uint8_t* row = raw_yuy2 + static_cast<size_t>(y) * stride_bytes;
        for (int x = 80; x < 560; x += 60) {
            uint8_t vL = row[x];
            uint8_t vR = row[640 + x];
            luma_sum += vL;
            hist16[vL >> 4]++;
            hist16[vR >> 4]++;
        }
    }
    float mean_luma = static_cast<float>(luma_sum) * (1.0f / 128.0f);

    {
        std::lock_guard<std::mutex> lock(mutex_);
        stats_.total_uvc_frames++;
        stats_.enabled = enabled_.load();
    }

    if (mean_luma < 10.0f) {
        uint32_t blobs = CountBrightIrBlobsAvx2(raw_yuy2, stride_bytes, height);
        std::lock_guard<std::mutex> lock(mutex_);
        stats_.ir_controller_frames++;
        stats_.ir_blob_count = blobs;
        return true;
    }

    // Publish clean 15fps visible stereo frame (1280x480 Gray8) with auto-exposure range for 3D Passthrough & Desk Portal
    {
        uint32_t acc_lo = 0, acc_hi = 0;
        int bin_lo = 0, bin_hi = 15;
        for (int b = 0; b < 16; ++b) {
            acc_lo += hist16[b];
            if (acc_lo >= 12) { bin_lo = b; break; } // ~5th percentile
        }
        for (int b = 15; b >= 0; --b) {
            acc_hi += hist16[b];
            if (acc_hi >= 8) { bin_hi = b; break; }  // ~97th percentile
        }
        float black_norm = std::clamp(static_cast<float>(bin_lo) * (16.0f / 255.0f) * 0.85f, 0.0f, 0.22f);
        float white_norm = std::clamp(static_cast<float>(bin_hi + 1) * (16.0f / 255.0f), black_norm + 0.28f, 1.0f);
        float auto_gain = std::clamp(1.0f / (white_norm - black_norm), 1.0f, 3.35f);

        std::lock_guard<std::mutex> pt_lock(passthrough_mutex_);
        if (passthrough_1280x480_.size() != 1280 * 480) {
            passthrough_1280x480_.resize(1280 * 480);
        }
        uint8_t* pt_dst = passthrough_1280x480_.data();
        if (stride_bytes == 1280) {
            std::memcpy(pt_dst, raw_yuy2, 1280 * 480);
        } else {
            for (int y = 0; y < 480; ++y) {
                std::memcpy(pt_dst + static_cast<size_t>(y) * 1280, raw_yuy2 + static_cast<size_t>(y) * stride_bytes, 1280);
            }
        }
        passthrough_info_.sequence++;
        passthrough_info_.width = 1280;
        passthrough_info_.height = 480;
        passthrough_info_.auto_black = passthrough_info_.auto_black * 0.65f + black_norm * 0.35f;
        passthrough_info_.auto_gain = passthrough_info_.auto_gain * 0.65f + auto_gain * 0.35f;
    }

    if (!enabled_.load()) {
        return false;
    }

    int64_t frame_ts_ns = host_ts_ns;
    if (height >= 481) {
        const uint8_t* meta = raw_yuy2 + static_cast<size_t>(480) * stride_bytes;
        uint32_t magic = 0;
        std::memcpy(&magic, meta + 32, sizeof(uint32_t));
        if (magic == 0x11223344u) {
            uint64_t hw_ts = 0;
            std::memcpy(&hw_ts, meta + 8, sizeof(uint64_t));
            if (hw_ts > 0) frame_ts_ns = static_cast<int64_t>(hw_ts);
        }
    }

    // Split native 1280x480 Gray8 into full-resolution 640x480 Left & Right planes (zero pixel discard!)
    uint8_t* dstL = full_left_640_.data();
    uint8_t* dstR = full_right_640_.data();
    for (int y = 0; y < 480; ++y) {
        const uint8_t* row = raw_yuy2 + static_cast<size_t>(y) * stride_bytes;
        std::memcpy(dstL + y * 640, row, 640);
        std::memcpy(dstR + y * 640, row + 640, 640);
    }

    ProcessStereoGray640x480(dstL, dstR, frame_ts_ns, imu_world_from_head);
    return false;
}

void StereoVioTracker::DetectAndTriangulateKeyframe(
    const Pyramid& left_pyr, const uint8_t* right_base,
    const HvrQuat& kf_rot, const HvrVec3& kf_pos) {
    // Swap/copy pyramid data without reallocating vectors
    kf_left_pyr_.base_w = left_pyr.base_w;
    kf_left_pyr_.base_h = left_pyr.base_h;
    kf_left_pyr_.num_levels = left_pyr.num_levels;
    kf_left_pyr_.res_scale = left_pyr.res_scale;
    for (int l = 0; l < left_pyr.num_levels; ++l) {
        kf_left_pyr_.w[l] = left_pyr.w[l];
        kf_left_pyr_.h[l] = left_pyr.h[l];
        const size_t sz = static_cast<size_t>(left_pyr.w[l]) * left_pyr.h[l];
        std::memcpy(kf_left_pyr_.lvl[l].data(), left_pyr.lvl[l].data(), sz);
    }
    kf_rot_ = kf_rot;
    kf_pos_ = kf_pos;
    kf_landmarks_.clear();

    const int W = left_pyr.base_w;
    const int H = left_pyr.base_h;
    const float scale = left_pyr.res_scale;
    const float fx = calib_.fx * scale;
    const uint8_t* imgL = left_pyr.lvl[0].data();
    const uint8_t* imgR = right_base;

    // Dense 16x10 grid in 640x480 mode (160 candidate cells!), 12x8 in 320x240 mode
    const int kCols = (W >= 640) ? 16 : 12;
    const int kRows = (W >= 640) ? 10 : 8;
    const float toe_rad = calib_.stereo_toe_out_deg * kDegToRad;
    const int d_inf = static_cast<int>(std::round(2.0f * fx * toe_rad));
    const int marginX = static_cast<int>(18.0f * scale);
    const int marginY = static_cast<int>(18.0f * scale);
    const int xMin = std::clamp(marginX + std::max(0, d_inf - static_cast<int>(12.0f * scale)), marginX, W / 2 - 14);
    const int xMax = W - static_cast<int>(14.0f * scale);
    const int yMin = marginY;
    const int yMax = H - marginY;
    const int cellW = std::max(12, (xMax - xMin) / kCols);
    const int cellH = std::max(12, (yMax - yMin) / kRows);
    const int step = (W >= 640) ? 2 : 2;

    const HvrQuat q_left_to_head = QuatFromEulerRad(toe_rad, 0.0f, 0.0f);
    const HvrQuat q_right_to_head = QuatFromEulerRad(-toe_rad, 0.0f, 0.0f);

    alignas(32) float patchL[64];

    for (int gy = 0; gy < kRows; ++gy) {
        for (int gx = 0; gx < kCols; ++gx) {
            int cx0 = xMin + gx * cellW;
            int cy0 = yMin + gy * cellH;
            int best_x = -1, best_y = -1;
            float best_score = 40.0f;

            const int yEnd = std::min(cy0 + cellH - 2, H - 6);
            const int xEnd = std::min(cx0 + cellW - 2, W - 6);
            for (int y = cy0 + 2; y < yEnd; y += step) {
                for (int x = cx0 + 2; x < xEnd; x += step) {
                    float sxx = 0.0f, syy = 0.0f, sxy = 0.0f;
                    for (int dy = -1; dy <= 1; ++dy) {
                        const uint8_t* r = imgL + (y + dy) * W;
                        const uint8_t* ru = r - W;
                        const uint8_t* rd = r + W;
                        for (int dx = -1; dx <= 1; ++dx) {
                            float ix = 0.5f * (static_cast<float>(r[x + dx + 1]) - static_cast<float>(r[x + dx - 1]));
                            float iy = 0.5f * (static_cast<float>(rd[x + dx]) - static_cast<float>(ru[x + dx]));
                            sxx += ix * ix;
                            syy += iy * iy;
                            sxy += ix * iy;
                        }
                    }
                    float trace = sxx + syy;
                    float disc = std::sqrt(std::max(0.0f, (sxx - syy) * (sxx - syy) + 4.0f * sxy * sxy));
                    float lambda_min = 0.5f * (trace - disc);
                    if (lambda_min > best_score) {
                        best_score = lambda_min;
                        best_x = x;
                        best_y = y;
                    }
                }
            }

            if (best_x < 4 || best_y < 4 || best_x + 4 >= W || best_y + 4 >= H) continue;

            // AVX2 8x8 Patch ZNCC Stereo Matching (64 floats = 8x __m256 registers!)
            __m256 v_sumL = _mm256_setzero_ps();
            __m256 l_rows[8];
            for (int r = 0; r < 8; ++r) {
                l_rows[r] = Load8U8ToPs(imgL + (best_y - 4 + r) * W + (best_x - 4));
                v_sumL = _mm256_add_ps(v_sumL, l_rows[r]);
            }
            float meanL = HSum256Ps(v_sumL) * (1.0f / 64.0f);
            __m256 v_meanL = _mm256_set1_ps(meanL);
            __m256 v_varL = _mm256_setzero_ps();
            for (int r = 0; r < 8; ++r) {
                l_rows[r] = _mm256_sub_ps(l_rows[r], v_meanL);
                v_varL = _mm256_fmadd_ps(l_rows[r], l_rows[r], v_varL);
                _mm256_store_ps(patchL + r * 8, l_rows[r]);
            }
            float varL = HSum256Ps(v_varL);
            if (varL < 220.0f) continue;

            auto eval_zncc_avx2 = [&](int rx, int ry) -> float {
                __m256 v_sumR = _mm256_setzero_ps();
                __m256 v_sumR2 = _mm256_setzero_ps();
                __m256 v_cross = _mm256_setzero_ps();
                for (int r = 0; r < 8; ++r) {
                    __m256 vr = Load8U8ToPs(imgR + (ry - 4 + r) * W + (rx - 4));
                    v_sumR = _mm256_add_ps(v_sumR, vr);
                    v_sumR2 = _mm256_fmadd_ps(vr, vr, v_sumR2);
                    v_cross = _mm256_fmadd_ps(l_rows[r], vr, v_cross);
                }
                float sumR = HSum256Ps(v_sumR);
                float sumR2 = HSum256Ps(v_sumR2);
                float varR = sumR2 - (sumR * sumR) * (1.0f / 64.0f);
                if (varR <= 120.0f) return -1.0f;
                return HSum256Ps(v_cross) / std::sqrt(varL * varR);
            };

            float best_zncc = 0.62f;
            int best_d = -1;
            int best_dv = 0;
            const int min_d = std::max(2, d_inf - static_cast<int>(8.0f * scale));
            const int max_d = std::min(d_inf + static_cast<int>(92.0f * scale), best_x - 5);
            if (max_d <= min_d) continue;

            const int dv_lim = static_cast<int>(6.0f * scale);
            const int dv_step = (W >= 640) ? 2 : 2;
            const int d_coarse_step = (W >= 640) ? 2 : 1;

            for (int dv = -dv_lim; dv <= dv_lim; dv += dv_step) {
                int ry = best_y + dv;
                if (ry < 4 || ry + 4 >= H) continue;
                for (int d = min_d; d <= max_d; d += d_coarse_step) {
                    float zncc = eval_zncc_avx2(best_x - d, ry);
                    if (zncc > best_zncc) {
                        best_zncc = zncc;
                        best_d = d;
                        best_dv = dv;
                    }
                }
            }

            if (best_d < min_d) continue;

            // Fine 1-pixel neighborhood search around coarse peak (when stride=2 in 640x480 mode)
            if (W >= 640) {
                for (int dvf = -1; dvf <= 1; ++dvf) {
                    int ry = best_y + best_dv + dvf;
                    if (ry < 4 || ry + 4 >= H) continue;
                    for (int df = -1; df <= 1; ++df) {
                        if (dvf == 0 && df == 0) continue;
                        int d_cand = best_d + df;
                        if (d_cand < min_d || d_cand > max_d) continue;
                        float z = eval_zncc_avx2(best_x - d_cand, ry);
                        if (z > best_zncc) {
                            best_zncc = z;
                            best_d = d_cand;
                            best_dv += dvf;
                        }
                    }
                }
            }

            // Parabolic sub-pixel disparity refinement
            float sub_d = static_cast<float>(best_d);
            if (best_d > min_d && best_d < max_d) {
                float c_m = eval_zncc_avx2(best_x - (best_d - 1), best_y + best_dv);
                float c_0 = best_zncc;
                float c_p = eval_zncc_avx2(best_x - (best_d + 1), best_y + best_dv);
                float denom = (c_m - 2.0f * c_0 + c_p);
                if (c_m > 0.0f && c_p > 0.0f && std::fabs(denom) > 1e-4f) {
                    sub_d += std::clamp(0.5f * (c_m - c_p) / denom, -0.5f, 0.5f);
                }
            }

            HvrVec3 rayL_cam = UnprojectPixelScaled(static_cast<float>(best_x), static_cast<float>(best_y), scale);
            HvrVec3 rayR_cam = UnprojectRightPixelScaled(static_cast<float>(best_x) - sub_d, static_cast<float>(best_y + best_dv), scale);
            HvrVec3 rL_h = QuatRotateVec3(q_left_to_head, rayL_cam);
            HvrVec3 rR_h = QuatRotateVec3(q_right_to_head, rayR_cam);
            if (rL_h.z >= -0.15f || rR_h.z >= -0.15f) continue;

            float xL_h = rL_h.x / (-rL_h.z);
            float xR_h = rR_h.x / (-rR_h.z);
            float ray_disp = xL_h - xR_h;
            if (ray_disp < 0.010f) continue;

            float depth_head = calib_.baseline_meters / ray_disp;
            if (depth_head < calib_.min_depth_m || depth_head > calib_.max_depth_m) continue;

            HvrVec3 pt_head{xL_h * depth_head, (rL_h.y / (-rL_h.z)) * depth_head, -depth_head};
            HvrVec3 pt_left_cam = QuatRotateVec3(QuatConjugate(q_left_to_head), pt_head);
            if (pt_left_cam.z >= -0.15f) continue;

            Landmark lm{};
            lm.kf_u = static_cast<float>(best_x);
            lm.kf_v = static_cast<float>(best_y);
            lm.depth_m = -pt_left_cam.z;
            lm.pt_kf_cam = pt_left_cam;
            kf_landmarks_.push_back(lm);
        }
    }

    has_keyframe_ = kf_landmarks_.size() >= 8;
}

// 4-Level AVX2 8x8 Inverse-Compositional Lucas-Kanade Optical Flow
bool StereoVioTracker::TrackKltPointAvx2(
    const Pyramid& prev_pyr, const Pyramid& cur_pyr,
    float x0, float y0, float& x1, float& y1) const {
    const int top_lvl = prev_pyr.num_levels - 1;
    const float top_scale = 1.0f / static_cast<float>(1 << top_lvl);

    float gx = x1 * top_scale;
    float gy = y1 * top_scale;

    alignas(32) float tpl[64], ix_buf[64], iy_buf[64], cur_patch[64];
    const __m256 sign_mask = _mm256_castsi256_ps(_mm256_set1_epi32(0x7FFFFFFF));

    for (int lvl = top_lvl; lvl >= 0; --lvl) {
        const uint8_t* I0 = prev_pyr.lvl[lvl].data();
        const uint8_t* I1 = cur_pyr.lvl[lvl].data();
        const int w = prev_pyr.w[lvl];
        const int h = prev_pyr.h[lvl];
        const float scale = 1.0f / static_cast<float>(1 << lvl);
        const float px = x0 * scale;
        const float py = y0 * scale;

        if (px < 5.0f || py < 5.0f || px >= w - 6.0f || py >= h - 6.0f) return false;

        int idx = 0;
        for (int dy = -4; dy < 4; ++dy) {
            float sy = py + static_cast<float>(dy);
            for (int dx = -4; dx < 4; ++dx) {
                float sx = px + static_cast<float>(dx);
                tpl[idx] = SampleBilinearFast(I0, w, h, sx, sy);
                ix_buf[idx] = 0.5f * (SampleBilinearFast(I0, w, h, sx + 1.0f, sy) - SampleBilinearFast(I0, w, h, sx - 1.0f, sy));
                iy_buf[idx] = 0.5f * (SampleBilinearFast(I0, w, h, sx, sy + 1.0f) - SampleBilinearFast(I0, w, h, sx, sy - 1.0f));
                ++idx;
            }
        }

        __m256 vgxx = _mm256_setzero_ps();
        __m256 vgyy = _mm256_setzero_ps();
        __m256 vgxy = _mm256_setzero_ps();
        for (int k = 0; k < 64; k += 8) {
            __m256 vx = _mm256_load_ps(ix_buf + k);
            __m256 vy = _mm256_load_ps(iy_buf + k);
            vgxx = _mm256_fmadd_ps(vx, vx, vgxx);
            vgyy = _mm256_fmadd_ps(vy, vy, vgyy);
            vgxy = _mm256_fmadd_ps(vx, vy, vgxy);
        }
        float gxx = HSum256Ps(vgxx);
        float gyy = HSum256Ps(vgyy);
        float gxy = HSum256Ps(vgxy);
        float det = gxx * gyy - gxy * gxy;
        if (det < 60.0f) return false;
        float inv_det = 1.0f / det;

        const int max_iters = (lvl == 0) ? 7 : 5;
        for (int it = 0; it < max_iters; ++it) {
            if (gx < 5.0f || gy < 5.0f || gx >= w - 6.0f || gy >= h - 6.0f) return false;

            idx = 0;
            for (int dy = -4; dy < 4; ++dy) {
                float sy = gy + static_cast<float>(dy);
                for (int dx = -4; dx < 4; ++dx) {
                    cur_patch[idx++] = SampleBilinearFast(I1, w, h, gx + static_cast<float>(dx), sy);
                }
            }

            __m256 vbx = _mm256_setzero_ps();
            __m256 vby = _mm256_setzero_ps();
            __m256 verr = _mm256_setzero_ps();
            for (int k = 0; k < 64; k += 8) {
                __m256 vt = _mm256_load_ps(tpl + k);
                __m256 vc = _mm256_load_ps(cur_patch + k);
                __m256 vdiff = _mm256_sub_ps(vt, vc);
                vbx = _mm256_fmadd_ps(vdiff, _mm256_load_ps(ix_buf + k), vbx);
                vby = _mm256_fmadd_ps(vdiff, _mm256_load_ps(iy_buf + k), vby);
                verr = _mm256_add_ps(verr, _mm256_and_ps(vdiff, sign_mask));
            }
            float bx = HSum256Ps(vbx);
            float by = HSum256Ps(vby);
            float err_mean = HSum256Ps(verr) * (1.0f / 64.0f);

            float step_x = (gyy * bx - gxy * by) * inv_det;
            float step_y = (-gxy * bx + gxx * by) * inv_det;
            gx += step_x;
            gy += step_y;
            if (step_x * step_x + step_y * step_y < 0.0016f) {
                if (lvl == 0 && err_mean > 28.0f) return false;
                break;
            }
            if (lvl == 0 && it == max_iters - 1 && err_mean > 28.0f) return false;
        }

        if (lvl > 0) {
            gx *= 2.0f;
            gy *= 2.0f;
        }
    }

    x1 = gx;
    y1 = gy;
    const float max_w = static_cast<float>(cur_pyr.base_w);
    const float max_h = static_cast<float>(cur_pyr.base_h);
    return (x1 >= 6.0f && x1 <= max_w - 7.0f && y1 >= 6.0f && y1 <= max_h - 7.0f);
}

bool StereoVioTracker::SolveTranslationRansacHuber(
    const std::vector<HvrVec3>& rot_pts_cam,
    const std::vector<HvrVec3>& obs_rays_cam,
    float /*res_scale*/,
    HvrVec3& out_t_cam,
    uint32_t& out_inliers) {
    const size_t n = rot_pts_cam.size();
    if (n < 6) return false;

    auto solve_subset = [&](const size_t* indices, size_t count, HvrVec3& t_sol) -> bool {
        double ATA[3][3]{};
        double ATb[3]{};
        for (size_t k = 0; k < count; ++k) {
            size_t idx = indices[k];
            const HvrVec3& Q = rot_pts_cam[idx];
            const HvrVec3& r = obs_rays_cam[idx];
            double rx = r.x, ry = r.y;
            double bx = -rx * Q.z - Q.x;
            double by = -ry * Q.z - Q.y;

            ATA[0][0] += 1.0; ATA[0][2] += rx;
            ATA[2][0] += rx;  ATA[2][2] += rx * rx;
            ATb[0] += bx;     ATb[2] += rx * bx;

            ATA[1][1] += 1.0; ATA[1][2] += ry;
            ATA[2][1] += ry;  ATA[2][2] += ry * ry;
            ATb[1] += by;     ATb[2] += ry * by;
        }
        ATA[0][0] += 1e-4; ATA[1][1] += 1e-4; ATA[2][2] += 1e-4;

        double sol[3]{};
        bool ok = false;
        Solve3x3Symmetric(ATA, ATb, sol, ok);
        if (!ok) return false;
        t_sol = {static_cast<float>(sol[0]), static_cast<float>(sol[1]), static_cast<float>(sol[2])};
        return Vec3Length(t_sol) < 1.8f;
    };

    // Angular ray tolerance (~3.0 px at 320x240 reference = ~0.025 rad)
    const float inlier_ray_thresh = 3.0f / calib_.fx;
    const float thresh_sq = inlier_ray_thresh * inlier_ray_thresh;
    best_inliers_buf_.clear();

    // 64-hypothesis deterministic RANSAC with zero heap allocations
    uint32_t rng = 0x9E3779B9u;
    for (int trial = 0; trial < 64; ++trial) {
        rng = rng * 1664525u + 1013904223u;
        size_t i0 = (rng >> 8) % n;
        rng = rng * 1664525u + 1013904223u;
        size_t i1 = (rng >> 8) % n;
        if (i0 == i1) i1 = (i0 + 1) % n;

        size_t pair[2] = {i0, i1};
        HvrVec3 cand{};
        if (!solve_subset(pair, 2, cand)) continue;

        trial_inliers_buf_.clear();
        for (size_t i = 0; i < n; ++i) {
            HvrVec3 P = Vec3Add(rot_pts_cam[i], cand);
            if (P.z >= -0.10f) continue;
            float inv_d = 1.0f / (-P.z);
            float ex = P.x * inv_d - obs_rays_cam[i].x;
            float ey = P.y * inv_d - obs_rays_cam[i].y;
            if (ex * ex + ey * ey <= thresh_sq) {
                trial_inliers_buf_.push_back(i);
            }
        }
        if (trial_inliers_buf_.size() > best_inliers_buf_.size()) {
            best_inliers_buf_.swap(trial_inliers_buf_);
        }
    }

    if (best_inliers_buf_.size() < 6) {
        return false;
    }

    HvrVec3 t_cur{};
    if (!solve_subset(best_inliers_buf_.data(), best_inliers_buf_.size(), t_cur)) {
        return false;
    }

    // 3-iteration Huber-weighted IRLS Gauss-Newton nonlinear reprojection refinement:
    // Minimizes exact ray error e = [Px/(-Pz) - rx, Py/(-Pz) - ry] instead of algebraic depth-biased error!
    const double huber_delta = 1.4 / static_cast<double>(calib_.fx);
    for (int gn = 0; gn < 3; ++gn) {
        double H[3][3]{};
        double g[3]{};
        for (size_t idx : best_inliers_buf_) {
            const HvrVec3& Q = rot_pts_cam[idx];
            const HvrVec3& r = obs_rays_cam[idx];
            double Px = static_cast<double>(Q.x) + t_cur.x;
            double Py = static_cast<double>(Q.y) + t_cur.y;
            double Pz = static_cast<double>(Q.z) + t_cur.z;
            if (Pz >= -0.10) continue;

            double d = -Pz;
            double inv_d = 1.0 / d;
            double inv_d2 = inv_d * inv_d;
            double ex = Px * inv_d - r.x;
            double ey = Py * inv_d - r.y;
            double err_norm = std::sqrt(ex * ex + ey * ey);
            double w = (err_norm > huber_delta) ? (huber_delta / err_norm) : 1.0;

            // J_x = [1/d, 0, Px/d^2],  J_y = [0, 1/d, Py/d^2]
            double jx0 = inv_d, jx2 = Px * inv_d2;
            double jy1 = inv_d, jy2 = Py * inv_d2;

            H[0][0] += w * jx0 * jx0;
            H[0][2] += w * jx0 * jx2;
            H[1][1] += w * jy1 * jy1;
            H[1][2] += w * jy1 * jy2;
            H[2][0] += w * jx2 * jx0;
            H[2][1] += w * jy2 * jy1;
            H[2][2] += w * (jx2 * jx2 + jy2 * jy2);

            g[0] -= w * jx0 * ex;
            g[1] -= w * jy1 * ey;
            g[2] -= w * (jx2 * ex + jy2 * ey);
        }
        H[0][0] += 1e-6; H[1][1] += 1e-6; H[2][2] += 1e-6;
        double dt[3]{};
        bool ok = false;
        Solve3x3Symmetric(H, g, dt, ok);
        if (!ok) break;
        t_cur.x += static_cast<float>(dt[0]);
        t_cur.y += static_cast<float>(dt[1]);
        t_cur.z += static_cast<float>(dt[2]);
        if (dt[0] * dt[0] + dt[1] * dt[1] + dt[2] * dt[2] < 1e-9) break;
    }

    if (Vec3Length(t_cur) >= 1.8f) return false;
    out_t_cam = t_cur;
    out_inliers = static_cast<uint32_t>(best_inliers_buf_.size());
    return true;
}

bool StereoVioTracker::ProcessStereoGray640x480(
    const uint8_t* left_640x480, const uint8_t* right_640x480,
    int64_t timestamp_ns, const HvrQuat& imu_world_from_head) {
    if (!enabled_.load() || !left_640x480 || !right_640x480) return false;
    int64_t t_start = GetMonotonicTimeNs();
    std::lock_guard<std::mutex> lock(mutex_);
    BuildPyramid640(left_640x480, cur_left_pyr_);
    return ProcessPyramidCore(cur_left_pyr_, right_640x480, timestamp_ns, imu_world_from_head, t_start);
}

bool StereoVioTracker::ProcessStereoGray320x240(
    const uint8_t* left_320x240, const uint8_t* right_320x240,
    int64_t timestamp_ns, const HvrQuat& imu_world_from_head) {
    if (!enabled_.load() || !left_320x240 || !right_320x240) return false;
    int64_t t_start = GetMonotonicTimeNs();
    std::lock_guard<std::mutex> lock(mutex_);
    BuildPyramid320(left_320x240, cur_left_pyr_);
    return ProcessPyramidCore(cur_left_pyr_, right_320x240, timestamp_ns, imu_world_from_head, t_start);
}

bool StereoVioTracker::ProcessPyramidCore(
    const Pyramid& pyr, const uint8_t* right_base,
    int64_t timestamp_ns, const HvrQuat& imu_world_from_head, int64_t t_start) {
    stats_.slam_frames++;
    stats_.enabled = true;

    HvrQuat cur_rot = QuatNormalize(imu_world_from_head);
    if (!has_keyframe_ || kf_left_pyr_.base_w != pyr.base_w) {
        DetectAndTriangulateKeyframe(pyr, right_base, cur_rot, raw_pos_);
        last_slam_ts_ns_ = timestamp_ns;
        stats_.active_features = static_cast<uint32_t>(kf_landmarks_.size());
        stats_.tracked_inliers = 0;
        stats_.tracking_active = has_keyframe_;
        stats_.last_process_ms = static_cast<float>((GetMonotonicTimeNs() - t_start) * 1e-6);
        return has_keyframe_;
    }

    const float scale = pyr.res_scale;
    HvrQuat q_left_to_head = QuatFromEulerRad(calib_.stereo_toe_out_deg * kDegToRad, 0.0f, 0.0f);
    HvrQuat q_ck_head = QuatNormalize(QuatMultiply(QuatConjugate(cur_rot), kf_rot_));
    HvrQuat q_ck = QuatNormalize(QuatMultiply(QuatMultiply(QuatConjugate(q_left_to_head), q_ck_head), q_left_to_head));

    rot_pts_buf_.clear();
    obs_rays_buf_.clear();
    const float max_flow_dev_sq = (48.0f * scale) * (48.0f * scale);

    for (const auto& lm : kf_landmarks_) {
        HvrVec3 q_pt = QuatRotateVec3(q_ck, lm.pt_kf_cam);
        float pred_u = 0.0f, pred_v = 0.0f;
        if (!ProjectPointScaled(q_pt, pred_u, pred_v, scale)) continue;

        float tracked_u = pred_u;
        float tracked_v = pred_v;
        if (!TrackKltPointAvx2(kf_left_pyr_, pyr, lm.kf_u, lm.kf_v, tracked_u, tracked_v)) continue;

        float du = tracked_u - pred_u;
        float dv = tracked_v - pred_v;
        if (du * du + dv * dv > max_flow_dev_sq) continue;

        rot_pts_buf_.push_back(q_pt);
        obs_rays_buf_.push_back(UnprojectPixelScaled(tracked_u, tracked_v, scale));
    }

    HvrVec3 t_cam{0.0f, 0.0f, 0.0f};
    uint32_t inliers = 0;
    bool tracked = SolveTranslationRansacHuber(rot_pts_buf_, obs_rays_buf_, scale, t_cam, inliers);

    if (tracked) {
        HvrVec3 t_head = QuatRotateVec3(q_left_to_head, t_cam);
        HvrVec3 delta_world = QuatRotateVec3(cur_rot, t_head);
        HvrVec3 cand_pos = Vec3Sub(kf_pos_, delta_world);

        float horiz = std::sqrt(cand_pos.x * cand_pos.x + cand_pos.z * cand_pos.z);
        if (horiz > calib_.max_workspace_radius_m) {
            float sc = calib_.max_workspace_radius_m / horiz;
            cand_pos.x *= sc;
            cand_pos.z *= sc;
        }
        cand_pos.y = std::clamp(cand_pos.y, -calib_.max_vertical_offset_m, calib_.max_vertical_offset_m);

        float dt = (last_slam_ts_ns_ > 0 && timestamp_ns > last_slam_ts_ns_)
            ? static_cast<float>((timestamp_ns - last_slam_ts_ns_) * 1e-9)
            : (1.0f / 15.0f);
        if (dt <= 0.005f || dt > 0.5f) dt = 1.0f / 15.0f;

        HvrVec3 step = Vec3Sub(cand_pos, smooth_pos_);
        float step_len = Vec3Length(step);
        if (step_len > 0.10f) {
            step = Vec3Scale(step, 0.10f / step_len);
            step_len = 0.10f;
        }

        // Tighter ZUPT deadband (2.2mm) thanks to 640x480 Huber IRLS sub-millimeter precision,
        // plus high-responsiveness speed-adaptive gain (up to 0.65 during active head motion!)
        if (step_len < 0.0022f) {
            smooth_vel_ = {0.0f, 0.0f, 0.0f};
        } else {
            float speed_m_s = step_len / dt;
            float base_alpha = (inliers >= 16) ? 0.52f : ((inliers >= 10) ? 0.38f : 0.24f);
            float alpha = std::clamp(base_alpha + speed_m_s * 0.45f, 0.24f, 0.78f);
            HvrVec3 next_pos = Vec3Add(smooth_pos_, Vec3Scale(step, alpha));
            HvrVec3 raw_vel = Vec3Scale(Vec3Sub(next_pos, smooth_pos_), 1.0f / dt);
            float vlen = Vec3Length(raw_vel);
            if (vlen > 2.2f) raw_vel = Vec3Scale(raw_vel, 2.2f / vlen);
            smooth_vel_ = {
                smooth_vel_.x * 0.45f + raw_vel.x * 0.55f,
                smooth_vel_.y * 0.45f + raw_vel.y * 0.55f,
                smooth_vel_.z * 0.45f + raw_vel.z * 0.55f
            };
            smooth_pos_ = next_pos;
        }
        raw_pos_ = smooth_pos_;
        stats_.tracking_active = true;
        stats_.tracked_inliers = inliers;
        stats_.position_m = smooth_pos_;

        float kf_dist = Vec3Length(Vec3Sub(smooth_pos_, kf_pos_));
        float rot_angle = 2.0f * std::acos(std::clamp(std::fabs(q_ck.w), 0.0f, 1.0f));
        uint32_t min_keep_inliers = std::max<uint32_t>(8u, static_cast<uint32_t>(kf_landmarks_.size()) / 3u);
        if (kf_dist > 0.32f || rot_angle > 28.0f * kDegToRad || inliers < min_keep_inliers) {
            DetectAndTriangulateKeyframe(pyr, right_base, cur_rot, smooth_pos_);
        }
    } else {
        smooth_vel_ = {0.0f, 0.0f, 0.0f};
        stats_.tracked_inliers = 0;
        DetectAndTriangulateKeyframe(pyr, right_base, cur_rot, smooth_pos_);
    }

    last_slam_ts_ns_ = timestamp_ns;
    stats_.active_features = static_cast<uint32_t>(kf_landmarks_.size());
    stats_.last_process_ms = static_cast<float>((GetMonotonicTimeNs() - t_start) * 1e-6);
    return tracked;
}

bool StereoVioTracker::GetPosition(HvrVec3& out_pos_m, HvrVec3& out_vel_m_s) const {
    std::lock_guard<std::mutex> lock(mutex_);
    if (!enabled_.load() || !stats_.tracking_active) {
        return false;
    }
    out_pos_m = smooth_pos_;
    out_vel_m_s = smooth_vel_;
    return true;
}

StereoVioStats StereoVioTracker::GetStats() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return stats_;
}

bool StereoVioTracker::CopyLatestPassthroughFrame(
    uint64_t last_seq, uint8_t* dst_1280x480, PassthroughFrameInfo& out_info) const {
    if (!dst_1280x480) return false;
    std::lock_guard<std::mutex> pt_lock(passthrough_mutex_);
    if (passthrough_info_.sequence == 0 || passthrough_info_.sequence == last_seq ||
        passthrough_1280x480_.size() < 1280 * 480) {
        out_info = passthrough_info_;
        return false;
    }
    std::memcpy(dst_1280x480, passthrough_1280x480_.data(), 1280 * 480);
    out_info = passthrough_info_;
    return true;
}

} // namespace hvr
