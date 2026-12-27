using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 纯 VR 空间本地选片抽屉（彻底免摘眼镜、零卡死）：
    /// - 点击空间主页「挑选本地影片」时直接在眼前暗色磨砂玻璃中展开，无需切回 Windows 桌面弹窗；
    /// - 支持桌面 / 视频 / 下载 / 本地盘符快捷胶囊 + 滚轮/摇杆平滑浏览目录与视频文件 + 自动识别 180°/360°/SBS 标签；
    /// - 仍保留右上角「电脑弹窗」备用入口供极少数场景使用。
    /// </summary>
    public sealed class HvrInVrMediaPickerPanel : MonoBehaviour
    {
        private const string LastDirPrefKey = "HvrInVrMediaPicker_LastDir";

        private static readonly HashSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mov", ".webm", ".wmv", ".asf", ".avi", ".ogv", ".mkv", ".ts", ".m2ts", ".flv"
        };

        private readonly struct PickerEntry
        {
            public readonly string Name;
            public readonly string FullPath;
            public readonly bool IsDirectory;
            public readonly long SizeBytes;

            public PickerEntry(string name, string fullPath, bool isDir, long sizeBytes)
            {
                Name = name;
                FullPath = fullPath;
                IsDirectory = isDir;
                SizeBytes = sizeBytes;
            }
        }

        private HvrCanvasFader _fader;
        private HvrGlassScrollView _scrollView;
        private Text _pathText;
        private Text _emptyHintText;
        private string _currentDir = string.Empty;
        private bool _isOpen;

        public bool IsOpen => _isOpen;
        public string CurrentDirectory => _currentDir;

        public event Action<string> OnVideoSelected;
        public event Action OnFallbackWindowsDialogRequested;
        public event Action OnClosed;

        public static HvrInVrMediaPickerPanel Create(
            Transform parent,
            Vector3 localPos,
            float worldScale = 0.00124f,
            int sortingOrder = 44)
        {
            var canvasGo = new GameObject("HvrInVrMediaPickerCanvas");
            canvasGo.transform.SetParent(parent, false);
            canvasGo.transform.localPosition = localPos;
            canvasGo.transform.localRotation = Quaternion.identity;

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = sortingOrder;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            canvasGo.AddComponent<GraphicRaycaster>();
            canvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(960f, 520f);
            rt.localScale = Vector3.one * worldScale;

            var fader = canvasGo.AddComponent<HvrCanvasFader>();
            fader.EnsureInit(rt, disableWhenHidden: true);

            var panel = canvasGo.AddComponent<HvrInVrMediaPickerPanel>();
            panel._fader = fader;
            panel.BuildUi(rt);
            panel.Close(immediate: true);
            return panel;
        }

        public void Open(string optionalStartDir = null)
        {
            _isOpen = true;
            _fader?.SetVisible(true);

            string targetDir = optionalStartDir;
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            {
                string saved = PlayerPrefs.GetString(LastDirPrefKey, string.Empty);
                if (!string.IsNullOrWhiteSpace(saved) && Directory.Exists(saved))
                {
                    targetDir = saved;
                }
            }
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            {
                targetDir = ResolveDefaultVideoDirectory();
            }

            OpenDirectory(targetDir);
        }

        public void Close(bool immediate = false)
        {
            bool wasOpen = _isOpen;
            _isOpen = false;
            _fader?.SetVisible(false, immediate);
            if (wasOpen) OnClosed?.Invoke();
        }

        public void OpenDirectory(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return;
            _currentDir = Path.GetFullPath(dirPath);
            PlayerPrefs.SetString(LastDirPrefKey, _currentDir);
            RefreshDirectoryEntries();
        }

        private void BuildUi(RectTransform root)
        {
            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                root,
                "InVrMediaPickerGlass",
                Vector2.zero,
                new Vector2(960f, 520f),
                28f,
                HvrGlassTheme.GlassBaseElevated,
                HvrGlassTheme.GlassRimHighlight,
                true);

            // Header (Y = +228)
            HvrGlassTheme.CreateIcon(card, "HdrIcon", HvrIconKind.Library, new Vector2(-438f, 228f), 24f, HvrGlassTheme.AccentPrimary);
            HvrGlassTheme.CreateLabel(
                card, "HdrTitle", "VR 空间本地选片（免摘眼镜直选）",
                new Vector2(-216f, 228f), new Vector2(400f, 34f), 21,
                TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);

            HvrGlassTheme.CreateButton(
                card, "BtnFallbackSys", "电脑窗口", HvrIconKind.Desktop,
                new Vector2(328f, 228f), new Vector2(120f, 36f), 14,
                () =>
                {
                    Close();
                    OnFallbackWindowsDialogRequested?.Invoke();
                },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card, "BtnClosePicker", string.Empty, HvrIconKind.Close,
                new Vector2(436f, 228f), new Vector2(40f, 40f), 16,
                () => Close(),
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateDivider(card, "HdrDiv", new Vector2(0f, 198f), new Vector2(912f, 1.2f));

            // Quick Folders Row (Y = +168)
            var quickDirs = BuildQuickFolders();
            float xCursor = -414f;
            for (int i = 0; i < quickDirs.Count && i < 7; i++)
            {
                string label = quickDirs[i].Key;
                string path = quickDirs[i].Value;
                HvrGlassTheme.CreateButton(
                    card, $"QuickDir_{i}", label, HvrIconKind.None,
                    new Vector2(xCursor + i * 96f, 168f), new Vector2(90f, 36f), 14,
                    () => OpenDirectory(path),
                    HvrButtonStyle.FilledPill);
            }

            HvrGlassTheme.CreateButton(
                card, "BtnUpDir", "上级", HvrIconKind.Back,
                new Vector2(332f, 168f), new Vector2(84f, 36f), 14,
                NavigateParentDirectory,
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card, "BtnReloadDir", string.Empty, HvrIconKind.Reload,
                new Vector2(416f, 168f), new Vector2(40f, 36f), 14,
                RefreshDirectoryEntries,
                HvrButtonStyle.Borderless);

            // Current Path Label (Y = +132)
            _pathText = HvrGlassTheme.CreateLabel(
                card, "PathLabel", "目录",
                new Vector2(0f, 132f), new Vector2(908f, 24f), 14,
                TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // Scrollable File List
            _scrollView = HvrGlassScrollView.Create(
                card, "PickerScrollList",
                new Vector2(0f, -66f), new Vector2(912f, 360f));

            _emptyHintText = HvrGlassTheme.CreateLabel(
                card, "EmptyHint",
                "当前文件夹暂无视频 · 点击上方快捷目录或盘符浏览（滚轮/摇杆平滑翻页）",
                new Vector2(0f, -66f), new Vector2(820f, 52f), 16,
                TextAnchor.MiddleCenter, HvrGlassTheme.TextSecondary);
        }

        private void NavigateParentDirectory()
        {
            if (string.IsNullOrWhiteSpace(_currentDir)) return;
            try
            {
                DirectoryInfo parent = Directory.GetParent(_currentDir);
                if (parent != null && parent.Exists)
                {
                    OpenDirectory(parent.FullName);
                }
            }
            catch { }
        }

        private void RefreshDirectoryEntries()
        {
            if (_scrollView == null) return;

            var items = new List<PickerEntry>(128);
            string errMsg = string.Empty;

            if (!string.IsNullOrWhiteSpace(_currentDir) && Directory.Exists(_currentDir))
            {
                try
                {
                    string[] dirs = Directory.GetDirectories(_currentDir);
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        try
                        {
                            var di = new DirectoryInfo(dirs[i]);
                            if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                            items.Add(new PickerEntry(di.Name, di.FullName, true, 0L));
                        }
                        catch { }
                    }

                    string[] files = Directory.GetFiles(_currentDir);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length; i++)
                    {
                        string ext = Path.GetExtension(files[i]);
                        if (!VideoExtensions.Contains(ext)) continue;
                        try
                        {
                            var fi = new FileInfo(files[i]);
                            if ((fi.Attributes & FileAttributes.Hidden) != 0) continue;
                            items.Add(new PickerEntry(fi.Name, fi.FullName, false, fi.Length));
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    errMsg = ex.Message;
                }
            }

            if (_pathText != null)
            {
                string p = _currentDir ?? string.Empty;
                if (p.Length > 74) p = "..." + p.Substring(p.Length - 71);
                _pathText.text = string.IsNullOrEmpty(errMsg)
                    ? $"{p}  ·  共 {items.Count} 项（点击视频立即进入 3D 影院）"
                    : $"{p}  [{errMsg}]";
            }

            RectTransform content = _scrollView.Content;
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                GameObject child = content.GetChild(i).gameObject;
                if (Application.isPlaying) Destroy(child);
                else DestroyImmediate(child);
            }

            if (_emptyHintText != null) _emptyHintText.gameObject.SetActive(items.Count == 0);

            const float rowH = 46f;
            const float gap = 6f;
            float yCursor = -rowH * 0.5f - 4f;

            for (int i = 0; i < items.Count; i++)
            {
                PickerEntry entry = items[i];
                string capturedPath = entry.FullPath;

                var rowGo = new GameObject($"Row_{i}");
                rowGo.transform.SetParent(content, false);
                var rt = rowGo.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 1f);
                rt.anchorMax = new Vector2(0.5f, 1f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.anchoredPosition = new Vector2(-6f, yCursor);
                rt.sizeDelta = new Vector2(884f, rowH);

                var img = rowGo.AddComponent<Image>();
                img.raycastTarget = true;
                rowGo.AddComponent<HvrGlassGraphic>();
                var btn = rowGo.AddComponent<HvrSpatialButton>();
                btn.ConfigureStyle(HvrButtonStyle.Borderless, 14f);

                if (entry.IsDirectory)
                {
                    btn.OnClicked.AddListener(() => OpenDirectory(capturedPath));
                    HvrGlassTheme.CreateIcon(rt, "Ico", HvrIconKind.Library, new Vector2(-416f, 0f), 20f, HvrGlassTheme.StatusWarning);
                    HvrGlassTheme.CreateLabel(rt, "Title", HvrGlassTheme.Truncate(entry.Name, 50), new Vector2(-118f, 0f), new Vector2(548f, 38f), 17, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);
                    HvrGlassTheme.CreateLabel(rt, "Meta", "文件夹 ›", new Vector2(292f, 0f), new Vector2(260f, 38f), 14, TextAnchor.MiddleRight, HvrGlassTheme.TextSecondary);
                }
                else
                {
                    btn.OnClicked.AddListener(() =>
                    {
                        Close();
                        OnVideoSelected?.Invoke(capturedPath);
                    });

                    string badge = GuessShortVrBadge(entry.Name);
                    bool isVr = badge != "2D";
                    HvrGlassTheme.CreateIcon(rt, "Ico", isVr ? HvrIconKind.Cinema3D : HvrIconKind.Play, new Vector2(-416f, 0f), 20f, isVr ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.TextSecondary);
                    HvrGlassTheme.CreateLabel(rt, "Title", HvrGlassTheme.Truncate(entry.Name, 48), new Vector2(-118f, 0f), new Vector2(548f, 38f), 17, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);
                    HvrGlassTheme.CreateLabel(rt, "Meta", $"{badge}  ·  {FormatSize(entry.SizeBytes)}", new Vector2(292f, 0f), new Vector2(260f, 38f), 14, TextAnchor.MiddleRight, isVr ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.TextSecondary);
                }

                yCursor -= (rowH + gap);
            }

            float totalH = Mathf.Max(360f, items.Count * (rowH + gap) + 12f);
            _scrollView.SetContentHeight(totalH, resetScroll: true);
        }

        private static string ResolveDefaultVideoDirectory()
        {
            string desktopVr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "VR正片");
            if (Directory.Exists(desktopVr)) return desktopVr;

            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (!string.IsNullOrEmpty(videos) && Directory.Exists(videos)) return videos;

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop)) return desktop;

            return @"C:\";
        }

        private static List<KeyValuePair<string, string>> BuildQuickFolders()
        {
            var list = new List<KeyValuePair<string, string>>(10);
            void TryAdd(string label, string p)
            {
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (string.Equals(list[i].Value, p, StringComparison.OrdinalIgnoreCase)) return;
                    }
                    list.Add(new KeyValuePair<string, string>(label, p));
                }
            }

            string desk = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            TryAdd("VR正片", Path.Combine(desk, "VR正片"));
            TryAdd("视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            TryAdd("桌面", desk);
            TryAdd("下载", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));

            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (drive.IsReady && (drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable))
                    {
                        TryAdd(drive.Name.TrimEnd('\\'), drive.RootDirectory.FullName);
                    }
                }
            }
            catch { }

            return list;
        }

        private static string GuessShortVrBadge(string filename)
        {
            string s = (filename ?? string.Empty).ToUpperInvariant();
            if (s.Contains("180") || s.Contains("LR_") || s.Contains("_LR") || s.Contains("SBS") || s.Contains("MKX") || s.Contains("RF52"))
            {
                if (s.Contains("360")) return "360° 3D";
                if (s.Contains("TB") || s.Contains("OU")) return "180° TB";
                return "180° SBS";
            }
            if (s.Contains("360") || s.Contains("EAC")) return "360°";
            if (s.Contains("3D") || s.Contains("TB") || s.Contains("OU")) return "3D";
            return "2D";
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1073741824L) return $"{bytes / 1073741824.0:F2} GB";
            if (bytes >= 1048576L) return $"{bytes / 1048576.0:F1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }
}
