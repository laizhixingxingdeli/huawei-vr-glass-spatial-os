using System;
using System.IO;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;


namespace HvrGlass.Player
{
    public sealed partial class HvrCinemaPlayerController
    {
        public void PlayNextVideo()
        {
            if (_playlist.TryGetNext(out string nextPath))
            {
                OpenVideo(nextPath);
            }
            else
            {
                _controlBar?.ShowStatusToast("当前目录仅此 1 部视频", false, 2.0f);
            }
        }

        public void PlayPreviousVideo()
        {
            if (_playlist.TryGetPrevious(out string prevPath))
            {
                OpenVideo(prevPath);
            }
            else
            {
                _controlBar?.ShowStatusToast("当前目录仅此 1 部视频", false, 2.0f);
            }
        }

        public void CycleAbLoop()
        {
            if (_backend == null || !_backend.IsPrepared)
            {
                return;
            }

            VrAbLoopState next = _playlist.CycleAbLoop(_backend.CurrentTimeSeconds);
            switch (next)
            {
                case VrAbLoopState.PointASet:
                    _controlBar?.ShowStatusToast($"A-B 循环：已设起点 A = {VrUiStyle.FormatTime(_playlist.PointASeconds)}，再按一次设终点 B", false, 3.0f);
                    break;
                case VrAbLoopState.Active:
                    _controlBar?.ShowStatusToast($"A-B 循环已启用：{VrUiStyle.FormatTime(_playlist.PointASeconds)} ↔ {VrUiStyle.FormatTime(_playlist.PointBSeconds)}", false, 3.0f);
                    break;
                default:
                    _controlBar?.ShowStatusToast("已取消 A-B 片段循环", false, 2.0f);
                    break;
            }

            _controlBar?.RefreshAllControls();
        }

        public void ToggleSubtitles()
        {
            if (_subtitleOverlay == null)
            {
                return;
            }

            bool next = !_subtitleOverlay.SubtitlesEnabled;
            _subtitleOverlay.SetEnabled(next);
            if (_memoryStore != null)
            {
                _memoryStore.Global.SubtitlesEnabled = next;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }

            string msg = !_subtitleEngine.HasSubtitles
                ? "当前视频同目录未找到 .srt/.vtt/.ass 字幕文件"
                : (next ? $"已开启字幕（共 {_subtitleEngine.CueCount} 条）" : "已关闭字幕显示");
            _controlBar?.ShowStatusToast(msg, false, 2.2f);
            _controlBar?.RefreshAllControls();
        }

        public void ToggleAutofocus()
        {
            if (_autofocusEngine == null) return;
            SetAutofocusExplicit(!_autofocusEngine.AutofocusEnabled);
        }

        public void SetAutofocusExplicit(bool enabled)
        {
            if (_autofocusEngine == null)
            {
                return;
            }

            _autofocusEngine.SetEnabled(enabled);
            if (_memoryStore != null)
            {
                _memoryStore.Global.AutofocusEnabled = enabled;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }

            _controlBar?.ShowStatusToast(
                enabled ? "已开启：视线中心自动防斗鸡眼对焦 (NCC)" : "已关闭自动对焦（保留手动汇聚值）",
                false,
                2.5f);
            _controlBar?.RefreshAllControls();
        }

        public void ToggleSingleEyeAntiStrain()
        {
            if (_projectionRig == null) return;
            SetSingleEyeExplicit(_projectionRig.StereoEyeOverride == VrStereoEyeOverride.AutoXrStereo);
        }

        public void SetSingleEyeExplicit(bool singleEyeEnabled)
        {
            if (_projectionRig == null)
            {
                return;
            }

            VrStereoEyeOverride next = singleEyeEnabled
                ? VrStereoEyeOverride.ForceLeftEye
                : VrStereoEyeOverride.AutoXrStereo;

            _projectionRig.SetStereoEyeOverride(next);
            PersistCurrentSettings();
            _controlBar?.ShowStatusToast(
                singleEyeEnabled ? "已开启：防晕单眼 2D 模式（零斗鸡眼负担）" : "已恢复：原生双目 3D 立体输出",
                false,
                2.5f);
            _controlBar?.RefreshAllControls();
        }

