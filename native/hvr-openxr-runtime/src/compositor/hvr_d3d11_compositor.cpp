#include "hvr_d3d11_compositor.h"
#include "hvr_display_discovery.h"
#include "../core/hvr_logger.h"

#include <avrt.h>
#include <d3dcompiler.h>
#include <mmsystem.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstring>

namespace hvr {

namespace {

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

const char* kDistortionVsHlsl = R"(
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

VSOut main(uint vid : SV_VertexID) {
    VSOut o;
    float2 pos = float2((vid == 2) ? 3.0 : -1.0, (vid == 1) ? -3.0 : 1.0);
    o.pos = float4(pos, 0.0, 1.0);
    o.uv  = float2(pos.x * 0.5 + 0.5, 0.5 - pos.y * 0.5);
    return o;
}
)";

const char* kDistortionPsCommon = R"(
cbuffer DistortionCB : register(b0) {
    float4 uv_rect;
    float4 lens_center;
    float4 k_red;
    float4 k_green;
    float4 k_blue;
    float4 panel_xform;
    float4 visual_tune;
    float4 passthrough_cfg;
    float4 passthrough_pose;
    float4 passthrough_intr;
    float4 diopter_comp;
    float4 fov_tan;
    float4 atw_row0;
    float4 atw_row1;
    float4 atw_row2;
};

Texture2D<float> passthroughTex : register(t1);
SamplerState linearSamp : register(s0);

struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

float2 MapPanelToEyeUv(float2 uv) {
    float mode = panel_xform.x;
    float2 outUv = uv;
    if (mode > 0.5 && mode < 1.5) {
        // 90 deg CW pre-rotation (Right LCD mounted -90 CCW: physical TOP at screen u=1, LEFT at screen v=0)
        outUv = float2(uv.y, 1.0 - uv.x);
    } else if (mode >= 1.5 && mode < 2.5) {
        // 180 deg
        outUv = float2(1.0 - uv.x, 1.0 - uv.y);
    } else if (mode >= 2.5) {
        // 270 deg / -90 CCW pre-rotation (Left LCD mounted +90 CW: physical TOP at screen u=0, LEFT at screen v=1)
        outUv = float2(1.0 - uv.y, uv.x);
    }
    if (panel_xform.y > 0.5) outUv.x = 1.0 - outUv.x;
    if (panel_xform.z > 0.5) outUv.y = 1.0 - outUv.y;
    return outUv;
}

float2 MapDirectDiopterUv(float2 eyeUv, float radialMul) {
    float2 centerUv = float2(0.5 + lens_center.x * 0.5, 0.5 + lens_center.y * 0.5);
    return float2(0.5, 0.5) + (eyeUv - centerUv) * (diopter_comp.x * radialMul);
}

float2 DistortUv(float2 p, float3 k, float scale) {
    float r2 = dot(p, p);
    float r4 = r2 * r2;
    float r6 = r4 * r2;
    float factor = (1.0 + k.x * r2 + k.y * r4 + k.z * r6) * scale;
    return p * factor * 0.5 + 0.5;
}

// 3DoF Late-Latching / Async Timewarp reprojection:
// Maps current undistorted eye ray back into the rendered eye texture using R(q_render^-1 * q_latest).
float2 ApplyAtwReprojectUv(float2 undistUv, out bool inBounds) {
    inBounds = true;
    if (atw_row0.w < 0.5) return undistUv;
    float tanX = lerp(-fov_tan.x, fov_tan.y, undistUv.x);
    float tanY = lerp( fov_tan.z, -fov_tan.w, undistUv.y);
    float3 rayNow = float3(tanX, tanY, -1.0);
    float3 rayOld = float3(
        dot(atw_row0.xyz, rayNow),
        dot(atw_row1.xyz, rayNow),
        dot(atw_row2.xyz, rayNow));
    if (rayOld.z >= -1e-4) {
        inBounds = false;
        return float2(-1.0, -1.0);
    }
    float invNegZ = -1.0 / rayOld.z;
    float rx = rayOld.x * invNegZ;
    float ry = rayOld.y * invNegZ;
    float uOld = (rx + fov_tan.x) / max(fov_tan.x + fov_tan.y, 1e-4);
    float vOld = (fov_tan.z - ry) / max(fov_tan.z + fov_tan.w, 1e-4);
    if (uOld < 0.0 || uOld > 1.0 || vOld < 0.0 || vOld > 1.0) {
        inBounds = false;
    }
    return float2(uOld, vOld);
}

float3 LinearToSrgb(float3 c) {
    c = max(c, 0.0);
    return lerp(12.92 * c, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
}

float3 SrgbToLinear(float3 c) {
    c = saturate(c);
    return lerp(c / 12.92, pow((c + 0.055) / 1.055, 2.4), step(0.04045, c));
}

float3 ApplyCas5TapSrgb(float3 c, float3 n, float3 s, float3 w, float3 e, float sharpness) {
    if (sharpness <= 0.001) return c;
    float3 mn = min(c, min(min(n, s), min(w, e)));
    float3 mx = max(c, max(max(n, s), max(w, e)));
    float3 amp = saturate(min(mn, 1.0 - mx) / max(mx, 1e-4));
    amp = sqrt(amp);
    // Calibrated halo-free peak (-0.175 max) eliminates double-edge ringing on high-contrast VR edges & subtitles
    float3 weight = -amp * lerp(0.0, 0.175, saturate(sharpness));
    return saturate((c + (n + s + w + e) * weight) / (1.0 + 4.0 * weight));
}

float3 CompositePassthroughSrgb(float3 vrSrgb, float2 undistEyeUv) {
    if (passthrough_cfg.x < 0.5) return vrSrgb;

    // Reconstruct exact 3D view ray in OpenXR Head frame (+X right, +Y up, -Z forward) using active CV10 tan(FOV)
    float tanX = lerp(-fov_tan.x, fov_tan.y, undistEyeUv.x);
    float tanY = lerp( fov_tan.z, -fov_tan.w, undistEyeUv.y);
    float3 rayHead = normalize(float3(tanX, tanY, -1.0));

    float maskAlpha = passthrough_cfg.y;
    float rimGlow = 0.0;

    if (passthrough_cfg.x >= 1.5) {
        // Mode 2: Desk Portal (auto-reveals 3D stereo physical keyboard, mouse & hands when glancing down at desk)
        float headPitchDeg = degrees(passthrough_pose.z);
        float lookDownGate = smoothstep(-5.5, -15.5, headPitchDeg);
        if (lookDownGate <= 0.002) return vrSrgb;

        float cr = cos(passthrough_pose.w);
        float sr = sin(passthrough_pose.w);
        float3 rUnrolled = float3(rayHead.x * cr + rayHead.y * sr, -rayHead.x * sr + rayHead.y * cr, rayHead.z);
        float cp = cos(passthrough_pose.z);
        float sp = sin(passthrough_pose.z);
        float3 rayWorld = float3(rUnrolled.x, rUnrolled.y * cp - rUnrolled.z * sp, rUnrolled.y * sp + rUnrolled.z * cp);

        float worldPitchDeg = degrees(asin(clamp(rayWorld.y, -0.99, 0.99)));
        float worldYawDeg   = degrees(atan2(rayWorld.x, max(-rayWorld.z, 1e-4)));

        // Rounded superellipse portal centered at -34 deg below horizon, +/-31 deg wide, +/-21 deg tall
        float2 q = abs(float2(worldYawDeg / 31.0, (worldPitchDeg + 34.0) / 21.0));
        float dist = pow(q.x * q.x * q.x + q.y * q.y * q.y, 0.3333333);
        float portalMask = (1.0 - smoothstep(0.83, 1.03, dist)) * lookDownGate;
        rimGlow = smoothstep(1.05, 0.95, dist) * smoothstep(0.83, 0.95, dist) * lookDownGate;
        maskAlpha = portalMask * max(passthrough_cfg.y, 0.95);
        if (maskAlpha <= 0.002 && rimGlow <= 0.002) return vrSrgb;
    }

    // Rotate rayHead into Par-CG012 Left (+21.5 deg toe-out) or Right (-21.5 deg toe-out) fisheye camera frame
    float cyaw = cos(passthrough_pose.x);
    float syaw = sin(passthrough_pose.x);
    float3 Xc = float3(cyaw, 0.0, -syaw);
    float3 Zc = float3(syaw, 0.0,  cyaw);
    float3 rCam0 = float3(dot(rayHead, Xc), rayHead.y, dot(rayHead, Zc));

    float cpitch = cos(passthrough_pose.y);
    float spitch = sin(passthrough_pose.y);
    float3 rCam = float3(rCam0.x, rCam0.y * cpitch - rCam0.z * spitch, rCam0.y * spitch + rCam0.z * cpitch);
    if (rCam.z >= -0.03) return vrSrgb + rimGlow * float3(0.14, 0.82, 0.95) * 0.42;

    // Equidistant fisheye projection using factory vrglass-handler.xml intrinsics (640x480 per eye inside 1280x480)
    float rxy = length(rCam.xy);
    float theta = atan2(rxy, -rCam.z);
    float2 dir2 = (rxy > 1e-5) ? (rCam.xy / rxy) : float2(0.0, 0.0);
    float uPx = passthrough_intr.y + passthrough_intr.x * dir2.x * theta;
    float vPx = passthrough_intr.z - passthrough_intr.x * dir2.y * theta;

    float edgeU = smoothstep(1.0, 18.0, uPx) * (1.0 - smoothstep(622.0, 639.0, uPx));
    float edgeV = smoothstep(1.0, 18.0, vPx) * (1.0 - smoothstep(462.0, 479.0, vPx));
    float sensorFeather = edgeU * edgeV;
    if (sensorFeather <= 0.002) return vrSrgb + rimGlow * float3(0.14, 0.82, 0.95) * 0.42;

    float halfOffset = (passthrough_pose.x > 0.0) ? 0.0 : 640.0;
    float2 camUv = float2((halfOffset + clamp(uPx, 1.0, 639.0)) * (1.0 / 1280.0),
                          clamp(vPx, 1.0, 479.0) * (1.0 / 480.0));
    const float2 camStep = float2(1.0 / 1280.0, 1.0 / 480.0);

    float lc = saturate((passthroughTex.SampleLevel(linearSamp, camUv, 0) - passthrough_cfg.z) * passthrough_cfg.w);
    float ln = saturate((passthroughTex.SampleLevel(linearSamp, camUv + float2(0.0, -camStep.y), 0) - passthrough_cfg.z) * passthrough_cfg.w);
    float ls = saturate((passthroughTex.SampleLevel(linearSamp, camUv + float2(0.0,  camStep.y), 0) - passthrough_cfg.z) * passthrough_cfg.w);
    float lw = saturate((passthroughTex.SampleLevel(linearSamp, camUv + float2(-camStep.x, 0.0), 0) - passthrough_cfg.z) * passthrough_cfg.w);
    float le = saturate((passthroughTex.SampleLevel(linearSamp, camUv + float2( camStep.x, 0.0), 0) - passthrough_cfg.z) * passthrough_cfg.w);

    float3 sharpMono = ApplyCas5TapSrgb(lc.xxx, ln.xxx, ls.xxx, lw.xxx, le.xxx, 0.68);
    float edgeMag = saturate((abs(le - lw) + abs(ls - ln)) * 1.45);

    float3 camCol = sharpMono * float3(0.99, 1.0, 1.01);
    if (passthrough_intr.w > 0.5) {
        // Cyan AR Night-Vision contour enhancement mode for dim cinema rooms
        camCol = sharpMono * float3(0.76, 0.96, 1.02) + edgeMag * float3(0.18, 0.88, 0.96) * 0.45;
    }

    float finalAlpha = saturate(maskAlpha * sensorFeather);
    return saturate(lerp(vrSrgb, saturate(camCol), finalAlpha) + rimGlow * float3(0.16, 0.86, 0.98) * 0.42);
}

float3 ApplyVisualGradeSrgb(float3 srgbCol, float vig, float2 posXy) {
    float3 c = pow(max(srgbCol, 1e-5), max(visual_tune.w, 0.5));
    c = (c - 0.5) * visual_tune.z + 0.5;
    c *= visual_tune.y;
    c = saturate(c) * vig;
    // Sub-bit Interleaved Gradient Noise (IGN) dithering eliminates 8-bit dark banding on 1058 PPI Fast LCD
    float ign = frac(52.9829189 * frac(dot(posXy, float2(0.06711056, 0.00583715)))) - 0.5;
    return saturate(c + ign * (1.0 / 255.0));
}
)";

const char* kDistortionPsTex2D = R"(
Texture2D eyeTex : register(t0);

// Tight Nyquist-matched 4-tap RGSS (0.26/0.09 physical pixel footprint) on hoisted per-channel UVs.
// Preserves full 8K detail & chromatic aberration correction with 60->12 center fetches & 60->3 DistortUv ALU!
float3 SampleRgssRgb2D(float2 baseR, float2 baseG, float2 baseB, float2 stepUv, float2 uvMin, float2 uvMax) {
    float2 o1 = float2( 0.26,  0.09) * stepUv;
    float2 o2 = float2(-0.26, -0.09) * stepUv;
    float2 o3 = float2(-0.09,  0.26) * stepUv;
    float2 o4 = float2( 0.09, -0.26) * stepUv;

    float3 acc = float3(0.0, 0.0, 0.0);
    acc.r += eyeTex.SampleLevel(linearSamp, clamp(baseR + o1, uvMin, uvMax), 0).r;
    acc.g += eyeTex.SampleLevel(linearSamp, clamp(baseG + o1, uvMin, uvMax), 0).g;
    acc.b += eyeTex.SampleLevel(linearSamp, clamp(baseB + o1, uvMin, uvMax), 0).b;

    acc.r += eyeTex.SampleLevel(linearSamp, clamp(baseR + o2, uvMin, uvMax), 0).r;
    acc.g += eyeTex.SampleLevel(linearSamp, clamp(baseG + o2, uvMin, uvMax), 0).g;
    acc.b += eyeTex.SampleLevel(linearSamp, clamp(baseB + o2, uvMin, uvMax), 0).b;

    acc.r += eyeTex.SampleLevel(linearSamp, clamp(baseR + o3, uvMin, uvMax), 0).r;
    acc.g += eyeTex.SampleLevel(linearSamp, clamp(baseG + o3, uvMin, uvMax), 0).g;
    acc.b += eyeTex.SampleLevel(linearSamp, clamp(baseB + o3, uvMin, uvMax), 0).b;

    acc.r += eyeTex.SampleLevel(linearSamp, clamp(baseR + o4, uvMin, uvMax), 0).r;
    acc.g += eyeTex.SampleLevel(linearSamp, clamp(baseG + o4, uvMin, uvMax), 0).g;
    acc.b += eyeTex.SampleLevel(linearSamp, clamp(baseB + o4, uvMin, uvMax), 0).b;
    return acc * 0.25;
}

float3 SampleRgssMono2D(float2 baseUv, float2 stepUv, float2 uvMin, float2 uvMax) {
    float2 o1 = float2( 0.26,  0.09) * stepUv;
    float2 o2 = float2(-0.26, -0.09) * stepUv;
    float2 o3 = float2(-0.09,  0.26) * stepUv;
    float2 o4 = float2( 0.09, -0.26) * stepUv;

    float3 acc = eyeTex.SampleLevel(linearSamp, clamp(baseUv + o1, uvMin, uvMax), 0).rgb;
    acc += eyeTex.SampleLevel(linearSamp, clamp(baseUv + o2, uvMin, uvMax), 0).rgb;
    acc += eyeTex.SampleLevel(linearSamp, clamp(baseUv + o3, uvMin, uvMax), 0).rgb;
    acc += eyeTex.SampleLevel(linearSamp, clamp(baseUv + o4, uvMin, uvMax), 0).rgb;
    return acc * 0.25;
}

float3 ApplyFastCas2D(float3 centerSrgb, float2 baseG, float2 outStep, float2 uvMin, float2 uvMax) {
    if (visual_tune.x <= 0.001) return centerSrgb;
    float3 n = LinearToSrgb(eyeTex.SampleLevel(linearSamp, clamp(baseG + float2(0.0, -outStep.y), uvMin, uvMax), 0).rgb);
    float3 s = LinearToSrgb(eyeTex.SampleLevel(linearSamp, clamp(baseG + float2(0.0,  outStep.y), uvMin, uvMax), 0).rgb);
    float3 w = LinearToSrgb(eyeTex.SampleLevel(linearSamp, clamp(baseG + float2(-outStep.x, 0.0), uvMin, uvMax), 0).rgb);
    float3 e = LinearToSrgb(eyeTex.SampleLevel(linearSamp, clamp(baseG + float2( outStep.x, 0.0), uvMin, uvMax), 0).rgb);
    return ApplyCas5TapSrgb(centerSrgb, n, s, w, e, visual_tune.x);
}

float4 main(PSIn i) : SV_TARGET {
    float2 eyeUv = MapPanelToEyeUv(i.uv);
    float2 p = (eyeUv * 2.0 - 1.0) - lens_center.xy;
    float r = length(p);
    float vig = 1.0 - smoothstep(k_red.w, k_green.w, r);

    uint tw = 1600, th = 1600;
    eyeTex.GetDimensions(tw, th);
    float2 texel = float2(1.0 / max(tw, 1u), 1.0 / max(th, 1u));
    // Calibrate RGSS box footprint & CAS neighbor spacing to PHYSICAL destination eye pixel size
    float outInv = (panel_xform.w > 1e-5) ? panel_xform.w : (1.0 / 1600.0);
    float2 outStep = max(texel, float2(outInv, outInv) * uv_rect.zw);
    float2 uvMin = uv_rect.xy;
    float2 uvMax = uv_rect.xy + uv_rect.zw;

    if (lens_center.w < 0.5) {
        float2 zoomedG = MapDirectDiopterUv(eyeUv, 1.0);
        if (zoomedG.x < 0.0 || zoomedG.x > 1.0 || zoomedG.y < 0.0 || zoomedG.y > 1.0) {
            float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), eyeUv);
            return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
        }
        bool atwOk = true;
        float2 atwG = ApplyAtwReprojectUv(zoomedG, atwOk);
        if (!atwOk) {
            float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), zoomedG);
            return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
        }
        float2 atwDelta = atwG - zoomedG;
        float2 baseG = uv_rect.xy + saturate(atwG) * uv_rect.zw;
        float3 cLin;
        if (diopter_comp.w < 0.5) {
            cLin = SampleRgssMono2D(baseG, outStep, uvMin, uvMax);
        } else {
            float2 baseR = uv_rect.xy + saturate(MapDirectDiopterUv(eyeUv, diopter_comp.y) + atwDelta) * uv_rect.zw;
            float2 baseB = uv_rect.xy + saturate(MapDirectDiopterUv(eyeUv, diopter_comp.z) + atwDelta) * uv_rect.zw;
            cLin = SampleRgssRgb2D(baseR, baseG, baseB, outStep, uvMin, uvMax);
        }
        float3 sharp = ApplyFastCas2D(LinearToSrgb(cLin), baseG, outStep, uvMin, uvMax);
        sharp = CompositePassthroughSrgb(sharp, zoomedG);
        return float4(SrgbToLinear(ApplyVisualGradeSrgb(sharp, vig, i.pos.xy)), 1.0);
    }

    float2 uvG = DistortUv(p, k_green.xyz, lens_center.z);
    if (uvG.x < 0.0 || uvG.x > 1.0 || uvG.y < 0.0 || uvG.y > 1.0) {
        return float4(0.0, 0.0, 0.0, 1.0);
    }

    bool atwOkD = true;
    float2 atwUvG = ApplyAtwReprojectUv(uvG, atwOkD);
    if (!atwOkD) {
        float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), uvG);
        return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
    }
    float2 atwDeltaD = atwUvG - uvG;
    float2 uvR = DistortUv(p, k_red.xyz, lens_center.z * diopter_comp.y) + atwDeltaD;
    float2 uvB = DistortUv(p, k_blue.xyz, lens_center.z * diopter_comp.z) + atwDeltaD;
    float2 baseR = uv_rect.xy + saturate(uvR) * uv_rect.zw;
    float2 baseG = uv_rect.xy + saturate(atwUvG) * uv_rect.zw;
    float2 baseB = uv_rect.xy + saturate(uvB) * uv_rect.zw;

    float3 cLin = SampleRgssRgb2D(baseR, baseG, baseB, outStep, uvMin, uvMax);
    float3 sharp = ApplyFastCas2D(LinearToSrgb(cLin), baseG, outStep, uvMin, uvMax);
    sharp = CompositePassthroughSrgb(sharp, uvG);
    return float4(SrgbToLinear(ApplyVisualGradeSrgb(sharp, vig, i.pos.xy)), 1.0);
}
)";

