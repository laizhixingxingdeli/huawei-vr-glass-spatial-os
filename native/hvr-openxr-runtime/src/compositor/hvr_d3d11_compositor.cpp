#include "hvr_d3d11_compositor_internal.h"
#include "../core/hvr_logger.h"

#include <avrt.h>
#include <mmsystem.h>
#include <algorithm>
#include <cmath>
#include <cstring>

namespace hvr {

bool D3D11StereoCompositor::ComputeAtwMatrix(
    const HvrQuat& render_orientation,
    const HvrQuat& latest_orientation,
    float out_row0[4],
    float out_row1[4],
    float out_row2[4],
    float& out_angle_deg) {
    out_row0[0] = 1.0f; out_row0[1] = 0.0f; out_row0[2] = 0.0f; out_row0[3] = 0.0f;
    out_row1[0] = 0.0f; out_row1[1] = 1.0f; out_row1[2] = 0.0f; out_row1[3] = 0.0f;
    out_row2[0] = 0.0f; out_row2[1] = 0.0f; out_row2[2] = 1.0f; out_row2[3] = 0.0f;
    out_angle_deg = 0.0f;

    HvrQuat qr = QuatNormalize(render_orientation);
    HvrQuat ql = QuatNormalize(latest_orientation);
    HvrQuat qd = QuatNormalize(QuatMultiply(QuatConjugate(qr), ql));
    if (qd.w < 0.0f) {
        qd.x = -qd.x; qd.y = -qd.y; qd.z = -qd.z; qd.w = -qd.w;
    }

    float angle_rad = 2.0f * std::acos(std::clamp(qd.w, -1.0f, 1.0f));
    out_angle_deg = angle_rad * kRadToDeg;

    // Identity fast-path for sub-0.01 deg noise; safety bypass for >30 deg recenter/teleport snaps
    if (angle_rad < 0.00015f || angle_rad > 0.523599f) {
        return false;
    }

    const float x = qd.x, y = qd.y, z = qd.z, w = qd.w;
    out_row0[0] = 1.0f - 2.0f * (y * y + z * z);
    out_row0[1] = 2.0f * (x * y - z * w);
    out_row0[2] = 2.0f * (x * z + y * w);
    out_row0[3] = 1.0f; // Active flag

    out_row1[0] = 2.0f * (x * y + z * w);
    out_row1[1] = 1.0f - 2.0f * (x * x + z * z);
    out_row1[2] = 2.0f * (y * z - x * w);
    out_row1[3] = 0.0f;

    out_row2[0] = 2.0f * (x * z - y * w);
    out_row2[1] = 2.0f * (y * z + x * w);
    out_row2[2] = 1.0f - 2.0f * (x * x + y * y);
    out_row2[3] = 0.0f;
    return true;
}

AtwStats D3D11StereoCompositor::GetAtwStats() const {
    AtwStats s{};
    s.enabled = atw_enabled_.load();
    s.late_latched_frames = atw_late_latched_frames_.load();
    s.reprojected_missed_frames = atw_reprojected_frames_.load();
    s.last_delta_deg = atw_last_delta_deg_.load();
    s.avg_delta_deg = atw_avg_delta_deg_.load();
    return s;
}

bool D3D11StereoCompositor::ShouldReprojectMissedFrame(int64_t now_ns, int64_t period_ns) const {
    if (!initialized_ || !atw_enabled_.load() || !has_atw_snapshot_ || last_present_qpc_ns_ <= 0 || period_ns <= 0) {
        return false;
    }
    return (now_ns - last_present_qpc_ns_) > (period_ns * 165LL / 100LL);
}

bool D3D11StereoCompositor::ReprojectLastFrame(const HvrQuat& latest_head_orientation) {
    if (!initialized_ || !has_atw_snapshot_) return false;
    return SubmitAndPresentInternal(atw_snapshot_eyes_[0], atw_snapshot_eyes_[1], &latest_head_orientation, true);
}

void D3D11StereoCompositor::UpdateAtwSnapshot(
    const CompositorEyeSubmit& left_eye,
    ID3D11Texture2D* resolved_left,
    const CompositorEyeSubmit& right_eye,
    ID3D11Texture2D* resolved_right) {
    if (!device_ || !ctx_) return;

    auto ensure_snap_slot = [&](int slot, ID3D11Texture2D* src_tex) -> bool {
        if (!src_tex) return false;
        D3D11_TEXTURE2D_DESC td{};
        src_tex->GetDesc(&td);
        if (td.Width == 0 || td.Height == 0 || td.SampleDesc.Count > 1) return false;
        uint32_t arr = std::max<uint32_t>(1u, td.ArraySize);
        if (!atw_snapshot_tex_[slot] ||
            atw_snapshot_w_[slot] != td.Width || atw_snapshot_h_[slot] != td.Height ||
            atw_snapshot_arr_[slot] != arr || atw_snapshot_fmt_[slot] != td.Format) {
            if (atw_snapshot_tex_[slot]) InvalidateTextureCache(atw_snapshot_tex_[slot]);
            SafeRelease(atw_snapshot_tex_[slot]);
            D3D11_TEXTURE2D_DESC sd{};
            sd.Width = td.Width;
            sd.Height = td.Height;
            sd.MipLevels = 1;
            sd.ArraySize = arr;
            sd.Format = td.Format;
            sd.SampleDesc.Count = 1;
            sd.Usage = D3D11_USAGE_DEFAULT;
            sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(device_->CreateTexture2D(&sd, nullptr, &atw_snapshot_tex_[slot])) || !atw_snapshot_tex_[slot]) {
                return false;
            }
            atw_snapshot_w_[slot] = td.Width;
            atw_snapshot_h_[slot] = td.Height;
            atw_snapshot_arr_[slot] = arr;
            atw_snapshot_fmt_[slot] = td.Format;
        }
        ctx_->CopyResource(atw_snapshot_tex_[slot], src_tex);
        return true;
    };

