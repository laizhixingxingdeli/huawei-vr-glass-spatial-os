#include "hvr_controller_pnp_eskf.h"
#include "hvr_controller_tracker.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace hvr {

namespace {

inline float Vec3Dot(const HvrVec3& a, const HvrVec3& b) {
    return a.x * b.x + a.y * b.y + a.z * b.z;
}

inline HvrVec3 Vec3Cross(const HvrVec3& a, const HvrVec3& b) {
    return {
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x
    };
}

inline HvrVec3 Vec3Norm(const HvrVec3& v) {
    float n = Vec3Length(v);
    return (n > 1e-7f) ? Vec3Scale(v, 1.0f / n) : HvrVec3{0.0f, 0.0f, -1.0f};
}

inline float WrapAngle(float a) {
    while (a > kPi) a -= 2.0f * kPi;
    while (a < -kPi) a += 2.0f * kPi;
    return a;
}

// Small-angle SO(3) log map: q_err = q_a^* * q_b -> rotation vector (rad)
HvrVec3 QuatLogVec(const HvrQuat& q_in) {
    HvrQuat q = QuatNormalize(q_in);
    if (q.w < 0.0f) {
        q = {-q.x, -q.y, -q.z, -q.w};
    }
    float vnorm = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z);
    if (vnorm < 1e-6f) {
        return {2.0f * q.x, 2.0f * q.y, 2.0f * q.z};
    }
    float angle = 2.0f * std::atan2(vnorm, std::clamp(q.w, -1.0f, 1.0f));
    float s = angle / vnorm;
    return {q.x * s, q.y * s, q.z * s};
}

HvrQuat QuatExpVec(const HvrVec3& w) {
    float angle = Vec3Length(w);
    if (angle < 1e-6f) {
        return QuatNormalize({0.5f * w.x, 0.5f * w.y, 0.5f * w.z, 1.0f});
    }
    return QuatFromAxisAngle(w, angle);
}

// Robust 6x6 symmetric linear system solver (Gaussian elimination with partial pivoting)
bool Solve6x6(const double A_in[6][6], const double b_in[6], double x[6]) {
    double M[6][7]{};
    for (int r = 0; r < 6; ++r) {
        for (int c = 0; c < 6; ++c) M[r][c] = A_in[r][c];
        M[r][6] = b_in[r];
    }
    for (int col = 0; col < 6; ++col) {
        int piv = col;
        double best = std::fabs(M[col][col]);
        for (int r = col + 1; r < 6; ++r) {
            if (std::fabs(M[r][col]) > best) {
                best = std::fabs(M[r][col]);
                piv = r;
            }
        }
        if (best < 1e-10) return false;
        if (piv != col) {
            for (int c = col; c < 7; ++c) std::swap(M[col][c], M[piv][c]);
        }
        double inv = 1.0 / M[col][col];
        for (int c = col; c < 7; ++c) M[col][c] *= inv;
        for (int r = 0; r < 6; ++r) {
            if (r == col) continue;
            double f = M[r][col];
            for (int c = col; c < 7; ++c) M[r][c] -= f * M[col][c];
        }
    }
    for (int i = 0; i < 6; ++i) {
        if (!std::isfinite(M[i][6])) return false;
        x[i] = M[i][6];
    }
    return true;
}

struct PnpRunOutcome {
    bool ok = false;
    HvrVec3 pos{0.0f, 0.0f, 0.0f};
    HvrQuat rot = QuatIdentity();
    uint32_t unique_leds = 0;
    uint32_t obs_l = 0;
    uint32_t obs_r = 0;
    float rms_px = 999.0f;
    std::vector<int> matched_l_idx;
    std::vector<int> matched_r_idx;
};