        public void ActivateTestPattern()
        {
            if (_backend != null && _backend.IsPlaying)
            {
                _backend.Pause();
            }

            _isTestPatternActive = true;
            _activeMediaPath = string.Empty;
            _subtitleEngine.Clear();
            _autofocusEngine?.ResetOffset();
            RegenerateTestPatternForCurrentMode();
            _controlBar?.CloseDrawers();
        }

        public void SetProjectionModeManual(VrProjectionMode mode)
        {
            _isManualFormatOverride = true;
            _projectionRig?.SetProjectionMode(mode);
            if (_isTestPatternActive)
            {
                RegenerateTestPatternForCurrentMode();
            }
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void SetStereoModeManual(VrStereoMode mode)
        {
            _isManualFormatOverride = true;
            _projectionRig?.SetStereoMode(mode);
            if (_isTestPatternActive)
            {
                RegenerateTestPatternForCurrentMode();
            }
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void ToggleSwapEyes()
        {
            if (_projectionRig == null)
            {
                return;
            }

            _isManualFormatOverride = true;
            _projectionRig.SetSwapEyes(!_projectionRig.SwapEyes);
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void TogglePlayPause()
        {
            if (_isTestPatternActive)
            {
                _controlBar?.ShowStatusToast("当前为光学测试图，点击【片库】或按 [O] 加载视频", false, 3.0f);
                return;
            }

            _backend?.TogglePlayPause();
            if (_backend != null && !_backend.IsPlaying)
            {
                SaveCurrentPlaybackProgress(true);
            }
            _controlBar?.RefreshAllControls();
        }

        public void SeekRelative(double deltaSeconds)
        {
            if (_backend == null || !_backend.IsPrepared)
            {
                return;
            }

            _backend.SeekRelative(deltaSeconds);
            string dir = deltaSeconds >= 0 ? $"+{deltaSeconds:F0}s" : $"{deltaSeconds:F0}s";
            _controlBar?.ShowStatusToast($"进度跳转 {dir} ({VrUiStyle.FormatTime(_backend.CurrentTimeSeconds)})", false, 1.8f);
        }

        public void SetVolume(float volume01)
        {
            if (_backend == null)
            {
                return;
            }

            _backend.IsMuted = false;
            _backend.Volume = Mathf.Clamp01(volume01);
            if (_memoryStore != null)
            {
                _memoryStore.Global.Volume = _backend.Volume;
                _memoryStore.MarkGlobalDirty();
            }
            _controlBar?.RefreshAllControls();
        }

        public void AdjustVolume(float delta)
        {
            if (_backend == null)
            {
                return;
            }

            SetVolume(_backend.Volume + delta);
            _controlBar?.ShowStatusToast($"音量：{Mathf.RoundToInt(_backend.Volume * 100f)}%", false, 1.5f);
        }

        public void ToggleMute()
        {
            if (_backend == null)
            {
                return;
            }

            _backend.IsMuted = !_backend.IsMuted;
            _controlBar?.RefreshAllControls();
        }

        public void CyclePlaybackSpeed()
        {
            _speedIndex = (_speedIndex + 1) % PlaybackSpeedSteps.Length;
            ApplyPlaybackSpeedIndex();
        }

        public void StepPlaybackSpeed(int direction)
        {
            _speedIndex = Mathf.Clamp(_speedIndex + direction, 0, PlaybackSpeedSteps.Length - 1);
            ApplyPlaybackSpeedIndex();
        }

        public void TriggerRecenter()
        {
            Vector3 headFwd = _input != null ? (_input.HeadWorldRotation * Vector3.forward).normalized : Vector3.forward;
            if (headFwd.y > 0.55f && !HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                HvrPassthroughRuntimeBridge.SetReclinedMode(true);
            }

            // 仅在非 OpenXR 桌面模拟器下调用软件 _displayGovernor.Recenter()；
            // 真机 OpenXR 下绝不篡改软件偏航偏移（防止与 OpenXR 双目渲染相机失步造成重影与对焦偏移），
            // 而是直接将巨幕/全景穹顶的「水平方向 + 上下高低」完整对齐到当前真实视线！
            bool isRealXr = _displayGovernor != null && _displayGovernor.IsXrDisplayRunning;
            if (!isRealXr)
            {
                _displayGovernor?.Recenter();
            }
            if (_input is HvrUnifiedInputManager uim)
            {
                uim.RecenterSpatialMouseToHead();
            }

            _projectionRig?.RecenterDisplay(includePitch: true);
            PersistCurrentSettings();
            _controlBar?.SnapToSweetSpot(includePitch: true);
            _subtitleOverlay?.SnapToSweetSpot(includePitch: true);
            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
            _controlBar?.RefreshAllControls();

            float pitchDeg = _projectionRig != null ? _projectionRig.ScreenSettings.DomePitchOffsetDeg : 0f;
            string toast = Mathf.Abs(pitchDeg) >= 3.5f
                ? $"已对齐当前视线（水平 + 高低 {pitchDeg:+0;-0;0}° · 按 R 恢复水平 0°）"
                : "画面已水平对齐至当前正前方";
            _controlBar?.ShowStatusToast(toast, false, 2.4f);
        }

        public void PersistCurrentSettings()
        {
            if (_memoryStore == null || _projectionRig == null)
            {
                return;
            }

            _memoryStore.Global.CinemaEnvironmentEnabled = _projectionRig.CinemaEnvironmentEnabled;
            _memoryStore.Global.DefaultSharpness = _projectionRig.ImageSettings.Sharpness;
            _memoryStore.MarkGlobalDirty();

            if (!string.IsNullOrEmpty(_activeMediaPath))
            {
                _memoryStore.SaveVideoSettings(
                    _activeMediaPath,
                    _projectionRig.ProjectionMode,
                    _projectionRig.StereoMode,
                    _projectionRig.SwapEyes,
                    _projectionRig.StereoEyeOverride,
                    _projectionRig.ScreenSettings,
                    _projectionRig.ImageSettings);
            }

            _memoryStore.SaveIfDirty();
        }

        public void SaveGlobalRenderScale(float renderScale)
        {
            if (_memoryStore != null)
            {
                _memoryStore.Global.EyeRenderScale = renderScale;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }
            _controlBar?.ShowStatusToast($"渲染超采样清晰度：{renderScale:F2}x", false, 2.2f);
        }

        public void AdjustStereoConvergence(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = Mathf.Clamp(s.StereoConvergenceDeg + deltaDeg, -12f, 12f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"防斗鸡眼汇聚：{s.StereoConvergenceDeg:+0.0;-0.0;0.0}°（正值推远近景，Backspace 归零）", false, 2.2f);
        }

        public void AdjustDomeZoom(float deltaZoom)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            float cur = s.DomeZoom <= 0.01f ? 1.0f : s.DomeZoom;
            s.DomeZoom = Mathf.Clamp(cur + deltaZoom, 0.55f, 1.40f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"视野缩放：{s.DomeZoom:F2}x", false, 2.0f);
        }

        public void AdjustDomePitch(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomePitchOffsetDeg = Mathf.Clamp(s.DomePitchOffsetDeg + deltaDeg, -75f, 89.5f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面高低基准：{s.DomePitchOffsetDeg:+0;-0;0}°（正值抬高至天花板，R 恢复水平）", false, 2.2f);
        }

        public void AdjustDomeYaw(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomeYawOffsetDeg = Mathf.Clamp(s.DomeYawOffsetDeg + deltaDeg, -180f, 180f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面水平基准：{s.DomeYawOffsetDeg:+0;-0;0}°", false, 2.0f);
        }

        public void AdjustBrightness(float delta)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Brightness = Mathf.Clamp(img.Brightness + delta, -0.5f, 0.5f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面亮度：{img.Brightness:+0.00;-0.00;0.00}（F7 降亮 / F8 提亮）", false, 2.0f);
        }

        public void AdjustSharpness(float delta)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Sharpness = Mathf.Clamp01(img.Sharpness + delta);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"AMD CAS 锐化：{Mathf.RoundToInt(img.Sharpness * 100f)}%（F9 减 / F10 加）", false, 2.0f);
        }

        public void ResetStereoComfort()
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = 0f;
            s.StereoVerticalDeg = 0f;
            s.DomeRollOffsetDeg = 0f;
            s.DomeZoom = 1.0f;
            s.DomePitchOffsetDeg = 0f;
            s.DomeYawOffsetDeg = 0f;
            _projectionRig.SetScreenSettings(s);
            _autofocusEngine?.ResetOffset();
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast("已重置防斗鸡眼、缩放与画面基准", false, 2.0f);
        }

        private void AutoLoadMatchingSubtitle(string videoPath)
        {
            _subtitleEngine.Clear();
            string subPath = VrSubtitleEngine.FindMatchingSubtitlePath(videoPath);
            if (!string.IsNullOrEmpty(subPath))
            {
                _subtitleEngine.LoadFromFile(subPath);
            }
        }

        private void SaveCurrentPlaybackProgress(bool flushDisk)
        {
            if (_memoryStore == null || _backend == null || string.IsNullOrEmpty(_activeMediaPath) || !_backend.IsPrepared)
            {
                return;
            }

            _memoryStore.UpdatePlaybackProgress(_activeMediaPath, _backend.CurrentTimeSeconds, _backend.DurationSeconds);
            if (flushDisk)
            {
                _memoryStore.SaveIfDirty(true);
            }
            else
            {
                _memoryStore.SaveIfDirty();
            }
        }

        private void ApplyPlaybackSpeedIndex()
        {
            float speed = PlaybackSpeedSteps[_speedIndex];
            if (_backend != null)
            {
                _backend.PlaybackSpeed = speed;
            }
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"播放倍速：{speed:0.##}x", false, 1.8f);
        }

