using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// VR 空间钢琴高反馈视觉动效引擎（全对象池零 GC）：
    /// - 敲键/命中星火粒子喷涌（按八度与判定着色）
    /// - 判定线 3D 扩散冲击光环（Shockwave Ring）
    /// - 舞台后方 21 根音律均衡器律动柱（随按键产生波纹联动）
    /// </summary>
    public sealed class PianoVisualEffects : MonoBehaviour
    {
        private sealed class SparkParticle
        {
            public GameObject Go;
            public Renderer Rend;
            public Vector3 Pos;
            public Vector3 Vel;
            public Color BaseColor;
            public float Age;
            public float Lifetime;
            public float BaseScale;
            public bool Active;
        }

        private sealed class ShockwaveRing
        {
            public GameObject Go;
            public Renderer Rend;
            public Color BaseColor;
            public float Age;
            public float Lifetime;
            public float MaxScale;
            public bool Active;
        }

        private const int MaxSparks = 140;
        private const int MaxRings = 24;
        private const int EqualizerBarCount = 21;

        private readonly List<SparkParticle> _sparks = new List<SparkParticle>(MaxSparks);
        private readonly List<ShockwaveRing> _rings = new List<ShockwaveRing>(MaxRings);
        private readonly Transform[] _eqBars = new Transform[EqualizerBarCount];
        private readonly Renderer[] _eqRends = new Renderer[EqualizerBarCount];
        private readonly float[] _eqEnergy = new float[EqualizerBarCount];
        private readonly Color[] _eqBaseColors = new Color[EqualizerBarCount];

        private Transform _fxRoot;
        private int _sparkCursor;
        private int _ringCursor;
        private float _comboGlow;

        public void Initialize(Transform keyboardParent, float keyboardTotalWidth, float hitLineY, float hitLineZ)
        {
            if (_fxRoot != null) return;

            var rootGo = new GameObject("PianoVfxRoot");
            rootGo.transform.SetParent(keyboardParent, false);
            _fxRoot = rootGo.transform;

            BuildSparkPool();
            BuildRingPool();
            BuildEqualizerArc(keyboardTotalWidth, hitLineY, hitLineZ);
        }

        public void SetComboIntensity(int combo)
        {
            _comboGlow = Mathf.Clamp01(combo / 25f);
        }

        /// <summary>
        /// 在指定琴键局部坐标处触发星火爆发 + 冲击光环 + 舞台均衡器波纹。
        /// </summary>
        public void TriggerKeyImpact(Vector3 localPos, Color accentColor, float intensity, int whiteIndexHint = -1)
        {
            if (_fxRoot == null) return;

            float power = Mathf.Clamp(intensity, 0.45f, 1.5f);
            SpawnRing(localPos + new Vector3(0f, 0.008f, 0.005f), accentColor, 0.085f + 0.065f * power);

            int sparkCount = Mathf.RoundToInt(7 + 7 * power);
            for (int i = 0; i < sparkCount; i++)
            {
                SpawnSpark(localPos, accentColor, power);
            }

            // 触发舞台后方均衡器波纹扩散
            int centerBar = whiteIndexHint >= 0
                ? Mathf.Clamp(whiteIndexHint, 0, EqualizerBarCount - 1)
                : EqualizerBarCount / 2;

            for (int b = 0; b < EqualizerBarCount; b++)
            {
                int dist = Mathf.Abs(b - centerBar);
                if (dist <= 3)
                {
                    float falloff = dist == 0 ? 1.0f : (dist == 1 ? 0.62f : (dist == 2 ? 0.34f : 0.16f));
                    _eqEnergy[b] = Mathf.Clamp01(Mathf.Max(_eqEnergy[b], power * falloff));
                }
            }
        }

        private void Update()
        {
            if (_fxRoot == null) return;
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            UpdateSparks(dt);
            UpdateRings(dt);
            UpdateEqualizer(dt);
        }

        private void BuildSparkPool()
        {
            for (int i = 0; i < MaxSparks; i++)
            {
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.name = $"Spark_{i}";
                go.transform.SetParent(_fxRoot, false);
                go.SetActive(false);
                DestroyCollider(go);

                Renderer r = go.GetComponent<Renderer>();
                r.material = HvrShaderUtils.CreateUnlitTransparentMaterial("SparkMat", Color.white);
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;

                _sparks.Add(new SparkParticle
                {
                    Go = go,
                    Rend = r,
                    Active = false
                });
            }
        }

        private void BuildRingPool()
        {
            for (int i = 0; i < MaxRings; i++)
            {
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Quad);
                go.name = $"ImpactRing_{i}";
                go.transform.SetParent(_fxRoot, false);
                go.SetActive(false);
                DestroyCollider(go);

                Renderer r = go.GetComponent<Renderer>();
                r.material = HvrShaderUtils.CreateUnlitTransparentMaterial("RingMat", Color.white);
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;

                _rings.Add(new ShockwaveRing
                {
                    Go = go,
                    Rend = r,
                    Active = false
                });
            }
        }

        private void BuildEqualizerArc(float totalWidth, float hitLineY, float hitLineZ)
        {
            var eqRoot = new GameObject("ReactiveEqualizerArc");
            eqRoot.transform.SetParent(_fxRoot, false);
            eqRoot.transform.localPosition = new Vector3(0f, hitLineY + 0.02f, hitLineZ + 0.24f);

            float spanW = totalWidth * 1.18f;
            float step = spanW / (EqualizerBarCount - 1);
            float startX = -spanW * 0.5f;

            for (int i = 0; i < EqualizerBarCount; i++)
            {
                float t = i / (float)(EqualizerBarCount - 1);
                float x = startX + i * step;
                // 弧形环绕舞台后方，增强 VR 空间景深感
                float arcZ = Mathf.Sin(t * Mathf.PI) * 0.18f;

                Color col = i < 7
                    ? new Color(0.16f, 0.78f, 1.0f, 0.72f)
                    : (i < 14
                        ? new Color(0.26f, 0.96f, 0.68f, 0.72f)
                        : new Color(1.0f, 0.76f, 0.26f, 0.72f));
                _eqBaseColors[i] = col;

                GameObject bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
                bar.name = $"EqBar_{i}";
                bar.transform.SetParent(eqRoot.transform, false);
                bar.transform.localPosition = new Vector3(x, 0.03f, arcZ);
                bar.transform.localScale = new Vector3(0.024f, 0.05f, 0.014f);
                DestroyCollider(bar);

                Renderer r = bar.GetComponent<Renderer>();
                r.material = HvrShaderUtils.CreateUnlitTransparentMaterial($"EqMat_{i}", col);
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;

                _eqBars[i] = bar.transform;
                _eqRends[i] = r;
            }
        }

        private void SpawnSpark(Vector3 origin, Color baseColor, float power)
        {
            SparkParticle sp = _sparks[_sparkCursor];
            _sparkCursor = (_sparkCursor + 1) % MaxSparks;

            sp.Active = true;
            sp.Age = 0f;
            sp.Lifetime = Random.Range(0.28f, 0.56f);
            sp.BaseScale = Random.Range(0.008f, 0.017f) * (0.85f + 0.25f * power);
            sp.BaseColor = Color.Lerp(baseColor, Color.white, Random.Range(0.15f, 0.55f));
            sp.Pos = origin + new Vector3(Random.Range(-0.022f, 0.022f), Random.Range(0.005f, 0.025f), Random.Range(-0.01f, 0.01f));
            sp.Vel = new Vector3(
                Random.Range(-0.34f, 0.34f) * power,
                Random.Range(0.55f, 1.35f) * power,
                Random.Range(-0.12f, 0.28f) * power);

            sp.Go.transform.localPosition = sp.Pos;
            sp.Go.transform.localScale = Vector3.one * sp.BaseScale;
            sp.Go.transform.localRotation = Quaternion.Euler(Random.Range(0f, 90f), Random.Range(0f, 90f), Random.Range(0f, 90f));
            sp.Rend.material.color = sp.BaseColor;
            sp.Go.SetActive(true);
        }

        private void SpawnRing(Vector3 origin, Color baseColor, float maxScale)
        {
            ShockwaveRing ring = _rings[_ringCursor];
            _ringCursor = (_ringCursor + 1) % MaxRings;

            ring.Active = true;
            ring.Age = 0f;
            ring.Lifetime = 0.34f;
            ring.MaxScale = maxScale;
            ring.BaseColor = Color.Lerp(baseColor, Color.white, 0.35f);

            ring.Go.transform.localPosition = origin;
            ring.Go.transform.localRotation = Quaternion.Euler(22f, 0f, 45f);
            ring.Go.transform.localScale = Vector3.one * 0.02f;
            ring.Rend.material.color = ring.BaseColor;
            ring.Go.SetActive(true);
        }

        private void UpdateSparks(float dt)
        {
            for (int i = 0; i < MaxSparks; i++)
            {
                SparkParticle sp = _sparks[i];
                if (!sp.Active) continue;

                sp.Age += dt;
                if (sp.Age >= sp.Lifetime)
                {
                    sp.Active = false;
                    sp.Go.SetActive(false);
                    continue;
                }

                float t = sp.Age / sp.Lifetime;
                sp.Vel.y -= 1.55f * dt;
                sp.Vel *= (1f - 1.4f * dt);
                sp.Pos += sp.Vel * dt;

                sp.Go.transform.localPosition = sp.Pos;
                sp.Go.transform.Rotate(180f * dt, 240f * dt, 120f * dt, Space.Self);
                float scale = sp.BaseScale * (1f - t * 0.72f);
                sp.Go.transform.localScale = Vector3.one * scale;

                Color c = sp.BaseColor;
                c.a = (1f - t) * (1f - t);
                sp.Rend.material.color = c;
            }
        }

        private void UpdateRings(float dt)
        {
            for (int i = 0; i < MaxRings; i++)
            {
                ShockwaveRing ring = _rings[i];
                if (!ring.Active) continue;

                ring.Age += dt;
                if (ring.Age >= ring.Lifetime)
                {
                    ring.Active = false;
                    ring.Go.SetActive(false);
                    continue;
                }

                float t = ring.Age / ring.Lifetime;
                float easeOut = 1f - (1f - t) * (1f - t);
                float sz = Mathf.Lerp(0.025f, ring.MaxScale, easeOut);
                ring.Go.transform.localScale = new Vector3(sz, sz * 0.55f, 1f);
                ring.Go.transform.localPosition += new Vector3(0f, 0.12f * dt, 0f);

                Color c = ring.BaseColor;
                c.a = (1f - t) * 0.72f;
                ring.Rend.material.color = c;
            }
        }

        private void UpdateEqualizer(float dt)
        {
            float idleWaveTime = Time.time * 2.2f;
            for (int i = 0; i < EqualizerBarCount; i++)
            {
                _eqEnergy[i] = Mathf.MoveTowards(_eqEnergy[i], 0f, dt * 2.6f);
                float idleBreath = 0.045f + 0.022f * Mathf.Sin(idleWaveTime + i * 0.45f);
                float height = idleBreath + _eqEnergy[i] * (0.48f + 0.18f * _comboGlow);

                Transform bar = _eqBars[i];
                if (bar != null)
                {
                    Vector3 p = bar.localPosition;
                    p.y = height * 0.5f;
                    bar.localPosition = p;
                    bar.localScale = new Vector3(0.026f, height, 0.014f);
                }

                Renderer rend = _eqRends[i];
                if (rend != null)
                {
                    Color c = Color.Lerp(_eqBaseColors[i], Color.white, _eqEnergy[i] * 0.48f);
                    c.a = 0.28f + _eqEnergy[i] * 0.68f;
                    rend.material.color = c;
                }
            }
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