PnpRunOutcome RunLmSe3PnP(
    const HvrVec3 led_pos_local[16],
    const HvrVec3 led_nrm_local[16],
    const StereoRigCalibration& rig,
    const HvrVec3 cam_pos_head[2],
    const HvrQuat q_cam_to_head[2],
    const HvrQuat q_head_to_cam[2],
    const HvrVec3& init_pos,
    const HvrQuat& init_rot,
    const HvrQuat& tilt_prior_rot,
    const HvrVec3& world_up_in_head,
    const std::vector<IrBlobObs2D>& blobs_l,
    const std::vector<IrBlobObs2D>& blobs_r,
    int max_iters) {
    PnpRunOutcome res{};
    HvrVec3 pos = init_pos;
    HvrQuat rot = QuatNormalize(init_rot);
    const std::vector<IrBlobObs2D>* cam_blobs[2] = {&blobs_l, &blobs_r};

    // Progressive association gate narrows as pose converges (28px -> 14px -> 7.5px)
    static const float kGatesPx[8] = {28.0f, 22.0f, 16.0f, 12.0f, 9.0f, 8.0f, 7.5f, 7.5f};

    struct MatchCand {
        int led_k;
        int blob_i;
        float d2;
        float pu, pv;
        HvrVec3 wk;
        float du_dpc[3];
        float dv_dpc[3];
    };
    std::vector<MatchCand> pair_cands;
    pair_cands.reserve(64);
    auto collect_sorted_matches = [&](int c, const HvrVec3& cur_pos, const HvrQuat& cur_rot, float gate_sq, bool need_jac) {
        const auto& blobs = *cam_blobs[c];
        pair_cands.clear();
        if (blobs.empty()) return;
        for (int k = 0; k < 16; ++k) {
            HvrVec3 wk = QuatRotateVec3(cur_rot, led_pos_local[k]);
            HvrVec3 nk = QuatRotateVec3(cur_rot, led_nrm_local[k]);
            HvrVec3 p_head = Vec3Add(cur_pos, wk);
            HvrVec3 to_cam = Vec3Norm(Vec3Sub(cam_pos_head[c], p_head));
            if (Vec3Dot(nk, to_cam) < -0.02f) continue; // Reject back-facing occluded LEDs

            HvrVec3 p_cam = QuatRotateVec3(q_head_to_cam[c], Vec3Sub(p_head, cam_pos_head[c]));
            float pu = 0.0f, pv = 0.0f, du_dpc[3]{}, dv_dpc[3]{};
            bool ok_p = need_jac
                ? rig.cam[c].ProjectWithJacobian(p_cam, pu, pv, du_dpc, dv_dpc, 1.0f)
                : rig.cam[c].Project(p_cam, pu, pv, 1.0f);
            if (!ok_p) continue;

            for (size_t bi = 0; bi < blobs.size(); ++bi) {
                float eu = blobs[bi].u - pu;
                float ev = blobs[bi].v - pv;
                float d2 = eu * eu + ev * ev;
                if (d2 < gate_sq) {
                    MatchCand mc{k, static_cast<int>(bi), d2, pu, pv, wk, {}, {}};
                    if (need_jac) {
                        std::memcpy(mc.du_dpc, du_dpc, sizeof(du_dpc));
                        std::memcpy(mc.dv_dpc, dv_dpc, sizeof(dv_dpc));
                    }
                    pair_cands.push_back(mc);
                }
            }
        }
        std::sort(pair_cands.begin(), pair_cands.end(), [](const MatchCand& a, const MatchCand& b) {
            return a.d2 < b.d2;
        });
    };

    std::vector<uint8_t> blob_used[2];
    double lambda = 1.2;

    for (int iter = 0; iter < max_iters; ++iter) {
        const float gate_px = kGatesPx[std::min(iter, 7)];
        const float gate_sq = gate_px * gate_px;

        double H[6][6]{};
        double g[6]{};
        blob_used[0].assign(blobs_l.size(), 0);
        blob_used[1].assign(blobs_r.size(), 0);

        bool led_seen[16]{};
        uint32_t obs_cam[2]{0, 0};
        double sum_err2 = 0.0;

        for (int c = 0; c < 2; ++c) {
            const auto& blobs = *cam_blobs[c];
            collect_sorted_matches(c, pos, rot, gate_sq, true);
            bool led_used_cam[16]{};
            for (const auto& mc : pair_cands) {
                if (led_used_cam[mc.led_k] || blob_used[c][static_cast<size_t>(mc.blob_i)]) continue;
                led_used_cam[mc.led_k] = true;
                blob_used[c][static_cast<size_t>(mc.blob_i)] = 1;
                led_seen[mc.led_k] = true;
                obs_cam[c]++;

                float ru = blobs[static_cast<size_t>(mc.blob_i)].u - mc.pu;
                float rv = blobs[static_cast<size_t>(mc.blob_i)].v - mc.pv;
                float err = std::sqrt(ru * ru + rv * rv);
                sum_err2 += static_cast<double>(ru * ru + rv * rv);

                constexpr float kHuberPx = 2.5f;
                double w = (err > kHuberPx) ? static_cast<double>(kHuberPx / err) : 1.0;

                HvrVec3 du_dh = QuatRotateVec3(q_cam_to_head[c], {mc.du_dpc[0], mc.du_dpc[1], mc.du_dpc[2]});
                HvrVec3 dv_dh = QuatRotateVec3(q_cam_to_head[c], {mc.dv_dpc[0], mc.dv_dpc[1], mc.dv_dpc[2]});
                HvrVec3 du_dr = Vec3Cross(mc.wk, du_dh);
                HvrVec3 dv_dr = Vec3Cross(mc.wk, dv_dh);

                double ju[6] = {du_dh.x, du_dh.y, du_dh.z, du_dr.x, du_dr.y, du_dr.z};
                double jv[6] = {dv_dh.x, dv_dh.y, dv_dh.z, dv_dr.x, dv_dr.y, dv_dr.z};
                for (int r = 0; r < 6; ++r) {
                    g[r] += w * (ju[r] * ru + jv[r] * rv);
                    for (int cl = r; cl < 6; ++cl) {
                        H[r][cl] += w * (ju[r] * ju[cl] + jv[r] * jv[cl]);
                    }
                }
            }
        }

        uint32_t uniq = 0;
        for (int k = 0; k < 16; ++k) if (led_seen[k]) uniq++;
        const uint32_t total_obs = obs_cam[0] + obs_cam[1];
        if (total_obs < 4 || uniq < 3) return res;

        // Soft gravity-tilt regularization (anchors roll/pitch to IMU gravity while leaving YAW 100% free)
        HvrVec3 err_head = QuatLogVec(QuatMultiply(tilt_prior_rot, QuatConjugate(rot)));
        HvrVec3 tilt_err = Vec3Sub(err_head, Vec3Scale(world_up_in_head, Vec3Dot(err_head, world_up_in_head)));
        constexpr double kTiltWeight = 320.0;
        const double ux = world_up_in_head.x, uy = world_up_in_head.y, uz = world_up_in_head.z;
        const double Pt[3][3] = {
            {1.0 - ux * ux, -ux * uy,       -ux * uz},
            {-uy * ux,       1.0 - uy * uy, -uy * uz},
            {-uz * ux,      -uz * uy,        1.0 - uz * uz}
        };
        const double te[3] = {tilt_err.x, tilt_err.y, tilt_err.z};
        for (int r = 0; r < 3; ++r) {
            g[3 + r] += kTiltWeight * te[r];
            for (int cl = r; cl < 3; ++cl) H[3 + r][3 + cl] += kTiltWeight * Pt[r][cl];
        }

        for (int r = 0; r < 6; ++r) {
            for (int cl = 0; cl < r; ++cl) H[r][cl] = H[cl][r];
            H[r][r] += lambda * (r < 3 ? 40.0 : 4.0) + 1e-4;
        }

        double dx[6]{};
        if (!Solve6x6(H, g, dx)) { lambda *= 4.0; continue; }

        HvrVec3 dt_step{static_cast<float>(dx[0]), static_cast<float>(dx[1]), static_cast<float>(dx[2])};
        HvrVec3 dr_step{static_cast<float>(dx[3]), static_cast<float>(dx[4]), static_cast<float>(dx[5])};
        float t_len = Vec3Length(dt_step);
        if (t_len > 0.08f) dt_step = Vec3Scale(dt_step, 0.08f / t_len);
        float r_len = Vec3Length(dr_step);
        if (r_len > 0.25f) dr_step = Vec3Scale(dr_step, 0.25f / r_len);

        pos = Vec3Add(pos, dt_step);
        rot = QuatNormalize(QuatMultiply(QuatExpVec(dr_step), rot));
        if (pos.z > -0.08f || Vec3Length(pos) > 2.2f) return res;

        res.ok = true;
        res.pos = pos;
        res.rot = rot;
        res.unique_leds = uniq;
        res.obs_l = obs_cam[0];
        res.obs_r = obs_cam[1];
        res.rms_px = static_cast<float>(std::sqrt(sum_err2 / static_cast<double>(total_obs)));

        lambda = std::max(0.15, lambda * 0.6);
        if (t_len < 1e-4f && r_len < 5e-4f && iter >= 2) break;
    }

    if (res.ok) {
        res.matched_l_idx.clear();
        res.matched_r_idx.clear();
        blob_used[0].assign(blobs_l.size(), 0);
        blob_used[1].assign(blobs_r.size(), 0);
        bool led_seen[16]{};
        uint32_t obs_cam[2]{0, 0};
        double sum_err2 = 0.0;

        for (int c = 0; c < 2; ++c) {
            collect_sorted_matches(c, res.pos, res.rot, 7.5f * 7.5f, false);
            bool led_used_cam[16]{};
            for (const auto& mc : pair_cands) {
                if (led_used_cam[mc.led_k] || blob_used[c][static_cast<size_t>(mc.blob_i)]) continue;
                led_used_cam[mc.led_k] = true;
                blob_used[c][static_cast<size_t>(mc.blob_i)] = 1;
                led_seen[mc.led_k] = true;
                obs_cam[c]++;
                sum_err2 += static_cast<double>(mc.d2);
                if (c == 0) res.matched_l_idx.push_back(mc.blob_i);
                else res.matched_r_idx.push_back(mc.blob_i);
            }
        }

        uint32_t uniq = 0;
        for (int k = 0; k < 16; ++k) if (led_seen[k]) uniq++;
        uint32_t total_obs = obs_cam[0] + obs_cam[1];
        if (total_obs >= 4 && uniq >= 3) {
            res.unique_leds = uniq;
            res.obs_l = obs_cam[0];
            res.obs_r = obs_cam[1];
            res.rms_px = static_cast<float>(std::sqrt(sum_err2 / static_cast<double>(total_obs)));
        } else {
            res.ok = false;
        }
    }
    return res;
}

} // namespace

