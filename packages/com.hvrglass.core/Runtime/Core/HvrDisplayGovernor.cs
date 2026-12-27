using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace HvrGlass.Core
{
    /// <summary>
    /// 华为 VR Glass 显示与刷新率总管：
    /// 负责同步 90Hz 帧率、渲染倍率 (Eye Texture Scale)、物理步长以及全局视角重居中 (Recenter)。
    /// </summary>
    public sealed class HvrDisplayGovernor
    {
        private readonly List<XRDisplaySubsystem> _displaySubsystems = new List<XRDisplaySubsystem>(4);
        private readonly List<XRInputSubsystem> _inputSubsystems = new List<XRInputSubsystem>(4);
        private HvrDeviceProfile _profile;

        public float ActiveRefreshRateHz { get; private set; } = 90f;
        public float ActiveRenderScale { get; private set; } = 1.80f;
        public int ActiveMsaaLevel { get; private set; } = 2;
        public bool IsXrDisplayRunning { get; private set; }
        public bool IsFloorOriginActive { get; private set; }

        /// <summary>
        /// 自适应 MSAA 档位：1.45x 以上高超采搭配合成器 4-tap RGSS 已具备极高抗锯齿，使用 2x MSAA 可削减 75% 眼帧显存与解析带宽；
        /// 1.45x 以下自动提升至 4x MSAA 保持边缘平滑。
        /// </summary>
        public static int ComputeRecommendedMsaa(float renderScale)
        {
            return renderScale >= 1.45f ? 2 : 4;
        }

        /// <summary>
        /// 当触发软件视角重居中时广播（供 3DoF 颈部/肘部模型与桌面模拟器同步重置水平朝向）。
        /// </summary>
        public event Action OnRecentered;

        /// <summary>
        /// 当底层 C++ 驱动已执行硬件级 6DoF 原点与偏航归零时广播（清零 Unity 端叠加偏航角，防止双重扣减）。
        /// </summary>
        public event Action OnHardwareRecentered;

        public void Initialize(HvrDeviceProfile profile)
        {
            _profile = profile != null ? profile : HvrDeviceProfile.CreateRuntimeDefault();
            ActiveRenderScale = Mathf.Clamp(_profile.EyeRenderResolutionScale, 0.5f, 2.25f);
            ApplyDisplayAndTimingSettings();
        }

        public void RefreshStatus()
        {
            bool wasRunning = IsXrDisplayRunning;
            IsXrDisplayRunning = CheckXrDisplayRunning(out float detectedHz);

            float targetHz = detectedHz > 1f ? detectedHz : _profile.TargetRefreshRateHz;
            if (wasRunning != IsXrDisplayRunning || Mathf.Abs(targetHz - ActiveRefreshRateHz) > 0.5f)
            {
                ActiveRefreshRateHz = targetHz;
                ApplyDisplayAndTimingSettings();
            }
        }

        public void SetRenderScale(float scale)
        {
            float clamped = Mathf.Clamp(scale, 0.5f, 2.25f);
            ActiveRenderScale = clamped;
#if !UNITY_EDITOR
            if (_profile != null)
            {
                _profile.EyeRenderResolutionScale = clamped;
            }
#endif
            int msaa = ComputeRecommendedMsaa(clamped);
            ActiveMsaaLevel = msaa;
            QualitySettings.antiAliasing = msaa;
            XRSettings.eyeTextureResolutionScale = clamped;
        }

        public void NotifyHardwareRecentered()
        {
            OnHardwareRecentered?.Invoke();
        }

        /// <summary>
        /// 执行全局视角与正方向重居中（适配 OpenXR Floor/Device Tracking Origin 及 3DoF 偏航角校准）。
        /// </summary>
        public void Recenter()
        {
            _inputSubsystems.Clear();
            SubsystemManager.GetSubsystems(_inputSubsystems);
            for (int i = 0; i < _inputSubsystems.Count; i++)
            {
                var sub = _inputSubsystems[i];
                if (sub != null && sub.running)
                {
                    sub.TryRecenter();
                }
            }

            OnRecentered?.Invoke();
        }

        private void ApplyDisplayAndTimingSettings()
        {
            IsXrDisplayRunning = CheckXrDisplayRunning(out float detectedHz);
            ActiveRefreshRateHz = detectedHz > 1f ? detectedHz : _profile.TargetRefreshRateHz;

            int msaa = ComputeRecommendedMsaa(ActiveRenderScale);
            ActiveMsaaLevel = msaa;

            if (IsXrDisplayRunning)
            {
                // OpenXR 合成器接管硬件 VBlank 相位同步，启用自适应 2x/4x MSAA + 全局各向异性过滤（避免 8x MSAA + 高超采产生 ~1GB/帧 解析带宽瓶颈）
                QualitySettings.vSyncCount = 0;
                QualitySettings.antiAliasing = msaa;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                Application.targetFrameRate = -1;
                XRSettings.eyeTextureResolutionScale = Mathf.Clamp(ActiveRenderScale, 0.5f, 2.25f);
                EnsureFloorTrackingOrigin();
            }
            else
            {
                // 桌面模拟模式锁定 90FPS + 自适应 MSAA，保持与头显一致的交互手感与低功耗
                QualitySettings.vSyncCount = 0;
                QualitySettings.antiAliasing = msaa;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                Application.targetFrameRate = Mathf.RoundToInt(ActiveRefreshRateHz);
            }

            if (_profile.SyncPhysicsTimestepToRefreshRate && ActiveRefreshRateHz >= 30f)
            {
                Time.fixedDeltaTime = 1f / ActiveRefreshRateHz;
            }
        }

        private void EnsureFloorTrackingOrigin()
        {
            _inputSubsystems.Clear();
            SubsystemManager.GetSubsystems(_inputSubsystems);
            bool floorOk = false;
            for (int i = 0; i < _inputSubsystems.Count; i++)
            {
                var sub = _inputSubsystems[i];
                if (sub == null || !sub.running) continue;
                if (sub.GetTrackingOriginMode() == TrackingOriginModeFlags.Floor ||
                    sub.TrySetTrackingOriginMode(TrackingOriginModeFlags.Floor))
                {
                    floorOk = true;
                }
            }
            IsFloorOriginActive = floorOk;
        }

        private bool CheckXrDisplayRunning(out float refreshRateHz)
        {
            refreshRateHz = 0f;
            _displaySubsystems.Clear();
            SubsystemManager.GetSubsystems(_displaySubsystems);

            for (int i = 0; i < _displaySubsystems.Count; i++)
            {
                var display = _displaySubsystems[i];
                if (display != null && display.running)
                {
                    if (display.TryGetDisplayRefreshRate(out float hz) && hz > 1f)
                    {
                        refreshRateHz = hz;
                    }
                    return true;
                }
            }

            return XRSettings.isDeviceActive;
        }
    }
}
