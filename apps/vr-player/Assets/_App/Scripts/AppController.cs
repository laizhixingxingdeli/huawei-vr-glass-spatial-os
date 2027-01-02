using HvrGlass.Player;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using UnityEngine;

namespace HvrApps.VrPlayer
{
    /// <summary>
    /// 独立 VR 视频播放器轻量薄壳入口：
    /// 复用共享包 com.hvrglass.player 中的 HvrCinemaPlayerController，
    /// 保留 builds\vr-player\vr-player.exe 与 .\tools\launch-vr-player-direct.ps1 -VideoPath 独立启动完全兼容。
    /// </summary>
    public sealed class AppController : MonoBehaviour
    {
        private HvrCinemaPlayerController _session;

        public HvrCinemaPlayerController Session => EnsureSession();
        public IVrVideoBackend VideoBackend => _session != null ? _session.VideoBackend : null;
        public VrVideoProjectionRig ProjectionRig => _session != null ? _session.ProjectionRig : null;
        public VrPlayerControlBar ControlBar => _session != null ? _session.ControlBar : null;
        public VrVideoMemoryStore MemoryStore => _session != null ? _session.MemoryStore : null;
        public bool AreSubtitlesEnabled => _session != null && _session.AreSubtitlesEnabled;
        public bool IsTestPatternActive => _session != null && _session.IsTestPatternActive;

        private void Awake()
        {
            EnsureSession();
        }

        public HvrCinemaPlayerController EnsureSession()
        {
            if (_session == null)
            {
                _session = GetComponent<HvrCinemaPlayerController>();
                if (_session == null)
                {
                    _session = gameObject.AddComponent<HvrCinemaPlayerController>();
                }
            }
            return _session;
        }
    }
}
