Shader "HvrGlass/BinocularCalibrationChart"
{
    Properties
    {
        _Mode ("Calibration Step (0=Focus 1=Nonius 2=Grid 3=SizeMatch)", Float) = 1
        _Alpha ("Opacity", Range(0, 1)) = 0.97
        _StereoPreviewBoth ("Preview Both Eyes On Mono", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "Queue"="Transparent-15"
            "IgnoreProjector"="True"
            "RenderType"="Transparent"
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest LEqual
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "HvrBinocularChart"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float _Mode;
            float _Alpha;
            float _StereoPreviewBoth;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float segMask(float2 p, float2 a, float2 b, float halfWidth)
            {
                float2 pa = p - a;
                float2 ba = b - a;
                float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-6));
                float d = length(pa - ba * h);
                float aa = max(fwidth(d), 0.0012);
                return 1.0 - smoothstep(halfWidth - aa, halfWidth + aa, d);
            }

            float ringMask(float r, float radius, float halfWidth)
            {
                float d = abs(r - radius);
                float aa = max(fwidth(r), 0.0012);
                return 1.0 - smoothstep(halfWidth - aa, halfWidth + aa, d);
            }

            float boxBorderMask(float2 p, float2 halfSize, float halfWidth)
            {
                float2 q = abs(p) - halfSize;
                float d = abs(length(max(q, 0.0)) + min(max(q.x, q.y), 0.0));
                float aa = max(fwidth(d), 0.0012);
                return 1.0 - smoothstep(halfWidth - aa, halfWidth + aa, d);
            }

            // Minimal crisp vector glyphs 'L' and 'R' for eye identification
            float glyphL(float2 p, float2 origin, float sz)
            {
                float2 q = (p - origin) / sz;
                float m = segMask(q, float2(-0.35, 0.55), float2(-0.35, -0.55), 0.11);
                m = max(m, segMask(q, float2(-0.35, -0.55), float2(0.38, -0.55), 0.11));
                return m;
            }

            float glyphR(float2 p, float2 origin, float sz)
            {
                float2 q = (p - origin) / sz;
                float m = segMask(q, float2(-0.35, 0.55), float2(-0.35, -0.55), 0.11);
                m = max(m, segMask(q, float2(-0.35, 0.55), float2(0.28, 0.55), 0.11));
                m = max(m, segMask(q, float2(0.28, 0.55), float2(0.28, 0.02), 0.11));
                m = max(m, segMask(q, float2(-0.35, 0.02), float2(0.28, 0.02), 0.11));
                m = max(m, segMask(q, float2(-0.02, 0.02), float2(0.38, -0.55), 0.11));
                return m;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                // p in [-1, +1] x [-1, +1], +Y is UP, +X is RIGHT
                float2 p = i.uv * 2.0 - 1.0;
                float r = length(p);

                // Rounded dark obsidian board with clean outer edge
                float2 boardQ = abs(p) - float2(0.96, 0.96);
                float boardD = length(max(boardQ, 0.0)) + min(max(boardQ.x, boardQ.y), 0.0) - 0.025;
                float boardAa = max(fwidth(boardD), 0.002);
                float boardAlpha = 1.0 - smoothstep(-boardAa, boardAa, boardD);
                if (boardAlpha <= 0.001) discard;

                float3 col = lerp(float3(0.024, 0.032, 0.048), float3(0.012, 0.016, 0.025), saturate(r * 0.85));
                const float3 colWhite  = float3(0.95, 0.97, 1.00);
                const float3 colSoft   = float3(0.32, 0.39, 0.50);
                const float3 colCyan   = float3(0.22, 0.82, 1.00);  // Left eye
                const float3 colAmber  = float3(1.00, 0.58, 0.18);  // Right eye
                const float3 colGreen  = float3(0.24, 0.88, 0.62);

                bool showLeft  = (_StereoPreviewBoth > 0.5) || (unity_StereoEyeIndex == 0);
                bool showRight = (_StereoPreviewBoth > 0.5) || (unity_StereoEyeIndex == 1);

                // Subtle outer rim frame
                float outerRim = boxBorderMask(p, float2(0.955, 0.955), 0.0035);
                col = lerp(col, colSoft, outerRim * 0.55);

                if (_Mode < 0.5)
                {
                    // ======== MODE 0: Single-Eye Focus & Resolution Target ========
                    // Siemens radial star in center (r in [0.02, 0.24])
                    float ang = atan2(p.y, p.x);
                    float spokes = smoothstep(-0.08, 0.08, sin(ang * 24.0));
                    float starMask = smoothstep(0.018, 0.026, r) * (1.0 - smoothstep(0.225, 0.238, r));
                    col = lerp(col, colWhite, spokes * starMask * 0.88);

                    // Concentric focus rings
                    col = lerp(col, colCyan,  ringMask(r, 0.24, 0.003) * 0.85);
                    col = lerp(col, colWhite, ringMask(r, 0.48, 0.003) * 0.72);
                    col = lerp(col, colSoft,  ringMask(r, 0.74, 0.003) * 0.65);

                    // Center dot + cross
                    float dotM = 1.0 - smoothstep(0.012, 0.018, r);
                    col = lerp(col, colGreen, dotM);
                    col = lerp(col, colSoft, segMask(p, float2(-0.88, 0.0), float2(-0.26, 0.0), 0.0022) * 0.55);
                    col = lerp(col, colSoft, segMask(p, float2( 0.26, 0.0), float2( 0.88, 0.0), 0.0022) * 0.55);
                    col = lerp(col, colSoft, segMask(p, float2(0.0, -0.88), float2(0.0, -0.26), 0.0022) * 0.55);
                    col = lerp(col, colSoft, segMask(p, float2(0.0,  0.26), float2(0.0,  0.88), 0.0022) * 0.55);

                    // High-frequency horizontal & vertical resolution bar blocks (N/S/E/W)
                    float2 bN = p - float2(0.0, 0.58);
                    if (abs(bN.x) < 0.20 && abs(bN.y) < 0.075)
                    {
                        float bars = step(0.5, frac((bN.x + 0.20) * 58.0));
                        col = lerp(col, colWhite, bars * 0.92);
                    }
                    float2 bS = p - float2(0.0, -0.58);
                    if (abs(bS.x) < 0.20 && abs(bS.y) < 0.075)
                    {
                        float bars = step(0.5, frac((bS.y + 0.075) * 58.0));
                        col = lerp(col, colWhite, bars * 0.92);
                    }
                    float2 bW = p - float2(-0.58, 0.0);
                    if (abs(bW.x) < 0.085 && abs(bW.y) < 0.18)
                    {
                        float bars = step(0.5, frac((bW.x + 0.085) * 34.0));
                        col = lerp(col, colWhite, bars * 0.90);
                    }
                    float2 bE = p - float2(0.58, 0.0);
                    if (abs(bE.x) < 0.085 && abs(bE.y) < 0.18)
                    {
                        float bars = step(0.5, frac((bE.y + 0.18) * 34.0));
                        col = lerp(col, colWhite, bars * 0.90);
                    }
                }
                else if (_Mode < 1.5)
                {
                    // ======== MODE 1: Dichoptic Nonius Vernier Crosshair (Zero-Strain Binocular Alignment!) ========
                    // Shared binocular anchor rings & corner brackets (keeps fixation gently steady without forcing inner cross!)
                    col = lerp(col, colWhite, ringMask(r, 0.56, 0.0038) * 0.78);
                    col = lerp(col, colSoft,  ringMask(r, 0.12, 0.0022) * 0.50);
                    col = lerp(col, colSoft,  boxBorderMask(p, float2(0.76, 0.76), 0.0025) * 0.45);

                    // Shared tiny outer tick marks at 12/6/9/3 o'clock outside the ring
                    col = lerp(col, colSoft, segMask(p, float2(0.0,  0.58), float2(0.0,  0.66), 0.003) * 0.65);
                    col = lerp(col, colSoft, segMask(p, float2(0.0, -0.58), float2(0.0, -0.66), 0.003) * 0.65);
                    col = lerp(col, colSoft, segMask(p, float2(-0.58, 0.0), float2(-0.66, 0.0), 0.003) * 0.65);
                    col = lerp(col, colSoft, segMask(p, float2( 0.58, 0.0), float2( 0.66, 0.0), 0.003) * 0.65);

                    // LEFT EYE ONLY (Cyan): TOP vertical bar + LEFT horizontal bar + 'L' badge
                    if (showLeft)
                    {
                        float lVert = segMask(p, float2(0.0, 0.045), float2(0.0, 0.50), 0.0055);
                        float lHorz = segMask(p, float2(-0.50, 0.0), float2(-0.045, 0.0), 0.0055);
                        float lChar = glyphL(p, float2(-0.28, 0.28), 0.095);
                        float lMask = max(max(lVert, lHorz), lChar);
                        col = lerp(col, colCyan, lMask);
                    }

                    // RIGHT EYE ONLY (Amber): BOTTOM vertical bar + RIGHT horizontal bar + 'R' badge
                    if (showRight)
                    {
                        float rVert = segMask(p, float2(0.0, -0.045), float2(0.0, -0.50), 0.0055);
                        float rHorz = segMask(p, float2(0.045, 0.0), float2(0.50, 0.0), 0.0055);
                        float rChar = glyphR(p, float2(0.28, -0.28), 0.095);
                        float rMask = max(max(rVert, rHorz), rChar);
                        col = lerp(col, colAmber, rMask);
                    }
                }
                else if (_Mode < 2.5)
                {
                    // ======== MODE 2: Architectural Distortion (k1) & Real-Scale FOV Grid ========
                    // Crisp 12x12 uniform grid lines
                    float2 g = abs(frac((p * 0.5 + 0.5) * 12.0 + 0.5) - 0.5);
                    float2 dg = max(fwidth(p * 6.0), float2(0.008, 0.008));
                    float gx = 1.0 - smoothstep(0.025 - dg.x, 0.025 + dg.x, g.x);
                    float gy = 1.0 - smoothstep(0.025 - dg.y, 0.025 + dg.y, g.y);
                    float gridMask = max(gx, gy);
                    col = lerp(col, colWhite, gridMask * 0.62);

                    // Diagonal reference lines to catch barrel/pincushion bow immediately
                    float diag1 = segMask(p, float2(-0.92, -0.92), float2(0.92,  0.92), 0.0025);
                    float diag2 = segMask(p, float2(-0.92,  0.92), float2(0.92, -0.92), 0.0025);
                    col = lerp(col, colSoft, max(diag1, diag2) * 0.65);

                    // Bright center cross + outer straightness frame + inner sweet-spot square
                    col = lerp(col, colCyan,  boxBorderMask(p, float2(0.8333, 0.8333), 0.0055) * 0.92);
                    col = lerp(col, colGreen, boxBorderMask(p, float2(0.50, 0.50), 0.0045) * 0.88);
                    col = lerp(col, colWhite, segMask(p, float2(-0.92, 0.0), float2(0.92, 0.0), 0.004) * 0.85);
                    col = lerp(col, colWhite, segMask(p, float2(0.0, -0.92), float2(0.0, 0.92), 0.004) * 0.85);
                    col = lerp(col, colWhite, ringMask(r, 0.50, 0.0035) * 0.72);
                }
                else
                {
                    // ======== MODE 3: Aniseikonia (L/R Size Match) + Stereo Depth Check ========
                    // Shared center fusion target + outer guide ring
                    col = lerp(col, colWhite, 1.0 - smoothstep(0.015, 0.022, r));
                    col = lerp(col, colSoft,  ringMask(r, 0.68, 0.003) * 0.55);

                    // LEFT EYE ONLY (Cyan): '[' bracket at radius 0.42 (height 0.84)
                    if (showLeft)
                    {
                        float lb = segMask(p, float2(-0.42, -0.42), float2(-0.42,  0.42), 0.0075);
                        lb = max(lb, segMask(p, float2(-0.42,  0.42), float2(-0.04,  0.42), 0.0075));
                        lb = max(lb, segMask(p, float2(-0.42, -0.42), float2(-0.04, -0.42), 0.0075));
                        lb = max(lb, glyphL(p, float2(-0.26, 0.0), 0.10));
                        col = lerp(col, colCyan, lb);
                    }

                    // RIGHT EYE ONLY (Amber): ']' bracket at identical radius 0.42 (height 0.84)
                    if (showRight)
                    {
                        float rb = segMask(p, float2( 0.42, -0.42), float2( 0.42,  0.42), 0.0075);
                        rb = max(rb, segMask(p, float2( 0.04,  0.42), float2( 0.42,  0.42), 0.0075));
                        rb = max(rb, segMask(p, float2( 0.04, -0.42), float2( 0.42, -0.42), 0.0075));
                        rb = max(rb, glyphR(p, float2( 0.26, 0.0), 0.10));
                        col = lerp(col, colAmber, rb);
                    }
                }

                return fixed4(col, boardAlpha * _Alpha);
            }
            ENDCG
        }
    }
}
