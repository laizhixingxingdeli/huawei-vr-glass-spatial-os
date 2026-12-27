Shader "HvrGlass/SpatialReticle"
{
    Properties
    {
        _CoreColor ("Core Color", Color) = (1, 1, 1, 0.98)
        _OutlineColor ("Dark Outline Color", Color) = (0.04, 0.06, 0.10, 0.88)
        _ProgressColor ("Recenter Ring Color", Color) = (0.353, 0.784, 0.98, 1.0)
        _Progress01 ("Recenter Progress 0..1", Range(0, 1)) = 0.0
        _HoverScale ("Hover Boost 0..1", Range(0, 1)) = 0.0
        _Opacity ("Global Opacity", Range(0, 1)) = 1.0
    }

    SubShader
    {
        Tags { "Queue"="Overlay" "IgnoreProjector"="True" "RenderType"="Transparent" }
        Cull Off
        Lighting Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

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
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            fixed4 _CoreColor;
            fixed4 _OutlineColor;
            fixed4 _ProgressColor;
            float _Progress01;
            float _HoverScale;
            float _Opacity;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float2 p = (i.uv - 0.5) * 2.0;
                float r = length(p);
                float aa = max(fwidth(r), 0.03);

                // Dual-layer high-contrast cursor: crisp white core + dark outline halo
                float coreRadius = lerp(0.24, 0.30, _HoverScale);
                float outlineRadius = coreRadius + 0.14;

                float coreMask = 1.0 - smoothstep(coreRadius - aa, coreRadius + aa, r);
                float outlineMask = (1.0 - smoothstep(outlineRadius - aa, outlineRadius + aa, r)) * (1.0 - coreMask);

                fixed4 col = fixed4(0, 0, 0, 0);
                col.rgb = _OutlineColor.rgb * outlineMask + _CoreColor.rgb * coreMask;
                col.a = _OutlineColor.a * outlineMask + _CoreColor.a * coreMask;

                // Subtle outer halo when hovering interactive UI
                if (_HoverScale > 0.05 && _Progress01 <= 0.01)
                {
                    float hoverRing = (1.0 - smoothstep(0.055, 0.055 + aa, abs(r - 0.58))) * _HoverScale * 0.55;
                    col.rgb = lerp(col.rgb, _ProgressColor.rgb, hoverRing);
                    col.a = max(col.a, hoverRing * 0.85);
                }

                // Clockwise ice-blue circular progress ring while holding Middle Click to Recenter
                if (_Progress01 > 0.01)
                {
                    float ringBand = 1.0 - smoothstep(0.085, 0.085 + aa, abs(r - 0.72));
                    // Angle clockwise starting from top (12 o'clock)
                    float angle = atan2(p.x, p.y); // -PI..PI, 0 at +Y
                    float cw01 = frac(angle / 6.2831853 + 1.0);
                    float arcMask = step(cw01, saturate(_Progress01));

                    // Faint background track ring
                    float trackAlpha = ringBand * 0.25;
                    col.rgb = lerp(col.rgb, float3(1, 1, 1), trackAlpha);
                    col.a = max(col.a, trackAlpha);

                    // Active ice-blue progress arc
                    float progAlpha = ringBand * arcMask;
                    col.rgb = lerp(col.rgb, _ProgressColor.rgb, progAlpha);
                    col.a = max(col.a, progAlpha * _ProgressColor.a);
                }

                col.a *= _Opacity;
                if (col.a <= 0.005) discard;
                return col;
            }
            ENDCG
        }
    }
}
