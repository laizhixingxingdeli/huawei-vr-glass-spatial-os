using System;
using System.Collections.Generic;
using System.IO;

namespace HvrApps.VrPlayer.Media
{
    public enum VrAbLoopState
    {
        Inactive = 0,
        PointASet = 1,
        Active = 2
    }

    /// <summary>
    /// 同目录自动播放列表与 A-B 片段循环管理器（对标 SKYBOX / HereSphere）：
    /// 打开任意本地视频时自动建立同目录有序片单，在头显内直接一键切换上一部/下一部视频。
    /// </summary>
    public sealed class VrPlaylistManager
    {
        private readonly List<string> _playlistPaths = new List<string>(64);
        private int _currentIndex = -1;

        public int Count => _playlistPaths.Count;
        public int CurrentIndex => _currentIndex;
        public bool HasPlaylist => _playlistPaths.Count > 1 && _currentIndex >= 0;

        public VrAbLoopState AbLoopState { get; private set; } = VrAbLoopState.Inactive;
        public double PointASeconds { get; private set; }
        public double PointBSeconds { get; private set; }

        public string BuildPositionBadge()
        {
            if (_playlistPaths.Count <= 0 || _currentIndex < 0)
            {
                return string.Empty;
            }
            return $"{_currentIndex + 1}/{_playlistPaths.Count}";
        }

        public void BuildFromVideoPath(string activeVideoPath)
        {
            _playlistPaths.Clear();
            _currentIndex = -1;
            ClearAbLoop();

            if (string.IsNullOrWhiteSpace(activeVideoPath) || !File.Exists(activeVideoPath))
            {
                return;
            }

            string dir = Path.GetDirectoryName(activeVideoPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return;
            }

            List<VrMediaEntry> entries = VrMediaCatalog.ListDirectory(dir, out _);
            string fullTarget = Path.GetFullPath(activeVideoPath);

            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].IsDirectory)
                {
                    continue;
                }

                string path = entries[i].FullPath;
                _playlistPaths.Add(path);
                if (string.Equals(Path.GetFullPath(path), fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    _currentIndex = _playlistPaths.Count - 1;
                }
            }
        }

        public bool TryGetNext(out string nextPath)
        {
            nextPath = null;
            if (_playlistPaths.Count <= 1 || _currentIndex < 0)
            {
                return false;
            }

            int nextIdx = (_currentIndex + 1) % _playlistPaths.Count;
            nextPath = _playlistPaths[nextIdx];
            return File.Exists(nextPath);
        }

        public bool TryGetPrevious(out string prevPath)
        {
            prevPath = null;
            if (_playlistPaths.Count <= 1 || _currentIndex < 0)
            {
                return false;
            }

            int prevIdx = (_currentIndex - 1 + _playlistPaths.Count) % _playlistPaths.Count;
            prevPath = _playlistPaths[prevIdx];
            return File.Exists(prevPath);
        }

        /// <summary>
        /// 三态循环按钮：未开启 -> 设 A 点 -> 设 B 点并开始循环 -> 关闭清除。
        /// </summary>
        public VrAbLoopState CycleAbLoop(double currentTimeSeconds)
        {
            switch (AbLoopState)
            {
                case VrAbLoopState.Inactive:
                    PointASeconds = Math.Max(0.0, currentTimeSeconds);
                    PointBSeconds = 0.0;
                    AbLoopState = VrAbLoopState.PointASet;
                    break;

                case VrAbLoopState.PointASet:
                    if (currentTimeSeconds > PointASeconds + 0.5)
                    {
                        PointBSeconds = currentTimeSeconds;
                        AbLoopState = VrAbLoopState.Active;
                    }
                    else
                    {
                        ClearAbLoop();
                    }
                    break;

                default:
                    ClearAbLoop();
                    break;
            }

            return AbLoopState;
        }

        public void ClearAbLoop()
        {
            AbLoopState = VrAbLoopState.Inactive;
            PointASeconds = 0.0;
            PointBSeconds = 0.0;
        }
    }
}
