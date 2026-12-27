using System;
using System.IO;
using System.Text;
using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.UI
{
    public enum HvrEnvironmentTheme
    {
        DarkCinemaGlow = 0,
        StarryVoid = 1,
        PureBlack = 2
    }

    public enum HvrVoiceFeedbackStyle
    {
        /// <summary>默认：沉浸静默风（快捷控机仅轻音+底部数值微胶囊+5秒撤销，不压低电影声音）</summary>
        ImmersiveSilent = 0,
        /// <summary>可选：全语音播报风（每条控机操作均朗读确认）</summary>
        SpokenConfirmation = 1
    }

    [Serializable]
    public sealed class HvrUiPreferencesData
    {
        public int environment_theme = (int)HvrEnvironmentTheme.DarkCinemaGlow;
        public int voice_feedback_style = (int)HvrVoiceFeedbackStyle.ImmersiveSilent;
        public bool auto_popup_virtual_keyboard = false;
        public bool sync_both_eyes_diopter = true;
        public bool ui_audio_enabled = true;
        public float eye_render_scale = 1.80f;
    }

    /// <summary>
    /// 跨进程（vr-home / vr-player）实时共享的 HVR Spatial OS UI 与交互偏好配置持久化。
    /// 保存至 &lt;WorkspaceRoot&gt;/builds/hvr_ui_prefs.json，切换应用 100% 保持一致体验。
    /// </summary>
    public static class HvrUiPreferences
    {
        private static HvrUiPreferencesData _data;
        private static string _cachedPath;

        public static event Action OnPreferencesChanged;

        public static string ResolveConfigPath()
        {
            if (!string.IsNullOrEmpty(_cachedPath)) return _cachedPath;
            string root = HvrPassthroughRuntimeBridge.ResolveWorkspaceRoot();
            _cachedPath = Path.Combine(root, "builds", "hvr_ui_prefs.json");
            return _cachedPath;
        }

        public static HvrUiPreferencesData Current
        {
            get
            {
                if (_data == null) Load();
                return _data;
            }
        }

        public static HvrEnvironmentTheme EnvironmentTheme
        {
            get => (HvrEnvironmentTheme)Mathf.Clamp(Current.environment_theme, 0, 2);
            set
            {
                int v = Mathf.Clamp((int)value, 0, 2);
                if (Current.environment_theme == v) return;
                Current.environment_theme = v;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static HvrVoiceFeedbackStyle VoiceFeedbackStyle
        {
            get => (HvrVoiceFeedbackStyle)Mathf.Clamp(Current.voice_feedback_style, 0, 1);
            set
            {
                int v = Mathf.Clamp((int)value, 0, 1);
                if (Current.voice_feedback_style == v) return;
                Current.voice_feedback_style = v;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static bool IsImmersiveSilentVoice => VoiceFeedbackStyle == HvrVoiceFeedbackStyle.ImmersiveSilent;

        public static bool AutoPopupVirtualKeyboard
        {
            get => Current.auto_popup_virtual_keyboard;
            set
            {
                if (Current.auto_popup_virtual_keyboard == value) return;
                Current.auto_popup_virtual_keyboard = value;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static bool SyncBothEyesDiopter
        {
            get => Current.sync_both_eyes_diopter;
            set
            {
                if (Current.sync_both_eyes_diopter == value) return;
                Current.sync_both_eyes_diopter = value;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static bool UiAudioEnabled
        {
            get => Current.ui_audio_enabled;
            set
            {
                if (Current.ui_audio_enabled == value) return;
                Current.ui_audio_enabled = value;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static float EyeRenderScale
        {
            get => Mathf.Clamp(Current.eye_render_scale, 0.80f, 2.25f);
            set
            {
                float clamped = Mathf.Clamp(Mathf.Round(value * 20f) / 20f, 0.80f, 2.25f);
                if (Mathf.Abs(Current.eye_render_scale - clamped) < 0.005f) return;
                Current.eye_render_scale = clamped;
                Save();
                OnPreferencesChanged?.Invoke();
            }
        }

        public static void Load(string customPath = null)
        {
            if (!string.IsNullOrWhiteSpace(customPath))
            {
                _cachedPath = customPath;
            }

            string path = ResolveConfigPath();
            _data = new HvrUiPreferencesData();
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonUtility.FromJson<HvrUiPreferencesData>(json);
                    if (parsed != null) _data = parsed;
                }
            }
            catch
            {
                _data = new HvrUiPreferencesData();
            }
        }

        public static bool Save()
        {
            try
            {
                string path = ResolveConfigPath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonUtility.ToJson(Current, true);
                File.WriteAllText(path, json, new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
