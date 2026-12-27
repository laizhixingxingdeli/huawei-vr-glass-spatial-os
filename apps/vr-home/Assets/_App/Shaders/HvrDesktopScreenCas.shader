Shader "HvrGlass/DesktopScreenCas"
{
    Properties
    {
        _MainTex ("Desktop BGRA Texture", 2D) = "black" {}
        _Brightness ("Brightness", Range(0.5, 1.5)) = 1.0
        _Contrast ("Contrast", Range(0.7, 1.4)) = 1.02
        _Sharpness ("CAS Sharpness", Range(0.0, 1.0)) = 0.55
        _FlipY ("Flip Y (DXGI Top-Down)", Float) = 1.0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry+50" }
        Cull Off
        ZWrite On
        ZTest LEqual

        Pass
        {
            CGPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _Brightness;
            float _Contrast;
            float _Sharpness;
            float _FlipY;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                if (_FlipY > 0.5)
                {
                    o.uv.y = 1.0 - o.uv.y;
                }
                return o;
            }

            // Pure Mip-0 4-Tap Rotated Grid Super-Sampling (RGSS):
            // Crisp 2.5K/4K desktop & browser text directly from Texture2D without Graphics.Blit or mipmap RT overhead!
            float3 SampleRgssMip0(float2 uv, float2 duv_dx, float2 duv_dy)
            {
                float2 maxD = _MainTex_TexelSize.xy * 3.0;
                float2 dx = clamp(duv_dx, -maxD, maxD);
                float2 dy = clamp(duv_dy, -maxD, maxD);
                float2 c0 = saturate(uv + dx *  0.375 + dy * -0.125);
                float2 c1 = saturate(uv + dx * -0.375 + dy *  0.125);
                float2 c2 = saturate(uv + dx *  0.125 + dy *  0.375);
                float2 c3 = saturate(uv + dx * -0.125 + dy * -0.375);
                float3 acc = 0.0;
                acc += tex2Dlod(_MainTex, float4(c0, 0.0, 0.0)).rgb;
                acc += tex2Dlod(_MainTex, float4(c1, 0.0, 0.0)).rgb;
                acc += tex2Dlod(_MainTex, float4(c2, 0.0, 0.0)).rgb;
                acc += tex2Dlod(_MainTex, float4(c3, 0.0, 0.0)).rgb;
                return acc * 0.25;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float2 uv = saturate(i.uv);
                float2 duv_dx = ddx(uv);
                float2 duv_dy = ddy(uv);
                float2 dpx_dx = duv_dx * _MainTex_TexelSize.zw;
                float2 dpx_dy = duv_dy * _MainTex_TexelSize.zw;
                float footprintSq = max(dot(dpx_dx, dpx_dx), dot(dpx_dy, dpx_dy));

                float3 c = (footprintSq > 1.05)
                    ? SampleRgssMip0(uv, duv_dx, duv_dy)
                    : tex2Dlod(_MainTex, float4(uv, 0.0, 0.0)).rgb;

                if (_Sharpness > 0.01)
                {
                    float2 t = _MainTex_TexelSize.xy * clamp(sqrt(max(footprintSq, 1.0)) * 0.5, 1.0, 1.8);
                    float3 n = tex2Dlod(_MainTex, float4(saturate(uv + float2(0.0, -t.y)), 0.0, 0.0)).rgb;
                    float3 s = tex2Dlod(_MainTex, float4(saturate(uv + float2(0.0,  t.y)), 0.0, 0.0)).rgb;
                    float3 w = tex2Dlod(_MainTex, float4(saturate(uv + float2(-t.x, 0.0)), 0.0, 0.0)).rgb;
                    float3 e = tex2Dlod(_MainTex, float4(saturate(uv + float2( t.x, 0.0)), 0.0, 0.0)).rgb;

                    float3 mn = min(c, min(min(n, s), min(w, e)));
                    float3 mx = max(c, max(max(n, s), max(w, e)));
                    float3 amp = saturate(min(mn, 1.0 - mx) / max(mx, 1e-4));
                    amp = sqrt(amp);
                    float3 weight = -amp * lerp(0.0, 0.18, saturate(_Sharpness));
                    c = saturate((c + (n + s + w + e) * weight) / (1.0 + 4.0 * weight));
                }

                // Perceptual gamma-space contrast & brightness so dark grays stay rich in Linear color space
                #ifndef UNITY_COLORSPACE_GAMMA
                    c = LinearToGammaSpace(max(c, 0.0));
                #endif
                c = saturate(((c - 0.5) * _Contrast + 0.5) * _Brightness);
                #ifndef UNITY_COLORSPACE_GAMMA
                    c = GammaToLinearSpace(c);
                #endif

                return fixed4(c, 1.0);
            }
            ENDCG
        }
    }
}