ControllerPnpResult SolveController6DoFPnP(
    uint8_t hand_index,
    const StereoRigCalibration& rig,
    const HvrVec3& init_pos_head,
    const HvrQuat& prior_rot_head,
    const HvrQuat& raw_head_rot_world,
    const std::vector<IrBlobObs2D>& blobs_l,
    const std::vector<IrBlobObs2D>& blobs_r,
    bool allow_yaw_bootstrap,
    std::vector<uint8_t>* mark_used_l,
    std::vector<uint8_t>* mark_used_r) {
    ControllerPnpResult out{};
    if (hand_index > 1 || (blobs_l.empty() && blobs_r.empty())) {
        return out;
    }

    HvrVec3 led_pos[16]{};
    HvrVec3 led_nrm[16]{};
    for (int k = 0; k < 16; ++k) {
        HvrControllerTracker::GetLedModelOxr(hand_index, k, led_pos[k], led_nrm[k]);
    }

    const float half_b = rig.baseline_meters * 0.5f;
    const float toe_rad = rig.stereo_toe_out_deg * kDegToRad;
    const HvrVec3 cam_pos_head[2] = {{-half_b, 0.0f, 0.0f}, {+half_b, 0.0f, 0.0f}};
    const HvrQuat q_cam_to_head[2] = {
        QuatFromEulerRad(+toe_rad, 0.0f, 0.0f),
        QuatFromEulerRad(-toe_rad, 0.0f, 0.0f)
    };
    const HvrQuat q_head_to_cam[2] = {
        QuatConjugate(q_cam_to_head[0]),
        QuatConjugate(q_cam_to_head[1])
    };
    const HvrVec3 world_up_in_head = Vec3Norm(QuatRotateVec3(QuatConjugate(QuatNormalize(raw_head_rot_world)), {0.0f, 1.0f, 0.0f}));

    // Primary LM run from ESKF prior
    PnpRunOutcome best = RunLmSe3PnP(
        led_pos, led_nrm, rig, cam_pos_head, q_cam_to_head, q_head_to_cam,
        init_pos_head, prior_rot_head, prior_rot_head, world_up_in_head,
        blobs_l, blobs_r, 8);

    // Multi-yaw bootstrap (30 deg grid -> every yaw is within <=15 deg of a seed!)
    auto score_outcome = [](const PnpRunOutcome& r) -> float {
        if (!r.ok) return -1e9f;
        float stereo_bonus = (r.obs_l >= 2 && r.obs_r >= 2) ? 4.0f : 0.0f;
        return static_cast<float>(r.obs_l + r.obs_r) * 2.5f +
               static_cast<float>(r.unique_leds) * 3.0f + stereo_bonus - r.rms_px * 4.5f;
    };

    if (allow_yaw_bootstrap && (!best.ok || best.rms_px > 1.8f || best.unique_leds < 5)) {
        static const float kYawOffsetsDeg[11] = {
            -150.0f, -120.0f, -90.0f, -60.0f, -30.0f,
            30.0f, 60.0f, 90.0f, 120.0f, 150.0f, 180.0f
        };
        float best_score = score_outcome(best) + 0.5f;
        for (float deg : kYawOffsetsDeg) {
            HvrQuat q_spin = QuatFromAxisAngle(world_up_in_head, deg * kDegToRad);
            HvrQuat cand_rot = QuatNormalize(QuatMultiply(q_spin, prior_rot_head));
            PnpRunOutcome cand = RunLmSe3PnP(
                led_pos, led_nrm, rig, cam_pos_head, q_cam_to_head, q_head_to_cam,
                init_pos_head, cand_rot, cand_rot, world_up_in_head,
                blobs_l, blobs_r, 7);
            float sc = score_outcome(cand);
            if (cand.ok && sc > best_score) {
                best_score = sc;
                best = std::move(cand);
            }
        }
    }

    if (!best.ok || best.rms_px > 5.0f) {
        return out;
    }

    out.valid = true;
    out.is_stereo = (best.obs_l >= 2 && best.obs_r >= 2);
    out.pos_head = best.pos;
    out.rot_head = best.rot;
    out.matched_unique_leds = best.unique_leds;
    out.total_obs_2d = best.obs_l + best.obs_r;
    out.reproj_rms_px = best.rms_px;
    // Lock optical 3D orientation / yaw only when constellation fit is super crisp
    out.orientation_valid = (best.unique_leds >= 5 && out.total_obs_2d >= 6 && best.rms_px < 2.6f);

    if (mark_used_l && mark_used_l->size() == blobs_l.size()) {
        for (int idx : best.matched_l_idx) (*mark_used_l)[static_cast<size_t>(idx)] = 1;
    }
    if (mark_used_r && mark_used_r->size() == blobs_r.size()) {
        for (int idx : best.matched_r_idx) (*mark_used_r)[static_cast<size_t>(idx)] = 1;
    }
    return out;
}

