using System.Collections.Generic;
using UnityEngine;

namespace HvrGlass.UI
{
    public enum HvrIconKind
    {
        None = 0,
        Home,
        Browser,
        Cinema3D,
        Desktop,
        Play,
        Pause,
        Prev,
        Next,
        SeekBack,
        SeekFwd,
        Volume,
        VolumeMute,
        Mic,
        Passthrough,
        Recline,
        Moon,
        Settings,
        Recenter,
        Keyboard,
        Undo,
        Close,
        ChevronRight,
        ChevronDown,
        Back,
        Forward,
        Reload,
        Library,
        Sparkles,
        Check,
        Search,
        Exit,
        Sun,
        Display,
        Sliders
    }

    /// <summary>
    /// 程序化 2× 超采样抗锯齿极简线性矢量图标集（64×64 精准 SDF 渲染，统一 2px 圆端线宽）：
    /// 彻底替代在 Windows YaHei 字体下参差不齐的单色系统 Emoji，任意缩放清晰锐利。
    /// </summary>
    public static class HvrGlassIconAtlas
    {
        private const int IconSize = 64;
        private static readonly Dictionary<HvrIconKind, Sprite> s_Cache = new Dictionary<HvrIconKind, Sprite>(40);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetCache()
        {
            s_Cache.Clear();
        }

        public static Sprite GetIcon(HvrIconKind kind)
        {
            if (kind == HvrIconKind.None) return null;
            if (s_Cache.TryGetValue(kind, out Sprite cached) && cached != null)
            {
                return cached;
            }

            Sprite created = RenderIconSprite(kind);
            s_Cache[kind] = created;
            return created;
        }

