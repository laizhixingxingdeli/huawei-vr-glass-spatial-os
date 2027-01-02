using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrPiano
{
    public sealed class PianoKeyVisual
    {
        public int SemitoneOffset;
        public int WhiteColumnIndex;
        public bool IsBlack;
        public Transform Pivot;
        public Renderer KeyRenderer;
        public Renderer BeamRenderer;
        public Transform BeamTransform;
        public Text KeycapText;
        public Color IdleColor;
        public Color PressedColor;
        public Vector3 TopCenterLocal; // 琴键后沿（瀑布流判定线落点）的局部坐标
        public float KeyWidth;
        public float PressAmount;
        public float HitFlash;
        public bool IsPressed;
        public bool IsGuideLit;
    }

    /// <summary>
    /// 3D 36 键宽幅三角钢琴键床（C4..B6 三八度：21 白键 + 15 黑键，总宽 ~1.09m）：
    /// 带深键程物理铰链、发光材质、动态光柱拉伸、判定条律动脉冲与动态键帽文字。
    /// </summary>
    public sealed class PianoKeyboardView : MonoBehaviour
    {
        public const int WhiteKeyCount = 21;
        public const float WhiteKeyPitch = 0.052f;   // 21 键总宽 1.092m，大钢琴级沉浸开阔视野
        public const float WhiteKeyWidth = 0.048f;
        public const float WhiteKeyLength = 0.245f;
        public const float WhiteKeyHeight = 0.030f;

        public const float BlackKeyWidth = 0.030f;
        public const float BlackKeyLength = 0.150f;
        public const float BlackKeyHeight = 0.040f;

        private readonly Dictionary<int, PianoKeyVisual> _keysByOffset = new Dictionary<int, PianoKeyVisual>(36);
        private int _baseMidi = PianoKeyboardInput.DefaultBaseMidi;
        private PianoKeyLayoutMode _layoutMode = PianoKeyLayoutMode.ThreeRowWhite;
        private Transform _hitRailTransform;
        private Renderer _hitRailRenderer;
        private float _hitRailPulse;
        private Color _hitRailTint = new Color(0.32f, 0.88f, 1.0f, 0.92f);

        public float TotalWidth => WhiteKeyCount * WhiteKeyPitch;
        public float HitLineZ => WhiteKeyLength * 0.5f + 0.01f;
        public float HitLineY => WhiteKeyHeight + 0.012f;

        public IReadOnlyDictionary<int, PianoKeyVisual> KeysByOffset => _keysByOffset;

        public void BuildKeyboard(
            int baseMidi = PianoKeyboardInput.DefaultBaseMidi,
            PianoKeyLayoutMode layoutMode = PianoKeyLayoutMode.ThreeRowWhite)
        {
            _baseMidi = baseMidi;
            _layoutMode = layoutMode;
            if (_keysByOffset.Count > 0) return;

            BuildChassis();

            int[] whiteIndexByOffset = new int[PianoKeyboardInput.KeyCount];
            int whiteIdx = 0;
            for (int off = 0; off < PianoKeyboardInput.KeyCount; off++)
            {
                if (!PianoKeyboardInput.IsBlackKey(off))
                {
                    whiteIndexByOffset[off] = whiteIdx++;
                }
            }

            float startX = -0.5f * TotalWidth + 0.5f * WhiteKeyPitch;

            // 先建 21 个白键（三八度按行分色：低八度青蓝 / 中八度薄荷绿 / 高八度琥珀金）
            for (int off = 0; off < PianoKeyboardInput.KeyCount; off++)
            {
                if (PianoKeyboardInput.IsBlackKey(off)) continue;
                float x = startX + whiteIndexByOffset[off] * WhiteKeyPitch;
                Color pressedColor = off < 12
                    ? new Color(0.18f, 0.80f, 1.0f, 1f)
                    : (off < 24
                        ? new Color(0.28f, 0.94f, 0.68f, 1f)
                        : new Color(1.0f, 0.78f, 0.24f, 1f));
                CreateKey(off, whiteIndexByOffset[off], false, x, pressedColor);
            }

            // 再建 15 个黑键
            for (int off = 0; off < PianoKeyboardInput.KeyCount; off++)
            {
                if (!PianoKeyboardInput.IsBlackKey(off)) continue;
                int prevWhite = whiteIndexByOffset[off - 1];
                float boundaryX = startX + (prevWhite + 0.5f) * WhiteKeyPitch;
                int semi = off % 12;
                float fineShift = semi == 1 ? -0.0022f : semi == 3 ? 0.0022f : semi == 6 ? -0.0028f : semi == 10 ? 0.0028f : 0f;
                Color pressedColor = off < 12
                    ? new Color(0.55f, 0.44f, 1.0f, 1f)
                    : (off < 24
                        ? new Color(0.84f, 0.45f, 1.0f, 1f)
                        : new Color(1.0f, 0.44f, 0.76f, 1f));
                CreateKey(off, prevWhite, true, boundaryX + fineShift, pressedColor);
            }
        }

        public void PulseHitRail(Color tint, float strength = 1.0f)
        {
            _hitRailPulse = Mathf.Clamp01(Mathf.Max(_hitRailPulse, strength));
            _hitRailTint = Color.Lerp(new Color(0.32f, 0.88f, 1.0f, 0.92f), tint, 0.65f);
        }

        public void RefreshKeycapLabels(PianoKeyLayoutMode layoutMode)
        {
            _layoutMode = layoutMode;
            foreach (PianoKeyVisual key in _keysByOffset.Values)
            {
                if (key.KeycapText != null)
                {
                    key.KeycapText.text = PianoKeyboardInput.GetKeycapLabelForOffset(key.SemitoneOffset, _layoutMode);
                }
            }
        }

        public void SetBaseMidi(int baseMidi)
        {
            _baseMidi = baseMidi;
        }

        public bool TryGetKeyByMidi(int midiNote, out PianoKeyVisual key)
        {
            return _keysByOffset.TryGetValue(midiNote - _baseMidi, out key);
        }

        public bool TryGetKeyByOffset(int semitoneOffset, out PianoKeyVisual key)
        {
            return _keysByOffset.TryGetValue(semitoneOffset, out key);
        }

        public void SetKeyPressed(int midiNote, bool pressed)
        {
            if (TryGetKeyByMidi(midiNote, out PianoKeyVisual key))
            {
                key.IsPressed = pressed;
            }
        }

        public void TriggerHitFlash(int midiNote, float intensity = 1.0f)
        {
            if (TryGetKeyByMidi(midiNote, out PianoKeyVisual key))
            {
                key.HitFlash = Mathf.Max(key.HitFlash, Mathf.Clamp01(intensity));
            }
        }

        public void ClearAllGuideLights()
        {
            foreach (PianoKeyVisual key in _keysByOffset.Values)
            {
                key.IsGuideLit = false;
            }
        }

        public void SetGuideLight(int midiNote, bool lit)
        {
            if (TryGetKeyByMidi(midiNote, out PianoKeyVisual key))
            {
                key.IsGuideLit = lit;
            }
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            _hitRailPulse = Mathf.MoveTowards(_hitRailPulse, 0f, dt * 4.5f);
            if (_hitRailTransform != null && _hitRailRenderer != null)
            {
                float railH = 0.006f + _hitRailPulse * 0.009f;
                _hitRailTransform.localScale = new Vector3(TotalWidth + 0.02f, railH, 0.010f + _hitRailPulse * 0.006f);
                Color rc = Color.Lerp(new Color(0.28f, 0.86f, 1.0f, 0.82f), Color.Lerp(_hitRailTint, Color.white, 0.45f), _hitRailPulse);
                _hitRailRenderer.material.color = rc;
            }

            foreach (PianoKeyVisual key in _keysByOffset.Values)
            {
                float target = key.IsPressed ? 1f : 0f;
                key.PressAmount = Mathf.MoveTowards(key.PressAmount, target, dt * (key.IsPressed ? 32f : 16f));
                key.HitFlash = Mathf.MoveTowards(key.HitFlash, 0f, dt * 3.4f);

                if (key.Pivot != null)
                {
                    // 更利落的 7.6° 物理键程 + 轻微命中回弹
                    float bounce = key.HitFlash * 1.1f;
                    key.Pivot.localRotation = Quaternion.Euler(key.PressAmount * 7.6f + bounce, 0f, 0f);
                }

                if (key.KeyRenderer != null)
                {
                    Color targetCol = key.IdleColor;
                    float emitStrength = 0f;
                    if (key.IsPressed)
                    {
                        targetCol = key.PressedColor;
                        emitStrength = 0.78f;
                    }
                    else if (key.IsGuideLit)
                    {
                        targetCol = Color.Lerp(key.IdleColor, key.PressedColor, 0.62f);
                        emitStrength = 0.35f;
                    }

                    if (key.HitFlash > 0.01f)
                    {
                        targetCol = Color.Lerp(targetCol, Color.white, key.HitFlash * 0.68f);
                        emitStrength = Mathf.Max(emitStrength, key.HitFlash * 0.95f);
                    }

                    Material mat = key.KeyRenderer.material;
                    mat.color = targetCol;
                    if (mat.HasProperty("_EmissionColor"))
                    {
                        mat.SetColor("_EmissionColor", targetCol * emitStrength);
                    }
                }

                if (key.BeamRenderer != null && key.BeamTransform != null)
                {
                    float beamAlpha = Mathf.Clamp01(key.PressAmount * 0.58f + key.HitFlash * 0.52f);
                    key.BeamRenderer.enabled = beamAlpha > 0.02f;
                    if (key.BeamRenderer.enabled)
                    {
                        float beamH = 0.28f + 0.58f * Mathf.Clamp01(key.PressAmount + key.HitFlash * 0.7f);
                        key.BeamTransform.localPosition = new Vector3(key.TopCenterLocal.x, HitLineY + beamH * 0.5f, HitLineZ + 0.008f);
                        key.BeamTransform.localScale = new Vector3(key.KeyWidth * 0.92f, beamH, 1f);
                        Color bc = Color.Lerp(key.PressedColor, Color.white, key.HitFlash * 0.35f);
                        bc.a = beamAlpha;
                        key.BeamRenderer.material.color = bc;
                    }
                }
            }
        }

        private void BuildChassis()
        {
            float bodyW = TotalWidth + 0.055f;

            // 钢琴主底座（深钢琴漆黑）
            GameObject baseBox = GameObject.CreatePrimitive(PrimitiveType.Cube);
            baseBox.name = "PianoChassis";
            baseBox.transform.SetParent(transform, false);
            baseBox.transform.localPosition = new Vector3(0f, -0.022f, 0.015f);
            baseBox.transform.localScale = new Vector3(bodyW, 0.044f, WhiteKeyLength + 0.075f);
            DestroyCollider(baseBox);
            ApplyLitMaterial(baseBox, new Color(0.055f, 0.062f, 0.088f, 1f), 0.85f);

            // 琴键后方发光判定条（瀑布流音符落点准星线，敲键时动态脉冲加粗闪亮）
            GameObject hitRail = GameObject.CreatePrimitive(PrimitiveType.Cube);
            hitRail.name = "PianoHitLineRail";
            hitRail.transform.SetParent(transform, false);
            hitRail.transform.localPosition = new Vector3(0f, HitLineY - 0.002f, HitLineZ);
            hitRail.transform.localScale = new Vector3(TotalWidth + 0.02f, 0.006f, 0.010f);
            DestroyCollider(hitRail);
            _hitRailTransform = hitRail.transform;
            _hitRailRenderer = hitRail.GetComponent<Renderer>();
            if (_hitRailRenderer != null)
            {
                _hitRailRenderer.material = HvrShaderUtils.CreateUnlitTransparentMaterial(
                    "HitRailMat",
                    new Color(0.28f, 0.86f, 1.0f, 0.88f));
                _hitRailRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }

            // 琴身前缘微发光装饰条，强化三八度分区与立体纵深
            GameObject frontAccent = GameObject.CreatePrimitive(PrimitiveType.Cube);
            frontAccent.name = "PianoFrontAccentStrip";
            frontAccent.transform.SetParent(transform, false);
            frontAccent.transform.localPosition = new Vector3(0f, -0.006f, -WhiteKeyLength * 0.5f - 0.022f);
            frontAccent.transform.localScale = new Vector3(bodyW - 0.03f, 0.004f, 0.005f);
            DestroyCollider(frontAccent);
            Renderer frontRend = frontAccent.GetComponent<Renderer>();
            if (frontRend != null)
            {
                frontRend.sharedMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial(
                    "FrontAccentMat",
                    new Color(0.22f, 0.68f, 0.96f, 0.60f));
                frontRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }

            // 两侧琴腮板
            for (int side = -1; side <= 1; side += 2)
            {
                GameObject cheek = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cheek.name = side < 0 ? "LeftCheek" : "RightCheek";
                cheek.transform.SetParent(transform, false);
                cheek.transform.localPosition = new Vector3(side * (bodyW * 0.5f - 0.012f), 0.014f, 0.015f);
                cheek.transform.localScale = new Vector3(0.024f, 0.052f, WhiteKeyLength + 0.075f);
                DestroyCollider(cheek);
                ApplyLitMaterial(cheek, new Color(0.075f, 0.085f, 0.12f, 1f), 0.85f);
            }
        }

        private void CreateKey(int offset, int whiteColIndex, bool isBlack, float x, Color pressedColor)
        {
            float keyLen = isBlack ? BlackKeyLength : WhiteKeyLength;
            float keyW = isBlack ? BlackKeyWidth : WhiteKeyWidth;
            float keyH = isBlack ? BlackKeyHeight : WhiteKeyHeight;
            float backZ = WhiteKeyLength * 0.5f;

            // 铰链支点位于琴键最远端（靠近音符瀑布流底端），按下时前端自然下沉
            var pivotGo = new GameObject($"KeyPivot_{offset}");
            pivotGo.transform.SetParent(transform, false);
            pivotGo.transform.localPosition = new Vector3(x, isBlack ? WhiteKeyHeight * 0.65f : 0f, backZ);

            GameObject meshGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            meshGo.name = isBlack ? $"BlackKey_{offset}" : $"WhiteKey_{offset}";
            meshGo.transform.SetParent(pivotGo.transform, false);
            meshGo.transform.localPosition = new Vector3(0f, keyH * 0.5f, -keyLen * 0.5f);
            meshGo.transform.localScale = new Vector3(keyW, keyH, keyLen);
            DestroyCollider(meshGo);

            Color idleColor = isBlack
                ? new Color(0.11f, 0.12f, 0.16f, 1f)
                : new Color(0.92f, 0.94f, 0.98f, 1f);
            ApplyLitMaterial(meshGo, idleColor, isBlack ? 0.78f : 0.60f, enableEmission: true);

            // 按下时沿瀑布流轨道向上射出的柔光柱
            GameObject beamGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            beamGo.name = $"KeyBeam_{offset}";
            beamGo.transform.SetParent(transform, false);
            beamGo.transform.localPosition = new Vector3(x, HitLineY + 0.34f, HitLineZ + 0.008f);
            beamGo.transform.localScale = new Vector3(keyW * 0.92f, 0.68f, 1f);
            DestroyCollider(beamGo);
            Renderer beamRend = beamGo.GetComponent<Renderer>();
            if (beamRend != null)
            {
                Color c = pressedColor;
                c.a = 0f;
                beamRend.material = HvrShaderUtils.CreateUnlitTransparentMaterial($"BeamMat_{offset}", c);
                beamRend.enabled = false;
                beamRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }

            // 键面上的机械键盘键帽映射提示文字（随三排白键 / DAW 模式动态同步）
            string label = PianoKeyboardInput.GetKeycapLabelForOffset(offset, _layoutMode);
            Text txt = CreateKeycapLabel(meshGo.transform, label, isBlack, keyW, keyH, keyLen);

            _keysByOffset[offset] = new PianoKeyVisual
            {
                SemitoneOffset = offset,
                WhiteColumnIndex = whiteColIndex,
                IsBlack = isBlack,
                Pivot = pivotGo.transform,
                KeyRenderer = meshGo.GetComponent<Renderer>(),
                BeamRenderer = beamRend,
                BeamTransform = beamGo.transform,
                KeycapText = txt,
                IdleColor = idleColor,
                PressedColor = pressedColor,
                TopCenterLocal = new Vector3(x, HitLineY, HitLineZ),
                KeyWidth = keyW
            };
        }

        private static Text CreateKeycapLabel(
            Transform keyMesh,
            string label,
            bool isBlack,
            float keyW,
            float keyH,
            float keyLen)
        {
            var canvasGo = new GameObject("KeycapCanvas");
            canvasGo.transform.SetParent(keyMesh.parent, false);
            // 位于琴键上表面靠近玩家的一端，朝上可读
            float zOffset = isBlack ? (-keyLen * 0.68f) : (-keyLen * 0.76f);
            canvasGo.transform.localPosition = new Vector3(0f, keyH + 0.0015f, zOffset);
            canvasGo.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            canvasGo.transform.localScale = Vector3.one * 0.00055f;

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            RectTransform rt = canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(keyW / 0.00055f, 44f);

            var textGo = new GameObject("Label");
            textGo.transform.SetParent(canvasGo.transform, false);
            RectTransform trt = textGo.AddComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = Vector2.zero;
            trt.offsetMax = Vector2.zero;

            Text text = textGo.AddComponent<Text>();
            text.text = label;
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                        ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
            text.fontSize = isBlack ? 24 : 34;
            text.fontStyle = FontStyle.Bold;
            text.alignment = TextAnchor.MiddleCenter;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.color = isBlack
                ? new Color(0.86f, 0.90f, 1.0f, 0.92f)
                : new Color(0.14f, 0.18f, 0.28f, 0.88f);
            return text;
        }

        private static void ApplyLitMaterial(GameObject go, Color color, float smoothness, bool enableEmission = false)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null) return;
            Shader sh = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
            var mat = new Material(sh);
            mat.color = color;
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.08f);
            if (enableEmission && mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", Color.black);
            }
            r.material = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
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