// =============================================================================
// ControllerEskf Implementation
// =============================================================================

void ControllerEskf::AxisKf3::Reset(float init_pos) {
    x[0] = init_pos;
    x[1] = 0.0f;
    x[2] = 0.0f;
    std::memset(P, 0, sizeof(P));
    P[0][0] = 0.05f;
    P[1][1] = 0.25f;
    P[2][2] = 0.16f;
}

void ControllerEskf::AxisKf3::Predict(float accel_world, float dt, bool integrate_accel) {
    if (dt <= 0.0f || dt > 0.1f) return;
    if (!integrate_accel) {
        // Gentle velocity bleed when optically occluded
        float decay = std::exp(-6.0f * dt);
        x[1] *= decay;
        x[0] += x[1] * dt;
        P[0][0] = std::min(0.5f, P[0][0] + 0.04f * dt);
        P[1][1] = std::min(1.0f, P[1][1] + 0.20f * dt);
        return;
    }

    float a_net = std::clamp(accel_world - x[2], -25.0f, 25.0f);
    float dt2 = 0.5f * dt * dt;
    x[0] += x[1] * dt + a_net * dt2;
    x[1] = std::clamp((x[1] + a_net * dt) * std::exp(-0.5f * dt), -4.5f, 4.5f);

    // F = [1, dt, -0.5*dt^2; 0, 1, -dt; 0, 0, 1]
    const float F[3][3] = {
        {1.0f, dt,   -dt2},
        {0.0f, 1.0f, -dt},
        {0.0f, 0.0f, 1.0f}
    };
    float FP[3][3]{};
    for (int r = 0; r < 3; ++r) {
        for (int c = 0; c < 3; ++c) {
            FP[r][c] = F[r][0] * P[0][c] + F[r][1] * P[1][c] + F[r][2] * P[2][c];
        }
    }
    for (int r = 0; r < 3; ++r) {
        for (int c = 0; c < 3; ++c) {
            P[r][c] = FP[r][0] * F[c][0] + FP[r][1] * F[c][1] + FP[r][2] * F[c][2];
        }
    }
    // Process noise Q (continuous white accel noise + random walk bias)
    constexpr float q_a = 1.6f * 1.6f;
    constexpr float q_ba = 0.12f * 0.12f;
    P[0][0] += q_a * dt2 * dt2 + 1e-6f;
    P[1][1] += q_a * dt * dt;
    P[2][2] += q_ba * dt;
}

