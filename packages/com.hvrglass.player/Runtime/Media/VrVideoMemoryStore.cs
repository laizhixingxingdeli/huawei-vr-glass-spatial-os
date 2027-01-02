using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HvrGlass.Player.Playback;
using UnityEngine;

namespace HvrGlass.Player.Media
{
    [Serializable]
    public sealed class VrGlobalPlayerPreferences
    {
        public float EyeRenderScale = 1.80f; // RTX 4070 SUPER + CV10 极限压榨 2880x2880/眼 (5760x2880 双眼) + 8x MSAA 超采样
        public float DefaultSharpness = 0.42f;
        public bool AutofocusEnabled = false;
        public bool CinemaEnvironmentEnabled = true;
        public float Volume = 0.85f;
        public bool SubtitlesEnabled = true;
        public int SubtitleFontSize = 28;
        public float SubtitleVerticalOffset = -0.26f;
        public string LastDirectory = string.Empty;
    }

    [Serializable]
    public sealed class VrVideoMemoryRecord
    {
        public string MediaKey = string.Empty;
        public string FilePath = string.Empty;
        public string DisplayTitle = string.Empty;
        public long LastPlayedUtcTicks;

        public double LastPositionSeconds;
        public double DurationSeconds;

        public bool HasCustomSettings;
        public int ProjectionMode;
        public int StereoMode;
        public bool SwapEyes;
        public int StereoEyeOverride;

        public VrScreenSettings ScreenSettings = VrScreenSettings.Default;
        public VrImageSettings ImageSettings = VrImageSettings.Default;

        public float ProgressRatio =>
            DurationSeconds > 1.0 ? Mathf.Clamp01((float)(LastPositionSeconds / DurationSeconds)) : 0f;
    }

    [Serializable]
    internal sealed class VrPlayerPersistencePayload
    {
        public int SchemaVersion = 2;
        public VrGlobalPlayerPreferences Global = new VrGlobalPlayerPreferences();
        public List<VrVideoMemoryRecord> Videos = new List<VrVideoMemoryRecord>();
    }

    /// <summary>
    /// 单片参数记忆、断点续播、最近播放与全局光学偏好持久化存储（对标 HereSphere / SKYBOX）：
    /// - 以文件名 + 文件字节大小作为稳定主键（同一文件移动目录或重命名后仍可命中记忆）；
    /// - 自动保存每个视频的播放进度、投影/立体格式、防斗鸡眼汇聚、画面高低、曲率、亮度与锐化值。
    /// </summary>
    public sealed class VrVideoMemoryStore
    {
        private const int MaxStoredVideos = 200;
        private readonly string _storeFilePath;
        private VrPlayerPersistencePayload _payload = new VrPlayerPersistencePayload();
        private bool _dirty;

        public VrGlobalPlayerPreferences Global => _payload.Global;

