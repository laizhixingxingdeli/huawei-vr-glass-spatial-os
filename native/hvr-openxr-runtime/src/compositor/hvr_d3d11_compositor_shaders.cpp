#include "hvr_d3d11_compositor_internal.h"
#include "../core/hvr_logger.h"

#include <d3dcompiler.h>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace hvr {

namespace {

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

struct DxbcCacheHeader {
    char magic[8];
    uint64_t source_hash;
    uint32_t bytecode_size;
    uint32_t payload_fnv32;
};

uint64_t Fnv1a64(const void* data, size_t len, uint64_t seed = 14695981039346656037ULL) {
    const auto* p = static_cast<const uint8_t*>(data);
    uint64_t h = seed;
    for (size_t i = 0; i < len; ++i) {
        h ^= static_cast<uint64_t>(p[i]);
        h *= 1099511628211ULL;
    }
    return h;
}

uint32_t Fnv1a32(const void* data, size_t len) {
    const auto* p = static_cast<const uint8_t*>(data);
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < len; ++i) {
        h ^= static_cast<uint32_t>(p[i]);
        h *= 16777619u;
    }
    return h;
}

std::string ResolveShaderCacheDir() {
    std::string env_dir = Logger::GetEnvString("HVR_SHADER_CACHE_DIR");
    if (!env_dir.empty()) {
        std::wstring wd = Utf8ToWideSmart(env_dir);
        CreateDirectoryW(wd.c_str(), nullptr);
        return env_dir;
    }

    std::string mod_cache = Logger::GetModuleDirectory() + "\\shader_cache";
    std::wstring wmod = Utf8ToWideSmart(mod_cache);
    if (!wmod.empty() && (CreateDirectoryW(wmod.c_str(), nullptr) || GetLastError() == ERROR_ALREADY_EXISTS)) {
        return mod_cache;
    }

    wchar_t tmp_buf[MAX_PATH]{};
    DWORD n = GetTempPathW(MAX_PATH, tmp_buf);
    if (n > 0 && n < MAX_PATH) {
        std::wstring wtmp = std::wstring(tmp_buf) + L"hvr_shader_cache";
        CreateDirectoryW(wtmp.c_str(), nullptr);
        int utf8_len = WideCharToMultiByte(CP_UTF8, 0, wtmp.c_str(), -1, nullptr, 0, nullptr, nullptr);
        if (utf8_len > 1) {
            std::string out(static_cast<size_t>(utf8_len - 1), '\0');
            WideCharToMultiByte(CP_UTF8, 0, wtmp.c_str(), -1, out.data(), utf8_len, nullptr, nullptr);
            return out;
        }
    }
    return {};
}

bool TryLoadCachedShaderBlob(const std::string& cache_path, uint64_t expected_hash, ID3DBlob** out_blob) {
    if (cache_path.empty() || !out_blob) return false;
    std::wstring wp = Utf8ToWideSmart(cache_path);
    if (wp.empty()) return false;

    HANDLE hf = CreateFileW(
        wp.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hf == INVALID_HANDLE_VALUE) return false;

    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart <= static_cast<LONGLONG>(sizeof(DxbcCacheHeader)) ||
        sz.QuadPart > (8LL * 1024 * 1024)) {
        CloseHandle(hf);
        return false;
    }

    std::vector<uint8_t> raw(static_cast<size_t>(sz.QuadPart));
    DWORD read_total = 0;
    while (read_total < static_cast<DWORD>(sz.QuadPart)) {
        DWORD chunk = 0;
        if (!ReadFile(hf, raw.data() + read_total, static_cast<DWORD>(sz.QuadPart) - read_total, &chunk, nullptr) || chunk == 0) {
            CloseHandle(hf);
            return false;
        }
        read_total += chunk;
    }
    CloseHandle(hf);

    DxbcCacheHeader hdr{};
    std::memcpy(&hdr, raw.data(), sizeof(hdr));
    if (std::memcmp(hdr.magic, "HVRDXBC1", 8) != 0 ||
        hdr.source_hash != expected_hash ||
        hdr.bytecode_size == 0 ||
        sizeof(hdr) + hdr.bytecode_size != raw.size()) {
        return false;
    }

    const uint8_t* payload = raw.data() + sizeof(hdr);
    if (Fnv1a32(payload, hdr.bytecode_size) != hdr.payload_fnv32) {
        return false;
    }

    ID3DBlob* blob = nullptr;
    if (FAILED(D3DCreateBlob(hdr.bytecode_size, &blob)) || !blob) {
        return false;
    }
    std::memcpy(blob->GetBufferPointer(), payload, hdr.bytecode_size);
    *out_blob = blob;
    return true;
}