void ControllerEskf::AxisKf3::UpdatePos(float z_pos, float r_var) {
    float innov = z_pos - x[0];
    float S = P[0][0] + r_var;
    if (S < 1e-9f) return;
    float K[3] = {P[0][0] / S, P[1][0] / S, P[2][0] / S};

    x[0] += K[0] * innov;
    x[1] = std::clamp(x[1] + K[1] * innov, -4.5f, 4.5f);
    x[2] = std::clamp(x[2] + K[2] * innov, -1.2f, 1.2f);

    // Joseph-form covariance update for unconditional positive definiteness:
    // P_new = (I - K*H) * P * (I - K*H)^T + K * r_var * K^T  with H = [1, 0, 0]
    float IKH[3][3] = {
        {1.0f - K[0], 0.0f, 0.0f},
        {-K[1],       1.0f, 0.0f},
        {-K[2],       0.0f, 1.0f}
    };
    float tmp[3][3]{};
    for (int r = 0; r < 3; ++r) {
        for (int c = 0; c < 3; ++c) {
            tmp[r][c] = IKH[r][0] * P[0][c] + IKH[r][1] * P[1][c] + IKH[r][2] * P[2][c];
        }
    }
    for (int r = 0; r < 3; ++r) {
        for (int c = 0; c < 3; ++c) {
            P[r][c] = tmp[r][0] * IKH[c][0] + tmp[r][1] * IKH[c][1] + tmp[r][2] * IKH[c][2] +
                      K[r] * r_var * K[c];
        }
    }
}

void ControllerEskf::OriAxisKf2::Reset() {
    P00 = 0.20f;
    P01 = 0.0f;
    P11 = 0.0025f;
}

void ControllerEskf::OriAxisKf2::Predict(float dt, float q_gyro, float q_bg) {
    // F = [1, -dt; 0, 1]
    float n00 = P00 - 2.0f * dt * P01 + dt * dt * P11 + q_gyro * dt;
    float n01 = P01 - dt * P11;
    float n11 = P11 + q_bg * dt;
    P00 = std::min(1.0f, n00);
    P01 = std::clamp(n01, -0.5f, 0.5f);
    P11 = std::min(0.04f, n11);
}