        public static string ResolveDefaultStorePath()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                return Path.Combine(
                    userProfile,
                    "AppData", "LocalLow", "HvrGlassWorkspace", "VR视频播放器", "vr-player-memory.json");
            }
            return Path.Combine(Application.persistentDataPath, "vr-player-memory.json");
        }

        public VrVideoMemoryStore(string customFilePath = null)
        {
            _storeFilePath = string.IsNullOrWhiteSpace(customFilePath)
                ? ResolveDefaultStorePath()
                : customFilePath;
            Load();
        }

        public void Load()
        {
            try
            {
                if (File.Exists(_storeFilePath))
                {
                    string json = File.ReadAllText(_storeFilePath, Encoding.UTF8);
                    VrPlayerPersistencePayload loaded = JsonUtility.FromJson<VrPlayerPersistencePayload>(json);
                    if (loaded != null)
                    {
                        _payload = loaded;
                        if (_payload.Global == null) _payload.Global = new VrGlobalPlayerPreferences();
                        if (_payload.Videos == null) _payload.Videos = new List<VrVideoMemoryRecord>();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrPlayer] 读取记忆文件失败，使用默认配置：{ex.Message}");
                _payload = new VrPlayerPersistencePayload();
            }
        }

        public void SaveIfDirty(bool force = false)
        {
            if (!_dirty && !force)
            {
                return;
            }

            try
            {
                string dir = Path.GetDirectoryName(_storeFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                TrimHistoryIfNeeded();
                string json = JsonUtility.ToJson(_payload, true);
                string tmp = _storeFilePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(_storeFilePath))
                {
                    File.Delete(_storeFilePath);
                }
                File.Move(tmp, _storeFilePath);
                _dirty = false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrPlayer] 保存播放记忆失败：{ex.Message}");
            }
        }

        public void MarkGlobalDirty()
        {
            _dirty = true;
        }

        public bool TryGetRecord(string filePathOrUrl, out VrVideoMemoryRecord record)
        {
            string key = ComputeMediaKey(filePathOrUrl);
            for (int i = 0; i < _payload.Videos.Count; i++)
            {
                VrVideoMemoryRecord item = _payload.Videos[i];
                if (string.Equals(item.MediaKey, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.FilePath, filePathOrUrl, StringComparison.OrdinalIgnoreCase))
                {
                    record = item;
                    return true;
                }
            }

            record = null;
            return false;
        }

        public VrVideoMemoryRecord TouchVideo(string filePathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl))
            {
                return null;
            }

            if (!TryGetRecord(filePathOrUrl, out VrVideoMemoryRecord rec))
            {
                rec = new VrVideoMemoryRecord
                {
                    MediaKey = ComputeMediaKey(filePathOrUrl),
                    FilePath = filePathOrUrl,
                    DisplayTitle = SafeExtractName(filePathOrUrl),
                    ScreenSettings = VrScreenSettings.Default,
                    ImageSettings = VrImageSettings.Default
                };
                rec.ImageSettings.Sharpness = _payload.Global.DefaultSharpness;
                _payload.Videos.Add(rec);
            }

            rec.FilePath = filePathOrUrl;
            rec.DisplayTitle = SafeExtractName(filePathOrUrl);
            rec.LastPlayedUtcTicks = DateTime.UtcNow.Ticks;
            _dirty = true;
            return rec;
        }

        public void SaveVideoSettings(
            string filePathOrUrl,
            VrProjectionMode proj,
            VrStereoMode stereo,
            bool swapEyes,
            VrStereoEyeOverride eyeOverride,
            VrScreenSettings screen,
            VrImageSettings image)
        {
            VrVideoMemoryRecord rec = TouchVideo(filePathOrUrl);
            if (rec == null)
            {
                return;
            }

            rec.HasCustomSettings = true;
            rec.ProjectionMode = (int)proj;
            rec.StereoMode = (int)stereo;
            rec.SwapEyes = swapEyes;
            rec.StereoEyeOverride = (int)eyeOverride;
            rec.ScreenSettings = screen;
            rec.ImageSettings = image;
            _dirty = true;
        }

        public void UpdatePlaybackProgress(string filePathOrUrl, double positionSec, double durationSec)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl) || durationSec <= 1.0)
            {
                return;
            }

            VrVideoMemoryRecord rec = TouchVideo(filePathOrUrl);
            if (rec == null)
            {
                return;
            }

            // 播到最后 96% 以上视作看完，下次从头播放
            double ratio = positionSec / durationSec;
            rec.LastPositionSeconds = ratio >= 0.96 ? 0.0 : Math.Max(0.0, positionSec);
            rec.DurationSeconds = durationSec;
            _dirty = true;
        }

        public List<VrVideoMemoryRecord> GetRecentVideos(int maxCount = 30)
        {
            var result = new List<VrVideoMemoryRecord>(_payload.Videos.Count);
            for (int i = 0; i < _payload.Videos.Count; i++)
            {
                VrVideoMemoryRecord item = _payload.Videos[i];
                if (!string.IsNullOrWhiteSpace(item.FilePath))
                {
                    result.Add(item);
                }
            }

            result.Sort((a, b) => b.LastPlayedUtcTicks.CompareTo(a.LastPlayedUtcTicks));
            if (result.Count > maxCount)
            {
                result.RemoveRange(maxCount, result.Count - maxCount);
            }

            return result;
        }

        public static string ComputeMediaKey(string filePathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl))
            {
                return string.Empty;
            }

            string trimmed = filePathOrUrl.Trim().Trim('"');
            try
            {
                if (File.Exists(trimmed))
                {
                    var fi = new FileInfo(trimmed);
                    return $"{fi.Name.ToLowerInvariant()}|{fi.Length}";
                }
            }
            catch
            {
                // Ignore IO errors and fallback to normalized URI
            }

            return trimmed.ToLowerInvariant();
        }

        private void TrimHistoryIfNeeded()
        {
            if (_payload.Videos.Count <= MaxStoredVideos)
            {
                return;
            }

            _payload.Videos.Sort((a, b) => b.LastPlayedUtcTicks.CompareTo(a.LastPlayedUtcTicks));
            _payload.Videos.RemoveRange(MaxStoredVideos, _payload.Videos.Count - MaxStoredVideos);
        }

        private static string SafeExtractName(string path)
        {
            try
            {
                string n = Path.GetFileName(path.Trim().Trim('"'));
                return string.IsNullOrEmpty(n) ? path : n;
            }
            catch
            {
                return path;
            }
        }
    }
}