const char* kDistortionPsTex2DArray = R"(
Texture2DArray eyeTexArr : register(t0);

float3 SampleRgssRgbArr(float2 baseR, float2 baseG, float2 baseB, float2 stepUv, float2 uvMin, float2 uvMax, float slice) {
    float2 o1 = float2( 0.26,  0.09) * stepUv;
    float2 o2 = float2(-0.26, -0.09) * stepUv;
    float2 o3 = float2(-0.09,  0.26) * stepUv;
    float2 o4 = float2( 0.09, -0.26) * stepUv;

    float3 acc = float3(0.0, 0.0, 0.0);
    acc.r += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseR + o1, uvMin, uvMax), slice), 0).r;
    acc.g += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + o1, uvMin, uvMax), slice), 0).g;
    acc.b += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseB + o1, uvMin, uvMax), slice), 0).b;

    acc.r += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseR + o2, uvMin, uvMax), slice), 0).r;
    acc.g += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + o2, uvMin, uvMax), slice), 0).g;
    acc.b += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseB + o2, uvMin, uvMax), slice), 0).b;

    acc.r += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseR + o3, uvMin, uvMax), slice), 0).r;
    acc.g += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + o3, uvMin, uvMax), slice), 0).g;
    acc.b += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseB + o3, uvMin, uvMax), slice), 0).b;

    acc.r += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseR + o4, uvMin, uvMax), slice), 0).r;
    acc.g += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + o4, uvMin, uvMax), slice), 0).g;
    acc.b += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseB + o4, uvMin, uvMax), slice), 0).b;
    return acc * 0.25;
}