void ControllerEskf::OriAxisKf2::UpdateAngle(float innov_rad, float r_var, float& out_dtheta, float& out_dbg) {
    float S = P00 + r_var;
    if (S < 1e-9f) { out_dtheta = 0.0f; out_dbg = 0.0f; return; }
    float K0 = P00 / S;
    float K1 = P01 / S;
    out_dtheta = K0 * innov_rad;
    out_dbg = K1 * innov_rad;

    float a00 = 1.0f - K0;
    float a10 = -K1;
    // Joseph form for 2x2
    float t00 = a00 * P00;
    float t01 = a00 * P01;
    float t10 = a10 * P00 + P01;
    float t11 = a10 * P01 + P11;
    P00 = std::max(1e-7f, t00 * a00 + K0 * r_var * K0);
    P01 = t00 * a10 + t01 + K0 * r_var * K1;
    P11 = std::max(1e-8f, t10 * a10 + t11 + K1 * r_var * K1);
}

void ControllerEskf::Reset() {
    tilt_ahrs_.Reset();
    tilt_ahrs_.SetBeta(0.055f);
    tilt_ahrs_.SetAutoBiasEnabled(false);
    q_world_ = QuatIdentity();
    pos_world_ = {0.0f, 0.0f, 0.0f};
    vel_world_ = {0.0f, 0.0f, 0.0f};
    omega_local_ = {0.0f, 0.0f, 0.0f};
    gyro_bias_ = {0.0f, 0.0f, 0.0f};
    has_prev_imu_ = false;
    still_streak_ = 0;
    stationary_bias_samples_ = 0;
    stationary_bias_accum_ = {0.0f, 0.0f, 0.0f};
    yaw_initialized_ = false;
    optical_initialized_ = false;
    optical_yaw_locked_ = false;
    optical_blend_ = 0.0f;
    last_matched_leds_ = 0;
    last_reproj_rms_px_ = 0.0f;
    last_optical_ns_ = 0;
    last_imu_ns_ = 0;
    imu_packets_ = 0;
    for (int i = 0; i < 3; ++i) {
        pos_kf_[i].Reset(0.0f);
        ori_kf_[i].Reset();
    }
}

void ControllerEskf::SetFallbackSeedPosition(const HvrVec3& pos_world) {
    if (!optical_initialized_) {
        pos_world_ = pos_world;
        pos_kf_[0].Reset(pos_world.x);
        pos_kf_[1].Reset(pos_world.y);
        pos_kf_[2].Reset(pos_world.z);
    }
}

