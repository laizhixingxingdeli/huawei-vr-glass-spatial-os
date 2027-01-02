using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// 暗夜星空音乐厅舞台：低眩光深空背景、柔光舞台地面、声光联动霓虹光柱与随连击加速的星空点阵。
    /// </summary>
    public sealed class PianoStageEnvironment : MonoBehaviour
    {
        private sealed class AuraPillar
        {
            public Transform Tf;
            public Renderer Rend;
            public Color BaseColor;
            public float BaseRadius;
        }

        private readonly List<AuraPillar> _pillars = new List<AuraPillar>(6);
        private Transform _starRoot;
        private float _stagePulse;
        private float _comboFactor;
        private Color _pulseColor = new Color(0.25f, 0.85f, 1.0f, 1f);

        public void PulseStage(float amount, Color accentColor)
        {
            _stagePulse = Mathf.Clamp01(Mathf.Max(_stagePulse, amount));
            _pulseColor = accentColor;
        }

        public void SetComboIntensity(int combo)
        {
            _comboFactor = Mathf.Clamp01(combo / 25f);
        }

        public void BuildEnvironment()
        {
            if (transform.Find("StageFloor") != null) return;

            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.11f, 0.14f, 0.22f, 1f);
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.ExponentialSquared;
            RenderSettings.fogColor = new Color(0.015f, 0.022f, 0.042f, 1f);
            RenderSettings.fogDensity = 0.045f;

            // 主暖白顶灯照亮 3D 钢琴键面
            var keyLightGo = new GameObject("PianoKeyLight");
            keyLightGo.transform.SetParent(transform, false);
            keyLightGo.transform.position = new Vector3(0f, 2.6f, 0.35f);
            keyLightGo.transform.rotation = Quaternion.Euler(52f, 0f, 0f);
            Light keyLight = keyLightGo.AddComponent<Light>();
            keyLight.type = LightType.Directional;
            keyLight.color = new Color(0.95f, 0.96f, 1.0f);
            keyLight.intensity = 1.15f;
            keyLight.shadows = LightShadows.None;

            // 蓝紫氛围补光
            var rimLightGo = new GameObject("ConcertRimLight");
            rimLightGo.transform.SetParent(transform, false);
            rimLightGo.transform.position = new Vector3(0f, 1.8f, 2.2f);
            rimLightGo.transform.rotation = Quaternion.Euler(25f, 180f, 0f);
            Light rimLight = rimLightGo.AddComponent<Light>();
            rimLight.type = LightType.Directional;
            rimLight.color = new Color(0.32f, 0.62f, 1.0f);
            rimLight.intensity = 0.55f;
            rimLight.shadows = LightShadows.None;

            // 舞台暗色地板
            GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "StageFloor";
            floor.transform.SetParent(transform, false);
            floor.transform.localPosition = new Vector3(0f, -0.04f, 1.5f);
            floor.transform.localScale = new Vector3(14f, 0.08f, 14f);
            DestroyCollider(floor);
            ApplyStandardMaterial(floor, new Color(0.03f, 0.042f, 0.072f, 1f), 0.72f);

            // 舞台前方微发光引导线
            for (int i = -2; i <= 2; i++)
            {
                GameObject strip = GameObject.CreatePrimitive(PrimitiveType.Cube);
                strip.name = $"StageGridLine_{i + 2}";
                strip.transform.SetParent(transform, false);
                strip.transform.localPosition = new Vector3(i * 0.65f, 0.002f, 2.1f);
                strip.transform.localScale = new Vector3(0.008f, 0.002f, 5.2f);
                DestroyCollider(strip);
                ApplyUnlitColor(strip, new Color(0.14f, 0.42f, 0.72f, 0.35f));
            }

            // 音乐厅左右霓虹光柱
            CreateAuraPillar(new Vector3(-1.85f, 1.8f, 2.6f), new Color(0.14f, 0.68f, 0.96f, 0.45f));
            CreateAuraPillar(new Vector3(1.85f, 1.8f, 2.6f), new Color(0.62f, 0.34f, 0.98f, 0.45f));
            CreateAuraPillar(new Vector3(-3.1f, 2.1f, 4.4f), new Color(0.18f, 0.45f, 0.88f, 0.28f));
            CreateAuraPillar(new Vector3(3.1f, 2.1f, 4.4f), new Color(0.75f, 0.32f, 0.85f, 0.28f));

            // 远景星空点阵
            var starRootGo = new GameObject("ConcertStars");
            starRootGo.transform.SetParent(transform, false);
            _starRoot = starRootGo.transform;

            var rng = new System.Random(2027);
            Material starCyan = CreateUnlitMat("StarCyan", new Color(0.55f, 0.86f, 1.0f, 0.85f));
            Material starWarm = CreateUnlitMat("StarWarm", new Color(1.0f, 0.88f, 0.65f, 0.85f));

            for (int i = 0; i < 64; i++)
            {
                double azimuth = (rng.NextDouble() - 0.5) * 2.4; // 前方大视野
                double elev = 0.08 + rng.NextDouble() * 0.95;
                float dist = 6.5f + (float)rng.NextDouble() * 8.0f;
                float x = (float)(Mathf.Sin((float)azimuth) * Mathf.Cos((float)elev) * dist);
                float y = 0.8f + (float)(Mathf.Sin((float)elev) * dist);
                float z = (float)(Mathf.Cos((float)azimuth) * Mathf.Cos((float)elev) * dist);

                GameObject star = GameObject.CreatePrimitive(PrimitiveType.Quad);
                star.name = $"Star_{i}";
                star.transform.SetParent(_starRoot, false);
                star.transform.localPosition = new Vector3(x, y, z);
                star.transform.LookAt(new Vector3(0f, 1.25f, 0f));
                float sz = 0.025f + (float)rng.NextDouble() * 0.045f;
                star.transform.localScale = new Vector3(sz, sz, 1f);
                DestroyCollider(star);
                Renderer r = star.GetComponent<Renderer>();
                if (r != null)
                {
                    r.sharedMaterial = (i % 3 == 0) ? starWarm : starCyan;
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }
            }
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            _stagePulse = Mathf.MoveTowards(_stagePulse, 0f, dt * 2.4f);

            if (_starRoot != null)
            {
                float rotSpeed = 0.45f + _stagePulse * 1.4f + _comboFactor * 1.2f;
                _starRoot.Rotate(Vector3.up, dt * rotSpeed, Space.World);
            }

            float breath = 0.5f + 0.5f * Mathf.Sin(Time.time * 2.1f);
            for (int i = 0; i < _pillars.Count; i++)
            {
                AuraPillar p = _pillars[i];
                if (p.Tf == null || p.Rend == null) continue;
                float radius = p.BaseRadius * (1f + 0.12f * breath + 0.65f * _stagePulse);
                p.Tf.localScale = new Vector3(radius, 2.35f + _stagePulse * 0.25f, radius);

                Color c = Color.Lerp(p.BaseColor, Color.Lerp(_pulseColor, Color.white, 0.25f), _stagePulse * 0.68f);
                c.a = Mathf.Clamp01(p.BaseColor.a + _stagePulse * 0.38f + _comboFactor * 0.15f);
                p.Rend.material.color = c;
            }
        }

        private void CreateAuraPillar(Vector3 pos, Color color)
        {
            GameObject pillar = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pillar.name = "ConcertAuraPillar";
            pillar.transform.SetParent(transform, false);
            pillar.transform.localPosition = pos;
            pillar.transform.localScale = new Vector3(0.06f, 2.35f, 0.06f);
            DestroyCollider(pillar);
            Renderer r = pillar.GetComponent<Renderer>();
            if (r != null)
            {
                r.material = CreateUnlitMat("StageGlow", color);
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
                _pillars.Add(new AuraPillar
                {
                    Tf = pillar.transform,
                    Rend = r,
                    BaseColor = color,
                    BaseRadius = 0.06f
                });
            }
        }

        private static void ApplyStandardMaterial(GameObject go, Color color, float smoothness)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null) return;
            Shader sh = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
            var mat = new Material(sh);
            mat.color = color;
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.2f);
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        private static void ApplyUnlitColor(GameObject go, Color color)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null) return;
            r.sharedMaterial = CreateUnlitMat("StageGlow", color);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        private static Material CreateUnlitMat(string name, Color color)
        {
            return HvrShaderUtils.CreateUnlitTransparentMaterial(name, color);
        }

        private static void DestroyCollider(GameObject go)
        {
            Collider c = go.GetComponent<Collider>();
            if (c != null)
            {
                if (Application.isPlaying) Destroy(c);
                else DestroyImmediate(c);
            }
        }
    }
}