float3 SampleRgssMonoArr(float2 baseUv, float2 stepUv, float2 uvMin, float2 uvMax, float slice) {
    float2 o1 = float2( 0.26,  0.09) * stepUv;
    float2 o2 = float2(-0.26, -0.09) * stepUv;
    float2 o3 = float2(-0.09,  0.26) * stepUv;
    float2 o4 = float2( 0.09, -0.26) * stepUv;

    float3 acc = eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseUv + o1, uvMin, uvMax), slice), 0).rgb;
    acc += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseUv + o2, uvMin, uvMax), slice), 0).rgb;
    acc += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseUv + o3, uvMin, uvMax), slice), 0).rgb;
    acc += eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseUv + o4, uvMin, uvMax), slice), 0).rgb;
    return acc * 0.25;
}

float3 ApplyFastCasArr(float3 centerSrgb, float2 baseG, float2 outStep, float2 uvMin, float2 uvMax, float slice) {
    if (visual_tune.x <= 0.001) return centerSrgb;
    float3 n = LinearToSrgb(eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + float2(0.0, -outStep.y), uvMin, uvMax), slice), 0).rgb);
    float3 s = LinearToSrgb(eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + float2(0.0,  outStep.y), uvMin, uvMax), slice), 0).rgb);
    float3 w = LinearToSrgb(eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + float2(-outStep.x, 0.0), uvMin, uvMax), slice), 0).rgb);
    float3 e = LinearToSrgb(eyeTexArr.SampleLevel(linearSamp, float3(clamp(baseG + float2( outStep.x, 0.0), uvMin, uvMax), slice), 0).rgb);
    return ApplyCas5TapSrgb(centerSrgb, n, s, w, e, visual_tune.x);
}

