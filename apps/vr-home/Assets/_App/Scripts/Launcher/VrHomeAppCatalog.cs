using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HvrApps.VrHome.Launcher
{
    [Serializable]
    public sealed class VrHomeAppEntry
    {
        public string Id = string.Empty;
        public string DisplayName = string.Empty;
        public string Subtitle = string.Empty;
        public string Badge = "VR";
        public string ExePath = string.Empty;
        public string DefaultArguments = string.Empty;
        public bool IsBuilt;
        public bool IsSystemAction;
    }

    [Serializable]
    public sealed class VrRecentVideoEntry
    {
        public string FilePath = string.Empty;
        public string DisplayTitle = string.Empty;
        public double LastPositionSeconds;
        public double DurationSeconds;
        public long LastPlayedUtcTicks;
        public bool FileExists;
    }

    [Serializable]
    public sealed class VrShellHandoffRequest
    {
        public string action = "launch";
        public string app_id = string.Empty;
        public string display_name = string.Empty;
        public string exe_path = string.Empty;
        public string video_path = string.Empty;
        public string extra_args = string.Empty;
        public bool return_to_home = true;
    }

    [Serializable]
    internal sealed class CustomAppsFilePayload
    {
        public List<VrHomeAppEntry> apps = new List<VrHomeAppEntry>();
    }

    [Serializable]
    internal sealed class PlayerMemoryVideoMirror
    {
        public string FilePath = string.Empty;
        public string DisplayTitle = string.Empty;
        public long LastPlayedUtcTicks;
        public double LastPositionSeconds;
        public double DurationSeconds;
    }

    [Serializable]
    internal sealed class PlayerMemoryFileMirror
    {
        public List<PlayerMemoryVideoMirror> Videos = new List<PlayerMemoryVideoMirror>();
    }

    /// <summary>
    /// VR 空间桌面应用发现、最近影片读取与 OpenXR 无缝接力启动器：
    /// - 自动定位统一工作区根目录（c:\program1\VR），扫描 builds\ 下已编译的所有自研 VR 应用；
    /// - 支持读取 builds\vr-home-apps.json 扩展自定义 VR 应用卡片；
    /// - 直接读取 VR 视频播放器的单片记忆文件（vr-player-memory.json），展示最近播放影片并支持一键续播；
    /// - 与 tools\hvr-shell-host.ps1 配合：写入 hvr_shell_handoff.json 后安全退出当前 OpenXR 会话，
    ///   由宿主管家无缝将头显与 Par-CG012 移交目标应用，目标应用关闭后再自动回到 VR 空间桌面。
    /// </summary>
    public sealed class VrHomeAppCatalog
    {
        private readonly string _workspaceRoot;
        private readonly string _handoffFilePath;
        private readonly string _customAppsJsonPath;
        private readonly string _playerMemoryJsonPath;

        public string WorkspaceRoot => _workspaceRoot;
        public string HandoffFilePath => _handoffFilePath;
        public bool IsRunningUnderShellHost =>
            string.Equals(Environment.GetEnvironmentVariable("HVR_SHELL_HOST"), "1", StringComparison.OrdinalIgnoreCase);

        public List<VrHomeAppEntry> Apps { get; } = new List<VrHomeAppEntry>(8);
        public List<VrRecentVideoEntry> RecentVideos { get; } = new List<VrRecentVideoEntry>(8);

        public VrHomeAppCatalog(string customWorkspaceRoot = null, string customHandoffPath = null, string customPlayerMemoryPath = null)
        {
            _workspaceRoot = !string.IsNullOrWhiteSpace(customWorkspaceRoot)
                ? Path.GetFullPath(customWorkspaceRoot)
                : ResolveWorkspaceRoot();

            string envHandoff = Environment.GetEnvironmentVariable("HVR_HANDOFF_FILE");
            _handoffFilePath = !string.IsNullOrWhiteSpace(customHandoffPath)
                ? customHandoffPath
                : (!string.IsNullOrWhiteSpace(envHandoff)
                    ? envHandoff
                    : Path.Combine(_workspaceRoot, "builds", "hvr_shell_handoff.json"));

            _customAppsJsonPath = Path.Combine(_workspaceRoot, "builds", "vr-home-apps.json");

            if (!string.IsNullOrWhiteSpace(customPlayerMemoryPath))
            {
                _playerMemoryJsonPath = customPlayerMemoryPath;
            }
            else
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                _playerMemoryJsonPath = Path.Combine(
                    userProfile,
                    "AppData", "LocalLow", "HvrGlassWorkspace", "VR视频播放器", "vr-player-memory.json");
            }

            Refresh();
        }

        public void Refresh()
        {
            Apps.Clear();
            RecentVideos.Clear();

            // 1. 核心内置应用：VR 视频播放器 + HVR 空间钢琴
            string playerExe = Path.Combine(_workspaceRoot, "builds", "vr-player", "vr-player.exe");
            Apps.Add(new VrHomeAppEntry
            {
                Id = "vr-player",
                DisplayName = "VR 视频播放器",
                Subtitle = "180°/360° 立体影院 · 防斗鸡眼 · CAS 锐化",
                Badge = "影院",
                ExePath = playerExe,
                IsBuilt = File.Exists(playerExe)
            });

            string pianoExe = Path.Combine(_workspaceRoot, "builds", "vr-piano", "vr-piano.exe");
            Apps.Add(new VrHomeAppEntry
            {
                Id = "vr-piano",
                DisplayName = "HVR 空间钢琴",
                Subtitle = "90Hz 3D 钢琴 · 瀑布流音游 · 机械键盘实时合成",
                Badge = "音乐",
                ExePath = pianoExe,
                IsBuilt = File.Exists(pianoExe)
            });

            // 2. 扫描 builds 下其他已编译的自研 VR 应用（排除已内置的 vr-home / vr-player / vr-piano）
            string buildsDir = Path.Combine(_workspaceRoot, "builds");
            if (Directory.Exists(buildsDir))
            {
                try
                {
                    string[] subDirs = Directory.GetDirectories(buildsDir);
                    for (int i = 0; i < subDirs.Length; i++)
                    {
                        string folderName = Path.GetFileName(subDirs[i]);
                        if (string.Equals(folderName, "vr-home", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(folderName, "vr-player", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(folderName, "vr-piano", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string candidateExe = Path.Combine(subDirs[i], folderName + ".exe");
                        if (!File.Exists(candidateExe))
                        {
                            string[] anyExes = Directory.GetFiles(subDirs[i], "*.exe", SearchOption.TopDirectoryOnly);
                            if (anyExes.Length > 0)
                            {
                                candidateExe = anyExes[0];
                            }
                        }

                        if (File.Exists(candidateExe))
                        {
                            Apps.Add(new VrHomeAppEntry
                            {
                                Id = folderName,
                                DisplayName = FormatAppDisplayName(folderName),
                                Subtitle = "工作区自研 PCVR 应用（自研驱动直连）",
                                Badge = "应用",
                                ExePath = candidateExe,
                                IsBuilt = true
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[VrHome] 扫描 builds 目录失败：{ex.Message}");
                }
            }

            // 3. 加载可选的自定义应用清单（builds/vr-home-apps.json）
            LoadCustomApps();

            // 4. 加载 VR 视频播放器最近播放历史
            LoadRecentVideos();
        }

        public VrHomeAppEntry FindAppById(string appId)
        {
            for (int i = 0; i < Apps.Count; i++)
            {
                if (string.Equals(Apps[i].Id, appId, StringComparison.OrdinalIgnoreCase))
                {
                    return Apps[i];
                }
            }
            return null;
        }

        public bool RequestLaunchApp(VrHomeAppEntry entry, string optionalVideoPath, out string message)
        {
            if (entry == null)
            {
                message = "未找到目标应用";
                return false;
            }

            if (string.IsNullOrWhiteSpace(entry.ExePath) || !File.Exists(entry.ExePath))
            {
                message = $"未找到可执行文件：{Path.GetFileName(entry.ExePath)}（请先编译该应用）";
                return false;
            }

            var req = new VrShellHandoffRequest
            {
                action = "launch",
                app_id = entry.Id,
                display_name = entry.DisplayName,
                exe_path = entry.ExePath,
                video_path = optionalVideoPath ?? string.Empty,
                extra_args = entry.DefaultArguments ?? string.Empty,
                return_to_home = true
            };

            if (!WriteHandoffFile(req, out string err))
            {
                message = $"写入切换请求失败：{err}";
                return false;
            }

            // 若未通过 hvr-shell-host.ps1 启动（用户直接双击 vr-home.exe），则直接启动目标进程
            if (!IsRunningUnderShellHost && !Application.isEditor)
            {
                TryDirectSpawnProcess(req);
            }

            message = $"正在切换至【{entry.DisplayName}】...";
            return true;
        }

        public bool RequestExitVrDesktop(out string message)
        {
            var req = new VrShellHandoffRequest
            {
                action = "exit",
                app_id = "vr-home",
                display_name = "退出 VR 空间桌面",
                return_to_home = false
            };

            if (!WriteHandoffFile(req, out string err))
            {
                message = $"写入退出指令失败：{err}";
                return false;
            }

            message = "正在安全关闭 VR 空间桌面并释放头显...";
            return true;
        }

        public bool WriteHandoffFile(VrShellHandoffRequest request, out string error)
        {
            error = string.Empty;
            try
            {
                string dir = Path.GetDirectoryName(_handoffFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonUtility.ToJson(request, true);
                File.WriteAllText(_handoffFilePath, json, new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static string ResolveWorkspaceRoot()
        {
            string envRoot = Environment.GetEnvironmentVariable("HVR_WORKSPACE_ROOT");
            if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot))
            {
                return Path.GetFullPath(envRoot);
            }

            string probe = Application.dataPath;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(probe); depth++)
            {
                if (Directory.Exists(Path.Combine(probe, "native", "hvr-openxr-runtime")) &&
                    Directory.Exists(Path.Combine(probe, "packages")))
                {
                    return Path.GetFullPath(probe);
                }

                DirectoryInfo parent = Directory.GetParent(probe);
                probe = parent != null ? parent.FullName : null;
            }

            return Directory.GetCurrentDirectory();
        }

        private void LoadCustomApps()
        {
            if (!File.Exists(_customAppsJsonPath))
            {
                return;
            }

            try
            {
                string json = File.ReadAllText(_customAppsJsonPath, Encoding.UTF8);
                CustomAppsFilePayload payload = JsonUtility.FromJson<CustomAppsFilePayload>(json);
                if (payload?.apps == null)
                {
                    return;
                }

                for (int i = 0; i < payload.apps.Count; i++)
                {
                    VrHomeAppEntry custom = payload.apps[i];
                    if (custom == null || string.IsNullOrWhiteSpace(custom.ExePath))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(custom.Id))
                    {
                        custom.Id = Path.GetFileNameWithoutExtension(custom.ExePath);
                    }
                    if (string.IsNullOrWhiteSpace(custom.DisplayName))
                    {
                        custom.DisplayName = custom.Id;
                    }
                    if (string.IsNullOrWhiteSpace(custom.Badge))
                    {
                        custom.Badge = "扩展";
                    }

                    custom.IsBuilt = File.Exists(custom.ExePath);
                    if (FindAppById(custom.Id) == null)
                    {
                        Apps.Add(custom);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrHome] 读取自定义应用列表失败：{ex.Message}");
            }
        }

        private void LoadRecentVideos()
        {
            if (string.IsNullOrWhiteSpace(_playerMemoryJsonPath) || !File.Exists(_playerMemoryJsonPath))
            {
                return;
            }

            try
            {
                string json = File.ReadAllText(_playerMemoryJsonPath, Encoding.UTF8);
                PlayerMemoryFileMirror mirror = JsonUtility.FromJson<PlayerMemoryFileMirror>(json);
                if (mirror?.Videos == null)
                {
                    return;
                }

                mirror.Videos.Sort((a, b) => b.LastPlayedUtcTicks.CompareTo(a.LastPlayedUtcTicks));
                for (int i = 0; i < mirror.Videos.Count && RecentVideos.Count < 8; i++)
                {
                    PlayerMemoryVideoMirror v = mirror.Videos[i];
                    if (v == null || string.IsNullOrWhiteSpace(v.FilePath))
                    {
                        continue;
                    }

                    bool exists = File.Exists(v.FilePath);
                    if (!exists)
                    {
                        continue;
                    }

                    RecentVideos.Add(new VrRecentVideoEntry
                    {
                        FilePath = v.FilePath,
                        DisplayTitle = !string.IsNullOrWhiteSpace(v.DisplayTitle)
                            ? v.DisplayTitle
                            : Path.GetFileName(v.FilePath),
                        LastPositionSeconds = v.LastPositionSeconds,
                        DurationSeconds = v.DurationSeconds,
                        LastPlayedUtcTicks = v.LastPlayedUtcTicks,
                        FileExists = true
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrHome] 读取最近播放影片失败：{ex.Message}");
            }
        }

        private void TryDirectSpawnProcess(VrShellHandoffRequest req)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = req.exe_path,
                    WorkingDirectory = Path.GetDirectoryName(req.exe_path) ?? _workspaceRoot,
                    UseShellExecute = false
                };

                var args = new StringBuilder("-screen-fullscreen 0 -screen-width 1280 -screen-height 720");
                if (!string.IsNullOrWhiteSpace(req.extra_args))
                {
                    args.Append(' ').Append(req.extra_args);
                }
                if (!string.IsNullOrWhiteSpace(req.video_path))
                {
                    args.Append(" \"").Append(req.video_path).Append('"');
                }
                psi.Arguments = args.ToString();

                string runtimeJson = Path.Combine(_workspaceRoot, "native", "hvr-openxr-runtime", "build", "hvr_openxr_runtime.json");
                if (File.Exists(runtimeJson))
                {
                    psi.EnvironmentVariables["XR_RUNTIME_JSON"] = runtimeJson;
                }

                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[VrHome] 直接启动应用失败：{ex.Message}");
            }
        }

        private static string FormatAppDisplayName(string folderName)
        {
            if (string.Equals(folderName, "vr-playground", StringComparison.OrdinalIgnoreCase))
            {
                return "PCVR 沙盒实验场";
            }
            return folderName;
        }
    }

    /// <summary>
    /// 轻量原生 Windows 文件选择框（纯 comdlg32.dll P/Invoke），供 VR 桌面一键选片直播。
    /// </summary>
    public static class VrHomeFilePicker
    {
        private const int MaxFileBufferChars = 1024;
        private const int OfnFileMustExist = 0x00001000;
        private const int OfnPathMustExist = 0x00000800;
        private const int OfnNoChangeDir = 0x00000008;
        private const int OfnExplorer = 0x00080000;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileNameW
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string lpstrFilter;
            public string lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public string lpstrFileTitle;
            public int nMaxFileTitle;
            public string lpstrInitialDir;
            public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string lpstrTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileNameW ofn);
#endif

        private static int s_DialogActive;

        public static bool IsDialogOpen => System.Threading.Interlocked.CompareExchange(ref s_DialogActive, 0, 0) != 0;

        /// <summary>
        /// 异步 STA 线程弹出 Windows 选片对话框：彻底杜绝阻塞 Unity 主线程导致头显画面卡死！
        /// </summary>
        public static bool OpenVideoFileDialogAsync(Action<string> onCompleted)
        {
            if (System.Threading.Interlocked.CompareExchange(ref s_DialogActive, 1, 0) != 0)
            {
                return false;
            }

#if UNITY_EDITOR
            string path = OpenVideoFileDialog();
            System.Threading.Interlocked.Exchange(ref s_DialogActive, 0);
            onCompleted?.Invoke(path);
            return true;
#else
            var thread = new System.Threading.Thread(() =>
            {
                string picked = null;
                try
                {
                    picked = OpenVideoFileDialog();
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref s_DialogActive, 0);
                    onCompleted?.Invoke(picked);
                }
            })
            {
                IsBackground = true,
                Name = "HvrAsyncFilePicker"
            };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            return true;
#endif
        }

        public static string OpenVideoFileDialog()
        {
#if UNITY_EDITOR
            string path = UnityEditor.EditorUtility.OpenFilePanel(
                "选择要直接播放的 VR / 2D 视频",
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "mp4,m4v,mov,webm,wmv,avi,mkv");
            return string.IsNullOrEmpty(path) ? null : Path.GetFullPath(path);
#elif UNITY_STANDALONE_WIN
            IntPtr fileBuffer = IntPtr.Zero;
            try
            {
                int byteSize = MaxFileBufferChars * 2;
                fileBuffer = Marshal.AllocHGlobal(byteSize);
                for (int i = 0; i < byteSize; i++)
                {
                    Marshal.WriteByte(fileBuffer, i, 0);
                }

                string startDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrEmpty(startDir) || !Directory.Exists(startDir))
                {
                    startDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                }

                var ofn = new OpenFileNameW
                {
                    lStructSize = Marshal.SizeOf(typeof(OpenFileNameW)),
                    hwndOwner = IntPtr.Zero,
                    lpstrFilter = "视频文件 (*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv)\0*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv\0所有文件 (*.*)\0*.*\0\0",
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = MaxFileBufferChars,
                    lpstrInitialDir = startDir,
                    lpstrTitle = "选择要直接播放的 VR / 2D 视频",
                    Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir
                };

                if (GetOpenFileNameW(ref ofn))
                {
                    string selected = Marshal.PtrToStringUni(fileBuffer);
                    if (!string.IsNullOrWhiteSpace(selected) && File.Exists(selected))
                    {
                        return Path.GetFullPath(selected);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrHome] 打开选片对话框失败：{ex.Message}");
            }
            finally
            {
                if (fileBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(fileBuffer);
                }
            }
            return null;
#else
            return null;
#endif
        }
    }
}
