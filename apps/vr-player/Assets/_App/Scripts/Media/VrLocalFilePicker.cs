using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace HvrApps.VrPlayer.Media
{
    public readonly struct VrQuickFolderItem
    {
        public readonly string Label;
        public readonly string FullPath;

        public VrQuickFolderItem(string label, string fullPath)
        {
            Label = label;
            FullPath = fullPath;
        }
    }

    /// <summary>
    /// Windows 原生文件选择对话框（纯 P/Invoke comdlg32.dll，零外部 DLL 依赖，Editor 与 Standalone x64 通用）
    /// 与本地常用视频目录探测工具。
    /// </summary>
    public static class VrLocalFilePicker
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
        /// 异步后台 STA 线程选片，杜绝阻塞 VR 90Hz 渲染循环。
        /// </summary>
        public static bool OpenVideoFileDialogAsync(string initialDirectory, Action<string> onCompleted)
        {
            if (System.Threading.Interlocked.CompareExchange(ref s_DialogActive, 1, 0) != 0)
            {
                return false;
            }

#if UNITY_EDITOR
            string path = OpenVideoFileDialog(initialDirectory);
            System.Threading.Interlocked.Exchange(ref s_DialogActive, 0);
            onCompleted?.Invoke(path);
            return true;
#else
            var thread = new System.Threading.Thread(() =>
            {
                string picked = null;
                try
                {
                    picked = OpenVideoFileDialog(initialDirectory);
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref s_DialogActive, 0);
                    onCompleted?.Invoke(picked);
                }
            })
            {
                IsBackground = true,
                Name = "HvrPlayerAsyncFilePicker"
            };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            return true;
#endif
        }

        /// <summary>
        /// 弹出 Windows 系统文件选择框，返回选中的视频绝对路径（用户取消则返回 null）。
        /// </summary>
        public static string OpenVideoFileDialog(string initialDirectory = null)
        {
#if UNITY_EDITOR
            string startDir = !string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)
                ? initialDirectory
                : GetDefaultVideosDirectory();
            string path = UnityEditor.EditorUtility.OpenFilePanel(
                "选择本地 VR / 2D 视频文件",
                startDir,
                "mp4,m4v,mov,webm,wmv,asf,avi,mkv");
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

                string startDir = !string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)
                    ? initialDirectory
                    : GetDefaultVideosDirectory();

                var ofn = new OpenFileNameW
                {
                    lStructSize = Marshal.SizeOf(typeof(OpenFileNameW)),
                    hwndOwner = IntPtr.Zero,
                    lpstrFilter = "视频文件 (*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv)\0*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.asf;*.avi;*.mkv\0所有文件 (*.*)\0*.*\0\0",
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = MaxFileBufferChars,
                    lpstrInitialDir = startDir,
                    lpstrTitle = "选择本地 VR / 2D 视频文件",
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
                Debug.LogWarning($"[VrPlayer] 调用 Windows 文件对话框失败：{ex.Message}");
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

        public static string GetDefaultVideosDirectory()
        {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (!string.IsNullOrEmpty(videos) && Directory.Exists(videos))
            {
                return videos;
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile) && Directory.Exists(userProfile))
            {
                return userProfile;
            }

            return Application.dataPath;
        }

        public static List<VrQuickFolderItem> GetQuickMediaFolders()
        {
            var list = new List<VrQuickFolderItem>(8);

            AddIfExists(list, "视频库", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                AddIfExists(list, "下载", Path.Combine(userProfile, "Downloads"));
            }

            AddIfExists(list, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.Desktop));

            if (!string.IsNullOrEmpty(Application.streamingAssetsPath) && Directory.Exists(Application.streamingAssetsPath))
            {
                AddIfExists(list, "示例", Application.streamingAssetsPath);
            }

            // 加入电脑盘符（如 C:\, D:\）方便头显内自由浏览
            try
            {
                string[] drives = Directory.GetLogicalDrives();
                for (int i = 0; i < drives.Length && list.Count < 7; i++)
                {
                    string drive = drives[i];
                    if (Directory.Exists(drive))
                    {
                        string shortName = drive.TrimEnd('\\');
                        list.Add(new VrQuickFolderItem(shortName, drive));
                    }
                }
            }
            catch
            {
                // 忽略不可访问盘符
            }

            return list;
        }

        private static void AddIfExists(List<VrQuickFolderItem> target, string label, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return;
            }

            for (int i = 0; i < target.Count; i++)
            {
                if (string.Equals(target[i].FullPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            target.Add(new VrQuickFolderItem(label, path));
        }
    }
}
