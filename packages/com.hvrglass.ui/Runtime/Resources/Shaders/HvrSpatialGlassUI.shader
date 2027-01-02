Shader "HvrGlass/SpatialGlassUI"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (0.06, 0.075, 0.106, 0.86)

        _RectSize ("Rect Size (px)", Vector) = (240, 64, 0, 0)
        _CornerRadius ("Corner Radius (px)", Float) = 18.0
        _RimColor ("Rim Highlight Color", Color) = (1, 1, 1, 0.14)
        _RimWidth ("Rim Width (px)", Float) = 1.25
        _TopGlowBoost ("Top Rim Boost", Range(0, 2)) = 1.15

        _HoverUV ("Hover UV", Vector) = (0.5, 0.5, 0, 0)
        _HoverIntensity ("Hover Intensity", Range(0, 1)) = 0.0
        _HoverColor ("Hover Specular Color", Color) = (0.85, 0.95, 1.0, 0.22)
        _HoverRadius ("Hover Radius", Range(0.1, 1.5)) = 0.55
        _RimSpotRadius ("Rim Spotlight Radius (px)", Float) = 148.0

        _RippleUV ("Ripple UV", Vector) = (0.5, 0.5, 0, 0)
        _RippleProgress ("Ripple Progress", Range(0, 1)) = 0.0
        _RippleColor ("Ripple Color", Color) = (0.48, 0.84, 1.0, 0.36)

        _FlowBorderStrength ("Flow Border Strength", Range(0, 1)) = 0.0
        _FlowBorderSpeed ("Flow Border Speed", Float) = 2.0
        _FlowColorA ("Flow Border Color A", Color) = (0.204, 0.827, 0.600, 1.0)
        _FlowColorB ("Flow Border Color B", Color) = (0.353, 0.784, 0.980, 1.0)

        _AccentGlowColor ("Inner Accent Glow Color", Color) = (0.353, 0.784, 0.98, 0.14)
        _AccentGlowStrength ("Inner Accent Glow Strength", Range(0, 1)) = 0.0
        _GradientTopTint ("Top Gradient Tint", Color) = (1, 1, 1, 0.008)

        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
    }

    SubShader
    {
        Tags
        {
            "Queue"="Transparent"
            "IgnoreProjector"="True"
            "RenderType"="Transparent"
            "PreviewType"="Plane"
            "CanUseSpriteAtlas"="True"
        }

        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend SrcAlpha OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Pass
        {
            Name "HvrSpatialGlass"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ UNITY_UI_CLIP_RECT

            #include "UnityCG.cginc"
            #include "UnityUI.cginc"

            struct appdata_t
            {
                float4 vertex   : POSITION;
                float4 color    : COLOR;
                float2 texcoord : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex        : SV_POSITION;
                fixed4 color         : COLOR;
                float2 uv            : TEXCOORD0;
                float4 worldPosition : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            fixed4 _Color;
            float4 _ClipRect;

            float4 _RectSize;
            float _CornerRadius;
            fixed4 _RimColor;
            float _RimWidth;
            float _TopGlowBoost;

            float4 _HoverUV;
            float _HoverIntensity;
            fixed4 _HoverColor;
            float _HoverRadius;
            float _RimSpotRadius;

            float4 _RippleUV;
            float _RippleProgress;
            fixed4 _RippleColor;

            float _FlowBorderStrength;
            float _FlowBorderSpeed;
            fixed4 _FlowColorA;
            fixed4 _FlowColorB;

            fixed4 _AccentGlowColor;
            float _AccentGlowStrength;
            fixed4 _GradientTopTint;

            v2f vert(appdata_t v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.worldPosition = v.vertex;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord;
                o.color = v.color * _Color;
                return o;
            }

            // Analytical SDF for rounded box in pixel space
            float sdRoundedBox(float2 p, float2 halfSize, float radius)
            {
                float r = clamp(radius, 0.0, min(halfSize.x, halfSize.y));
                float2 q = abs(p) - (halfSize - float2(r, r));
                return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float2 sz = max(_RectSize.xy, float2(4.0, 4.0));
                float2 halfSz = sz * 0.5;
                float2 p = (i.uv - 0.5) * sz;

                float dist = sdRoundedBox(p, halfSz, _CornerRadius);
                float aa = max(fwidth(dist), 0.75);
                float shapeAlpha = 1.0 - smoothstep(-aa, aa, dist);
                if (shapeAlpha <= 0.001)
                {
                    discard;
                }

                // Base dark obsidian frosted glass with subtle Linear-calibrated vertical sheen
                fixed4 baseCol = i.color;
                float vertGrad = smoothstep(0.0, 1.0, i.uv.y);
                baseCol.rgb += _GradientTopTint.rgb * _GradientTopTint.a * (vertGrad * 0.85 + 0.15);

                // Optional radial inner accent glow (Linear-calibrated so dark obsidian cards stay rich & deep)
                if (_AccentGlowStrength > 0.001)
                {
                    float2 accentPos = float2(0.28, 0.74);
                    float dAcc = length((i.uv - accentPos) * float2(sz.x / max(sz.y, 1.0), 1.0));
                    float accMask = exp(-dAcc * dAcc * 2.4) * _AccentGlowStrength;
                    baseCol.rgb += _AccentGlowColor.rgb * (_AccentGlowColor.a * 0.16) * accMask;
                }

                // visionOS Specular Pointer Hover Sheen (subtle optical glint in Linear space)
                if (_HoverIntensity > 0.001)
                {
                    float aspect = sz.x / max(sz.y, 1.0);
                    float2 delta = (i.uv - _HoverUV.xy) * float2(aspect, 1.0);
                    float rad = max(_HoverRadius, 0.15);
                    float hoverDist = length(delta) / rad;
                    float sheen = saturate(1.0 - hoverDist);
                    sheen = sheen * sheen * _HoverIntensity;
                    baseCol.rgb += _HoverColor.rgb * (_HoverColor.a * 0.18) * sheen;
                }

                // UI Atlas #76 Ripple Effect: optical click wave expanding from raycast hit UV
                if (_RippleProgress > 0.001 && _RippleProgress < 0.999)
                {
                    float2 rippleP = (_RippleUV.xy - 0.5) * sz;
                    float maxRad = length(sz) * 0.62;
                    float rDist = length(p - rippleP);
                    float eased = 1.0 - pow(1.0 - _RippleProgress, 3.0);
                    float ringCenter = eased * maxRad;
                    float ringWidth = lerp(20.0, 44.0, eased);
                    float ring = exp(-pow((rDist - ringCenter) / max(ringWidth, 1.0), 2.0));
                    float fade = (1.0 - _RippleProgress) * (1.0 - _RippleProgress);
                    baseCol.rgb += _RippleColor.rgb * (_RippleColor.a * 0.42) * ring * fade;
                }

                // Crisp 1.25px specular glass rim + UI Atlas #134 Spotlight Border near pointer
                float rimMask = smoothstep(-_RimWidth - aa, -_RimWidth * 0.25, dist) * shapeAlpha;
                float topFactor = lerp(0.45, 1.0 + _TopGlowBoost * 0.45, pow(vertGrad, 2.2));
                float spotRim = 0.0;
                if (_HoverIntensity > 0.001)
                {
                    float2 hoverP = (_HoverUV.xy - 0.5) * sz;
                    float edgeDistPx = length(p - hoverP);
                    float spotFalloff = saturate(1.0 - edgeDistPx / max(_RimSpotRadius, 44.0));
                    spotRim = spotFalloff * spotFalloff * _HoverIntensity;
                }
                float rimAlpha = saturate(_RimColor.a * topFactor * (1.0 + _HoverIntensity * 0.18) * 0.42);
                baseCol.rgb = lerp(baseCol.rgb, _RimColor.rgb, rimMask * rimAlpha);
                if (spotRim > 0.001)
                {
                    baseCol.rgb += _HoverColor.rgb * rimMask * spotRim * 0.42;
                }

                // UI Atlas #245 Animated Gradient Border (conic flow strictly masked to glass edge, ideal for AI Voice HUD)
                if (_FlowBorderStrength > 0.001)
                {
                    float angle = atan2(p.y, p.x);
                    float phase = angle + _Time.y * _FlowBorderSpeed;
                    float wave = 0.5 + 0.5 * sin(phase);
                    float highlightArc = pow(0.5 + 0.5 * cos(phase), 3.0);
                    float3 flowCol = lerp(_FlowColorA.rgb, _FlowColorB.rgb, wave);
                    float flowRim = smoothstep(-(_RimWidth + 0.85) - aa, -_RimWidth * 0.15, dist) * shapeAlpha;
                    baseCol.rgb += flowCol * flowRim * _FlowBorderStrength * (0.20 + 0.44 * highlightArc);
                }

                fixed4 outCol = fixed4(baseCol.rgb, baseCol.a * shapeAlpha);

                #ifdef UNITY_UI_CLIP_RECT
                outCol.a *= UnityGet2DClipping(i.worldPosition.xy, _ClipRect);
                #endif

                return outCol;
            }
            ENDCG
        }
    }
}