    if (left_eye.valid && right_eye.valid && resolved_left && resolved_left == resolved_right) {
        // Single-Pass Instanced Texture2DArray: one single ~0.04ms GPU CopyResource snapshots BOTH eyes!
        if (ensure_snap_slot(0, resolved_left)) {
            atw_snapshot_eyes_[0] = left_eye;
            atw_snapshot_eyes_[1] = right_eye;
            atw_snapshot_eyes_[0].texture = atw_snapshot_tex_[0];
            atw_snapshot_eyes_[1].texture = atw_snapshot_tex_[0];
            has_atw_snapshot_ = true;
        }
    } else {
        bool ok0 = left_eye.valid && resolved_left && ensure_snap_slot(0, resolved_left);
        bool ok1 = right_eye.valid && resolved_right && ensure_snap_slot(1, resolved_right);
        if (ok0 || ok1) {
            atw_snapshot_eyes_[0] = left_eye;
            atw_snapshot_eyes_[1] = right_eye;
            atw_snapshot_eyes_[0].texture = ok0 ? atw_snapshot_tex_[0] : nullptr;
            atw_snapshot_eyes_[0].valid = ok0;
            atw_snapshot_eyes_[1].texture = ok1 ? atw_snapshot_tex_[1] : nullptr;
            atw_snapshot_eyes_[1].valid = ok1;
            has_atw_snapshot_ = true;
        }
    }
}

bool D3D11StereoCompositor::SubmitAndPresent(
    const CompositorEyeSubmit& left_eye,
    const CompositorEyeSubmit& right_eye,
    const HvrQuat* latest_head_orientation) {
    return SubmitAndPresentInternal(left_eye, right_eye, latest_head_orientation, false);
}