float4 main(PSIn i) : SV_TARGET {
    float slice = k_blue.w;
    float2 eyeUv = MapPanelToEyeUv(i.uv);
    float2 p = (eyeUv * 2.0 - 1.0) - lens_center.xy;
    float r = length(p);
    float vig = 1.0 - smoothstep(k_red.w, k_green.w, r);

    uint tw = 1600, th = 1600, elems = 2;
    eyeTexArr.GetDimensions(tw, th, elems);
    float2 texel = float2(1.0 / max(tw, 1u), 1.0 / max(th, 1u));
    float outInv = (panel_xform.w > 1e-5) ? panel_xform.w : (1.0 / 1600.0);
    float2 outStep = max(texel, float2(outInv, outInv) * uv_rect.zw);
    float2 uvMin = uv_rect.xy;
    float2 uvMax = uv_rect.xy + uv_rect.zw;

    if (lens_center.w < 0.5) {
        float2 zoomedG = MapDirectDiopterUv(eyeUv, 1.0);
        if (zoomedG.x < 0.0 || zoomedG.x > 1.0 || zoomedG.y < 0.0 || zoomedG.y > 1.0) {
            float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), eyeUv);
            return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
        }
        bool atwOk = true;
        float2 atwG = ApplyAtwReprojectUv(zoomedG, atwOk);
        if (!atwOk) {
            float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), zoomedG);
            return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
        }
        float2 atwDelta = atwG - zoomedG;
        float2 baseG = uv_rect.xy + saturate(atwG) * uv_rect.zw;
        float3 cLin;
        if (diopter_comp.w < 0.5) {
            cLin = SampleRgssMonoArr(baseG, outStep, uvMin, uvMax, slice);
        } else {
            float2 baseR = uv_rect.xy + saturate(MapDirectDiopterUv(eyeUv, diopter_comp.y) + atwDelta) * uv_rect.zw;
            float2 baseB = uv_rect.xy + saturate(MapDirectDiopterUv(eyeUv, diopter_comp.z) + atwDelta) * uv_rect.zw;
            cLin = SampleRgssRgbArr(baseR, baseG, baseB, outStep, uvMin, uvMax, slice);
        }
        float3 sharp = ApplyFastCasArr(LinearToSrgb(cLin), baseG, outStep, uvMin, uvMax, slice);
        sharp = CompositePassthroughSrgb(sharp, zoomedG);
        return float4(SrgbToLinear(ApplyVisualGradeSrgb(sharp, vig, i.pos.xy)), 1.0);
    }

    float2 uvG = DistortUv(p, k_green.xyz, lens_center.z);
    if (uvG.x < 0.0 || uvG.x > 1.0 || uvG.y < 0.0 || uvG.y > 1.0) {
        return float4(0.0, 0.0, 0.0, 1.0);
    }

    bool atwOkD = true;
    float2 atwUvG = ApplyAtwReprojectUv(uvG, atwOkD);
    if (!atwOkD) {
        float3 borderPt = CompositePassthroughSrgb(float3(0.0, 0.0, 0.0), uvG);
        return float4(SrgbToLinear(ApplyVisualGradeSrgb(borderPt, vig, i.pos.xy)), 1.0);
    }
    float2 atwDeltaD = atwUvG - uvG;
    float2 uvR = DistortUv(p, k_red.xyz, lens_center.z * diopter_comp.y) + atwDeltaD;
    float2 uvB = DistortUv(p, k_blue.xyz, lens_center.z * diopter_comp.z) + atwDeltaD;
    float2 baseR = uv_rect.xy + saturate(uvR) * uv_rect.zw;
    float2 baseG = uv_rect.xy + saturate(atwUvG) * uv_rect.zw;
    float2 baseB = uv_rect.xy + saturate(uvB) * uv_rect.zw;

    float3 cLin = SampleRgssRgbArr(baseR, baseG, baseB, outStep, uvMin, uvMax, slice);
    float3 sharp = ApplyFastCasArr(LinearToSrgb(cLin), baseG, outStep, uvMin, uvMax, slice);
    sharp = CompositePassthroughSrgb(sharp, uvG);
    return float4(SrgbToLinear(ApplyVisualGradeSrgb(sharp, vig, i.pos.xy)), 1.0);
}
)";