        private void ApplyProjectionAndStereo(VrProjectionMode proj, VrStereoMode stereo, bool swapEyes)
        {
            if (_projectionRig == null) return;
            _projectionRig.SetStereoMode(stereo);
            _projectionRig.SetSwapEyes(swapEyes);
            _projectionRig.SetProjectionMode(proj);
        }

        private void RegenerateTestPatternForCurrentMode()
        {
            if (_projectionRig == null) return;
            ReleaseTestPatternTexture();
            VrProjectionMode proj = _projectionRig.ProjectionMode;
            VrStereoMode stereo = _projectionRig.StereoMode;
            _activeTestPatternTex = VrTestPatternGenerator.CreatePattern(proj, stereo);

            float aspect = (float)_activeTestPatternTex.width / Mathf.Max(1, _activeTestPatternTex.height);
            _projectionRig.SetVideoTexture(_activeTestPatternTex, aspect);

            string label = $"光学测试图 ({VrVideoFormatGuess.FormatProjectionShort(proj)} · {VrVideoFormatGuess.FormatStereoShort(stereo)})";
            _controlBar?.NotifyTestPatternActive(true, label);
        }

        private void ReleaseTestPatternTexture()
        {
            if (_activeTestPatternTex != null)
            {
                Destroy(_activeTestPatternTex);
                _activeTestPatternTex = null;
            }
        }