bool D3D11StereoCompositor::SubmitAndPresentInternal(
    const CompositorEyeSubmit& left_eye,
    const CompositorEyeSubmit& right_eye,
    const HvrQuat* latest_head_orientation,
    bool is_reproject) {
    if (!initialized_ || !ctx_ || !backbuffer_rtv_) return false;
    if ((presented_frames_.load() % 8) == 0) {
        CheckHotReloadOptics();
    }

    // Instant global hardware hotkey Alt+P cycles: 0 (Off) -> 2 (Desk Portal) -> 1 (Full 3D Passthrough) -> 0 (Off)
    if (output_kind_ != ActiveCompositorOutput::HeadlessOffscreen) {
        bool alt_held = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        bool p_held = (GetAsyncKeyState('P') & 0x8000) != 0;
        bool alt_p = alt_held && p_held;
        if (alt_p && !prev_alt_p_down_) {
            std::lock_guard<std::mutex> lock(optics_mutex_);
            int cur = optics_.passthrough_mode;
            optics_.passthrough_mode = (cur == 0) ? 2 : ((cur == 2) ? 1 : 0);
            HVR_LOG_INFO("Compositor", "Alt+P toggled 3D Passthrough mode -> %d", optics_.passthrough_mode);
        }
        prev_alt_p_down_ = alt_p;
    }

    // Save client D3D11 context state so Unity's pipeline is 100% undisturbed
    ID3D11RenderTargetView* prev_rtvs[4]{};
    ID3D11DepthStencilView* prev_dsv = nullptr;
    ctx_->OMGetRenderTargets(4, prev_rtvs, &prev_dsv);

    D3D11_VIEWPORT prev_vps[4]{};
    UINT prev_vp_count = 4;
    ctx_->RSGetViewports(&prev_vp_count, prev_vps);

    ID3D11VertexShader* prev_vs = nullptr;
    ID3D11PixelShader* prev_ps = nullptr;
    ID3D11GeometryShader* prev_gs = nullptr;
    ID3D11HullShader* prev_hs = nullptr;
    ID3D11DomainShader* prev_ds = nullptr;
    ctx_->VSGetShader(&prev_vs, nullptr, nullptr);
    ctx_->PSGetShader(&prev_ps, nullptr, nullptr);
    ctx_->GSGetShader(&prev_gs, nullptr, nullptr);
    ctx_->HSGetShader(&prev_hs, nullptr, nullptr);
    ctx_->DSGetShader(&prev_ds, nullptr, nullptr);

    ID3D11ShaderResourceView* prev_srvs[2]{};
    ID3D11SamplerState* prev_samp = nullptr;
    ID3D11Buffer* prev_cb = nullptr;
    ctx_->PSGetShaderResources(0, 2, prev_srvs);
    ctx_->PSGetSamplers(0, 1, &prev_samp);
    ctx_->PSGetConstantBuffers(0, 1, &prev_cb);

    ID3D11RasterizerState* prev_rs = nullptr;
    ID3D11BlendState* prev_bs = nullptr;
    FLOAT prev_bf[4]{};
    UINT prev_sm = 0;
    ID3D11DepthStencilState* prev_dss = nullptr;
    UINT prev_stencil = 0;
    ctx_->RSGetState(&prev_rs);
    ctx_->OMGetBlendState(&prev_bs, prev_bf, &prev_sm);
    ctx_->OMGetDepthStencilState(&prev_dss, &prev_stencil);

    D3D11_PRIMITIVE_TOPOLOGY prev_topo = D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST;
    ID3D11InputLayout* prev_il = nullptr;
    ctx_->IAGetPrimitiveTopology(&prev_topo);
    ctx_->IAGetInputLayout(&prev_il);

    // Clear compositor target to pure black
    const float clear_col[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    ctx_->OMSetRenderTargets(1, &backbuffer_rtv_, nullptr);
    ctx_->ClearRenderTargetView(backbuffer_rtv_, clear_col);

    ctx_->IASetInputLayout(nullptr);
    ctx_->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ctx_->RSSetState(rs_none_);
    ctx_->OMSetBlendState(bs_opaque_, nullptr, 0xFFFFFFFFu);
    ctx_->OMSetDepthStencilState(dss_disabled_, 0);
    ctx_->VSSetShader(vs_, nullptr, 0);
    ctx_->GSSetShader(nullptr, nullptr, 0);
    ctx_->HSSetShader(nullptr, nullptr, 0);
    ctx_->DSSetShader(nullptr, nullptr, 0);
    ctx_->PSSetSamplers(0, 1, &sampler_linear_);
    ctx_->PSSetConstantBuffers(0, 1, &cb_params_);

    HvrOpticsProfile opt_snap;
    {
        std::lock_guard<std::mutex> lock(optics_mutex_);
        opt_snap = optics_;
    }

    EyeDiopterCompensation comp_left{}, comp_right{};
    ComputePerEyeDiopterCompensation(opt_snap, comp_left, comp_right);

    const CompositorEyeSubmit* eyes[2] = {
        opt_snap.swap_eyes ? &right_eye : &left_eye,
        opt_snap.swap_eyes ? &left_eye : &right_eye
    };
    const float half_w = static_cast<float>(out_width_) * 0.5f;
    const float full_h = static_cast<float>(out_height_);

    ID3D11Texture2D* resolved_per_logical_eye[2] = {nullptr, nullptr};
    bool any_atw_applied = false;
    float frame_atw_deg = 0.0f;
    const bool use_atw = atw_enabled_.load() && (latest_head_orientation != nullptr);

    for (int eye_idx = 0; eye_idx < 2; ++eye_idx) {
        const auto& eye = *eyes[eye_idx];
        if (!eye.valid || !eye.texture || eye.tex_width == 0 || eye.tex_height == 0) {
            continue;
        }

        ID3D11Texture2D* resolved_tex = nullptr;
        ID3D11ShaderResourceView* srv = PrepareEyeSrv(eye.texture, eye.array_index, eye.array_size, &resolved_tex);
        if (!srv) continue;
        int logical_idx = (&eye == &left_eye) ? 0 : 1;
        resolved_per_logical_eye[logical_idx] = resolved_tex;

        D3D11_VIEWPORT vp{};
        vp.TopLeftX = (eye_idx == 0) ? 0.0f : half_w;
        vp.TopLeftY = 0.0f;
        vp.Width = half_w;
        vp.Height = full_h;
        vp.MinDepth = 0.0f;
        vp.MaxDepth = 1.0f;
        ctx_->RSSetViewports(1, &vp);

        float inv_w = 1.0f / static_cast<float>(eye.tex_width);
        float inv_h = 1.0f / static_cast<float>(eye.tex_height);
        float u0 = static_cast<float>(eye.rect_x) * inv_w;
        float v0 = static_cast<float>(eye.rect_y) * inv_h;
        float uw = (eye.rect_w > 0 ? static_cast<float>(eye.rect_w) : static_cast<float>(eye.tex_width)) * inv_w;
        float vh = (eye.rect_h > 0 ? static_cast<float>(eye.rect_h) : static_cast<float>(eye.tex_height)) * inv_h;

        // Physical panel eye index (0 = physical Left CV10 lens, 1 = physical Right CV10 lens)
        const EyeDiopterCompensation& eye_comp = (eye_idx == 0) ? comp_left : comp_right;

        DistortionConstants dc{};
        dc.uv_rect[0] = u0;
        dc.uv_rect[1] = v0;
        dc.uv_rect[2] = uw;
        dc.uv_rect[3] = vh;
        dc.lens_center[0] = ((eye_idx == 0) ? opt_snap.lens_center_offset_x : -opt_snap.lens_center_offset_x) + eye_comp.prism_center_dx;
        dc.lens_center[1] = opt_snap.lens_center_offset_y + ((eye_idx == 0) ? opt_snap.lens_center_offset_y_diff : -opt_snap.lens_center_offset_y_diff);
        dc.lens_center[2] = opt_snap.distortion_scale * eye_comp.uv_zoom;
        dc.lens_center[3] = opt_snap.distortion_enabled ? 1.0f : 0.0f;
        dc.k_red[0] = opt_snap.k1_red;
        dc.k_red[1] = opt_snap.k2_red;
        dc.k_red[2] = opt_snap.k3_red;
        dc.k_red[3] = opt_snap.vignette_start_radius;
        dc.k_green[0] = opt_snap.k1_green;
        dc.k_green[1] = opt_snap.k2_green;
        dc.k_green[2] = opt_snap.k3_green;
        dc.k_green[3] = opt_snap.vignette_end_radius;
        dc.k_blue[0] = opt_snap.k1_blue;
        dc.k_blue[1] = opt_snap.k2_blue;
        dc.k_blue[2] = opt_snap.k3_blue;
        dc.k_blue[3] = static_cast<float>(eye.array_index);

        int rot_deg = 0;
        if (output_kind_ == ActiveCompositorOutput::DxgiHuaweiHmd) {
            rot_deg = (eye_idx == 0) ? opt_snap.left_eye_rotation_deg : opt_snap.right_eye_rotation_deg;
        }
        rot_deg = ((rot_deg % 360) + 360) % 360;
        float rot_mode = 0.0f;
        if (rot_deg == 90) rot_mode = 1.0f;
        else if (rot_deg == 180) rot_mode = 2.0f;
        else if (rot_deg == 270) rot_mode = 3.0f;
        dc.panel_xform[0] = rot_mode;
        dc.panel_xform[1] = opt_snap.flip_x ? 1.0f : 0.0f;
        dc.panel_xform[2] = opt_snap.flip_y ? 1.0f : 0.0f;
        dc.panel_xform[3] = 1.0f / std::max<float>(1.0f, std::min<float>(half_w, full_h));
        dc.visual_tune[0] = std::clamp(eye_comp.effective_sharpness, 0.0f, 1.0f);
        dc.visual_tune[1] = std::clamp(opt_snap.brightness, 0.65f, 1.65f);
        dc.visual_tune[2] = std::clamp(opt_snap.contrast, 0.75f, 1.40f);
        dc.visual_tune[3] = std::clamp(opt_snap.gamma, 0.70f, 1.35f);

        const bool has_lca = (std::fabs(eye_comp.lca_red_mul - 1.0f) > 1e-5f) ||
                             (std::fabs(eye_comp.lca_blue_mul - 1.0f) > 1e-5f);
        dc.diopter_comp[0] = eye_comp.uv_zoom;
        dc.diopter_comp[1] = eye_comp.lca_red_mul;
        dc.diopter_comp[2] = eye_comp.lca_blue_mul;
        dc.diopter_comp[3] = has_lca ? 1.0f : 0.0f;

        constexpr float kDegToRadLocal = 0.017453292519943295f;
        dc.fov_tan[0] = std::tan(std::clamp(opt_snap.fov_left_deg, 25.0f, 60.0f) * kDegToRadLocal);
        dc.fov_tan[1] = std::tan(std::clamp(opt_snap.fov_right_deg, 25.0f, 60.0f) * kDegToRadLocal);
        dc.fov_tan[2] = std::tan(std::clamp(opt_snap.fov_up_deg, 25.0f, 60.0f) * kDegToRadLocal);
        dc.fov_tan[3] = std::tan(std::clamp(opt_snap.fov_down_deg, 25.0f, 60.0f) * kDegToRadLocal);

        // Par-CG012 cameras are mounted on the forehead bar (not at human eye positions), so dual-eye raw feeds cause double vision.
        // Default passthrough_camera_mode=1 feeds the single rectified left camera identically to BOTH eyes for effortless binocular fusion!
        int phys_cam_eye = 0;
        if (opt_snap.passthrough_camera_mode == 1) {
            phys_cam_eye = 0;
        } else if (opt_snap.passthrough_camera_mode == 2) {
            phys_cam_eye = 1;
        } else {
            phys_cam_eye = opt_snap.swap_eyes ? (1 - eye_idx) : eye_idx;
        }
        const bool pt_active = (opt_snap.passthrough_mode > 0) && (passthrough_srv_ != nullptr) && (passthrough_uploaded_seq_ > 0);
        dc.passthrough_cfg[0] = pt_active ? static_cast<float>(std::clamp(opt_snap.passthrough_mode, 0, 2)) : 0.0f;
        dc.passthrough_cfg[1] = std::clamp(opt_snap.passthrough_opacity, 0.35f, 1.0f);
        dc.passthrough_cfg[2] = passthrough_auto_black_;
        dc.passthrough_cfg[3] = passthrough_auto_gain_;

        // Par-CG012 factory stereo camera outward yaw (+/-21.5 deg = +/-0.3752458 rad) + slight downward brow tilt
        dc.passthrough_pose[0] = (phys_cam_eye == 0) ? 0.3752458f : -0.3752458f;
        dc.passthrough_pose[1] = -0.065f;
        dc.passthrough_pose[2] = head_pitch_rad_.load();
        dc.passthrough_pose[3] = head_roll_rad_.load();

        // Factory vrglass-handler.xml intrinsics for Cam0 (Left) and Cam1 (Right)
        dc.passthrough_intr[0] = (phys_cam_eye == 0) ? 235.71f : 234.23f;
        dc.passthrough_intr[1] = (phys_cam_eye == 0) ? 319.56f : 320.03f;
        dc.passthrough_intr[2] = (phys_cam_eye == 0) ? 246.05f : 242.22f;
        dc.passthrough_intr[3] = (opt_snap.passthrough_tint > 0) ? 1.0f : 0.0f;

        // 3DoF Late-Latching / Async Timewarp delta rotation matrix R(q_render^-1 * q_latest)
        float eye_atw_deg = 0.0f;
        if (use_atw && eye.has_render_orientation) {
            if (ComputeAtwMatrix(eye.render_orientation, *latest_head_orientation, dc.atw_row0, dc.atw_row1, dc.atw_row2, eye_atw_deg)) {
                any_atw_applied = true;
                frame_atw_deg = std::max(frame_atw_deg, eye_atw_deg);
            }
        } else {
            dc.atw_row0[0] = 1.0f; dc.atw_row1[1] = 1.0f; dc.atw_row2[2] = 1.0f;
            dc.atw_row0[3] = 0.0f;
        }

        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (SUCCEEDED(ctx_->Map(cb_params_, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
            std::memcpy(mapped.pData, &dc, sizeof(dc));
            ctx_->Unmap(cb_params_, 0);
        }

        ctx_->PSSetShader((eye.array_size > 1) ? ps_tex2d_array_ : ps_tex2d_, nullptr, 0);
        ID3D11ShaderResourceView* srvs[2] = {srv, passthrough_srv_};
        ctx_->PSSetShaderResources(0, 2, srvs);
        ctx_->Draw(3, 0);
    }

    // Unbind SRVs so Unity can immediately render into the swapchain texture next frame without D3D11 hazard warnings
    ID3D11ShaderResourceView* null_srvs[2] = {nullptr, nullptr};
    ctx_->PSSetShaderResources(0, 2, null_srvs);

    // Cache non-MSAA GPU snapshot for missed-frame / empty-layer Async Timewarp reprojection (~0.04ms CopyResource)
    if (!is_reproject && (resolved_per_logical_eye[0] || resolved_per_logical_eye[1])) {
        UpdateAtwSnapshot(left_eye, resolved_per_logical_eye[0], right_eye, resolved_per_logical_eye[1]);
    }

    if (is_reproject) {
        atw_reprojected_frames_.fetch_add(1, std::memory_order_relaxed);
    } else if (any_atw_applied) {
        atw_late_latched_frames_.fetch_add(1, std::memory_order_relaxed);
    }
    if (any_atw_applied) {
        atw_last_delta_deg_.store(frame_atw_deg, std::memory_order_relaxed);
        float prev_avg = atw_avg_delta_deg_.load(std::memory_order_relaxed);
        atw_avg_delta_deg_.store(prev_avg * 0.90f + frame_atw_deg * 0.10f, std::memory_order_relaxed);
    }

    if (swapchain_) {
        // SyncInterval=1 on real HMD locks cleanly to 90Hz VBlank; SyncInterval=0 on desktop preview prevents throttling to 60Hz desktop monitor
        UINT sync = (output_kind_ == ActiveCompositorOutput::DxgiHuaweiHmd) ? 1u : 0u;
        swapchain_->Present(sync, 0);

        if (output_kind_ == ActiveCompositorOutput::DxgiHuaweiHmd) {
            DXGI_FRAME_STATISTICS fstats{};
            if (SUCCEEDED(swapchain_->GetFrameStatistics(&fstats)) && fstats.SyncQPCTime.QuadPart > 0) {
                last_hw_vblank_ns_.store(QpcTicksToNs(fstats.SyncQPCTime.QuadPart));
            }
        }
    }

    int64_t now_qpc_ns = GetMonotonicTimeNs();
    if (last_present_qpc_ns_ > 0 && now_qpc_ns > last_present_qpc_ns_) {
        float dt_s = static_cast<float>(static_cast<double>(now_qpc_ns - last_present_qpc_ns_) * 1e-9);
        if (dt_s > 0.001f && dt_s < 0.5f) {
            float inst_fps = 1.0f / dt_s;
            float prev_fps = measured_fps_.load();
            measured_fps_.store(prev_fps * 0.88f + inst_fps * 0.12f);
        }
    }
    last_present_qpc_ns_ = now_qpc_ns;

    uint64_t frame_num = presented_frames_.fetch_add(1) + 1;
    if (frame_num == 1 || frame_num == 90 || (frame_num % 450) == 0) {
        HVR_LOG_INFO("Compositor", "Presented stereo frame #%llu (L=%ux%u[%u] R=%ux%u[%u] -> %ux%u @ %.1f FPS)",
                     static_cast<unsigned long long>(frame_num),
                     left_eye.tex_width, left_eye.tex_height, left_eye.array_index,
                     right_eye.tex_width, right_eye.tex_height, right_eye.array_index,
                     out_width_, out_height_, measured_fps_.load());
    }

    // Restore client D3D11 state
    ctx_->OMSetRenderTargets(4, prev_rtvs, prev_dsv);
    for (int i = 0; i < 4; ++i) SafeRelease(prev_rtvs[i]);
    SafeRelease(prev_dsv);
    if (prev_vp_count > 0) ctx_->RSSetViewports(prev_vp_count, prev_vps);
    ctx_->VSSetShader(prev_vs, nullptr, 0);
    ctx_->PSSetShader(prev_ps, nullptr, 0);
    ctx_->GSSetShader(prev_gs, nullptr, 0);
    ctx_->HSSetShader(prev_hs, nullptr, 0);
    ctx_->DSSetShader(prev_ds, nullptr, 0);
    ctx_->PSSetShaderResources(0, 2, prev_srvs);
    ctx_->PSSetSamplers(0, 1, &prev_samp);
    ctx_->PSSetConstantBuffers(0, 1, &prev_cb);
    ctx_->RSSetState(prev_rs);
    ctx_->OMSetBlendState(prev_bs, prev_bf, prev_sm);
    ctx_->OMSetDepthStencilState(prev_dss, prev_stencil);
    ctx_->IASetPrimitiveTopology(prev_topo);
    ctx_->IASetInputLayout(prev_il);

    SafeRelease(prev_vs);
    SafeRelease(prev_ps);
    SafeRelease(prev_gs);
    SafeRelease(prev_hs);
    SafeRelease(prev_ds);
    SafeRelease(prev_srvs[0]);
    SafeRelease(prev_srvs[1]);
    SafeRelease(prev_samp);
    SafeRelease(prev_cb);
    SafeRelease(prev_rs);
    SafeRelease(prev_bs);
    SafeRelease(prev_dss);
    SafeRelease(prev_il);
    return true;
}

int64_t D3D11StereoCompositor::WaitNextFrame(int64_t& out_predicted_period_ns) {
    float refresh_hz = 90.0f;
    float photon_sec = 0.011111f;
    {
        std::lock_guard<std::mutex> lock(optics_mutex_);
        refresh_hz = optics_.refresh_rate_hz;
        photon_sec = optics_.seconds_from_vsync_to_photons;
    }

    float hz = std::clamp(refresh_hz, 30.0f, 165.0f);
    int64_t period_ns = static_cast<int64_t>(1000000000.0 / static_cast<double>(hz));
    out_predicted_period_ns = period_ns;

    // Drain DXGI 1-frame waitable object first so GPU queue depth NEVER exceeds 1 frame
    if (frame_latency_waitable_ && output_kind_ == ActiveCompositorOutput::DxgiHuaweiHmd) {
        WaitForSingleObject(frame_latency_waitable_, 13);
    }

    int64_t now = GetMonotonicTimeNs();
    int64_t hw_vblank = last_hw_vblank_ns_.load();

    if (hw_vblank > 0 && output_kind_ == ActiveCompositorOutput::DxgiHuaweiHmd &&
        now >= hw_vblank && (now - hw_vblank) < period_ns * 6) {
        // Phase-lock to HWV0003 DisplayPort VBlank while leaving Unity a full ~8.5ms frame budget
        // (avoids half-VSync 45fps drops during 2240x2240 4x MSAA + 60fps WebView2 uploads)
        constexpr int64_t kRunningStartLeadNs = 8500000LL;
        int64_t next_vblank = hw_vblank + period_ns;
        while (next_vblank <= now + 600000LL) {
            next_vblank += period_ns;
        }
        int64_t target_wakeup = next_vblank - kRunningStartLeadNs;
        if (target_wakeup > now) {
            int64_t remain_ns = target_wakeup - now;
            if (remain_ns > 1800000LL) {
                Sleep(static_cast<DWORD>((remain_ns - 1300000LL) / 1000000LL));
            }
            while (GetMonotonicTimeNs() < target_wakeup) {
                YieldProcessor();
            }
        }
        next_frame_time_ns_ = next_vblank;
        int64_t photon_offset_ns = static_cast<int64_t>(photon_sec * 1e9);
        return next_vblank + photon_offset_ns;
    }

    if (next_frame_time_ns_ <= 0 || now > next_frame_time_ns_ + period_ns * 2) {
        next_frame_time_ns_ = now;
    }

    int64_t target = next_frame_time_ns_;
    next_frame_time_ns_ += period_ns;

    // Sleep coarse (1ms precision via timeBeginPeriod), spin fine for sub-microsecond 90Hz pacing
    int64_t remain_ns = target - now;
    if (remain_ns > 1800000LL) {
        Sleep(static_cast<DWORD>((remain_ns - 1300000LL) / 1000000LL));
    }
    while (GetMonotonicTimeNs() < target) {
        YieldProcessor();
    }

    int64_t photon_offset_ns = static_cast<int64_t>(photon_sec * 1e9);
    return GetMonotonicTimeNs() + photon_offset_ns;
}

void D3D11StereoCompositor::CheckHotReloadOptics() {
    if (optics_config_path_.empty()) return;
    uint64_t mt = GetEffectiveConfigStamp(optics_config_path_);
    if (mt != 0 && mt != last_optics_mtime_) {
        HvrOpticsProfile reloaded;
        {
            std::lock_guard<std::mutex> lock(optics_mutex_);
            reloaded = optics_;
        }
        if (LoadEffectiveOpticsProfile(optics_config_path_, reloaded)) {
            last_optics_mtime_ = mt;
            std::lock_guard<std::mutex> lock(optics_mutex_);
            optics_.ipd_meters = std::clamp(reloaded.ipd_meters, 0.052f, 0.076f);
            optics_.fov_left_deg = std::clamp(reloaded.fov_left_deg, 30.0f, 60.0f);
            optics_.fov_right_deg = std::clamp(reloaded.fov_right_deg, 30.0f, 60.0f);
            optics_.fov_up_deg = std::clamp(reloaded.fov_up_deg, 30.0f, 60.0f);
            optics_.fov_down_deg = std::clamp(reloaded.fov_down_deg, 30.0f, 60.0f);
            optics_.standing_eye_height_meters = std::clamp(reloaded.standing_eye_height_meters, 0.7f, 2.0f);
            optics_.distortion_enabled = reloaded.distortion_enabled;
            optics_.swap_eyes = reloaded.swap_eyes;
            optics_.left_eye_rotation_deg = reloaded.left_eye_rotation_deg;
            optics_.right_eye_rotation_deg = reloaded.right_eye_rotation_deg;
            optics_.flip_x = reloaded.flip_x;
            optics_.flip_y = reloaded.flip_y;
            optics_.lens_center_offset_x = reloaded.lens_center_offset_x;
            optics_.lens_center_offset_y = reloaded.lens_center_offset_y;
            optics_.lens_center_offset_y_diff = std::clamp(reloaded.lens_center_offset_y_diff, -0.08f, 0.08f);
            optics_.distortion_scale = reloaded.distortion_scale;
            optics_.k1_red = reloaded.k1_red;
            optics_.k2_red = reloaded.k2_red;
            optics_.k3_red = reloaded.k3_red;
            optics_.k1_green = reloaded.k1_green;
            optics_.k2_green = reloaded.k2_green;
            optics_.k3_green = reloaded.k3_green;
            optics_.k1_blue = reloaded.k1_blue;
            optics_.k2_blue = reloaded.k2_blue;
            optics_.k3_blue = reloaded.k3_blue;
            optics_.vignette_start_radius = reloaded.vignette_start_radius;
            optics_.vignette_end_radius = reloaded.vignette_end_radius;
            optics_.sharpness = reloaded.sharpness;
            optics_.brightness = reloaded.brightness;
            optics_.contrast = reloaded.contrast;
            optics_.gamma = reloaded.gamma;
            optics_.passthrough_mode = std::clamp(reloaded.passthrough_mode, 0, 2);
            optics_.passthrough_camera_mode = std::clamp(reloaded.passthrough_camera_mode, 0, 2);
            optics_.passthrough_opacity = std::clamp(reloaded.passthrough_opacity, 0.35f, 1.0f);
            optics_.passthrough_tint = std::clamp(reloaded.passthrough_tint, 0, 1);
            optics_.left_diopter_deg = std::clamp(reloaded.left_diopter_deg, 0.0f, 700.0f);
            optics_.right_diopter_deg = std::clamp(reloaded.right_diopter_deg, 0.0f, 700.0f);
            optics_.auto_diopter_balance = reloaded.auto_diopter_balance;
            optics_.left_eye_scale_trim = std::clamp(reloaded.left_eye_scale_trim, -0.06f, 0.06f);
            optics_.right_eye_scale_trim = std::clamp(reloaded.right_eye_scale_trim, -0.06f, 0.06f);
            optics_.reclined_mode = reloaded.reclined_mode;
            optics_reloaded_.store(true);
            HVR_LOG_INFO("Compositor", "Hot-reloaded optics: IPD=%.1fmm diopter=(L%.0f/R%.0f auto=%d) bright=%.2f sharp=%.2f dist=%d pt=%d reclined=%d",
                         optics_.ipd_meters * 1000.0f, optics_.left_diopter_deg, optics_.right_diopter_deg,
                         optics_.auto_diopter_balance ? 1 : 0, optics_.brightness, optics_.sharpness,
                         optics_.distortion_enabled ? 1 : 0, optics_.passthrough_mode,
                         optics_.reclined_mode ? 1 : 0);
        }
    }
}

} // namespace hvr