DXGI_FORMAT ToSrvReadableFormat(DXGI_FORMAT fmt) {
    switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        default: return fmt;
    }
}

LRESULT CALLBACK CompositorWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_CLOSE) {
        ShowWindow(hwnd, SW_HIDE);
        return 0;
    }
    return DefWindowProcA(hwnd, msg, wp, lp);
}

bool CompileShaderBlob(const std::string& src, const char* target, ID3DBlob** out_blob, std::string& out_err) {
    ID3DBlob* err = nullptr;
    HRESULT hr = D3DCompile(
        src.data(), src.size(), nullptr, nullptr, nullptr,
        "main", target, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, out_blob, &err);
    if (FAILED(hr)) {
        if (err) {
            out_err.assign(static_cast<const char*>(err->GetBufferPointer()), err->GetBufferSize());
            err->Release();
        } else {
            out_err = "D3DCompile failed with no message";
        }
        return false;
    }
    if (err) err->Release();
    return true;
}

template <typename T>
void SafeRelease(T*& ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

} // namespace

D3D11StereoCompositor::~D3D11StereoCompositor() {
    Shutdown();
}

bool D3D11StereoCompositor::SelfTestCompileShaders(std::string& out_error) {
    ID3DBlob* vs = nullptr;
    ID3DBlob* ps2d = nullptr;
    ID3DBlob* psArr = nullptr;

    bool ok = CompileShaderBlob(kDistortionVsHlsl, "vs_5_0", &vs, out_error);
    if (ok) ok = CompileShaderBlob(std::string(kDistortionPsCommon) + kDistortionPsTex2D, "ps_5_0", &ps2d, out_error);
    if (ok) ok = CompileShaderBlob(std::string(kDistortionPsCommon) + kDistortionPsTex2DArray, "ps_5_0", &psArr, out_error);

    SafeRelease(vs);
    SafeRelease(ps2d);
    SafeRelease(psArr);
    return ok;
}

HvrOpticsProfile D3D11StereoCompositor::ActiveOptics() const {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    return optics_;
}

int D3D11StereoCompositor::ActivePassthroughMode() const {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    return optics_.passthrough_mode;
}

void D3D11StereoCompositor::SetPassthroughMode(int mode) {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    optics_.passthrough_mode = std::clamp(mode, 0, 2);
}

void D3D11StereoCompositor::SetHeadHorizonPose(float head_pitch_rad, float head_roll_rad, float mount_pitch_rad) {
    head_pitch_rad_.store(head_pitch_rad);
    head_roll_rad_.store(head_roll_rad);
    mount_pitch_rad_.store(mount_pitch_rad);
}

void D3D11StereoCompositor::UpdatePassthroughFrame(
    const uint8_t* gray_1280x480, uint64_t seq, float auto_black, float auto_gain) {
    if (!gray_1280x480 || !ctx_ || !passthrough_tex_ || seq == 0 || seq == passthrough_uploaded_seq_) {
        return;
    }
    ctx_->UpdateSubresource(passthrough_tex_, 0, nullptr, gray_1280x480, 1280, 0);
    passthrough_uploaded_seq_ = seq;
    passthrough_auto_black_ = auto_black;
    passthrough_auto_gain_ = auto_gain;
}

void D3D11StereoCompositor::InvalidateTextureCache(ID3D11Texture2D* tex) {
    if (!tex) return;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (srv_cache_[i].tex == tex) {
            SafeRelease(srv_cache_[i].srv);
            srv_cache_[i].tex = nullptr;
        }
    }
}

bool D3D11StereoCompositor::Initialize(ID3D11Device* client_device, const HvrOpticsProfile& optics) {
    Shutdown();
    if (!client_device) return false;

    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
        timer_period_active_ = true;
    }

    {
        std::lock_guard<std::mutex> lock(optics_mutex_);
        optics_ = optics;
        measured_fps_.store(optics.refresh_rate_hz);
    }
    device_ = client_device;
    device_->AddRef();
    device_->GetImmediateContext(&ctx_);

    // Squeeze GPU queue latency to 1 frame & elevate VR compositor GPU preemption priority
    IDXGIDevice1* dxgi_dev1 = nullptr;
    if (SUCCEEDED(device_->QueryInterface(IID_PPV_ARGS(&dxgi_dev1))) && dxgi_dev1) {
        dxgi_dev1->SetMaximumFrameLatency(1);
        dxgi_dev1->SetGPUThreadPriority(7);
        dxgi_dev1->Release();
    }

    if (!CompileDistortionShaders()) {
        Shutdown();
        return false;
    }

    if (!CreateOutputTarget()) {
        Shutdown();
        return false;
    }

    next_frame_time_ns_ = GetMonotonicTimeNs();
    presented_frames_.store(0);
    optics_config_path_ = ResolveConfigFile("HVR_OPTICS_PROFILE", "hvr_optics_profile.json");
    last_optics_mtime_ = 0;
    if (!optics_config_path_.empty()) {
        std::wstring wpath = Utf8ToWideSmart(optics_config_path_);
        WIN32_FILE_ATTRIBUTE_DATA fad{};
        if (!wpath.empty() && GetFileAttributesExW(wpath.c_str(), GetFileExInfoStandard, &fad)) {
            last_optics_mtime_ = (static_cast<uint64_t>(fad.ftLastWriteTime.dwHighDateTime) << 32) |
                                 fad.ftLastWriteTime.dwLowDateTime;
        }
    }
    initialized_ = true;
    HVR_LOG_INFO("Compositor", "Initialized D3D11 stereo distortion compositor (mode=%d, %ux%u @ %.1fHz)",
                 static_cast<int>(output_kind_), out_width_, out_height_, optics_.refresh_rate_hz);
    return true;
}

