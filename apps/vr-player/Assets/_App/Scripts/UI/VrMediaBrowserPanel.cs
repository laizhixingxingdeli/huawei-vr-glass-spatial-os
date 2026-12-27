using System;
using System.Collections.Generic;
using System.IO;
using HvrApps.VrPlayer.Media;
using HvrApps.VrPlayer.Playback;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrPlayer.UI
{
    /// <summary>
    /// HVR Spatial OS 3D 影院片库抽屉：
    /// 采用极简暗色磨砂玻璃 + HvrGlassScrollView 平滑滚轮/摇杆滚动列表（告别翻页按钮墙），
    /// 支持最近播放断点续播、一键粘贴 YouTube/B站链接、Cookie 模式切换与 Windows 系统选片。
    /// </summary>
    public sealed class VrMediaBrowserPanel : MonoBehaviour
    {
        private VrVideoMemoryStore _memoryStore;
        private readonly List<VrMediaEntry> _entries = new List<VrMediaEntry>(128);
        private readonly List<VrVideoMemoryRecord> _recentRecords = new List<VrVideoMemoryRecord>(40);

        private HvrGlassScrollView _scrollView;
        private Text _pathText;
        private Text _emptyHintText;
        private HvrGlassTheme.GlassButtonRefs _recentTabBtn;
        private HvrGlassTheme.GlassButtonRefs _cookieBtn;

        private string _currentDirectory = string.Empty;
        private bool _showingRecentMode;

        public string CurrentDirectory => _currentDirectory;

        public event Action<string> OnVideoFileSelected;
        public event Action OnRequestSystemFileDialog;
        public event Action OnRequestClipboardOnlineUrl;
        public event Func<VrBrowserCookieSource> OnCycleCookieSource;
        public event Action OnRequestTestPattern;
        public event Action OnCloseRequested;
        public event Action OnAnyInteraction;

        public void Build(Transform parent, VrVideoMemoryStore memoryStore)
        {
            _memoryStore = memoryStore;

            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                parent,
                "MediaBrowserCard",
                Vector2.zero,
                new Vector2(960f, 500f),
                28f,
                HvrGlassTheme.GlassBasePrimary,
                HvrGlassTheme.GlassRimHighlight,
                true);

            // Header Row (Y = +218)
            HvrGlassTheme.CreateIcon(card, "LibIcon", HvrIconKind.Library, new Vector2(-438f, 218f), 24f, HvrGlassTheme.AccentPrimary);
            HvrGlassTheme.CreateLabel(
                card,
                "Title",
                "媒体片库",
                new Vector2(-342f, 218f),
                new Vector2(150f, 34f),
                22,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.TextPrimary,
                FontStyle.Bold);

            HvrGlassTheme.CreateButton(
                card,
                "BtnOnlinePaste",
                "粘贴网址",
                HvrIconKind.Browser,
                new Vector2(-148f, 218f),
                new Vector2(126f, 38f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    OnRequestClipboardOnlineUrl?.Invoke();
                },
                HvrButtonStyle.FilledPill);

            _cookieBtn = HvrGlassTheme.CreateButton(
                card,
                "BtnCookieMode",
                "Cookie:免登",
                HvrIconKind.None,
                new Vector2(-10f, 218f),
                new Vector2(130f, 38f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    if (OnCycleCookieSource != null)
                    {
                        VrBrowserCookieSource next = OnCycleCookieSource.Invoke();
                        string label = next == VrBrowserCookieSource.Edge ? "Cookie:Edge"
                            : (next == VrBrowserCookieSource.Chrome ? "Cookie:Chrome" : "Cookie:免登");
                        _cookieBtn?.SetLabel(label);
                        _cookieBtn?.SetSelected(next != VrBrowserCookieSource.None);
                    }
                },
                HvrButtonStyle.FilledPill,
                showActiveDot: true);

            HvrGlassTheme.CreateButton(
                card,
                "BtnSysDialog",
                "电脑弹窗",
                HvrIconKind.Desktop,
                new Vector2(126f, 218f),
                new Vector2(124f, 38f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    OnRequestSystemFileDialog?.Invoke();
                },
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                card,
                "BtnTestPattern",
                "测试图",
                HvrIconKind.Recenter,
                new Vector2(252f, 218f),
                new Vector2(108f, 38f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    OnRequestTestPattern?.Invoke();
                },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card,
                "BtnCloseBrowser",
                string.Empty,
                HvrIconKind.Close,
                new Vector2(436f, 218f),
                new Vector2(40f, 40f),
                16,
                () => OnCloseRequested?.Invoke(),
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateDivider(card, "HeaderDiv", new Vector2(0f, 190f), new Vector2(912f, 1.2f));

            // Quick Folder Pills Row (Y = +162)
            _recentTabBtn = HvrGlassTheme.CreateButton(
                card,
                "BtnRecentTab",
                "最近播放",
                HvrIconKind.Play,
                new Vector2(-404f, 162f),
                new Vector2(114f, 36f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    ShowRecentHistory();
                },
                HvrButtonStyle.FilledPill,
                showActiveDot: true);

            List<VrQuickFolderItem> quickFolders = VrLocalFilePicker.GetQuickMediaFolders();
            float startX = -286f;
            float spacing = 94f;
            for (int i = 0; i < quickFolders.Count && i < 6; i++)
            {
                VrQuickFolderItem item = quickFolders[i];
                string capturedPath = item.FullPath;
                HvrGlassTheme.CreateButton(
                    card,
                    $"BtnQuick_{i}",
                    TrimName(item.Label, 6),
                    HvrIconKind.None,
                    new Vector2(startX + i * spacing, 162f),
                    new Vector2(88f, 36f),
                    15,
                    () =>
                    {
                        OnAnyInteraction?.Invoke();
                        OpenDirectory(capturedPath);
                    },
                    HvrButtonStyle.Borderless);
            }

            HvrGlassTheme.CreateButton(
                card,
                "BtnParentDir",
                "上级",
                HvrIconKind.Back,
                new Vector2(328f, 162f),
                new Vector2(84f, 36f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    if (_showingRecentMode)
                    {
                        OpenDirectory(string.IsNullOrEmpty(_currentDirectory) ? VrLocalFilePicker.GetDefaultVideosDirectory() : _currentDirectory);
                        return;
                    }
                    string parentDir = VrMediaCatalog.GetParentDirectory(_currentDirectory);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        OpenDirectory(parentDir);
                    }
                },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card,
                "BtnRefresh",
                string.Empty,
                HvrIconKind.Reload,
                new Vector2(414f, 162f),
                new Vector2(40f, 36f),
                15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    RefreshCurrentView();
                },
                HvrButtonStyle.Borderless);

            // Current Path Subtitle (Y = +126)
            _pathText = HvrGlassTheme.CreateLabel(
                card,
                "CurrentPath",
                "目录",
                new Vector2(0f, 126f),
                new Vector2(906f, 24f),
                14,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.TextSecondary);

            // Smooth Scrollable List (no manual pagination buttons!)
            _scrollView = HvrGlassScrollView.Create(
                card,
                "MediaScrollList",
                new Vector2(0f, -66f),
                new Vector2(912f, 344f));

            _emptyHintText = HvrGlassTheme.CreateLabel(
                card,
                "EmptyHint",
                "当前目录暂无视频 · 点击上方【系统选片】或【粘贴网址】开始观影",
                new Vector2(0f, -66f),
                new Vector2(820f, 54f),
                17,
                TextAnchor.MiddleCenter,
                HvrGlassTheme.TextSecondary);

            string initialDir = (_memoryStore != null && !string.IsNullOrWhiteSpace(_memoryStore.Global.LastDirectory) && Directory.Exists(_memoryStore.Global.LastDirectory))
                ? _memoryStore.Global.LastDirectory
                : VrLocalFilePicker.GetDefaultVideosDirectory();
            OpenDirectory(initialDir);
        }

        public void ShowRecentHistory()
        {
            _showingRecentMode = true;
            RefreshCurrentView();
        }

        public void OpenDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                return;
            }

            _showingRecentMode = false;
            _currentDirectory = directoryPath;

            if (_memoryStore != null)
            {
                _memoryStore.Global.LastDirectory = directoryPath;
                _memoryStore.MarkGlobalDirty();
            }

            RefreshCurrentView();
        }

        public void RefreshCurrentDirectory()
        {
            RefreshCurrentView();
        }

        public void RefreshCurrentView()
        {
            _recentTabBtn?.SetSelected(_showingRecentMode);

            if (_showingRecentMode)
            {
                _recentRecords.Clear();
                if (_memoryStore != null)
                {
                    _recentRecords.AddRange(_memoryStore.GetRecentVideos(40));
                }

                if (_pathText != null)
                {
                    _pathText.text = $"最近播放 · 共 {_recentRecords.Count} 部（点击自动恢复断点与 3D 参数 · 滚轮/摇杆平滑浏览）";
                }
            }
            else
            {
                _entries.Clear();
                List<VrMediaEntry> scanned = VrMediaCatalog.ListDirectory(_currentDirectory, out string errorMsg);
                _entries.AddRange(scanned);

                if (_pathText != null)
                {
                    string displayPath = _currentDirectory;
                    if (displayPath.Length > 76)
                    {
                        displayPath = "..." + displayPath.Substring(displayPath.Length - 73);
                    }
                    _pathText.text = string.IsNullOrEmpty(errorMsg)
                        ? $"{displayPath}  ·  共 {_entries.Count} 项（支持滚轮/摇杆平滑浏览）"
                        : $"{displayPath}  [{errorMsg}]";
                }
            }

            RebuildScrollRows();
        }

        private void RebuildScrollRows()
        {
            if (_scrollView == null) return;

            RectTransform content = _scrollView.Content;
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                GameObject childGo = content.GetChild(i).gameObject;
                if (Application.isPlaying) Destroy(childGo);
                else DestroyImmediate(childGo);
            }

            int itemCount = _showingRecentMode ? _recentRecords.Count : _entries.Count;
            if (_emptyHintText != null)
            {
                _emptyHintText.gameObject.SetActive(itemCount == 0);
            }

            const float rowHeight = 46f;
            const float rowGap = 6f;
            float yCursor = -rowHeight * 0.5f - 4f;

            for (int i = 0; i < itemCount; i++)
            {
                if (_showingRecentMode)
                {
                    VrVideoMemoryRecord rec = _recentRecords[i];
                    string capturedPath = rec.FilePath;
                    bool exists = File.Exists(capturedPath);

                    string fmt = rec.HasCustomSettings
                        ? $"{VrVideoFormatGuess.FormatProjectionShort((VrProjectionMode)rec.ProjectionMode)}·{VrVideoFormatGuess.FormatStereoShort((VrStereoMode)rec.StereoMode)}"
                        : "自动";
                    string progText = rec.LastPositionSeconds > 3.0
                        ? $"{VrUiStyle.FormatTime(rec.LastPositionSeconds)} ({Mathf.RoundToInt(rec.ProgressRatio * 100f)}%)"
                        : "从头播放";

                    BuildRowItem(
                        content,
                        $"RecentRow_{i}",
                        yCursor,
                        rowHeight,
                        exists ? HvrIconKind.Play : HvrIconKind.Close,
                        exists ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.StatusDanger,
                        TrimName(rec.DisplayTitle, 48),
                        $"{fmt}  ·  {progText}",
                        exists ? HvrGlassTheme.TextSecondary : HvrGlassTheme.StatusDanger,
                        () =>
                        {
                            OnAnyInteraction?.Invoke();
                            OnVideoFileSelected?.Invoke(capturedPath);
                        });
                }
                else
                {
                    VrMediaEntry entry = _entries[i];
                    if (entry.IsDirectory)
                    {
                        string dirPath = entry.FullPath;
                        BuildRowItem(
                            content,
                            $"DirRow_{i}",
                            yCursor,
                            rowHeight,
                            HvrIconKind.Library,
                            HvrGlassTheme.StatusWarning,
                            TrimName(entry.Name, 50),
                            "文件夹 ›",
                            HvrGlassTheme.TextSecondary,
                            () =>
                            {
                                OnAnyInteraction?.Invoke();
                                OpenDirectory(dirPath);
                            });
                    }
                    else
                    {
                        string filePath = entry.FullPath;
                        bool isVr = entry.FormatGuess.WasDetected && entry.FormatGuess.Projection != VrProjectionMode.Flat2D;
                        string badge = entry.FormatGuess.BuildBadgeText();
                        string meta = $"{badge}  ·  {entry.FormatSizeText()}";
                        BuildRowItem(
                            content,
                            $"FileRow_{i}",
                            yCursor,
                            rowHeight,
                            isVr ? HvrIconKind.Cinema3D : HvrIconKind.Play,
                            isVr ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.TextSecondary,
                            TrimName(entry.Name, 48),
                            meta,
                            entry.FormatGuess.WasDetected ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.TextSecondary,
                            () =>
                            {
                                OnAnyInteraction?.Invoke();
                                OnVideoFileSelected?.Invoke(filePath);
                            });
                    }
                }

                yCursor -= (rowHeight + rowGap);
            }

            float totalHeight = Mathf.Max(344f, itemCount * (rowHeight + rowGap) + 10f);
            _scrollView.SetContentHeight(totalHeight, resetScroll: true);
        }

        private static void BuildRowItem(
            RectTransform parent,
            string name,
            float centerY,
            float height,
            HvrIconKind icon,
            Color iconColor,
            string title,
            string metaText,
            Color metaColor,
            Action onClick)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(-6f, centerY);
            rt.sizeDelta = new Vector2(884f, height);

            var img = go.AddComponent<Image>();
            img.raycastTarget = true;

            go.AddComponent<HvrGlassGraphic>();
            var sp = go.AddComponent<HvrSpatialButton>();
            sp.ConfigureStyle(HvrButtonStyle.Borderless, 14f);
            sp.OnClicked.AddListener(() => onClick?.Invoke());

            HvrGlassTheme.CreateIcon(rt, "RowIcon", icon, new Vector2(-416f, 0f), 20f, iconColor);

            HvrGlassTheme.CreateLabel(
                rt,
                "RowTitle",
                title,
                new Vector2(-118f, 0f),
                new Vector2(548f, height - 6f),
                17,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.TextPrimary);

            HvrGlassTheme.CreateLabel(
                rt,
                "RowMeta",
                metaText,
                new Vector2(292f, 0f),
                new Vector2(268f, height - 6f),
                14,
                TextAnchor.MiddleRight,
                metaColor);
        }

        private static string TrimName(string name, int maxChars)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= maxChars)
            {
                return name ?? string.Empty;
            }
            return name.Substring(0, maxChars - 3) + "...";
        }
    }
}
