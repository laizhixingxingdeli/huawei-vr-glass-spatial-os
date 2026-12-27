using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// Par-CG012 双目 3D 实景透视模式（由底层 C++20 D3D11 OpenXR 合成器直接执行双目鱼眼正交校正）：
    /// - Off (0)        : 纯 VR 巨幕 / 空间大厅（零额外 GPU 开销）
    /// - FullStereo (1) : 全景 1:1 真 3D 双目实景透视（不摘眼镜找水杯、走动、看门口）
    /// - DeskPortal (2) : 低头看键鼠混合现实小窗（平视看电影 0% 干扰，低头 -15° 自动浮现真手与物理键鼠）
    /// </summary>
    public enum HvrPassthroughMode
    {
        Off = 0,
        FullStereo = 1,
        DeskPortal = 2
    }

    public struct HvrLiveOpticsSnapshot
    {
        public float IpdMm;
        public float FovDeg;
        public bool DistortionEnabled;
        public float DistortionK1;
        public float LensCenterX;
        public float LensCenterY;
        public float LensCenterYDiff;
        public float LeftDiopterDeg;
        public float RightDiopterDeg;
        public bool AutoDiopterBalance;
        public float LeftEyeScaleTrim;
        public float RightEyeScaleTrim;
        public float Sharpness;
        public float Brightness;
        public bool StereoVio6DofEnabled;
        public float MountPitchDeg;
        public float MountRollDeg;

        public static HvrLiveOpticsSnapshot DefaultCv10 => new HvrLiveOpticsSnapshot
        {
            IpdMm = 64.0f,
            FovDeg = 37.5f,
            DistortionEnabled = true,
            DistortionK1 = 0.021f,
            LensCenterX = 0.0f,
            LensCenterY = 0.0f,
            LensCenterYDiff = 0.0f,
            LeftDiopterDeg = 0.0f,
            RightDiopterDeg = 0.0f,
            AutoDiopterBalance = true,
            LeftEyeScaleTrim = 0.0f,
            RightEyeScaleTrim = 0.0f,
            Sharpness = 0.45f,
            Brightness = 1.10f,
            StereoVio6DofEnabled = true,
            MountPitchDeg = 11.0f,
            MountRollDeg = 0.0f
        };
    }

    /// <summary>
    /// 跨应用（vr-home / vr-player / 任意子应用）通用的 3D 实景透视热控制桥接器：
    /// 原子更新 hvr_optics_profile.json（底层合成器每 8 帧 ~88ms 热加载生效），并同步读取遥测中的实时透视状态（兼容 Alt+P 全局热键）。
    /// </summary>
    public static class HvrPassthroughRuntimeBridge
    {
        private static readonly Regex PassthroughModeRegex =
            new Regex("\"passthrough_mode\"\\s*:\\s*(-?\\d+)", RegexOptions.Compiled);

        private static readonly Regex PassthroughTintRegex =
            new Regex("\"passthrough_tint\"\\s*:\\s*(-?\\d+)", RegexOptions.Compiled);

        private static readonly Regex ReclinedModeRegex =
            new Regex("\"reclined_mode\"\\s*:\\s*(true|false|1|0)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex BareGlassesModeRegex =
            new Regex("\"bare_glasses_mode\"\\s*:\\s*(true|false|1|0)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LeftDiopterRegex =
            new Regex("\"left_diopter_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex RightDiopterRegex =
            new Regex("\"right_diopter_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex AutoDiopterRegex =
            new Regex("\"auto_diopter_balance\"\\s*:\\s*(true|false|1|0)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PassthroughOpacityRegex =
            new Regex("\"passthrough_opacity\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex IpdMetersRegex =
            new Regex("\"ipd_meters\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex DistortionEnabledRegex =
            new Regex("\"distortion_enabled\"\\s*:\\s*(true|false|1|0)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex K1RedRegex =
            new Regex("\"k1_red\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex K1GreenRegex =
            new Regex("\"k1_green\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex K1BlueRegex =
            new Regex("\"k1_blue\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex LensCenterXRegex =
            new Regex("\"lens_center_offset_x\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex LensCenterYRegex =
            new Regex("\"lens_center_offset_y\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex LensCenterYDiffRegex =
            new Regex("\"lens_center_offset_y_diff\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex FovLeftRegex =
            new Regex("\"fov_left_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex FovRightRegex =
            new Regex("\"fov_right_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex FovUpRegex =
            new Regex("\"fov_up_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex FovDownRegex =
            new Regex("\"fov_down_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex LeftEyeScaleTrimRegex =
            new Regex("\"left_eye_scale_trim\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex RightEyeScaleTrimRegex =
            new Regex("\"right_eye_scale_trim\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex K2RedRegex =
            new Regex("\"k2_red\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex K2GreenRegex =
            new Regex("\"k2_green\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex K2BlueRegex =
            new Regex("\"k2_blue\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex SharpnessRegex =
            new Regex("\"sharpness\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex BrightnessRegex =
            new Regex("\"brightness\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex EnableVio6DofRegex =
            new Regex("\"enable_stereo_vio_6dof\"\\s*:\\s*(true|false|1|0)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex MountPitchRegex =
            new Regex("\"mount_pitch_offset_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex MountRollRegex =
            new Regex("\"mount_roll_offset_deg\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

        private static readonly Regex RecenterNonceRegex =
            new Regex("\"recenter_nonce\"\\s*:\\s*(-?\\d+)", RegexOptions.Compiled);

        private static HvrPassthroughMode _cachedMode = HvrPassthroughMode.Off;
        private static bool _cachedReclinedMode;
        private static bool _cachedBareGlasses166gMode;
        private static float _cachedLeftDiopterDeg;
        private static float _cachedRightDiopterDeg;
        private static bool _cachedAutoDiopterBalance = true;
        private static string _cachedOpticsPath;
        private static string _cachedTelemetryPath;

        public static HvrPassthroughMode CurrentMode => _cachedMode;
        public static bool IsReclinedMode => _cachedReclinedMode;
        public static bool IsBareGlasses166gMode => _cachedBareGlasses166gMode;
        public static float LeftDiopterDeg => _cachedLeftDiopterDeg;
        public static float RightDiopterDeg => _cachedRightDiopterDeg;
        public static bool AutoDiopterBalance => _cachedAutoDiopterBalance;

        public static event Action<bool> OnReclinedModeChanged;
        public static event Action<float, float, bool> OnDiopterChanged;

        public static HvrPassthroughMode CycleNextMode(HvrPassthroughMode current)
        {
            switch (current)
            {
                case HvrPassthroughMode.Off:
                    return HvrPassthroughMode.DeskPortal;
                case HvrPassthroughMode.DeskPortal:
                    return HvrPassthroughMode.FullStereo;
                default:
                    return HvrPassthroughMode.Off;
            }
        }

        public static string GetModeDisplayName(HvrPassthroughMode mode)
        {
            switch (mode)
            {
                case HvrPassthroughMode.FullStereo:
                    return "全景 3D 实景透视";
                case HvrPassthroughMode.DeskPortal:
                    return "低头桌面键鼠小窗";
                default:
                    return "已关闭";
            }
        }

        public static string GetButtonRichLabel(HvrPassthroughMode mode)
        {
            switch (mode)
            {
                case HvrPassthroughMode.FullStereo:
                    return "<color=#4DF5A3><b>👁 透视:全景</b></color>";
                case HvrPassthroughMode.DeskPortal:
                    return "<color=#52E0FF><b>👁 透视:键鼠</b></color>";
                default:
                    return "<b>👁 透视:关</b>";
            }
        }

        public static string GetReclinedButtonRichLabel(bool reclined, bool bare166g = false)
        {
            if (!reclined)
            {
                return bare166g ? "<color=#52E0FF><b>🛏 166g裸镜</b></color>" : "<b>🛏 躺看:关</b>";
            }
            return bare166g
                ? "<color=#4DF5A3><b>🛏 166g躺看</b></color>"
                : "<color=#4DF5A3><b>🛏 躺看:开</b></color>";
        }

        /// <summary>
        /// 与底层 C++20 D3D11 合成器完全一致的 CV10 Pancake 折叠光路双目屈光参差（0~700°）放大率解算：
        /// M(|D|) = (1 + f0 * |D|) / (1 + de * |D|), f0 = 23.5mm, de = 14.5mm
        /// </summary>
        public static void ComputeOpticalDiopterBalance(
            float leftDeg,
            float rightDeg,
            out float leftUvZoom,
            out float rightUvZoom,
            out float mismatchPercent)
        {
            const float f0 = 0.0235f;
            const float de = 0.0145f;
            float dl = Mathf.Clamp(leftDeg, 0f, 700f) * 0.01f;
            float dr = Mathf.Clamp(rightDeg, 0f, 700f) * 0.01f;

            float magL = (1f + f0 * dl) / (1f + de * dl);
            float magR = (1f + f0 * dr) / (1f + de * dr);
            float magMin = Mathf.Min(magL, magR);
            float magMax = Mathf.Max(magL, magR);

            leftUvZoom = magL / magMin;
            rightUvZoom = magR / magMin;
            mismatchPercent = (magMax / magMin - 1f) * 100f;
        }

        public static string FormatDiopterOsdBanner(float leftDeg, float rightDeg, bool autoBalance)
        {
            int lInt = Mathf.RoundToInt(Mathf.Clamp(leftDeg, 0f, 700f));
            int rInt = Mathf.RoundToInt(Mathf.Clamp(rightDeg, 0f, 700f));
            float lD = -lInt / 100f;
            float rD = -rInt / 100f;
            ComputeOpticalDiopterBalance(lInt, rInt, out _, out _, out float diffPct);

            if (lInt == 0 && rInt == 0)
            {
                return "左 0° (0.00D)  |  右 0° (0.00D) · 正视眼无近视补偿";
            }

            if (!autoBalance)
            {
                return $"左 {lInt}° ({lD:0.00}D)  |  右 {rInt}° ({rD:0.00}D) · 自动光学配平已关闭";
            }

            if (Mathf.Abs(lInt - rInt) < 10)
            {
                return $"左 {lInt}° ({lD:0.00}D)  |  右 {rInt}° ({rD:0.00}D) · 双目等度数色差/锐度已补偿";
            }

            string higherEye = rInt > lInt ? "右眼" : "左眼";
            return $"左 {lInt}° ({lD:0.00}D)  |  右 {rInt}° ({rD:0.00}D) · {higherEye}不等像差 +{diffPct:F2}% 已自动配平";
        }

        public static string ResolveWorkspaceRoot()
        {
            string envRoot = Environment.GetEnvironmentVariable("HVR_WORKSPACE_ROOT");
            if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot))
            {
                return Path.GetFullPath(envRoot);
            }

            try
            {
                string cur = Path.GetFullPath(Application.dataPath);
                for (int i = 0; i < 6 && !string.IsNullOrEmpty(cur); i++)
                {
                    if (Directory.Exists(Path.Combine(cur, "native", "hvr-openxr-runtime")))
                    {
                        return cur;
                    }
                    DirectoryInfo parent = Directory.GetParent(cur);
                    cur = parent != null ? parent.FullName : null;
                }
            }
            catch
            {
                // Fallback below
            }

            return @"c:\program1\VR";
        }

        public static string ResolveOpticsConfigPath()
        {
            if (!string.IsNullOrEmpty(_cachedOpticsPath) && File.Exists(_cachedOpticsPath))
            {
                return _cachedOpticsPath;
            }

            string envPath = Environment.GetEnvironmentVariable("HVR_OPTICS_PROFILE");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            {
                _cachedOpticsPath = envPath;
                return _cachedOpticsPath;
            }

            string root = ResolveWorkspaceRoot();
            _cachedOpticsPath = Path.Combine(root, "native", "hvr-openxr-runtime", "config", "hvr_optics_profile.json");
            return _cachedOpticsPath;
        }

        public static string ResolveTelemetryPath()
        {
            if (!string.IsNullOrEmpty(_cachedTelemetryPath))
            {
                return _cachedTelemetryPath;
            }

            string envTel = Environment.GetEnvironmentVariable("HVR_TELEMETRY_FILE");
            if (!string.IsNullOrWhiteSpace(envTel))
            {
                _cachedTelemetryPath = envTel;
                return _cachedTelemetryPath;
            }

            string root = ResolveWorkspaceRoot();
            _cachedTelemetryPath = Path.Combine(root, "native", "hvr-openxr-runtime", "build", "hvr_runtime_telemetry.json");
            return _cachedTelemetryPath;
        }

        public static bool PollLiveMode(out HvrPassthroughMode mode)
        {
            bool foundPt = false;
            string telPath = ResolveTelemetryPath();
            if (TryReadSharedText(telPath, out string telJson) && !string.IsNullOrEmpty(telJson))
            {
                ParseTelemetryFields(telJson);
                Match m = PassthroughModeRegex.Match(telJson);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int val))
                {
                    _cachedMode = (HvrPassthroughMode)Mathf.Clamp(val, 0, 2);
                    foundPt = true;
                }
            }

            string optPath = ResolveOpticsConfigPath();
            if (TryReadSharedText(optPath, out string optJson) && !string.IsNullOrEmpty(optJson))
            {
                ParseOpticsFields(optJson);
                if (!foundPt)
                {
                    Match m = PassthroughModeRegex.Match(optJson);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int val))
                    {
                        _cachedMode = (HvrPassthroughMode)Mathf.Clamp(val, 0, 2);
                        foundPt = true;
                    }
                }
            }

            mode = _cachedMode;
            return foundPt;
        }

        private static void ParseTelemetryFields(string json)
        {
            Match mb = BareGlassesModeRegex.Match(json);
            if (mb.Success)
            {
                _cachedBareGlasses166gMode = ParseJsonBool(mb.Groups[1].Value);
            }
        }

        private static void ParseOpticsFields(string json)
        {
            Match mr = ReclinedModeRegex.Match(json);
            if (mr.Success)
            {
                _cachedReclinedMode = ParseJsonBool(mr.Groups[1].Value);
            }

            Match ml = LeftDiopterRegex.Match(json);
            if (ml.Success && float.TryParse(ml.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ld))
            {
                _cachedLeftDiopterDeg = Mathf.Clamp(ld, 0f, 700f);
            }

            Match mri = RightDiopterRegex.Match(json);
            if (mri.Success && float.TryParse(mri.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float rd))
            {
                _cachedRightDiopterDeg = Mathf.Clamp(rd, 0f, 700f);
            }

            Match ma = AutoDiopterRegex.Match(json);
            if (ma.Success)
            {
                _cachedAutoDiopterBalance = ParseJsonBool(ma.Groups[1].Value);
            }
        }

        private static bool ParseJsonBool(string token)
        {
            return string.Equals(token, "true", StringComparison.OrdinalIgnoreCase) || token == "1";
        }

        public static bool SetReclinedMode(bool enabled, bool persistToOpticsJson = true)
        {
            bool changed = _cachedReclinedMode != enabled;
            _cachedReclinedMode = enabled;
            bool ok = true;

            if (persistToOpticsJson)
            {
                string optPath = ResolveOpticsConfigPath();
                if (TryReadSharedText(optPath, out string json) && !string.IsNullOrWhiteSpace(json))
                {
                    json = UpsertJsonField(json, ReclinedModeRegex, "reclined_mode", enabled ? "true" : "false");
                    ok = TryWriteAtomicText(optPath, json);
                }
                else
                {
                    ok = false;
                }
            }

            if (changed)
            {
                OnReclinedModeChanged?.Invoke(enabled);
            }
            return ok;
        }

        public static bool ToggleReclinedMode()
        {
            bool next = !_cachedReclinedMode;
            SetReclinedMode(next);
            return next;
        }

        public static bool SetDiopterPrescription(float leftDeg, float rightDeg, bool autoBalance = true, bool persistToOpticsJson = true)
        {
            float clampedL = Mathf.Round(Mathf.Clamp(leftDeg, 0f, 700f));
            float clampedR = Mathf.Round(Mathf.Clamp(rightDeg, 0f, 700f));
            _cachedLeftDiopterDeg = clampedL;
            _cachedRightDiopterDeg = clampedR;
            _cachedAutoDiopterBalance = autoBalance;

            bool ok = true;
            if (persistToOpticsJson)
            {
                string optPath = ResolveOpticsConfigPath();
                if (TryReadSharedText(optPath, out string json) && !string.IsNullOrWhiteSpace(json))
                {
                    string lStr = clampedL.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                    string rStr = clampedR.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                    json = UpsertJsonField(json, LeftDiopterRegex, "left_diopter_deg", lStr);
                    json = UpsertJsonField(json, RightDiopterRegex, "right_diopter_deg", rStr);
                    json = UpsertJsonField(json, AutoDiopterRegex, "auto_diopter_balance", autoBalance ? "true" : "false");
                    ok = TryWriteAtomicText(optPath, json);
                }
                else
                {
                    ok = false;
                }
            }

            OnDiopterChanged?.Invoke(clampedL, clampedR, autoBalance);
            return ok;
        }

        private static string UpsertJsonField(string json, Regex fieldRegex, string key, string rawValueLiteral)
        {
            if (fieldRegex.IsMatch(json))
            {
                return fieldRegex.Replace(json, $"\"{key}\": {rawValueLiteral}", 1);
            }

            int brace = json.LastIndexOf('}');
            if (brace > 0)
            {
                return json.Substring(0, brace).TrimEnd() + $",\n    \"{key}\": {rawValueLiteral}\n}}\n";
            }
            return json;
        }

        public static bool SetMode(HvrPassthroughMode mode, int optionalTint = -1)
        {
            int clamped = Mathf.Clamp((int)mode, 0, 2);
            _cachedMode = (HvrPassthroughMode)clamped;

            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            if (PassthroughModeRegex.IsMatch(json))
            {
                json = PassthroughModeRegex.Replace(json, $"\"passthrough_mode\": {clamped}", 1);
            }
            else
            {
                int brace = json.LastIndexOf('}');
                if (brace > 0)
                {
                    json = json.Substring(0, brace).TrimEnd() + $",\n    \"passthrough_mode\": {clamped}\n}}\n";
                }
            }

            if (optionalTint >= 0)
            {
                int tintVal = optionalTint > 0 ? 1 : 0;
                if (PassthroughTintRegex.IsMatch(json))
                {
                    json = PassthroughTintRegex.Replace(json, $"\"passthrough_tint\": {tintVal}", 1);
                }
            }

            return TryWriteAtomicText(optPath, json);
        }

        public static string ResolveHidConfigPath()
        {
            string envPath = Environment.GetEnvironmentVariable("HVR_HID_CONFIG");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            {
                return envPath;
            }

            string root = ResolveWorkspaceRoot();
            return Path.Combine(root, "native", "hvr-openxr-runtime", "config", "hvr_hid_protocol.json");
        }

        public static bool SetStereoVioEnabled(bool enabled)
        {
            string hidPath = ResolveHidConfigPath();
            if (!TryReadSharedText(hidPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            json = UpsertJsonField(json, EnableVio6DofRegex, "enable_stereo_vio_6dof", enabled ? "true" : "false");
            return TryWriteAtomicText(hidPath, json);
        }

        public static bool SetMountOffsets(float? pitchDeg, float? rollDeg)
        {
            string hidPath = ResolveHidConfigPath();
            if (!TryReadSharedText(hidPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            if (pitchDeg.HasValue)
            {
                string pStr = Mathf.Clamp(pitchDeg.Value, -25f, 25f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                json = UpsertJsonField(json, MountPitchRegex, "mount_pitch_offset_deg", pStr);
            }
            if (rollDeg.HasValue)
            {
                string rStr = Mathf.Clamp(rollDeg.Value, -15f, 15f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                json = UpsertJsonField(json, MountRollRegex, "mount_roll_offset_deg", rStr);
            }
            return TryWriteAtomicText(hidPath, json);
        }

        public static bool TriggerHardwareRecenter()
        {
            string hidPath = ResolveHidConfigPath();
            if (!TryReadSharedText(hidPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            int nextNonce = 1;
            Match m = RecenterNonceRegex.Match(json);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int cur))
            {
                nextNonce = cur + 1;
            }
            json = UpsertJsonField(json, RecenterNonceRegex, "recenter_nonce", nextNonce.ToString());
            return TryWriteAtomicText(hidPath, json);
        }

        public static bool SetIpdMillimeters(float ipdMm)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            float meters = Mathf.Clamp(ipdMm, 54f, 74f) * 0.001f;
            string mStr = meters.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            json = UpsertJsonField(json, IpdMetersRegex, "ipd_meters", mStr);
            return TryWriteAtomicText(optPath, json);
        }

        public static bool SetDistortion(bool? enabled, float? k1Green = null)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            if (enabled.HasValue)
            {
                json = UpsertJsonField(json, DistortionEnabledRegex, "distortion_enabled", enabled.Value ? "true" : "false");
            }
            if (k1Green.HasValue && k1Green.Value >= 0f)
            {
                float k1 = Mathf.Clamp(k1Green.Value, 0f, 0.18f);
                float k1R = Mathf.Clamp(k1 + 0.002f, 0f, 0.20f);
                float k1B = Mathf.Clamp(k1 - 0.002f, 0f, 0.18f);
                json = UpsertJsonField(json, K1RedRegex, "k1_red", k1R.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
                json = UpsertJsonField(json, K1GreenRegex, "k1_green", k1.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
                json = UpsertJsonField(json, K1BlueRegex, "k1_blue", k1B.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
            }
            return TryWriteAtomicText(optPath, json);
        }

        public static bool SetLensCenterOffset(float? offsetX, float? offsetY)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            if (offsetX.HasValue)
            {
                string xStr = Mathf.Clamp(offsetX.Value, -0.15f, 0.15f).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
                json = UpsertJsonField(json, LensCenterXRegex, "lens_center_offset_x", xStr);
            }
            if (offsetY.HasValue)
            {
                string yStr = Mathf.Clamp(offsetY.Value, -0.15f, 0.15f).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
                json = UpsertJsonField(json, LensCenterYRegex, "lens_center_offset_y", yStr);
            }
            return TryWriteAtomicText(optPath, json);
        }

        public static bool SetLensCenterVerticalDiff(float yDiff)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            string dStr = Mathf.Clamp(yDiff, -0.08f, 0.08f).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            json = UpsertJsonField(json, LensCenterYDiffRegex, "lens_center_offset_y_diff", dStr);
            return TryWriteAtomicText(optPath, json);
        }

        public static bool SetFovDegrees(float fovHalfDeg)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            string fStr = Mathf.Clamp(fovHalfDeg, 32.0f, 46.0f).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            json = UpsertJsonField(json, FovLeftRegex, "fov_left_deg", fStr);
            json = UpsertJsonField(json, FovRightRegex, "fov_right_deg", fStr);
            json = UpsertJsonField(json, FovUpRegex, "fov_up_deg", fStr);
            json = UpsertJsonField(json, FovDownRegex, "fov_down_deg", fStr);
            return TryWriteAtomicText(optPath, json);
        }

        public static bool SetEyeScaleTrim(float leftTrim, float rightTrim)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            string lStr = Mathf.Clamp(leftTrim, -0.06f, 0.06f).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            string rStr = Mathf.Clamp(rightTrim, -0.06f, 0.06f).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            json = UpsertJsonField(json, LeftEyeScaleTrimRegex, "left_eye_scale_trim", lStr);
            json = UpsertJsonField(json, RightEyeScaleTrimRegex, "right_eye_scale_trim", rStr);
            return TryWriteAtomicText(optPath, json);
        }

        public static bool ResetOpticsToCv10Defaults()
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            json = UpsertJsonField(json, IpdMetersRegex, "ipd_meters", "0.0640");
            json = UpsertJsonField(json, FovLeftRegex, "fov_left_deg", "37.5");
            json = UpsertJsonField(json, FovRightRegex, "fov_right_deg", "37.5");
            json = UpsertJsonField(json, FovUpRegex, "fov_up_deg", "37.5");
            json = UpsertJsonField(json, FovDownRegex, "fov_down_deg", "37.5");
            json = UpsertJsonField(json, DistortionEnabledRegex, "distortion_enabled", "true");
            json = UpsertJsonField(json, K1RedRegex, "k1_red", "0.0220");
            json = UpsertJsonField(json, K1GreenRegex, "k1_green", "0.0210");
            json = UpsertJsonField(json, K1BlueRegex, "k1_blue", "0.0200");
            json = UpsertJsonField(json, K2RedRegex, "k2_red", "0.0020");
            json = UpsertJsonField(json, K2GreenRegex, "k2_green", "0.0020");
            json = UpsertJsonField(json, K2BlueRegex, "k2_blue", "0.0020");
            json = UpsertJsonField(json, LensCenterXRegex, "lens_center_offset_x", "0.0000");
            json = UpsertJsonField(json, LensCenterYRegex, "lens_center_offset_y", "0.0000");
            json = UpsertJsonField(json, LensCenterYDiffRegex, "lens_center_offset_y_diff", "0.0000");
            json = UpsertJsonField(json, LeftDiopterRegex, "left_diopter_deg", "0.0");
            json = UpsertJsonField(json, RightDiopterRegex, "right_diopter_deg", "0.0");
            json = UpsertJsonField(json, AutoDiopterRegex, "auto_diopter_balance", "true");
            json = UpsertJsonField(json, LeftEyeScaleTrimRegex, "left_eye_scale_trim", "0.0000");
            json = UpsertJsonField(json, RightEyeScaleTrimRegex, "right_eye_scale_trim", "0.0000");
            json = UpsertJsonField(json, SharpnessRegex, "sharpness", "0.45");
            json = UpsertJsonField(json, BrightnessRegex, "brightness", "1.10");
            _cachedLeftDiopterDeg = 0f;
            _cachedRightDiopterDeg = 0f;
            _cachedAutoDiopterBalance = true;
            return TryWriteAtomicText(optPath, json);
        }

        public static HvrLiveOpticsSnapshot ReadLiveOpticsSnapshot()
        {
            HvrLiveOpticsSnapshot snap = HvrLiveOpticsSnapshot.DefaultCv10;
            snap.LeftDiopterDeg = _cachedLeftDiopterDeg;
            snap.RightDiopterDeg = _cachedRightDiopterDeg;
            snap.AutoDiopterBalance = _cachedAutoDiopterBalance;

            string optPath = ResolveOpticsConfigPath();
            if (TryReadSharedText(optPath, out string json) && !string.IsNullOrWhiteSpace(json))
            {
                ParseOpticsFields(json);
                snap.LeftDiopterDeg = _cachedLeftDiopterDeg;
                snap.RightDiopterDeg = _cachedRightDiopterDeg;
                snap.AutoDiopterBalance = _cachedAutoDiopterBalance;

                if (TryMatchFloat(json, IpdMetersRegex, out float ipdM)) snap.IpdMm = Mathf.Clamp(ipdM * 1000f, 52f, 76f);
                if (TryMatchFloat(json, FovLeftRegex, out float fov)) snap.FovDeg = Mathf.Clamp(fov, 32f, 46f);
                if (TryMatchBool(json, DistortionEnabledRegex, out bool distOn)) snap.DistortionEnabled = distOn;
                if (TryMatchFloat(json, K1GreenRegex, out float k1)) snap.DistortionK1 = Mathf.Clamp(k1, 0f, 0.18f);
                if (TryMatchFloat(json, LensCenterXRegex, out float cx)) snap.LensCenterX = Mathf.Clamp(cx, -0.15f, 0.15f);
                if (TryMatchFloat(json, LensCenterYRegex, out float cy)) snap.LensCenterY = Mathf.Clamp(cy, -0.15f, 0.15f);
                if (TryMatchFloat(json, LensCenterYDiffRegex, out float cyd)) snap.LensCenterYDiff = Mathf.Clamp(cyd, -0.08f, 0.08f);
                if (TryMatchFloat(json, LeftEyeScaleTrimRegex, out float lt)) snap.LeftEyeScaleTrim = Mathf.Clamp(lt, -0.06f, 0.06f);
                if (TryMatchFloat(json, RightEyeScaleTrimRegex, out float rt)) snap.RightEyeScaleTrim = Mathf.Clamp(rt, -0.06f, 0.06f);
                if (TryMatchFloat(json, SharpnessRegex, out float sh)) snap.Sharpness = Mathf.Clamp01(sh);
                if (TryMatchFloat(json, BrightnessRegex, out float br)) snap.Brightness = Mathf.Clamp(br, 0.65f, 1.65f);
            }

            string hidPath = ResolveHidConfigPath();
            if (TryReadSharedText(hidPath, out string hidJson) && !string.IsNullOrWhiteSpace(hidJson))
            {
                if (TryMatchBool(hidJson, EnableVio6DofRegex, out bool vio)) snap.StereoVio6DofEnabled = vio;
                if (TryMatchFloat(hidJson, MountPitchRegex, out float mp)) snap.MountPitchDeg = Mathf.Clamp(mp, -25f, 25f);
                if (TryMatchFloat(hidJson, MountRollRegex, out float mr)) snap.MountRollDeg = Mathf.Clamp(mr, -15f, 15f);
            }

            return snap;
        }

        private static bool TryMatchFloat(string json, Regex regex, out float val)
        {
            val = 0f;
            Match m = regex.Match(json);
            return m.Success && float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val);
        }

        private static bool TryMatchBool(string json, Regex regex, out bool val)
        {
            val = false;
            Match m = regex.Match(json);
            if (!m.Success) return false;
            val = ParseJsonBool(m.Groups[1].Value);
            return true;
        }

        public static bool SetPassthroughStyle(float? opacity, int? tint)
        {
            string optPath = ResolveOpticsConfigPath();
            if (!TryReadSharedText(optPath, out string json) || string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            if (opacity.HasValue && opacity.Value > 0f)
            {
                float op = opacity.Value > 1.5f ? Mathf.Clamp(opacity.Value / 100f, 0.20f, 1.0f) : Mathf.Clamp(opacity.Value, 0.20f, 1.0f);
                json = UpsertJsonField(json, PassthroughOpacityRegex, "passthrough_opacity", op.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
            if (tint.HasValue && tint.Value >= 0)
            {
                int tVal = tint.Value > 0 ? 1 : 0;
                json = UpsertJsonField(json, PassthroughTintRegex, "passthrough_tint", tVal.ToString());
            }
            return TryWriteAtomicText(optPath, json);
        }

        public static HvrPassthroughMode CycleMode()
        {
            PollLiveMode(out HvrPassthroughMode cur);
            HvrPassthroughMode next = CycleNextMode(cur);
            SetMode(next);
            return next;
        }

        private static bool TryReadSharedText(string path, out string content)
        {
            content = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    content = sr.ReadToEnd();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);
        private const uint MOVEFILE_REPLACE_EXISTING = 0x1u;
#endif

        private static bool TryWriteAtomicText(string path, string content)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tmp = path + ".pt.tmp";
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                if (MoveFileExW(tmp, path, MOVEFILE_REPLACE_EXISTING))
                {
                    return true;
                }
#endif
                File.Copy(tmp, path, true);
                File.Delete(tmp);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