void D3D11StereoCompositor::Shutdown() {
    initialized_ = false;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        SafeRelease(srv_cache_[i].srv);
        srv_cache_[i].tex = nullptr;
    }

    SafeRelease(msaa_resolve_srv_);
    SafeRelease(msaa_resolve_tex_);
    msaa_resolve_w_ = 0;
    msaa_resolve_h_ = 0;
    msaa_resolve_arr_ = 0;
    msaa_resolve_fmt_ = DXGI_FORMAT_UNKNOWN;

    for (int i = 0; i < 2; ++i) {
        if (atw_snapshot_tex_[i]) InvalidateTextureCache(atw_snapshot_tex_[i]);
        SafeRelease(atw_snapshot_tex_[i]);
        atw_snapshot_w_[i] = 0;
        atw_snapshot_h_[i] = 0;
        atw_snapshot_arr_[i] = 0;
        atw_snapshot_fmt_[i] = DXGI_FORMAT_UNKNOWN;
        atw_snapshot_eyes_[i] = CompositorEyeSubmit{};
    }
    has_atw_snapshot_ = false;

    SafeRelease(passthrough_srv_);
    SafeRelease(passthrough_tex_);
    passthrough_uploaded_seq_ = 0;

    if (frame_latency_waitable_) {
        CloseHandle(frame_latency_waitable_);
        frame_latency_waitable_ = nullptr;
    }
    last_hw_vblank_ns_.store(0);
    last_present_qpc_ns_ = 0;

    SafeRelease(backbuffer_rtv_);
    SafeRelease(offscreen_rt_tex_);
    SafeRelease(swapchain_);
    SafeRelease(vs_);
    SafeRelease(ps_tex2d_);
    SafeRelease(ps_tex2d_array_);
    SafeRelease(cb_params_);
    SafeRelease(sampler_linear_);
    SafeRelease(rs_none_);
    SafeRelease(bs_opaque_);
    SafeRelease(dss_disabled_);
    SafeRelease(ctx_);
    SafeRelease(device_);

    DestroyWindowThread();
    if (timer_period_active_) {
        timeEndPeriod(1);
        timer_period_active_ = false;
    }
    output_kind_ = ActiveCompositorOutput::None;
}

bool D3D11StereoCompositor::CompileDistortionShaders() {
    std::string err;
    ID3DBlob* vs_blob = nullptr;
    ID3DBlob* ps2d_blob = nullptr;
    ID3DBlob* psarr_blob = nullptr;

    if (!CompileShaderBlob(kDistortionVsHlsl, "vs_5_0", &vs_blob, err)) {
        HVR_LOG_ERROR("Compositor", "VS compile failed: %s", err.c_str());
        return false;
    }
    if (!CompileShaderBlob(std::string(kDistortionPsCommon) + kDistortionPsTex2D, "ps_5_0", &ps2d_blob, err)) {
        HVR_LOG_ERROR("Compositor", "PS2D compile failed: %s", err.c_str());
        SafeRelease(vs_blob);
        return false;
    }
    if (!CompileShaderBlob(std::string(kDistortionPsCommon) + kDistortionPsTex2DArray, "ps_5_0", &psarr_blob, err)) {
        HVR_LOG_ERROR("Compositor", "PS2DArray compile failed: %s", err.c_str());
        SafeRelease(vs_blob);
        SafeRelease(ps2d_blob);
        return false;
    }

    HRESULT hr1 = device_->CreateVertexShader(vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), nullptr, &vs_);
    HRESULT hr2 = device_->CreatePixelShader(ps2d_blob->GetBufferPointer(), ps2d_blob->GetBufferSize(), nullptr, &ps_tex2d_);
    HRESULT hr3 = device_->CreatePixelShader(psarr_blob->GetBufferPointer(), psarr_blob->GetBufferSize(), nullptr, &ps_tex2d_array_);
    SafeRelease(vs_blob);
    SafeRelease(ps2d_blob);
    SafeRelease(psarr_blob);

    if (FAILED(hr1) || FAILED(hr2) || FAILED(hr3)) {
        HVR_LOG_ERROR("Compositor", "Failed to create D3D11 shaders");
        return false;
    }

    D3D11_BUFFER_DESC cbd{};
    cbd.ByteWidth = sizeof(DistortionConstants);
    cbd.Usage = D3D11_USAGE_DYNAMIC;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(device_->CreateBuffer(&cbd, nullptr, &cb_params_))) return false;

    // Pure bilinear sampler paired with explicit 4-tap Nyquist RGSS avoids hardware aniso double-blur on Mip-0 eye textures
    D3D11_SAMPLER_DESC sd{};
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sd.MaxAnisotropy = 1;
    sd.AddressU = D3D11_TEXTURE_ADDRESS_BORDER;
    sd.AddressV = D3D11_TEXTURE_ADDRESS_BORDER;
    sd.AddressW = D3D11_TEXTURE_ADDRESS_BORDER;
    sd.MaxLOD = D3D11_FLOAT32_MAX;
    if (FAILED(device_->CreateSamplerState(&sd, &sampler_linear_))) return false;

    D3D11_RASTERIZER_DESC rsd{};
    rsd.FillMode = D3D11_FILL_SOLID;
    rsd.CullMode = D3D11_CULL_NONE;
    rsd.DepthClipEnable = FALSE;
    if (FAILED(device_->CreateRasterizerState(&rsd, &rs_none_))) return false;

    D3D11_BLEND_DESC bsd{};
    bsd.RenderTarget[0].BlendEnable = FALSE;
    bsd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    if (FAILED(device_->CreateBlendState(&bsd, &bs_opaque_))) return false;

    D3D11_DEPTH_STENCIL_DESC dsd{};
    dsd.DepthEnable = FALSE;
    dsd.StencilEnable = FALSE;
    if (FAILED(device_->CreateDepthStencilState(&dsd, &dss_disabled_))) return false;

    // Preallocate 1280x480 R8_UNORM GPU texture for Par-CG012 3D Stereo Passthrough & Desk Portal
    D3D11_TEXTURE2D_DESC ptd{};
    ptd.Width = 1280;
    ptd.Height = 480;
    ptd.MipLevels = 1;
    ptd.ArraySize = 1;
    ptd.Format = DXGI_FORMAT_R8_UNORM;
    ptd.SampleDesc.Count = 1;
    ptd.Usage = D3D11_USAGE_DEFAULT;
    ptd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (SUCCEEDED(device_->CreateTexture2D(&ptd, nullptr, &passthrough_tex_)) && passthrough_tex_) {
        D3D11_SHADER_RESOURCE_VIEW_DESC ptsrv{};
        ptsrv.Format = DXGI_FORMAT_R8_UNORM;
        ptsrv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        ptsrv.Texture2D.MostDetailedMip = 0;
        ptsrv.Texture2D.MipLevels = 1;
        device_->CreateShaderResourceView(passthrough_tex_, &ptsrv, &passthrough_srv_);
    }

    return true;
}

