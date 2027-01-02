using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace HvrApps.VrHome.Launcher
{
    [Serializable]
    public sealed class VrHomeResumeSnapshot
    {
        public string surface = "Home";
        public string browser_url = string.Empty;
        public long saved_utc_ms;
    }

    /// <summary>
    /// 离开 vr-home 启动独立外部 VR 游戏前保存当前浏览状态（所在视图与浏览器 URL），
    /// 游戏退出返回 vr-home 时自动恢复并清理快照文件。
    /// </summary>
    public static class VrHomeSessionSnapshot
    {
        private const long MaxResumeAgeMs = 6L * 60L * 60L * 1000L; // 6 hours

        public static string ResolveSnapshotPath(string workspaceRoot)
        {
            string root = !string.IsNullOrWhiteSpace(workspaceRoot)
                ? workspaceRoot
                : VrHomeAppCatalog.ResolveWorkspaceRoot();
            return Path.Combine(root, "builds", "hvr_home_resume_state.json");
        }

        public static bool SaveBeforeExternalLaunch(string workspaceRoot, string surface, string browserUrl)
        {
            try
            {
                string path = ResolveSnapshotPath(workspaceRoot);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var snap = new VrHomeResumeSnapshot
                {
                    surface = string.IsNullOrWhiteSpace(surface) ? "Home" : surface,
                    browser_url = browserUrl ?? string.Empty,
                    saved_utc_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                File.WriteAllText(path, JsonUtility.ToJson(snap, true), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrHome] 保存离场浏览状态失败：{ex.Message}");
                return false;
            }
        }

        public static bool TryConsumeResumeSnapshot(string workspaceRoot, out VrHomeResumeSnapshot snapshot)
        {
            snapshot = null;
            string path = ResolveSnapshotPath(workspaceRoot);
            if (!File.Exists(path)) return false;

            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                File.Delete(path);
                VrHomeResumeSnapshot parsed = JsonUtility.FromJson<VrHomeResumeSnapshot>(raw);
                if (parsed == null) return false;

                long ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - parsed.saved_utc_ms;
                if (ageMs < 0 || ageMs > MaxResumeAgeMs) return false;

                snapshot = parsed;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrHome] 读取离场恢复状态失败：{ex.Message}");
                try { File.Delete(path); } catch { }
                return false;
            }
        }
    }
}
