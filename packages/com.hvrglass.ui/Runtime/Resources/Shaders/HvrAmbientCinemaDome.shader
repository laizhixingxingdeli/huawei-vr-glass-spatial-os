Shader "HvrGlass/AmbientCinemaDome"
{
    Properties
    {
        _ZenithColor ("Zenith Color", Color) = (0.012, 0.016, 0.028, 1)
        _HorizonColor ("Horizon Color", Color) = (0.032, 0.044, 0.072, 1)
        _NadirColor ("Nadir Color", Color) = (0.014, 0.018, 0.028, 1)
        _GlowColor ("Ambient Screen Glow Color", Color) = (0.28, 0.56, 0.86, 1)
        _GlowDirection ("Glow Direction", Vector) = (0, 0.05, 1, 0)
        _GlowIntensity ("Glow Intensity", Range(0, 1)) = 0.28
        _AuroraIntensity ("Aurora Veil Intensity", Range(0, 1)) = 0.0
        _DimFactor ("Global Dim Factor", Range(0, 1)) = 1.0
    }

    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Cull Front
        Lighting Off
        ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 localDir : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            fixed4 _ZenithColor;
            fixed4 _HorizonColor;
            fixed4 _NadirColor;
            fixed4 _GlowColor;
            float4 _GlowDirection;
            float _GlowIntensity;
            float _AuroraIntensity;
            float _DimFactor;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.localDir = normalize(v.vertex.xyz);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float3 dir = normalize(i.localDir);
                float y = dir.y;

                float3 skyCol;
                if (y >= 0.0)
                {
                    float t = pow(saturate(y), 0.58);
                    skyCol = lerp(_HorizonColor.rgb, _ZenithColor.rgb, t);
                }
                else
                {
                    float t = pow(saturate(-y), 0.65);
                    skyCol = lerp(_HorizonColor.rgb, _NadirColor.rgb, t);
                }

                // Soft Cinema Ambient Glow radiating subtly behind the active screen
                float3 glowDir = normalize(_GlowDirection.xyz + float3(0, 0, 0.0001));
                float align = saturate(dot(dir, glowDir));
                float halo = pow(align, 3.6) * _GlowIntensity;
                skyCol += _GlowColor.rgb * halo;

                // UI Atlas #211 Aurora Veil: ultra-low-luminance slow oceanic aurora curtains (zero Pancake glare)
                if (_AuroraIntensity > 0.001 && y > 0.005)
                {
                    float az = atan2(dir.x, dir.z);
                    float tA = _Time.y * 0.12;
                    float c1 = sin(az * 2.0 + tA + sin(az * 3.0 - tA * 0.7) * 0.75);
                    float c2 = sin(az * 3.0 - tA * 0.8 + cos(az * 2.0 + tA * 0.5) * 0.65);
                    float band1Y = 0.22 + 0.075 * c1;
                    float band2Y = 0.35 + 0.095 * c2;
                    float veil1 = exp(-pow((y - band1Y) / 0.125, 2.0)) * (0.55 + 0.45 * sin(az * 4.0 + tA * 1.3));
                    float veil2 = exp(-pow((y - band2Y) / 0.155, 2.0)) * (0.55 + 0.45 * cos(az * 3.0 - tA * 1.0));
                    float horizonFade = smoothstep(0.01, 0.15, y) * (1.0 - smoothstep(0.46, 0.78, y));
                    float3 auroraCol = float3(0.042, 0.140, 0.225) * veil1 + float3(0.080, 0.062, 0.200) * veil2;
                    skyCol += auroraCol * horizonFade * _AuroraIntensity * 0.22;
                }

                // Subtle dither to eliminate 8-bit dark-gradient banding in CV10 pancake optics
                float dither = frac(sin(dot(i.pos.xy, float2(12.9898, 78.233))) * 43758.5453) - 0.5;
                skyCol = max(0.0, skyCol * _DimFactor + dither * (1.0 / 255.0));

                return fixed4(skyCol, 1.0);
            }
            ENDCG
        }
    }
}