        private void SubscribeBackendEvents()
        {
            if (_backend == null) return;
            _backend.OnPrepared += HandleBackendPrepared;
            _backend.OnTextureReady += HandleBackendTextureReady;
            _backend.OnStateChanged += HandleBackendStateChanged;
            _backend.OnCompleted += HandleBackendCompleted;
            _backend.OnError += HandleBackendError;
        }

        private void UnsubscribeBackendEvents()
        {
            if (_backend == null) return;
            _backend.OnPrepared -= HandleBackendPrepared;
            _backend.OnTextureReady -= HandleBackendTextureReady;
            _backend.OnStateChanged -= HandleBackendStateChanged;
            _backend.OnCompleted -= HandleBackendCompleted;
            _backend.OnError -= HandleBackendError;
        }

        private void HandleBackendPrepared(IVrVideoBackend backend)
        {
            if (!_loadedFromMemory && !_isManualFormatOverride && !_currentFormatGuess.WasDetected)
            {
                VrVideoFormatGuess refined = VrVideoFormatDetector.RefineWithVideoDimensions(
                    _currentFormatGuess,
                    backend.SourceUri,
                    backend.VideoWidth,
                    backend.VideoHeight);
                if (refined.WasDetected)
                {
                    _currentFormatGuess = refined;
                    ApplyProjectionAndStereo(refined.Projection, refined.Stereo, refined.SwapEyes);
                    _controlBar?.NotifyFormatUpdated(_currentFormatGuess, $"自动:{refined.MatchedRule}");
                }
            }

            if (_projectionRig != null && backend.FrameTexture != null)
            {
                _projectionRig.SetVideoTexture(backend.FrameTexture, backend.AspectRatio);
                if (!_loadedFromMemory)
                {
                    _projectionRig.RecenterDisplay(false);
                }
            }

            // 自动断点续播（若零拷贝 D3D11VA 已在 Open 时直接起播于断点附近则免二次 Seek）
            if (_pendingResumeSeconds >= 5.0 && backend.DurationSeconds > _pendingResumeSeconds + 2.0)
            {
                double resumeAt = _pendingResumeSeconds;
                _pendingResumeSeconds = 0.0;
                if (Math.Abs(backend.CurrentTimeSeconds - resumeAt) > 4.0)
                {
                    backend.SeekSeconds(resumeAt);
                }
            }
            else
            {
                _pendingResumeSeconds = 0.0;
            }

            _controlBar?.SnapToSweetSpot();
            _subtitleOverlay?.SnapToSweetSpot();
            _liveSubtitleOverlay?.SnapToSweetSpot();
            _controlBar?.RefreshAllControls();
            if (!string.IsNullOrEmpty(_activeMediaPath))
            {
                _voiceService?.UpdateDynamicAsrContext(Path.GetFileNameWithoutExtension(_activeMediaPath));
            }
            string readyToast = $"就绪：{backend.VideoWidth}×{backend.VideoHeight} · {VrVideoFormatGuess.FormatProjectionShort(_projectionRig.ProjectionMode)}·{VrVideoFormatGuess.FormatStereoShort(_projectionRig.StereoMode)} · {VrUiStyle.FormatTime(backend.DurationSeconds)}";
            _lastSystemNotice = readyToast;
            _controlBar?.ShowStatusToast(readyToast, false, 3.0f);
        }