void SaveCachedShaderBlob(const std::string& cache_path, uint64_t source_hash, ID3DBlob* blob) {
    if (cache_path.empty() || !blob || blob->GetBufferSize() == 0) return;
    DxbcCacheHeader hdr{};
    std::memcpy(hdr.magic, "HVRDXBC1", 8);
    hdr.source_hash = source_hash;
    hdr.bytecode_size = static_cast<uint32_t>(blob->GetBufferSize());
    hdr.payload_fnv32 = Fnv1a32(blob->GetBufferPointer(), blob->GetBufferSize());

    std::string tmp = cache_path + ".tmp." + std::to_string(GetCurrentProcessId());
    std::wstring wtmp = Utf8ToWideSmart(tmp);
    std::wstring wdst = Utf8ToWideSmart(cache_path);
    if (wtmp.empty() || wdst.empty()) return;

    HANDLE hf = CreateFileW(wtmp.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hf == INVALID_HANDLE_VALUE) return;

    DWORD w1 = 0, w2 = 0;
    BOOL ok1 = WriteFile(hf, &hdr, sizeof(hdr), &w1, nullptr);
    BOOL ok2 = ok1 && WriteFile(hf, blob->GetBufferPointer(), hdr.bytecode_size, &w2, nullptr);
    CloseHandle(hf);
    if (!ok2 || w1 != sizeof(hdr) || w2 != hdr.bytecode_size) {
        DeleteFileW(wtmp.c_str());
        return;
    }
    if (!MoveFileExW(wtmp.c_str(), wdst.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        DeleteFileW(wtmp.c_str());
    }
}

bool CompileShaderBlob(
    const char* cache_tag,
    const std::string& src,
    const char* target,
    ID3DBlob** out_blob,
    std::string& out_err,
    bool* out_cache_hit = nullptr) {
    if (out_cache_hit) *out_cache_hit = false;

    uint64_t h = Fnv1a64(target, std::strlen(target));
    h = Fnv1a64("|L3|", 4, h);
    h = Fnv1a64(src.data(), src.size(), h);

    std::string cache_path;
    std::string cache_dir = ResolveShaderCacheDir();
    if (!cache_dir.empty() && cache_tag && cache_tag[0] != '\0') {
        char fname[96]{};
        std::snprintf(fname, sizeof(fname), "\\hvr_%s_%016llx.dxbc", cache_tag, static_cast<unsigned long long>(h));
        cache_path = cache_dir + fname;
        if (TryLoadCachedShaderBlob(cache_path, h, out_blob)) {
            if (out_cache_hit) *out_cache_hit = true;
            return true;
        }
    }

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
    if (!cache_path.empty() && out_blob && *out_blob) {
        SaveCachedShaderBlob(cache_path, h, *out_blob);
    }
    return true;
}

} // namespace

bool D3D11StereoCompositor::SelfTestCompileShaders(std::string& out_error, int* out_cache_hits) {
    ID3DBlob* vs = nullptr;
    ID3DBlob* ps2d = nullptr;
    ID3DBlob* psArr = nullptr;
    bool hit1 = false, hit2 = false, hit3 = false;

    bool ok = CompileShaderBlob("dist_vs", kDistortionVsHlsl, "vs_5_0", &vs, out_error, &hit1);
    if (ok) ok = CompileShaderBlob("dist_ps2d", std::string(kDistortionPsCommon) + kDistortionPsTex2D, "ps_5_0", &ps2d, out_error, &hit2);
    if (ok) ok = CompileShaderBlob("dist_psarr", std::string(kDistortionPsCommon) + kDistortionPsTex2DArray, "ps_5_0", &psArr, out_error, &hit3);

    if (out_cache_hits) *out_cache_hits = (hit1 ? 1 : 0) + (hit2 ? 1 : 0) + (hit3 ? 1 : 0);

    SafeRelease(vs);
    SafeRelease(ps2d);
    SafeRelease(psArr);
    return ok;
}

bool D3D11StereoCompositor::CompileDistortionShaders() {
    const int64_t t0_ns = GetMonotonicTimeNs();
    std::string err;
    ID3DBlob* vs_blob = nullptr;
    ID3DBlob* ps2d_blob = nullptr;
    ID3DBlob* psarr_blob = nullptr;
    bool hit1 = false, hit2 = false, hit3 = false;

    if (!CompileShaderBlob("dist_vs", kDistortionVsHlsl, "vs_5_0", &vs_blob, err, &hit1)) {
        HVR_LOG_ERROR("Compositor", "VS compile failed: %s", err.c_str());
        return false;
    }
    if (!CompileShaderBlob("dist_ps2d", std::string(kDistortionPsCommon) + kDistortionPsTex2D, "ps_5_0", &ps2d_blob, err, &hit2)) {
        HVR_LOG_ERROR("Compositor", "PS2D compile failed: %s", err.c_str());
        SafeRelease(vs_blob);
        return false;
    }
    if (!CompileShaderBlob("dist_psarr", std::string(kDistortionPsCommon) + kDistortionPsTex2DArray, "ps_5_0", &psarr_blob, err, &hit3)) {
        HVR_LOG_ERROR("Compositor", "PS2DArray compile failed: %s", err.c_str());
        SafeRelease(vs_blob);
        SafeRelease(ps2d_blob);
        return false;
    }

    const int cache_hits = (hit1 ? 1 : 0) + (hit2 ? 1 : 0) + (hit3 ? 1 : 0);
    const double elapsed_ms = static_cast<double>(GetMonotonicTimeNs() - t0_ns) * 1e-6;
    HVR_LOG_INFO("Compositor", "Distortion shaders ready in %.2fms (DXBC cache hits=%d/3)", elapsed_ms, cache_hits);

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

} // namespace hvr
