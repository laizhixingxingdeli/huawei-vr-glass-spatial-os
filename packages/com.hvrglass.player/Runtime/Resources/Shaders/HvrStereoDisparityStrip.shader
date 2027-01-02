// =============================================================================
// HvrStereoDisparityStrip.shader
// 轻量级视线中心左右眼水平亮度条提取着色器（供 VrStereoAutofocusEngine 实时自动防斗鸡眼使用）：
// 将当前注视方向周围 ±18°×±4° 的左右眼亮度分别写入 128×8 极小纹理的 R（左眼）与 G（右眼）通道，
// 天然免疫 Direct3D 11 与 OpenGL 的垂直翻转差异，供 AsyncGPUReadback 零卡顿异步回读并计算 NCC 视差。
// =============================================================================
Shader "HvrApps/VrPlayer/StereoDisparityStrip"
{
    Properties
    {
        _MainTex ("Video Texture", 2D) = "black" {}
        _ProjectionMode ("Projection Mode", Float) = 1
        _StereoMode ("Stereo Mode", Float) = 1
        _SwapEyes ("Swap Eyes", Float) = 0
        _FisheyeFovRad ("Fisheye FOV (Rad)", Float) = 3.14159265
        _DomeZoom ("Dome Zoom", Float) = 1.0
        _GazeCenter ("Gaze Center (LonRad, LatRad, HalfSpanRad, HalfVertRad)", Vector) = (0, 0, 0.314159, 0.07)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            #define HVR_PI          3.14159265359
            #define HVR_HALF_PI     1.57079632679
            #define HVR_INV_PI      0.31830988618
            #define HVR_INV_TWO_PI  0.15915494309

            sampler2D _MainTex;
            float _ProjectionMode;
            float _StereoMode;
            float _SwapEyes;
            float _FisheyeFovRad;
            float _DomeZoom;
            float4 _GazeCenter; // x=lonRad, y=latRad, z=halfLonSpanRad, w=halfLatSpanRad

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float2 PackEyeUv(float2 baseUv, int eyeIndex)
            {
                baseUv = saturate(baseUv);
                if (_StereoMode < 0.5) return baseUv;
                if (_StereoMode < 1.5)
                {
                    return float2(((eyeIndex == 0) ? 0.0 : 0.5) + baseUv.x * 0.5, baseUv.y);
                }
                return float2(baseUv.x, ((eyeIndex == 0) ? 0.5 : 0.0) + baseUv.y * 0.5);
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float lon = _GazeCenter.x + (i.uv.x * 2.0 - 1.0) * _GazeCenter.z;
                float lat = clamp(_GazeCenter.y + (i.uv.y * 2.0 - 1.0) * _GazeCenter.w, -HVR_HALF_PI + 0.02, HVR_HALF_PI - 0.02);
                float invZoom = 1.0 / max(_DomeZoom, 0.5);

                float2 baseUv = float2(0.5, 0.5);
                if (_ProjectionMode < 0.5)
                {
                    // Flat 2D: 与主 Shader baseUv.x += convRad * HVR_INV_PI 严格保持同一角尺度 (±0.10 UV = ±18°)
                    float halfSpanUv = _GazeCenter.z * HVR_INV_PI;
                    baseUv = float2(
                        0.5 + (i.uv.x * 2.0 - 1.0) * halfSpanUv,
                        0.5 + (i.uv.y * 2.0 - 1.0) * 0.06
                    );
                }
                else if (_ProjectionMode < 1.5)
                {
                    baseUv = float2(
                        (lon * invZoom + HVR_HALF_PI) * HVR_INV_PI,
                        (lat * invZoom + HVR_HALF_PI) * HVR_INV_PI
                    );
                }
                else if (_ProjectionMode < 2.5)
                {
                    baseUv = float2(
                        frac((lon + HVR_PI) * HVR_INV_TWO_PI),
                        (lat + HVR_HALF_PI) * HVR_INV_PI
                    );
                }
                else
                {
                    float cosLat = cos(lat);
                    float3 dir = float3(cosLat * sin(lon), sin(lat), cosLat * cos(lon));
                    float theta = acos(clamp(dir.z, -1.0, 1.0)) * invZoom;
                    float r = theta / max(_FisheyeFovRad * 0.5, 0.001);
                    float phi = atan2(dir.y, dir.x);
                    baseUv = float2(0.5, 0.5) + float2(cos(phi), sin(phi)) * (0.5 * saturate(r));
                }

                int leftEye = (_SwapEyes > 0.5) ? 1 : 0;
                int rightEye = 1 - leftEye;

                half3 colL = tex2Dlod(_MainTex, float4(PackEyeUv(baseUv, leftEye), 0.0, 0.0)).rgb;
                half3 colR = tex2Dlod(_MainTex, float4(PackEyeUv(baseUv, rightEye), 0.0, 0.0)).rgb;

                half lumaL = dot(colL, half3(0.299h, 0.587h, 0.114h));
                half lumaR = dot(colR, half3(0.299h, 0.587h, 0.114h));
                // B channel encodes normalized UV.y (0=bottom/low lat -> 1=top/high lat) so CPU readback auto-detects D3D11/GL Y orientation!
                return fixed4(lumaL, lumaR, i.uv.y, 1.0);
            }
            ENDCG
        }
    }
}