        private void HandleBackendTextureReady(IVrVideoBackend backend, Texture tex, int width, int height)
        {
            if (_projectionRig != null && tex != null)
            {
                _projectionRig.SetVideoTexture(tex, backend.AspectRatio);
            }
        }

        private void HandleBackendStateChanged(IVrVideoBackend backend, VrVideoPlaybackState state)
        {
            _controlBar?.RefreshAllControls();
        }

        private void HandleBackendCompleted(IVrVideoBackend backend)
        {
            SaveCurrentPlaybackProgress(true);
            _controlBar?.SetHudVisible(true, true);
            _controlBar?.ShowStatusToast("播放完毕 · 按 [N] 播下一部或点击【▶】重播", false, 4.0f);
        }

        private void HandleBackendError(IVrVideoBackend backend, VrVideoError error)
        {
            _controlBar?.SetHudVisible(true, true);
            _controlBar?.ShowStatusToast($"播放失败：{error.Message}", true, 8.0f);
        }

        private void HandleTrackingModeChanged(HvrTrackingMode previous, HvrTrackingMode current)
        {
            Debug.Log($"[VR视频播放器] 追踪模式切换：{previous} -> {current}");
            _controlBar?.ShowStatusToast($"交互模式：{current}", false, 2.2f);
        }

    }
}
