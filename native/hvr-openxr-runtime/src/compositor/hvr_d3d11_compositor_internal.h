#pragma once

#include "hvr_d3d11_compositor.h"

namespace hvr {

struct alignas(16) DistortionConstants {
    float uv_rect[4];          // x=u0, y=v0, z=uSize, w=vSize
    float lens_center[4];      // x=cx, y=cy, z=scale, w=distortionEnabled (0 or 1)
    float k_red[4];            // k1, k2, k3, vignetteStart
    float k_green[4];          // k1, k2, k3, vignetteEnd
    float k_blue[4];           // k1, k2, k3, sliceIndex
    float panel_xform[4];      // x=rotMode (0=0, 1=90CW, 2=180, 3=270/90CCW), y=flipX, z=flipY, w=outInv
    float visual_tune[4];      // x=sharpness, y=brightness, z=contrast, w=gamma
    float passthrough_cfg[4];  // x=mode (0=off, 1=full, 2=desk_portal), y=opacity, z=auto_black, w=auto_gain
    float passthrough_pose[4]; // x=cam_yaw_rad (+0.37525 L / -0.37525 R), y=cam_pitch_rad, z=head_pitch_rad, w=head_roll_rad
    float passthrough_intr[4]; // x=fx, y=cx, z=cy, w=tint_mode (0=mono, 1=cyan_ar)
    float diopter_comp[4];     // x=uv_zoom (>=1 shrinks high-myopia eye), y=lca_red_mul, z=lca_blue_mul, w=has_lca
    float fov_tan[4];          // x=tan(fov_left), y=tan(fov_right), z=tan(fov_up), w=tan(fov_down)
    float atw_row0[4];         // xyz=row0 of R(q_render^-1 * q_latest), w=atw_active (0 or 1)
    float atw_row1[4];         // xyz=row1 of R(q_render^-1 * q_latest), w=0
    float atw_row2[4];         // xyz=row2 of R(q_render^-1 * q_latest), w=0
};

inline DXGI_FORMAT ToSrvReadableFormat(DXGI_FORMAT fmt) {
    switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        default: return fmt;
    }
}

template <typename T>
void SafeRelease(T*& ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

} // namespace hvr
