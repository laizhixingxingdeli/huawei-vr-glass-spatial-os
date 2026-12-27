// =============================================================================
// HvrVrVideoProjection.shader
// Huawei VR Glass (PCVR / OpenXR Single Pass Instanced) 极限画质 VR 视频投影着色器 (RTX 4070 SUPER 满血版)
//
// 开源数学来源与许可声明：
// 等距柱状 (360°)、半球 (180°)、双鱼眼 (Dual Fisheye) 与 YouTube EAC 立方体 (Equi-Angular Cubemap)
// 投影映射方程移植并适配自 kasper93/mpv360 (https://github.com/kasper93/mpv360, MIT License, Copyright (c) 2025 Kacper Michajłow)。
//
// V3 Extreme Hardware Upgrades (Shader Model 5.0 / 32-bit IEEE Float / RTX 4070 SUPER):
// 1. 放大重构：5-Fetch 9-Tap Catmull-Rom 双三次样条插值（严格单眼边界钳位），彻底消除 1080p/2K 视频在 2880x2880 超采缓冲下的双线性糊感与锯齿；
// 2. 缩小抗闪烁：解析导数跨 360° 经度接缝消隐 + 16x 各向异性三线性 Mipmap (`tex2Dgrad`)，彻底根除 4K/8K 视频高频闪烁及 360° 背后接缝白线；
// 3. 单眼防渗色 AMD FidelityFX CAS 自适应对比度锐化 + 32-bit 感知色彩空间分级 + IGN 亚比特防暗部色带抖动；
// 4. 补全 360° / EAC 全景的 _DomeZoom 视野缩放以及 YouTube Top-Bottom 立体 EAC 布局支持。
// =============================================================================
Shader "HvrApps/VrPlayer/VrVideoProjection"
{
    Properties
    {
        _MainTex ("Video Texture", 2D) = "black" {}

        // 0 = Flat2D, 1 = Hemisphere180, 2 = Sphere360, 3 = Fisheye180, 4 = Eac360
        _ProjectionMode ("Projection Mode", Float) = 0

        // 0 = Mono, 1 = SideBySide (L/R), 2 = TopBottom (Top=L, Bottom=R)
        _StereoMode ("Stereo Mode", Float) = 0

        // 0 = Normal, 1 = Swap Left & Right eyes
        _SwapEyes ("Swap Eyes", Float) = 0

        // 0 = Auto XR Stereo, 1 = Force Left Eye, 2 = Force Right Eye
        _StereoEyeOverride ("Stereo Eye Override", Float) = 0

        // Dual Fisheye lens FOV in radians (default PI = 180 deg; MKX200 = 200 deg)
        _FisheyeFovRad ("Fisheye FOV (Rad)", Float) = 3.14159265

        // Stereo comfort & scale adjustments
        _StereoConvergenceRad ("Stereo Convergence (Rad)", Float) = 0.0
        _StereoVerticalRad ("Stereo Vertical Align (Rad)", Float) = 0.0
        _DomeZoom ("Dome Zoom Scale", Range(0.5, 2.0)) = 1.0

        // Perceptual image grading + AMD CAS contrast-adaptive sharpening
        _Brightness ("Brightness", Range(-0.5, 0.5)) = 0.0
        _Contrast ("Contrast", Range(0.5, 2.0)) = 1.0
        _Saturation ("Saturation", Range(0.0, 2.0)) = 1.0
        _Gamma ("Gamma", Range(0.5, 2.0)) = 1.0
        _Sharpness ("CAS Sharpness", Range(0.0, 1.0)) = 0.42
        _Tint ("Tint", Color) = (1, 1, 1, 1)

        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2
        [Enum(Off,0,On,1)] _ZWriteMode ("ZWrite Mode", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
            "IgnoreProjector" = "True"
            "ForceNoShadowCasting" = "True"
        }

        Pass
        {
            Name "VRVideoProjectionPass"
            Cull [_CullMode]
            ZWrite [_ZWriteMode]
            ZTest LEqual
            Lighting Off

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"

            #define HVR_PI          3.14159265359
            #define HVR_HALF_PI     1.57079632679
            #define HVR_INV_PI      0.31830988618
            #define HVR_INV_TWO_PI  0.15915494309

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;

            float _ProjectionMode;
            float _StereoMode;
            float _SwapEyes;
            float _StereoEyeOverride;
            float _FisheyeFovRad;
            float _StereoConvergenceRad;
            float _StereoVerticalRad;
            float _DomeZoom;

            float _Brightness;
            float _Contrast;
            float _Saturation;
            float _Gamma;
            float _Sharpness;
            float4 _Tint;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos      : SV_POSITION;
                float2 uv       : TEXCOORD0;
                float3 localDir : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.localDir = v.vertex.xyz;
                return o;
            }

            float3 RotateDirYawPitch(float3 dir, float yawRad, float pitchRad)
            {
                float cY = cos(yawRad);
                float sY = sin(yawRad);
                float3 r = float3(
                    dir.x * cY + dir.z * sY,
                    dir.y,
                    -dir.x * sY + dir.z * cY
                );

                float cX = cos(pitchRad);
                float sX = sin(pitchRad);
                return float3(
                    r.x,
                    r.y * cX + r.z * sX,
                    -r.y * sX + r.z * cX
                );
            }

            float3 ApplyForwardZoomToDir(float3 dir, float invZoom)
            {
                return normalize(float3(dir.x * invZoom, dir.y * invZoom, dir.z));
            }

            // YouTube Equi-Angular Cubemap (EAC): Mono 3x2, Stereo SBS 4x3 (rotated), and Stereo Top-Bottom (3x2 stacked)
            float2 SampleEacProjection(float3 unityDir, int eyeIndex, float stereoMode, out float2 clampMin, out float2 clampMax)
            {
                float3 dir = float3(unityDir.x, -unityDir.y, unityDir.z);
                float3 absDir = abs(dir);
                int face;
                float3 view;

                if (absDir.x >= absDir.y && absDir.x >= absDir.z)
                {
                    face = (dir.x > 0.0) ? 2 : 0;
                    view = (dir.x > 0.0) ? float3(-dir.z, dir.y, dir.x)
                                         : float3( dir.z, dir.y, -dir.x);
                }
                else if (absDir.y >= absDir.z)
                {
                    face = (dir.y > 0.0) ? 3 : 5;
                    view = (dir.y > 0.0) ? float3( dir.x, -dir.z, dir.y)
                                         : float3( dir.x,  dir.z, -dir.y);
                }
                else
                {
                    face = (dir.z > 0.0) ? 1 : 4;
                    view = (dir.z > 0.0) ? float3( dir.x, dir.y, dir.z)
                                         : float3(-dir.x, dir.y, -dir.z);
                }

                float2 uv = float2(atan2(view.x, view.z), atan2(view.y, view.z)) * (2.0 * HVR_INV_PI) + 0.5;

                if (face == 3 || face == 5)
                {
                    uv = float2(uv.y, 1.0 - uv.x);
                }
                else if (face == 4)
                {
                    uv = float2(1.0 - uv.y, uv.x);
                }

                float gx = fmod((float)face, 3.0);
                float gy = floor((float)face / 3.0);
                bool isSbsEac = (stereoMode >= 0.5 && stereoMode < 1.5);
                bool isTbEac  = (stereoMode >= 1.5);

                if (isSbsEac)
                {
                    float oldGx = gx;
                    gx = gy;
                    gy = 2.0 - oldGx;
                    uv = float2(uv.y, 1.0 - uv.x);
                    if (eyeIndex == 1)
                    {
                        gx += 2.0;
                    }
                }
                else if (isTbEac && eyeIndex == 1)
                {
                    gy += 2.0;
                }

                float2 border = min(float2(2.0, 2.0) * _MainTex_TexelSize.xy, float2(0.01, 0.01));
                float2 faceSize;
                if (isSbsEac)
                {
                    faceSize = float2(0.25, (1.0 - 2.0 * border.y) / 3.0);
                }
                else if (isTbEac)
                {
                    faceSize = float2((1.0 - 2.0 * border.x) / 3.0, 0.25);
                }
                else
                {
                    faceSize = float2((1.0 - 2.0 * border.x) / 3.0, 0.5);
                }

                float2 uvStart = float2(gx, gy) * faceSize + border;
                float2 uvEnd = uvStart + faceSize + (isSbsEac ? float2(-2.0 * border.x, 0.0) : float2(0.0, -2.0 * border.y));

                float2 mpvUv = lerp(uvStart, uvEnd, saturate(uv));
                float2 unityUv = float2(mpvUv.x, 1.0 - mpvUv.y);

                clampMin = float2(min(uvStart.x, uvEnd.x), 1.0 - max(uvStart.y, uvEnd.y));
                clampMax = float2(max(uvStart.x, uvEnd.x), 1.0 - min(uvStart.y, uvEnd.y));
                return unityUv;
            }

            bool ComputeProjectedBaseUv(float2 meshUv, float3 localDir, int eyeIndex, out float2 baseUv)
            {
                float eyeSign = (_StereoMode > 0.5) ? ((eyeIndex == 0) ? 1.0 : -1.0) : 0.0;
                float convRad = eyeSign * _StereoConvergenceRad;
                float vertRad = eyeSign * _StereoVerticalRad;
                float invZoom = 1.0 / max(_DomeZoom, 0.5);

                baseUv = meshUv;

                // 0: 2D 平面/曲面巨幕
                if (_ProjectionMode < 0.5)
                {
                    baseUv.x += convRad * HVR_INV_PI;
                    baseUv.y += vertRad * HVR_INV_PI;
                    return (baseUv.x >= 0.0 && baseUv.x <= 1.0 && baseUv.y >= 0.0 && baseUv.y <= 1.0);
                }

                float3 dir = normalize(localDir);

                // 1: 180° 半球等距柱状
                if (_ProjectionMode < 1.5)
                {
                    if (dir.z < -0.15) return false;
                    float lon = atan2(dir.x, dir.z) * invZoom + convRad;
                    float lat = asin(clamp(dir.y, -1.0, 1.0)) * invZoom + vertRad;
                    if (lon < -HVR_HALF_PI || lon > HVR_HALF_PI || lat < -HVR_HALF_PI || lat > HVR_HALF_PI)
                    {
                        return false;
                    }
                    baseUv = float2((lon + HVR_HALF_PI) * HVR_INV_PI, (lat + HVR_HALF_PI) * HVR_INV_PI);
                    return true;
                }

                // 2: 360° 全景等距柱状 (含前向视野缩放 _DomeZoom)
                if (_ProjectionMode < 2.5)
                {
                    float3 zdir = ApplyForwardZoomToDir(dir, invZoom);
                    float lon = atan2(zdir.x, zdir.z) + convRad;
                    float lat = clamp(asin(clamp(zdir.y, -1.0, 1.0)) + vertRad, -HVR_HALF_PI, HVR_HALF_PI);
                    baseUv = float2(frac((lon + HVR_PI) * HVR_INV_TWO_PI), (lat + HVR_HALF_PI) * HVR_INV_PI);
                    return true;
                }

                // 3: 180°~220° 双鱼眼
                float3 rotDir = RotateDirYawPitch(dir, convRad, vertRad);
                float theta = acos(clamp(rotDir.z, -1.0, 1.0)) * invZoom;
                float halfFov = max(_FisheyeFovRad * 0.5, 0.001);
                float r = theta / halfFov;
                if (r > 1.0) return false;

                float phi = atan2(rotDir.y, rotDir.x);
                baseUv = float2(0.5, 0.5) + float2(cos(phi), sin(phi)) * (0.5 * r);
                return true;
            }

            float2 ApplyStereoPackingWithBounds(float2 baseUv, int eyeIndex, out float2 uvMin, out float2 uvMax)
            {
                float2 halfTexel = min(_MainTex_TexelSize.xy * 0.5, float2(0.01, 0.01));

                if (_StereoMode < 0.5)
                {
                    uvMin = halfTexel;
                    uvMax = 1.0 - halfTexel;
                    return clamp(baseUv, uvMin, uvMax);
                }

                if (_StereoMode < 1.5)
                {
                    uvMin = float2((eyeIndex == 0) ? halfTexel.x : (0.5 + halfTexel.x), halfTexel.y);
                    uvMax = float2((eyeIndex == 0) ? (0.5 - halfTexel.x) : (1.0 - halfTexel.x), 1.0 - halfTexel.y);
                    float u = ((eyeIndex == 0) ? 0.0 : 0.5) + baseUv.x * 0.5;
                    return clamp(float2(u, baseUv.y), uvMin, uvMax);
                }

                uvMin = float2(halfTexel.x, (eyeIndex == 0) ? (0.5 + halfTexel.y) : halfTexel.y);
                uvMax = float2(1.0 - halfTexel.x, (eyeIndex == 0) ? (1.0 - halfTexel.y) : (0.5 - halfTexel.y));
                float vFinal = ((eyeIndex == 0) ? 0.5 : 0.0) + baseUv.y * 0.5;
                return clamp(float2(baseUv.x, vFinal), uvMin, uvMax);
            }

            // 5-Fetch 9-Tap Fast Catmull-Rom Bicubic Spline Reconstruction (strictly clamped to single-eye bounds)
            float3 SampleCatmullRom5Tap(float2 uv, float2 uvMin, float2 uvMax)
            {
                float2 texSize = _MainTex_TexelSize.zw;
                float2 invTexSize = _MainTex_TexelSize.xy;

                float2 samplePos = uv * texSize;
                float2 texPos1 = floor(samplePos - 0.5) + 0.5;
                float2 f = samplePos - texPos1;

                float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
                float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
                float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
                float2 w3 = f * f * (-0.5 + 0.5 * f);

                float2 w12 = w1 + w2;
                float2 offset12 = w2 / max(w12, 1e-5);

                float2 tc0  = clamp((texPos1 - 1.0) * invTexSize, uvMin, uvMax);
                float2 tc3  = clamp((texPos1 + 2.0) * invTexSize, uvMin, uvMax);
                float2 tc12 = clamp((texPos1 + offset12) * invTexSize, uvMin, uvMax);

                float3 result = 0.0;
                result += tex2Dlod(_MainTex, float4(tc12.x, tc0.y,  0.0, 0.0)).rgb * (w12.x * w0.y);
                result += tex2Dlod(_MainTex, float4(tc0.x,  tc12.y, 0.0, 0.0)).rgb * (w0.x  * w12.y);
                result += tex2Dlod(_MainTex, float4(tc12.x, tc12.y, 0.0, 0.0)).rgb * (w12.x * w12.y);
                result += tex2Dlod(_MainTex, float4(tc3.x,  tc12.y, 0.0, 0.0)).rgb * (w3.x  * w12.y);
                result += tex2Dlod(_MainTex, float4(tc12.x, tc3.y,  0.0, 0.0)).rgb * (w12.x * w3.y);

                float norm = (w12.x * w0.y) + (w0.x * w12.y) + (w12.x * w12.y) + (w3.x * w12.y) + (w12.x * w3.y);
                return max(result / max(norm, 1e-5), 0.0);
            }

            // 4-Tap Rotated Grid Super-Sampling (RGSS) directly on Mip-0 along the screen-space UV Jacobian:
            // Eliminates 4K/8K minification shimmer & Unity VideoPlayer stale/blurry mipmap degradation
            // while clamping every tap strictly inside single-eye [uvMin, uvMax] bounds!
            float3 SampleRgss4TapMip0(float2 uv, float2 duv_dx, float2 duv_dy, float2 uvMin, float2 uvMax)
            {
                // Clamp derivative magnitude so 8K wide angles never over-blur across distant pixels
                float2 maxDuv = _MainTex_TexelSize.xy * 4.0;
                float2 dx = clamp(duv_dx, -maxDuv, maxDuv);
                float2 dy = clamp(duv_dy, -maxDuv, maxDuv);

                float2 uv0 = clamp(uv + dx *  0.375 + dy * -0.125, uvMin, uvMax);
                float2 uv1 = clamp(uv + dx * -0.375 + dy *  0.125, uvMin, uvMax);
                float2 uv2 = clamp(uv + dx *  0.125 + dy *  0.375, uvMin, uvMax);
                float2 uv3 = clamp(uv + dx * -0.125 + dy * -0.375, uvMin, uvMax);

                float3 c = 0.0;
                c += tex2Dlod(_MainTex, float4(uv0, 0.0, 0.0)).rgb;
                c += tex2Dlod(_MainTex, float4(uv1, 0.0, 0.0)).rgb;
                c += tex2Dlod(_MainTex, float4(uv2, 0.0, 0.0)).rgb;
                c += tex2Dlod(_MainTex, float4(uv3, 0.0, 0.0)).rgb;
                return c * 0.25;
            }

            // Adaptive Mip-0 Catmull-Rom Bicubic (magnification) + 4-Tap RGSS (4K/8K minification) + Perceptual sRGB AMD CAS
            // Returns perceptual sRGB [0..1] directly so ApplyPerceptualColorGradingAndDither avoids double gamma round-trips!
            float3 SampleVideoExtreme4070S(float2 uv, float2 uvMin, float2 uvMax)
            {
                float2 duv_dx = ddx(uv);
                float2 duv_dy = ddy(uv);
                // Suppress 360-degree longitude wrap-around derivative spikes so seams never blur
                if (abs(duv_dx.x) > 0.20) duv_dx.x = 0.0;
                if (abs(duv_dy.x) > 0.20) duv_dy.x = 0.0;
                if (abs(duv_dx.y) > 0.20) duv_dx.y = 0.0;
                if (abs(duv_dy.y) > 0.20) duv_dy.y = 0.0;

                float2 dpx_dx = duv_dx * _MainTex_TexelSize.zw;
                float2 dpx_dy = duv_dy * _MainTex_TexelSize.zw;
                float footprintSq = max(dot(dpx_dx, dpx_dx), dot(dpx_dy, dpx_dy));

                float3 eLin;
                if (footprintSq <= 0.65)
                {
                    eLin = SampleCatmullRom5Tap(uv, uvMin, uvMax);
                }
                else if (footprintSq < 1.25)
                {
                    float3 bicubic = SampleCatmullRom5Tap(uv, uvMin, uvMax);
                    float3 rgss = SampleRgss4TapMip0(uv, duv_dx, duv_dy, uvMin, uvMax);
                    float t = smoothstep(0.65, 1.25, footprintSq);
                    eLin = lerp(bicubic, rgss, t);
                }
                else
                {
                    eLin = SampleRgss4TapMip0(uv, duv_dx, duv_dy, uvMin, uvMax);
                }

                #ifndef UNITY_COLORSPACE_GAMMA
                    float3 e = LinearToGammaSpace(max(eLin, 0.0));
                #else
                    float3 e = saturate(eLin);
                #endif

                if (_Sharpness <= 0.005)
                {
                    return e;
                }

                // Pure Mip-0 perceptual-sRGB AMD FidelityFX CAS (halo-free peak curve, crisp detail without ghost edges!)
                float casStepScale = clamp(sqrt(max(footprintSq, 1.0)) * 0.5, 1.0, 1.5);
                float2 stepUv = _MainTex_TexelSize.xy * casStepScale;
                float3 bLin = tex2Dlod(_MainTex, float4(clamp(uv + float2(0.0, stepUv.y), uvMin, uvMax), 0.0, 0.0)).rgb;
                float3 dLin = tex2Dlod(_MainTex, float4(clamp(uv - float2(stepUv.x, 0.0), uvMin, uvMax), 0.0, 0.0)).rgb;
                float3 fLin = tex2Dlod(_MainTex, float4(clamp(uv + float2(stepUv.x, 0.0), uvMin, uvMax), 0.0, 0.0)).rgb;
                float3 hLin = tex2Dlod(_MainTex, float4(clamp(uv - float2(0.0, stepUv.y), uvMin, uvMax), 0.0, 0.0)).rgb;

                #ifndef UNITY_COLORSPACE_GAMMA
                    float3 b = LinearToGammaSpace(max(bLin, 0.0));
                    float3 d = LinearToGammaSpace(max(dLin, 0.0));
                    float3 f = LinearToGammaSpace(max(fLin, 0.0));
                    float3 h = LinearToGammaSpace(max(hLin, 0.0));
                #else
                    float3 b = saturate(bLin);
                    float3 d = saturate(dLin);
                    float3 f = saturate(fLin);
                    float3 h = saturate(hLin);
                #endif

                float3 mn = min(e, min(min(b, d), min(f, h)));
                float3 mx = max(e, max(max(b, d), max(f, h)));
                float3 amp = saturate(min(mn, 1.0 - mx) / max(mx, 1e-4));
                amp = sqrt(amp);

                float peak = -1.0 / lerp(9.0, 5.2, saturate(_Sharpness));
                float3 w = amp * peak;
                float3 rcpW = 1.0 / (1.0 + 4.0 * w);
                return saturate((e + (b + d + f + h) * w) * rcpW);
            }

            float3 ApplyPerceptualColorGradingAndDither(float3 perceptualSrgbColor, float2 screenPos)
            {
                float3 c = saturate(perceptualSrgbColor);

                c = pow(max(c, 0.0), 1.0 / max(_Gamma, 0.1));
                c = (c - 0.5) * _Contrast + 0.5 + _Brightness;

                float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
                c = lerp(float3(luma, luma, luma), c, _Saturation);
                c = saturate(c);

                // Sub-bit Interleaved Gradient Noise (IGN) eliminates 8-bit dark cinema banding
                float ign = frac(52.9829189 * frac(dot(screenPos, float2(0.06711056, 0.00583715)))) - 0.5;
                c = saturate(c + ign * (1.0 / 255.0));

                #ifndef UNITY_COLORSPACE_GAMMA
                    c = GammaToLinearSpace(c);
                #endif

                return c;
            }

            float4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                int eyeIndex = (int)unity_StereoEyeIndex;
                if (_StereoEyeOverride > 0.5 && _StereoEyeOverride < 1.5)
                {
                    eyeIndex = 0;
                }
                else if (_StereoEyeOverride >= 1.5)
                {
                    eyeIndex = 1;
                }

                if (_SwapEyes > 0.5)
                {
                    eyeIndex = 1 - eyeIndex;
                }

                float2 finalUv;
                float2 uvMin;
                float2 uvMax;

                // 4: YouTube EAC 360° (with _DomeZoom & SBS/TB Stereo EAC support)
                if (_ProjectionMode >= 3.5)
                {
                    float eyeSign = (_StereoMode > 0.5) ? ((eyeIndex == 0) ? 1.0 : -1.0) : 0.0;
                    float invZoom = 1.0 / max(_DomeZoom, 0.5);
                    float3 zoomed = ApplyForwardZoomToDir(normalize(i.localDir), invZoom);
                    float3 dir = RotateDirYawPitch(zoomed, eyeSign * _StereoConvergenceRad, eyeSign * _StereoVerticalRad);
                    finalUv = SampleEacProjection(dir, eyeIndex, _StereoMode, uvMin, uvMax);
                }
                else
                {
                    float2 baseUv;
                    if (!ComputeProjectedBaseUv(i.uv, i.localDir, eyeIndex, baseUv))
                    {
                        return float4(0.0, 0.0, 0.0, 1.0);
                    }
                    finalUv = ApplyStereoPackingWithBounds(baseUv, eyeIndex, uvMin, uvMax);
                }

                float3 sharpened = SampleVideoExtreme4070S(finalUv, uvMin, uvMax);
                float3 graded = ApplyPerceptualColorGradingAndDither(sharpened, i.pos.xy) * _Tint.rgb;
                return float4(graded, 1.0);
            }
            ENDCG
        }
    }

    Fallback Off
}