        private static Sprite RenderIconSprite(HvrIconKind kind)
        {
            var tex = new Texture2D(IconSize, IconSize, TextureFormat.RGBA32, true, false)
            {
                name = $"HvrIcon_{kind}",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            var pixels = new Color32[IconSize * IconSize];
            const float stroke = 0.068f;
            const float aa = 0.032f;

            for (int y = 0; y < IconSize; y++)
            {
                float ny = ((y + 0.5f) / IconSize) * 2f - 1f; // -1..1 bottom to top
                for (int x = 0; x < IconSize; x++)
                {
                    float nx = ((x + 0.5f) / IconSize) * 2f - 1f;
                    float d = EvaluateIconSdf(kind, new Vector2(nx, ny), stroke);
                    float a = Mathf.Clamp01(0.5f - d / aa);
                    byte ab = (byte)Mathf.RoundToInt(a * 255f);
                    pixels[y * IconSize + x] = new Color32(255, 255, 255, ab);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(true, false);
            return Sprite.Create(tex, new Rect(0, 0, IconSize, IconSize), new Vector2(0.5f, 0.5f), 100f);
        }

        private static float EvaluateIconSdf(HvrIconKind kind, Vector2 p, float w)
        {
            switch (kind)
            {
                case HvrIconKind.Home:
                {
                    float roofL = SdSeg(p, new Vector2(-0.68f, 0.06f), new Vector2(0f, 0.66f)) - w;
                    float roofR = SdSeg(p, new Vector2(0f, 0.66f), new Vector2(0.68f, 0.06f)) - w;
                    float wallL = SdSeg(p, new Vector2(-0.48f, 0.10f), new Vector2(-0.48f, -0.58f)) - w;
                    float wallR = SdSeg(p, new Vector2(0.48f, 0.10f), new Vector2(0.48f, -0.58f)) - w;
                    float baseL = SdSeg(p, new Vector2(-0.48f, -0.58f), new Vector2(0.48f, -0.58f)) - w;
                    float door = SdSeg(p, new Vector2(0f, -0.58f), new Vector2(0f, -0.18f)) - (w * 0.9f);
                    return Min(roofL, roofR, wallL, wallR, baseL, door);
                }

                case HvrIconKind.Browser:
                {
                    // Curved cinema widescreen icon
                    float top = SdArcSeg(p, new Vector2(-0.68f, 0.42f), new Vector2(0f, 0.30f), new Vector2(0.68f, 0.42f)) - w;
                    float bot = SdArcSeg(p, new Vector2(-0.68f, -0.42f), new Vector2(0f, -0.30f), new Vector2(0.68f, -0.42f)) - w;
                    float left = SdSeg(p, new Vector2(-0.68f, -0.42f), new Vector2(-0.68f, 0.42f)) - w;
                    float right = SdSeg(p, new Vector2(0.68f, -0.42f), new Vector2(0.68f, 0.42f)) - w;
                    return Min(top, bot, left, right);
                }

                case HvrIconKind.Cinema3D:
                {
                    // Minimal VR goggles silhouette
                    float frame = Mathf.Abs(SdRoundBox(p - new Vector2(0f, 0.04f), new Vector2(0.68f, 0.34f), 0.16f)) - w;
                    float lensL = SdCircle(p - new Vector2(-0.28f, 0.04f), 0.12f);
                    float lensR = SdCircle(p - new Vector2(0.28f, 0.04f), 0.12f);
                    return Min(frame, lensL, lensR);
                }

                case HvrIconKind.Desktop:
                {
                    float mon = Mathf.Abs(SdRoundBox(p - new Vector2(0f, 0.14f), new Vector2(0.66f, 0.42f), 0.10f)) - w;
                    float stem = SdSeg(p, new Vector2(0f, -0.28f), new Vector2(0f, -0.56f)) - w;
                    float foot = SdSeg(p, new Vector2(-0.34f, -0.56f), new Vector2(0.34f, -0.56f)) - w;
                    return Min(mon, stem, foot);
                }

                case HvrIconKind.Play:
                    return SdTriangle(p, new Vector2(-0.36f, 0.56f), new Vector2(-0.36f, -0.56f), new Vector2(0.56f, 0f)) - 0.04f;

                case HvrIconKind.Pause:
                {
                    float b1 = SdRoundBox(p - new Vector2(-0.26f, 0f), new Vector2(0.13f, 0.50f), 0.06f);
                    float b2 = SdRoundBox(p - new Vector2(0.26f, 0f), new Vector2(0.13f, 0.50f), 0.06f);
                    return Mathf.Min(b1, b2);
                }

                case HvrIconKind.Prev:
                {
                    float bar = SdSeg(p, new Vector2(-0.46f, -0.44f), new Vector2(-0.46f, 0.44f)) - w;
                    float tri = SdTriangle(p, new Vector2(0.46f, 0.46f), new Vector2(0.46f, -0.46f), new Vector2(-0.24f, 0f)) - 0.03f;
                    return Mathf.Min(bar, tri);
                }

                case HvrIconKind.Next:
                {
                    float bar = SdSeg(p, new Vector2(0.46f, -0.44f), new Vector2(0.46f, 0.44f)) - w;
                    float tri = SdTriangle(p, new Vector2(-0.46f, 0.46f), new Vector2(-0.46f, -0.46f), new Vector2(0.24f, 0f)) - 0.03f;
                    return Mathf.Min(bar, tri);
                }

                case HvrIconKind.SeekBack:
                {
                    float a1 = SdSeg(p, new Vector2(-0.08f, 0.40f), new Vector2(-0.50f, 0f)) - w;
                    float a2 = SdSeg(p, new Vector2(-0.50f, 0f), new Vector2(-0.08f, -0.40f)) - w;
                    float b1 = SdSeg(p, new Vector2(0.44f, 0.40f), new Vector2(0.02f, 0f)) - w;
                    float b2 = SdSeg(p, new Vector2(0.02f, 0f), new Vector2(0.44f, -0.40f)) - w;
                    return Min(a1, a2, b1, b2);
                }

                case HvrIconKind.SeekFwd:
                {
                    float a1 = SdSeg(p, new Vector2(-0.44f, 0.40f), new Vector2(-0.02f, 0f)) - w;
                    float a2 = SdSeg(p, new Vector2(-0.02f, 0f), new Vector2(-0.44f, -0.40f)) - w;
                    float b1 = SdSeg(p, new Vector2(0.08f, 0.40f), new Vector2(0.50f, 0f)) - w;
                    float b2 = SdSeg(p, new Vector2(0.50f, 0f), new Vector2(0.08f, -0.40f)) - w;
                    return Min(a1, a2, b1, b2);
                }

                case HvrIconKind.Volume:
                {
                    float body = SdRoundBox(p - new Vector2(-0.44f, 0f), new Vector2(0.16f, 0.22f), 0.05f);
                    float cone = SdTriangle(p, new Vector2(-0.34f, 0.16f), new Vector2(-0.34f, -0.16f), new Vector2(0.08f, 0.50f));
                    float cone2 = SdTriangle(p, new Vector2(-0.34f, -0.16f), new Vector2(0.08f, -0.50f), new Vector2(0.08f, 0.50f));
                    float w1 = (p.x > 0.15f) ? Mathf.Abs(SdCircle(p - new Vector2(0.02f, 0f), 0.34f)) - (w * 0.85f) : 1f;
                    float w2 = (p.x > 0.28f) ? Mathf.Abs(SdCircle(p - new Vector2(0.02f, 0f), 0.58f)) - (w * 0.85f) : 1f;
                    return Min(body, cone, cone2, w1, w2);
                }

                case HvrIconKind.VolumeMute:
                {
                    float body = SdRoundBox(p - new Vector2(-0.44f, 0f), new Vector2(0.16f, 0.22f), 0.05f);
                    float cone = SdTriangle(p, new Vector2(-0.34f, 0.16f), new Vector2(-0.34f, -0.16f), new Vector2(0.06f, 0.48f));
                    float cone2 = SdTriangle(p, new Vector2(-0.34f, -0.16f), new Vector2(0.06f, -0.48f), new Vector2(0.06f, 0.48f));
                    float x1 = SdSeg(p, new Vector2(0.24f, 0.22f), new Vector2(0.64f, -0.22f)) - w;
                    float x2 = SdSeg(p, new Vector2(0.24f, -0.22f), new Vector2(0.64f, 0.22f)) - w;
                    return Min(body, cone, cone2, x1, x2);
                }

                case HvrIconKind.Mic:
                {
                    float cap = SdRoundBox(p - new Vector2(0f, 0.24f), new Vector2(0.20f, 0.36f), 0.20f);
                    float arc = (p.y < 0.16f) ? Mathf.Abs(SdCircle(p - new Vector2(0f, 0.16f), 0.42f)) - w : 1f;
                    float stem = SdSeg(p, new Vector2(0f, -0.26f), new Vector2(0f, -0.60f)) - w;
                    float baseBar = SdSeg(p, new Vector2(-0.26f, -0.60f), new Vector2(0.26f, -0.60f)) - w;
                    return Min(cap, arc, stem, baseBar);
                }

                case HvrIconKind.Passthrough:
                {
                    float top = SdArcSeg(p, new Vector2(-0.72f, 0f), new Vector2(0f, 0.44f), new Vector2(0.72f, 0f)) - w;
                    float bot = SdArcSeg(p, new Vector2(-0.72f, 0f), new Vector2(0f, -0.44f), new Vector2(0.72f, 0f)) - w;
                    float iris = Mathf.Abs(SdCircle(p, 0.22f)) - w;
                    float pupil = SdCircle(p, 0.08f);
                    return Min(top, bot, iris, pupil);
                }

                case HvrIconKind.Recline:
                {
                    // Bed / reclined viewing icon
                    float baseLine = SdSeg(p, new Vector2(-0.70f, -0.30f), new Vector2(0.70f, -0.30f)) - w;
                    float legL = SdSeg(p, new Vector2(-0.62f, -0.30f), new Vector2(-0.62f, -0.58f)) - w;
                    float legR = SdSeg(p, new Vector2(0.62f, -0.30f), new Vector2(0.62f, -0.58f)) - w;
                    float backRest = SdSeg(p, new Vector2(-0.62f, -0.30f), new Vector2(-0.62f, 0.28f)) - w;
                    float pillow = SdCircle(p - new Vector2(-0.34f, -0.04f), 0.16f);
                    float blanket = SdSeg(p, new Vector2(-0.10f, -0.02f), new Vector2(0.58f, -0.02f)) - (w * 1.15f);
                    return Min(baseLine, legL, legR, backRest, pillow, blanket);
                }

                case HvrIconKind.Moon:
                {
                    float outer = SdCircle(p, 0.58f);
                    float cut = SdCircle(p - new Vector2(0.26f, 0.20f), 0.50f);
                    return Mathf.Max(outer, -cut);
                }

                case HvrIconKind.Sun:
                {
                    float core = Mathf.Abs(SdCircle(p, 0.26f)) - w;
                    float rays = 1f;
                    for (int i = 0; i < 8; i++)
                    {
                        float a = i * Mathf.PI * 0.25f;
                        Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                        rays = Mathf.Min(rays, SdSeg(p, dir * 0.44f, dir * 0.66f) - (w * 0.85f));
                    }
                    return Mathf.Min(core, rays);
                }

                case HvrIconKind.Settings:
                case HvrIconKind.Sliders:
                {
                    float l1 = SdSeg(p, new Vector2(-0.62f, 0.40f), new Vector2(0.62f, 0.40f)) - (w * 0.8f);
                    float l2 = SdSeg(p, new Vector2(-0.62f, 0.00f), new Vector2(0.62f, 0.00f)) - (w * 0.8f);
                    float l3 = SdSeg(p, new Vector2(-0.62f, -0.40f), new Vector2(0.62f, -0.40f)) - (w * 0.8f);
                    float k1 = SdCircle(p - new Vector2(-0.22f, 0.40f), 0.13f);
                    float k2 = SdCircle(p - new Vector2(0.24f, 0.00f), 0.13f);
                    float k3 = SdCircle(p - new Vector2(-0.12f, -0.40f), 0.13f);
                    return Min(l1, l2, l3, k1, k2, k3);
                }

                case HvrIconKind.Recenter:
                {
                    float ring = Mathf.Abs(SdCircle(p, 0.42f)) - w;
                    float dot = SdCircle(p, 0.10f);
                    float t = SdSeg(p, new Vector2(0f, 0.42f), new Vector2(0f, 0.72f)) - w;
                    float b = SdSeg(p, new Vector2(0f, -0.42f), new Vector2(0f, -0.72f)) - w;
                    float l = SdSeg(p, new Vector2(-0.42f, 0f), new Vector2(-0.72f, 0f)) - w;
                    float r = SdSeg(p, new Vector2(0.42f, 0f), new Vector2(0.72f, 0f)) - w;
                    return Min(ring, dot, t, b, l, r);
                }

                case HvrIconKind.Keyboard:
                {
                    float box = Mathf.Abs(SdRoundBox(p, new Vector2(0.70f, 0.44f), 0.12f)) - w;
                    float space = SdSeg(p, new Vector2(-0.28f, -0.20f), new Vector2(0.28f, -0.20f)) - (w * 0.85f);
                    float k1 = SdCircle(p - new Vector2(-0.36f, 0.14f), 0.07f);
                    float k2 = SdCircle(p - new Vector2(-0.12f, 0.14f), 0.07f);
                    float k3 = SdCircle(p - new Vector2(0.12f, 0.14f), 0.07f);
                    float k4 = SdCircle(p - new Vector2(0.36f, 0.14f), 0.07f);
                    return Min(box, space, k1, k2, k3, k4);
                }

                case HvrIconKind.Undo:
                {
                    float arc = (p.x > -0.10f || p.y < 0.0f) ? Mathf.Abs(SdCircle(p - new Vector2(0.06f, -0.06f), 0.42f)) - w : 1f;
                    float topLine = SdSeg(p, new Vector2(-0.46f, 0.36f), new Vector2(0.10f, 0.36f)) - w;
                    float arr1 = SdSeg(p, new Vector2(-0.52f, 0.36f), new Vector2(-0.26f, 0.60f)) - w;
                    float arr2 = SdSeg(p, new Vector2(-0.52f, 0.36f), new Vector2(-0.26f, 0.12f)) - w;
                    return Min(arc, topLine, arr1, arr2);
                }

                case HvrIconKind.Close:
                {
                    float d1 = SdSeg(p, new Vector2(-0.46f, 0.46f), new Vector2(0.46f, -0.46f)) - w;
                    float d2 = SdSeg(p, new Vector2(-0.46f, -0.46f), new Vector2(0.46f, 0.46f)) - w;
                    return Mathf.Min(d1, d2);
                }

                case HvrIconKind.ChevronRight:
                {
                    float d1 = SdSeg(p, new Vector2(-0.22f, 0.46f), new Vector2(0.28f, 0f)) - w;
                    float d2 = SdSeg(p, new Vector2(0.28f, 0f), new Vector2(-0.22f, -0.46f)) - w;
                    return Mathf.Min(d1, d2);
                }

                case HvrIconKind.ChevronDown:
                {
                    float d1 = SdSeg(p, new Vector2(-0.46f, 0.22f), new Vector2(0f, -0.28f)) - w;
                    float d2 = SdSeg(p, new Vector2(0f, -0.28f), new Vector2(0.46f, 0.22f)) - w;
                    return Mathf.Min(d1, d2);
                }

                case HvrIconKind.Back:
                {
                    float d1 = SdSeg(p, new Vector2(0.22f, 0.46f), new Vector2(-0.28f, 0f)) - w;
                    float d2 = SdSeg(p, new Vector2(-0.28f, 0f), new Vector2(0.22f, -0.46f)) - w;
                    return Mathf.Min(d1, d2);
                }

                case HvrIconKind.Forward:
                {
                    float d1 = SdSeg(p, new Vector2(-0.22f, 0.46f), new Vector2(0.28f, 0f)) - w;
                    float d2 = SdSeg(p, new Vector2(0.28f, 0f), new Vector2(-0.22f, -0.46f)) - w;
                    return Mathf.Min(d1, d2);
                }

                case HvrIconKind.Reload:
                {
                    float ang = Mathf.Atan2(p.y, p.x);
                    float ring = (ang < 0.35f || ang > 1.35f) ? Mathf.Abs(SdCircle(p, 0.48f)) - w : 1f;
                    float arr1 = SdSeg(p, new Vector2(0.46f, 0.16f), new Vector2(0.68f, 0.40f)) - w;
                    float arr2 = SdSeg(p, new Vector2(0.46f, 0.16f), new Vector2(0.20f, 0.34f)) - w;
                    return Min(ring, arr1, arr2);
                }

                case HvrIconKind.Library:
                {
                    float r1 = SdSeg(p, new Vector2(-0.56f, 0.42f), new Vector2(0.56f, 0.42f)) - w;
                    float r2 = SdSeg(p, new Vector2(-0.56f, 0.00f), new Vector2(0.56f, 0.00f)) - w;
                    float r3 = SdSeg(p, new Vector2(-0.56f, -0.42f), new Vector2(0.26f, -0.42f)) - w;
                    return Min(r1, r2, r3);
                }

                case HvrIconKind.Sparkles:
                {
                    float v1 = SdSeg(p, new Vector2(0f, -0.60f), new Vector2(0f, 0.60f)) - (w * 0.9f);
                    float h1 = SdSeg(p, new Vector2(-0.60f, 0f), new Vector2(0.60f, 0f)) - (w * 0.9f);
                    float d1 = SdSeg(p, new Vector2(-0.26f, -0.26f), new Vector2(0.26f, 0.26f)) - (w * 0.7f);
                    float d2 = SdSeg(p, new Vector2(-0.26f, 0.26f), new Vector2(0.26f, -0.26f)) - (w * 0.7f);
                    return Min(v1, h1, d1, d2);
                }

                case HvrIconKind.Check:
                {
                    float a = SdSeg(p, new Vector2(-0.52f, -0.02f), new Vector2(-0.14f, -0.42f)) - w;
                    float b = SdSeg(p, new Vector2(-0.14f, -0.42f), new Vector2(0.56f, 0.42f)) - w;
                    return Mathf.Min(a, b);
                }

                case HvrIconKind.Search:
                {
                    float c = Mathf.Abs(SdCircle(p - new Vector2(-0.12f, 0.12f), 0.42f)) - w;
                    float h = SdSeg(p, new Vector2(0.18f, -0.18f), new Vector2(0.60f, -0.60f)) - w;
                    return Mathf.Min(c, h);
                }

                case HvrIconKind.Exit:
                {
                    float ring = (p.y < 0.34f || Mathf.Abs(p.x) > 0.26f) ? Mathf.Abs(SdCircle(p - new Vector2(0f, -0.06f), 0.48f)) - w : 1f;
                    float stem = SdSeg(p, new Vector2(0f, 0.06f), new Vector2(0f, 0.66f)) - w;
                    return Mathf.Min(ring, stem);
                }

                case HvrIconKind.Display:
                default:
                    return Mathf.Abs(SdRoundBox(p, new Vector2(0.60f, 0.44f), 0.12f)) - w;
            }
        }

        private static float SdCircle(Vector2 p, float r) => p.magnitude - r;

        private static float SdRoundBox(Vector2 p, Vector2 b, float r)
        {
            Vector2 q = new Vector2(Mathf.Abs(p.x), Mathf.Abs(p.y)) - (b - new Vector2(r, r));
            Vector2 qMax = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f));
            return qMax.magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - r;
        }

        private static float SdSeg(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 pa = p - a;
            Vector2 ba = b - a;
            float h = Mathf.Clamp01(Vector2.Dot(pa, ba) / Mathf.Max(0.0001f, Vector2.Dot(ba, ba)));
            return (pa - ba * h).magnitude;
        }

        private static float SdArcSeg(Vector2 p, Vector2 a, Vector2 mid, Vector2 b)
        {
            // Approximate smooth quadratic bezier curve with 6 tiny segments
            float d = float.MaxValue;
            Vector2 prev = a;
            for (int i = 1; i <= 6; i++)
            {
                float t = i / 6f;
                float u = 1f - t;
                Vector2 pt = u * u * a + 2f * u * t * mid + t * t * b;
                d = Mathf.Min(d, SdSeg(p, prev, pt));
                prev = pt;
            }
            return d;
        }

        private static float SdTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            Vector2 e0 = b - a, e1 = c - b, e2 = a - c;
            Vector2 v0 = p - a, v1 = p - b, v2 = p - c;
            Vector2 pq0 = v0 - e0 * Mathf.Clamp01(Vector2.Dot(v0, e0) / Vector2.Dot(e0, e0));
            Vector2 pq1 = v1 - e1 * Mathf.Clamp01(Vector2.Dot(v1, e1) / Vector2.Dot(e1, e1));
            Vector2 pq2 = v2 - e2 * Mathf.Clamp01(Vector2.Dot(v2, e2) / Vector2.Dot(e2, e2));
            float s = Mathf.Sign(e0.x * e2.y - e0.y * e2.x);
            Vector2 d = Vector2.Min(
                Vector2.Min(
                    new Vector2(Vector2.Dot(pq0, pq0), s * (v0.x * e0.y - v0.y * e0.x)),
                    new Vector2(Vector2.Dot(pq1, pq1), s * (v1.x * e1.y - v1.y * e1.x))),
                new Vector2(Vector2.Dot(pq2, pq2), s * (v2.x * e2.y - v2.y * e2.x)));
            return -Mathf.Sqrt(d.x) * Mathf.Sign(d.y);
        }

        private static float Min(float a, float b, float c) => Mathf.Min(a, Mathf.Min(b, c));
        private static float Min(float a, float b, float c, float d) => Mathf.Min(Mathf.Min(a, b), Mathf.Min(c, d));
        private static float Min(float a, float b, float c, float d, float e) => Mathf.Min(Min(a, b, c, d), e);
        private static float Min(float a, float b, float c, float d, float e, float f) => Mathf.Min(Min(a, b, c, d, e), f);
    }
}