void ControllerEskf::PredictImu(
    const HvrVec3& gyro_oxr,
    const HvrVec3& accel_oxr,
    float dt,
    int64_t host_ts_ns,
    float head_yaw_rad) {
    const float a_norm = Vec3Length(accel_oxr);
    const float g_norm = Vec3Length(gyro_oxr);
    const float accel_dev = std::fabs(a_norm - 9.80665f);

    // 1. Fast variance-based stationary gyro zero-rate bias lock (0.10s~0.35s)
    if (has_prev_imu_) {
        float dg = Vec3Length(Vec3Sub(gyro_oxr, prev_raw_gyro_));
        float da = Vec3Length(Vec3Sub(accel_oxr, prev_raw_accel_));
        if (dg < 0.040f && da < 0.40f && g_norm < 0.25f && accel_dev < 1.2f) {
            still_streak_++;
            if (still_streak_ >= 10) {
                if (stationary_bias_samples_ < 35) {
                    stationary_bias_accum_ = Vec3Add(stationary_bias_accum_, gyro_oxr);
                    stationary_bias_samples_++;
                    float inv = 1.0f / static_cast<float>(stationary_bias_samples_);
                    gyro_bias_ = Vec3Scale(stationary_bias_accum_, inv);
                } else {
                    constexpr float kBiasEma = 0.03f;
                    gyro_bias_ = {
                        gyro_bias_.x + kBiasEma * (gyro_oxr.x - gyro_bias_.x),
                        gyro_bias_.y + kBiasEma * (gyro_oxr.y - gyro_bias_.y),
                        gyro_bias_.z + kBiasEma * (gyro_oxr.z - gyro_bias_.z)
                    };
                }
            }
        } else {
            still_streak_ = 0;
        }
    }
    prev_raw_gyro_ = gyro_oxr;
    prev_raw_accel_ = accel_oxr;
    has_prev_imu_ = true;

    // 2. Bias-corrected angular rate + micro-stillness deadband
    HvrVec3 omega = Vec3Sub(gyro_oxr, gyro_bias_);
    float omega_norm = Vec3Length(omega);
    if (omega_norm < 0.012f) {
        omega = {0.0f, 0.0f, 0.0f};
    } else if (omega_norm < 0.024f) {
        omega = Vec3Scale(omega, (omega_norm - 0.012f) / 0.012f);
    }

    // 3. Propagate world orientation via gyro + swing-gated gravity tilt anchor
    if (!yaw_initialized_) {
        tilt_ahrs_.SetBeta(0.055f);
        tilt_ahrs_.UpdateImu(omega.x, omega.y, omega.z, accel_oxr.x, accel_oxr.y, accel_oxr.z, dt);
        HvrQuat q0 = tilt_ahrs_.GetOrientation();
        float yaw0 = QuatExtractYawRad(q0);
        q_world_ = QuatNormalize(QuatMultiply(QuatFromEulerRad(WrapAngle(head_yaw_rad - yaw0), 0.0f, 0.0f), q0));
        yaw_initialized_ = true;
    } else {
        q_world_ = QuatNormalize(QuatMultiply(q_world_, QuatExpVec(Vec3Scale(omega, dt))));
        // Gentle gravity-tilt correction (never touches world yaw!)
        if (a_norm > 6.5f && a_norm < 13.5f) {
            HvrVec3 g_meas_world = Vec3Norm(QuatRotateVec3(q_world_, accel_oxr));
            HvrVec3 up_world{0.0f, 1.0f, 0.0f};
            HvrVec3 tilt_axis = Vec3Cross(g_meas_world, up_world);
            float sin_a = Vec3Length(tilt_axis);
            if (sin_a > 1e-5f) {
                float ang = std::asin(std::clamp(sin_a, 0.0f, 1.0f));
                float gain = (accel_dev < 1.8f) ? std::min(1.0f, 2.8f * dt) : std::min(1.0f, 0.35f * dt);
                HvrQuat q_corr = QuatFromAxisAngle(tilt_axis, ang * gain);
                q_world_ = QuatNormalize(QuatMultiply(q_corr, q_world_));
            }
        }
    }

    // Propagate orientation & gyro-bias ESKF covariance
    for (int i = 0; i < 3; ++i) {
        ori_kf_[i].Predict(dt, 0.0004f, 0.000015f);
    }

    constexpr float kOmegaEma = 0.25f;
    omega_local_ = {
        omega_local_.x * (1.0f - kOmegaEma) + omega.x * kOmegaEma,
        omega_local_.y * (1.0f - kOmegaEma) + omega.y * kOmegaEma,
        omega_local_.z * (1.0f - kOmegaEma) + omega.z * kOmegaEma
    };

    // 4. 100Hz/250Hz IMU Linear-Acceleration Position/Velocity Propagation between 30Hz optical frames!
    bool opt_fresh = optical_initialized_ && last_optical_ns_ > 0 &&
                     host_ts_ns >= last_optical_ns_ && (host_ts_ns - last_optical_ns_) < 220000000LL;
    HvrVec3 a_world = QuatRotateVec3(q_world_, accel_oxr);
    a_world.y -= 9.80665f; // Remove Earth gravity
    float a_lin[3] = {a_world.x, a_world.y, a_world.z};
    for (int i = 0; i < 3; ++i) {
        pos_kf_[i].Predict(a_lin[i], dt, opt_fresh);
    }
    pos_world_ = {pos_kf_[0].x[0], pos_kf_[1].x[0], pos_kf_[2].x[0]};
    vel_world_ = {pos_kf_[0].x[1], pos_kf_[1].x[1], pos_kf_[2].x[1]};

    last_imu_ns_ = host_ts_ns;
    imu_packets_++;
}