bool D3D11StereoCompositor::CreateWindowOnThread(int x, int y, int w, int h, bool borderless_topmost, const char* title) {
    DestroyWindowThread();
    win_ready_.store(false);
    win_stop_.store(false);
    hwnd_ = nullptr;

    std::string win_title(title ? title : "HUAWEI VR Glass Direct Compositor");
    win_thread_ = std::thread([this, x, y, w, h, borderless_topmost, win_title]() {
        const char* cls_name = "HvrGlassDirectCompositorWnd";
        WNDCLASSEXA wc{};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = CompositorWndProc;
        wc.hInstance = GetModuleHandleA(nullptr);
        wc.lpszClassName = cls_name;
        wc.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        RegisterClassExA(&wc);

        DWORD style = borderless_topmost
            ? (WS_POPUP | WS_VISIBLE)
            : (WS_OVERLAPPEDWINDOW | WS_VISIBLE);
        DWORD ex_style = borderless_topmost
            ? (WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)
            : 0;

        RECT rc{0, 0, w, h};
        if (!borderless_topmost) {
            AdjustWindowRectEx(&rc, style, FALSE, ex_style);
        }

        HWND hw = CreateWindowExA(
            ex_style, cls_name, win_title.c_str(), style,
            x, y, rc.right - rc.left, rc.bottom - rc.top,
            nullptr, nullptr, wc.hInstance, nullptr);
        if (hw && borderless_topmost) {
            SetWindowPos(hw, HWND_TOPMOST, x, y, w, h, SWP_SHOWWINDOW | SWP_NOACTIVATE);
        }

        hwnd_.store(hw);
        win_ready_.store(true);

        MSG msg{};
        while (!win_stop_.load()) {
            while (PeekMessageA(&msg, nullptr, 0, 0, PM_REMOVE)) {
                TranslateMessage(&msg);
                DispatchMessageA(&msg);
            }
            if (!win_stop_.load()) {
                MsgWaitForMultipleObjects(0, nullptr, FALSE, 15, QS_ALLINPUT);
            }
        }

        HWND cur = hwnd_.exchange(nullptr);
        if (cur) {
            DestroyWindow(cur);
        }
    });

    for (int i = 0; i < 200 && !win_ready_.load(); ++i) {
        Sleep(2);
    }
    return hwnd_.load() != nullptr;
}

void D3D11StereoCompositor::DestroyWindowThread() {
    win_stop_.store(true);
    HWND cur = hwnd_.load();
    if (cur) {
        PostMessageA(cur, WM_NULL, 0, 0);
    }
    if (win_thread_.joinable()) {
        win_thread_.join();
    }
    hwnd_.store(nullptr);
}

bool D3D11StereoCompositor::CreateOutputTarget() {
    std::string mode = optics_.compositor_mode;
    bool want_headless = (mode == "headless");
    bool want_preview = (mode == "preview");

    DiscoveredDisplay hmd_disp{};
    bool found_hmd = false;
    if (!want_headless && !want_preview) {
        found_hmd = DisplayDiscovery::FindHuaweiVrDisplay(
            hmd_disp, optics_.edid_manufacturer, optics_.edid_product_code, optics_.edid_friendly_name);
    }

    if (found_hmd && hmd_disp.is_attached_to_desktop && hmd_disp.width > 0 && hmd_disp.height > 0) {
        out_width_ = static_cast<uint32_t>(hmd_disp.width);
        out_height_ = static_cast<uint32_t>(hmd_disp.height);
        output_kind_ = ActiveCompositorOutput::DxgiHuaweiHmd;
        HVR_LOG_INFO("Compositor", "Binding directly to HUAWEI VR Glass display '%s' (%s) at (%d,%d) %ux%u@%.1fHz",
                     hmd_disp.friendly_name.c_str(), hmd_disp.gdi_device_name.c_str(),
                     hmd_disp.left, hmd_disp.top, out_width_, out_height_, hmd_disp.refresh_rate_hz);
        if (!CreateWindowOnThread(hmd_disp.left, hmd_disp.top, static_cast<int>(out_width_), static_cast<int>(out_height_),
                                  true, "HUAWEI VR Glass Direct Output")) {
            want_headless = true;
        }
    } else if (!want_headless) {
        out_width_ = optics_.preview_width > 0 ? optics_.preview_width : 1600;
        out_height_ = optics_.preview_height > 0 ? optics_.preview_height : 800;
        output_kind_ = ActiveCompositorOutput::DesktopPreviewWindow;
        HVR_LOG_INFO("Compositor", "HUAWEI VR Glass display not attached; opening Desktop Stereo Distortion Preview (%ux%u)",
                     out_width_, out_height_);
        if (!CreateWindowOnThread(80, 60, static_cast<int>(out_width_), static_cast<int>(out_height_),
                                  false, "HUAWEI VR Glass Direct Compositor [Preview - No SteamVR]")) {
            want_headless = true;
        }
    }

    HWND target_hwnd = hwnd_.load();
    if (!want_headless && target_hwnd) {
        IDXGIDevice* dxgi_dev = nullptr;
        IDXGIAdapter* adapter = nullptr;
        IDXGIFactory2* factory = nullptr;
        if (SUCCEEDED(device_->QueryInterface(IID_PPV_ARGS(&dxgi_dev))) &&
            SUCCEEDED(dxgi_dev->GetAdapter(&adapter)) &&
            SUCCEEDED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
            DXGI_SWAP_CHAIN_DESC1 scd{};
            scd.Width = out_width_;
            scd.Height = out_height_;
            scd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            scd.SampleDesc.Count = 1;
            scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            scd.BufferCount = 2;
            scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            scd.Scaling = DXGI_SCALING_STRETCH;
            scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
            scd.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;

            HRESULT hr = factory->CreateSwapChainForHwnd(device_, target_hwnd, &scd, nullptr, nullptr, &swapchain_);
            if (FAILED(hr)) {
                scd.Flags = 0;
                hr = factory->CreateSwapChainForHwnd(device_, target_hwnd, &scd, nullptr, nullptr, &swapchain_);
            } else if (swapchain_) {
                IDXGISwapChain2* sc2 = nullptr;
                if (SUCCEEDED(swapchain_->QueryInterface(IID_PPV_ARGS(&sc2))) && sc2) {
                    sc2->SetMaximumFrameLatency(1);
                    frame_latency_waitable_ = sc2->GetFrameLatencyWaitableObject();
                    sc2->Release();
                }
            }
            if (SUCCEEDED(hr) && swapchain_) {
                factory->MakeWindowAssociation(target_hwnd, DXGI_MWA_NO_ALT_ENTER);
                ID3D11Texture2D* bb = nullptr;
                if (SUCCEEDED(swapchain_->GetBuffer(0, IID_PPV_ARGS(&bb))) && bb) {
                    D3D11_RENDER_TARGET_VIEW_DESC rtvd{};
                    rtvd.Format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
                    rtvd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
                    hr = device_->CreateRenderTargetView(bb, &rtvd, &backbuffer_rtv_);
                    bb->Release();
                }
            }
            if (FAILED(hr) || !backbuffer_rtv_) {
                HVR_LOG_WARN("Compositor", "SwapChain creation failed (hr=0x%08X), falling back to headless offscreen RT", hr);
                SafeRelease(swapchain_);
                DestroyWindowThread();
                want_headless = true;
            }
        } else {
            want_headless = true;
        }
        SafeRelease(factory);
        SafeRelease(adapter);
        SafeRelease(dxgi_dev);
    }

    if (want_headless) {
        output_kind_ = ActiveCompositorOutput::HeadlessOffscreen;
        out_width_ = optics_.panel_width > 0 ? optics_.panel_width : 3200;
        out_height_ = optics_.panel_height > 0 ? optics_.panel_height : 1600;

        D3D11_TEXTURE2D_DESC td{};
        td.Width = out_width_;
        td.Height = out_height_;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

        if (FAILED(device_->CreateTexture2D(&td, nullptr, &offscreen_rt_tex_)) ||
            FAILED(device_->CreateRenderTargetView(offscreen_rt_tex_, nullptr, &backbuffer_rtv_))) {
            HVR_LOG_ERROR("Compositor", "Failed to create headless offscreen RenderTarget");
            return false;
        }
    }

    return backbuffer_rtv_ != nullptr;
}

