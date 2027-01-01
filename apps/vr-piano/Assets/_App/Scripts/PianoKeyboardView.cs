using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrPiano
{
    public sealed class PianoKeyVisual
    {
        public int SemitoneOffset;
        public bool IsBlack;
        public Transform Pivot;
        public Renderer KeyRenderer;
        public Renderer BeamRenderer;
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
    /// 3D 25 键三角钢琴键床（C4..C6 两八度 + 顶 C）：
    /// 带物理铰链按压下沉动画、键帽映射文字提示、按键光柱与命中闪光。
    /// </summary>
    public sealed class PianoKeyboardView : MonoBehaviour
    {
        public const int WhiteKeyCount = 15;
        public const float WhiteKeyPitch = 0.044f;   // 每键间距 4.4cm，总宽 ~66cm，在 VR 甜区内一览无余
        public const float WhiteKeyWidth = 0.0405f;
        public const float WhiteKeyLength = 0.19f;
        public const float WhiteKeyHeight = 0.024f;

        public const float BlackKeyWidth = 0.025f;
        public const float BlackKeyLength = 0.118f;
        public const float BlackKeyHeight = 0.032f;

        private readonly Dictionary<int, PianoKeyVisual> _keysByOffset = new Dictionary<int, PianoKeyVisual>(25);
        private int _baseMidi = PianoKeyboardInput.DefaultBaseMidi;

        public float TotalWidth => WhiteKeyCount * WhiteKeyPitch;
        public float HitLineZ => WhiteKeyLength * 0.5f + 0.01f;
        public float HitLineY => WhiteKeyHeight + 0.012f;

        public IReadOnlyDictionary<int, PianoKeyVisual> KeysByOffset => _keysByOffset;

        public void BuildKeyboard(int baseMidi = PianoKeyboardInput.DefaultBaseMidi)
        {
            _baseMidi = baseMidi;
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

            // 先建 15 个白键
            for (int off = 0; off < PianoKeyboardInput.KeyCount; off++)
            {
                if (PianoKeyboardInput.IsBlackKey(off)) continue;
                float x = startX + whiteIndexByOffset[off] * WhiteKeyPitch;
                Color pressedColor = off < 12
                    ? new Color(0.18f, 0.82f, 1.0f, 1f)   // 低八度：冰蓝青光
                    : new Color(1.0f, 0.78f, 0.22f, 1f);  // 高八度：琥珀金光
                CreateKey(off, false, x, pressedColor);
            }

            // 再建 10 个黑键
            for (int off = 0; off < PianoKeyboardInput.KeyCount; off++)
            {
                if (!PianoKeyboardInput.IsBlackKey(off)) continue;
                int prevWhite = whiteIndexByOffset[off - 1];
                float boundaryX = startX + (prevWhite + 0.5f) * WhiteKeyPitch;
                int semi = off % 12;
                float fineShift = semi == 1 ? -0.002f : semi == 3 ? 0.002f : semi == 6 ? -0.0025f : semi == 10 ? 0.0025f : 0f;
                Color pressedColor = off < 12
                    ? new Color(0.55f, 0.42f, 1.0f, 1f)
                    : new Color(1.0f, 0.44f, 0.78f, 1f);
                CreateKey(off, true, boundaryX + fineShift, pressedColor);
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
            foreach (PianoKeyVisual key in _keysByOffset.Values)
            {
                float target = key.IsPressed ? 1f : 0f;
                key.PressAmount = Mathf.MoveTowards(key.PressAmount, target, dt * (key.IsPressed ? 24f : 14f));
                key.HitFlash = Mathf.MoveTowards(key.HitFlash, 0f, dt * 3.8f);

                if (key.Pivot != null)
                {
                    // 琴键绕后沿轻微向下倾转（模拟真实钢琴键程）
                    key.Pivot.localRotation = Quaternion.Euler(key.PressAmount * 5.2f, 0f, 0f);
                }

                if (key.KeyRenderer != null)
                {
                    Color targetCol = key.IdleColor;
                    if (key.IsPressed)
                    {
                        targetCol = key.PressedColor;
                    }
                    else if (key.IsGuideLit)
                    {
                        targetCol = Color.Lerp(key.IdleColor, key.PressedColor, 0.55f);
                    }

                    if (key.HitFlash > 0.01f)
                    {
                        targetCol = Color.Lerp(targetCol, Color.white, key.HitFlash * 0.65f);
                    }
                    key.KeyRenderer.material.color = targetCol;
                }

                if (key.BeamRenderer != null)
                {
                    float beamAlpha = Mathf.Clamp01(key.PressAmount * 0.55f + key.HitFlash * 0.45f);
                    key.BeamRenderer.enabled = beamAlpha > 0.02f;
                    if (key.BeamRenderer.enabled)
                    {
                        Color bc = key.PressedColor;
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

            // 琴键后方发光判定条（瀑布流音符落点准星线）
            GameObject hitRail = GameObject.CreatePrimitive(PrimitiveType.Cube);
            hitRail.name = "PianoHitLineRail";
            hitRail.transform.SetParent(transform, false);
            hitRail.transform.localPosition = new Vector3(0f, HitLineY - 0.002f, HitLineZ);
            hitRail.transform.localScale = new Vector3(TotalWidth + 0.015f, 0.005f, 0.008f);
            DestroyCollider(hitRail);
            Renderer railRend = hitRail.GetComponent<Renderer>();
            if (railRend != null)
            {
                railRend.sharedMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial(
                    "HitRailMat",
                    new Color(0.32f, 0.86f, 1.0f, 0.88f));
                railRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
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

        private void CreateKey(int offset, bool isBlack, float x, Color pressedColor)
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
            ApplyLitMaterial(meshGo, idleColor, isBlack ? 0.72f : 0.55f);

            // 按下时沿瀑布流轨道向上射出的柔光柱
            GameObject beamGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            beamGo.name = $"KeyBeam_{offset}";
            beamGo.transform.SetParent(transform, false);
            beamGo.transform.localPosition = new Vector3(x, HitLineY + 0.28f, HitLineZ + 0.008f);
            beamGo.transform.localScale = new Vector3(keyW * 0.88f, 0.56f, 1f);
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

            // 键面上的机械键盘键帽映射提示文字（例如 Z / S / Q / 2）
            string label = PianoKeyboardInput.GetKeycapLabelForOffset(offset);
            Text txt = CreateKeycapLabel(meshGo.transform, label, isBlack, keyW, keyH, keyLen);

            _keysByOffset[offset] = new PianoKeyVisual
            {
                SemitoneOffset = offset,
                IsBlack = isBlack,
                Pivot = pivotGo.transform,
                KeyRenderer = meshGo.GetComponent<Renderer>(),
                BeamRenderer = beamRend,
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
            text.fontSize = isBlack ? 24 : 30;
            text.fontStyle = FontStyle.Bold;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = isBlack
                ? new Color(0.86f, 0.90f, 1.0f, 0.92f)
                : new Color(0.14f, 0.18f, 0.28f, 0.88f);
            return text;
        }

        private static void ApplyLitMaterial(GameObject go, Color color, float smoothness)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null) return;
            Shader sh = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
            var mat = new Material(sh);
            mat.color = color;
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.08f);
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