void ControllerEskf::UpdateOptical6DoF(
    const HvrVec3& meas_pos_world,
    const HvrQuat& meas_rot_world,
    bool orientation_valid,
    bool is_stereo,
    uint32_t matched_leds,
    float reproj_rms_px,
    int64_t frame_ts_ns) {
    const bool stale = (!optical_initialized_) || (frame_ts_ns - last_optical_ns_ > 450000000LL);
    if (stale) {
        pos_kf_[0].Reset(meas_pos_world.x);
        pos_kf_[1].Reset(meas_pos_world.y);
        pos_kf_[2].Reset(meas_pos_world.z);
        pos_world_ = meas_pos_world;
        vel_world_ = {0.0f, 0.0f, 0.0f};
        optical_initialized_ = true;
    } else {
        float jump = Vec3Length(Vec3Sub(meas_pos_world, pos_world_));
        if (jump > 0.35f) {
            // Sudden re-acquisition after hand teleported across FOV
            pos_kf_[0].Reset(meas_pos_world.x);
            pos_kf_[1].Reset(meas_pos_world.y);
            pos_kf_[2].Reset(meas_pos_world.z);
        } else {
            // 3mm stationary ZUPT suppresses micro-jitter on tiny UI buttons
            float sigma_m = is_stereo
                ? std::clamp(0.0020f + 0.0012f * reproj_rms_px, 0.0022f, 0.010f)
                : std::clamp(0.0075f + 0.0025f * reproj_rms_px, 0.0080f, 0.025f);
            float r_var = sigma_m * sigma_m;
            if (jump < 0.0030f && Vec3Length(vel_world_) < 0.05f) {
                r_var *= 4.0f; // Extra calm when dead still
                pos_kf_[0].x[1] *= 0.5f;
                pos_kf_[1].x[1] *= 0.5f;
                pos_kf_[2].x[1] *= 0.5f;
            }
            pos_kf_[0].UpdatePos(meas_pos_world.x, r_var);
            pos_kf_[1].UpdatePos(meas_pos_world.y, r_var);
            pos_kf_[2].UpdatePos(meas_pos_world.z, r_var);
        }
        pos_world_ = {pos_kf_[0].x[0], pos_kf_[1].x[0], pos_kf_[2].x[0]};
        vel_world_ = {pos_kf_[0].x[1], pos_kf_[1].x[1], pos_kf_[2].x[1]};
    }

    // Fuse optical 6DoF orientation + online gyro-bias observability when 2D PnP is tightly locked!
    if (orientation_valid) {
        HvrQuat q_meas = QuatNormalize(meas_rot_world);
        // Body-frame rotation innovation: delta = Log(q_world^* * q_meas)
        HvrVec3 innov = QuatLogVec(QuatMultiply(QuatConjugate(q_world_), q_meas));
        float innov_ang = Vec3Length(innov);

        if (!optical_yaw_locked_ && matched_leds >= 5 && reproj_rms_px < 2.2f) {
            // Instant initial yaw lock on first crisp 5+ LED constellation sighting
            q_world_ = q_meas;
            optical_yaw_locked_ = true;
            for (int i = 0; i < 3; ++i) ori_kf_[i].P00 = 0.01f;
        } else if (innov_ang < 0.65f) { // < 37 deg gating prevents glare flips
            float sigma_rad = std::clamp(0.012f + 0.010f * reproj_rms_px, 0.014f, 0.06f);
            float r_var = sigma_rad * sigma_rad;
            float inv_arr[3] = {innov.x, innov.y, innov.z};
            float dth[3]{}, dbg[3]{};
            for (int i = 0; i < 3; ++i) {
                ori_kf_[i].UpdateAngle(inv_arr[i], r_var, dth[i], dbg[i]);
            }
            q_world_ = QuatNormalize(QuatMultiply(q_world_, QuatExpVec({dth[0], dth[1], dth[2]})));
            // Online gyro-bias refinement (clamped conservatively to +/- 0.12 rad/s = +/- 7 deg/s)
            gyro_bias_.x = std::clamp(gyro_bias_.x + dbg[0], -0.12f, 0.12f);
            gyro_bias_.y = std::clamp(gyro_bias_.y + dbg[1], -0.12f, 0.12f);
            gyro_bias_.z = std::clamp(gyro_bias_.z + dbg[2], -0.12f, 0.12f);
            optical_yaw_locked_ = true;
        }
    }

    last_optical_ns_ = frame_ts_ns;
    last_matched_leds_ = matched_leds;
    last_reproj_rms_px_ = reproj_rms_px;
    optical_blend_ = std::min(1.0f, optical_blend_ + 0.40f);
}

void ControllerEskf::AlignYawToHead(float head_yaw_rad, bool force_all) {
    if (!force_all && optical_yaw_locked_ && optical_blend_ >= 0.5f) {
        return;
    }
    float cur_yaw = QuatExtractYawRad(q_world_);
    float dyaw = WrapAngle(head_yaw_rad - cur_yaw);
    q_world_ = QuatNormalize(QuatMultiply(QuatFromEulerRad(dyaw, 0.0f, 0.0f), q_world_));
    yaw_initialized_ = true;
}

bool ControllerEskf::HasOpticalLock(int64_t now_ns) const {
    return optical_initialized_ && last_optical_ns_ > 0 &&
           now_ns >= last_optical_ns_ && (now_ns - last_optical_ns_) < 400000000LL;
}

float ControllerEskf::ComputeOpticalBlend(int64_t now_ns) const {
    if (!optical_initialized_ || last_optical_ns_ <= 0 || now_ns < last_optical_ns_) {
        return 0.0f;
    }
    double age_sec = static_cast<double>(now_ns - last_optical_ns_) * 1e-9;
    if (age_sec <= 0.18) return optical_blend_;
    if (age_sec >= 0.85) return 0.0f;
    float decay = static_cast<float>((age_sec - 0.18) / (0.85 - 0.18));
    float smooth = 1.0f - (decay * decay * (3.0f - 2.0f * decay));
    return optical_blend_ * smooth;
}

} // namespace hvr