ID3D11ShaderResourceView* D3D11StereoCompositor::GetOrCreateSrv(ID3D11Texture2D* tex, uint32_t array_size) {
    if (!tex) return nullptr;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (srv_cache_[i].tex == tex && srv_cache_[i].srv) {
            return srv_cache_[i].srv;
        }
    }

    D3D11_TEXTURE2D_DESC td{};
    tex->GetDesc(&td);

    D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
    srvd.Format = ToSrvReadableFormat(td.Format);
    if (td.ArraySize > 1 || array_size > 1) {
        srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        srvd.Texture2DArray.MostDetailedMip = 0;
        srvd.Texture2DArray.MipLevels = 1;
        srvd.Texture2DArray.FirstArraySlice = 0;
        srvd.Texture2DArray.ArraySize = td.ArraySize;
    } else {
        srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        srvd.Texture2D.MostDetailedMip = 0;
        srvd.Texture2D.MipLevels = 1;
    }

    ID3D11ShaderResourceView* srv = nullptr;
    if (FAILED(device_->CreateShaderResourceView(tex, &srvd, &srv))) {
        return nullptr;
    }

    // Store in first free slot (or round-robin evict)
    int slot = -1;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (!srv_cache_[i].srv) { slot = i; break; }
    }
    if (slot < 0) {
        slot = next_srv_evict_slot_;
        next_srv_evict_slot_ = (next_srv_evict_slot_ + 1) % kMaxSrvCache;
    }
    SafeRelease(srv_cache_[slot].srv);
    srv_cache_[slot].tex = tex;
    srv_cache_[slot].srv = srv;
    return srv;
}

ID3D11ShaderResourceView* D3D11StereoCompositor::PrepareEyeSrv(
    ID3D11Texture2D* tex, uint32_t array_index, uint32_t array_size, ID3D11Texture2D** out_resolved_tex) {
    if (out_resolved_tex) *out_resolved_tex = nullptr;
    if (!tex) return nullptr;
    D3D11_TEXTURE2D_DESC td{};
    tex->GetDesc(&td);

    if (td.SampleDesc.Count <= 1) {
        if (out_resolved_tex) *out_resolved_tex = tex;
        return GetOrCreateSrv(tex, array_size);
    }

    DXGI_FORMAT resolve_fmt = ToSrvReadableFormat(td.Format);
    uint32_t arr = std::max<uint32_t>(1u, td.ArraySize);
    if (!msaa_resolve_tex_ || !msaa_resolve_srv_ ||
        msaa_resolve_w_ != td.Width || msaa_resolve_h_ != td.Height ||
        msaa_resolve_arr_ != arr || msaa_resolve_fmt_ != resolve_fmt) {
        SafeRelease(msaa_resolve_srv_);
        SafeRelease(msaa_resolve_tex_);

        D3D11_TEXTURE2D_DESC rtd{};
        rtd.Width = td.Width;
        rtd.Height = td.Height;
        rtd.MipLevels = 1;
        rtd.ArraySize = arr;
        rtd.Format = resolve_fmt;
        rtd.SampleDesc.Count = 1;
        rtd.SampleDesc.Quality = 0;
        rtd.Usage = D3D11_USAGE_DEFAULT;
        rtd.BindFlags = D3D11_BIND_SHADER_RESOURCE;

        if (FAILED(device_->CreateTexture2D(&rtd, nullptr, &msaa_resolve_tex_)) || !msaa_resolve_tex_) {
            HVR_LOG_ERROR("Compositor", "Failed to create MSAA resolve texture (%ux%u arr=%u fmt=%d)",
                          td.Width, td.Height, arr, static_cast<int>(resolve_fmt));
            return nullptr;
        }

        D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
        srvd.Format = resolve_fmt;
        if (arr > 1 || array_size > 1) {
            srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
            srvd.Texture2DArray.MostDetailedMip = 0;
            srvd.Texture2DArray.MipLevels = 1;
            srvd.Texture2DArray.FirstArraySlice = 0;
            srvd.Texture2DArray.ArraySize = arr;
        } else {
            srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            srvd.Texture2D.MostDetailedMip = 0;
            srvd.Texture2D.MipLevels = 1;
        }

        if (FAILED(device_->CreateShaderResourceView(msaa_resolve_tex_, &srvd, &msaa_resolve_srv_)) || !msaa_resolve_srv_) {
            SafeRelease(msaa_resolve_tex_);
            return nullptr;
        }

        msaa_resolve_w_ = td.Width;
        msaa_resolve_h_ = td.Height;
        msaa_resolve_arr_ = arr;
        msaa_resolve_fmt_ = resolve_fmt;
        HVR_LOG_INFO("Compositor", "Allocated %ux MSAA hardware resolve buffer (%ux%u arr=%u)",
                     td.SampleDesc.Count, td.Width, td.Height, arr);
    }

    UINT subres = D3D11CalcSubresource(0, std::min<uint32_t>(array_index, arr - 1), 1);
    ctx_->ResolveSubresource(msaa_resolve_tex_, subres, tex, subres, resolve_fmt);
    if (out_resolved_tex) *out_resolved_tex = msaa_resolve_tex_;
    return msaa_resolve_srv_;
}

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
    std::wstring wpath = Utf8ToWideSmart(optics_config_path_);
    if (wpath.empty()) return;
    WIN32_FILE_ATTRIBUTE_DATA fad{};
    if (!GetFileAttributesExW(wpath.c_str(), GetFileExInfoStandard, &fad)) return;
    if (fad.nFileSizeHigh == 0 && fad.nFileSizeLow < 24) return;
    uint64_t mt = (static_cast<uint64_t>(fad.ftLastWriteTime.dwHighDateTime) << 32) |
                  fad.ftLastWriteTime.dwLowDateTime;
    if (mt != 0 && mt != last_optics_mtime_) {
        HvrOpticsProfile reloaded;
        {
            std::lock_guard<std::mutex> lock(optics_mutex_);
            reloaded = optics_;
        }
        if (LoadOpticsProfile(optics_config_path_, reloaded)) {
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
