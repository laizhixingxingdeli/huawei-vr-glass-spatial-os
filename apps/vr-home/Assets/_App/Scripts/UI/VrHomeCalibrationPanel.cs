using System;
using HvrApps.VrHome.Driver;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrHome.UI
{
    /// <summary>
    /// VR 空间桌面内置「自研驱动与 6DoF / 光学实时标定面板」（超清大字版）。
    /// </summary>
    public sealed class VrHomeCalibrationPanel
    {
        private readonly HvrNativeDriverBridge _bridge;
        private readonly Action<string, bool> _showToast;
        private readonly Action _onHardwareRecenterRequested;

        public GameObject Root { get; private set; }

        private Text _telemetrySummaryText;
        private Text _poseTelemetryText;

        private VrHomeUiStyle.SpatialButtonRefs _vioToggleBtn;
        private VrHomeUiStyle.SpatialButtonRefs _hapticsToggleBtn;
        private VrHomeUiStyle.SpatialButtonRefs _distortionToggleBtn;
        private bool _warnedLeftLowBat;
        private bool _warnedRightLowBat;

        private VrHomeSpatialSlider _pitchSlider;
        private Text _pitchValText;

        private VrHomeSpatialSlider _rollSlider;
        private Text _rollValText;

        private VrHomeSpatialSlider _k1Slider;
        private Text _k1ValText;

        private VrHomeSpatialSlider _centerXSlider;
        private Text _centerXValText;

        private VrHomeSpatialSlider _centerYSlider;
        private Text _centerYValText;

        public VrHomeCalibrationPanel(
            Transform parent,
            HvrNativeDriverBridge bridge,
            Action<string, bool> showToast,
            Action onHardwareRecenterRequested)
        {
            _bridge = bridge;
            _showToast = showToast;
            _onHardwareRecenterRequested = onHardwareRecenterRequested;

            BuildUi(parent);
            SyncControlsFromConfig();
            RefreshTelemetry();
        }

        public void SetVisible(bool visible)
        {
            if (Root != null)
            {
                Root.SetActive(visible);
                if (visible)
                {
                    _bridge.LoadConfigs();
                    SyncControlsFromConfig();
                    RefreshTelemetry();
                }
            }
        }

        public void RefreshTelemetry()
        {
            if (_telemetrySummaryText == null || _bridge == null) return;

            HvrRuntimeTelemetrySnapshot t = _bridge.Telemetry;
            if (!_bridge.HasFreshTelemetry)
            {
                _telemetrySummaryText.text = "<color=#FFC257><b>● 未检测到运行中的自研驱动遥测</b></color>";
                _poseTelemetryText.text = "下方参数仍可直接保存到 config/*.json";
                return;
            }

            string vioTag = t.vio_tracking_active
                ? "<color=#4DF5A3><b>6DoF 已锁定</b></color>"
                : (t.bare_glasses_mode
                    ? (t.mag_yaw_locked
                        ? "<color=#4DF5A3><b>166g 裸镜 9轴锁偏航</b></color>"
                        : "<color=#4DF5A3><b>166g 裸镜内置 1kHz IMU</b></color>")
                    : (t.vio_enabled ? "<color=#52E0FF><b>6DoF 初始化</b></color>" : "<color=#C8DCF2><b>纯 3DoF</b></color>"));

            string hwExtra = _bridge.GetFriendlyHardwareExtraLabel();
            string hwExtraPart = string.IsNullOrEmpty(hwExtra) ? string.Empty : $"  |  <b>{hwExtra}</b>";
            _telemetrySummaryText.text =
                $"{vioTag}{hwExtraPart}  |  IMU: <b>{t.hid_packets:N0}</b>  |  度数: <b>L{t.left_diopter_deg:F0}°/R{t.right_diopter_deg:F0}°</b>  |  <b>{t.compositor_fps:F0}Hz</b>";

            float dxCm = t.head_x * 100f;
            float dyCm = (t.head_y - _bridge.OpticsConfig.standing_eye_height_meters) * 100f;
            float dzCm = t.head_z * 100f;
            string ctrlTag = _bridge.GetFriendlyControllerStatusLabel();
            _poseTelemetryText.text =
                $"位移 <b>X{dxCm:+0.0;-0.0;0.0} Y{dyCm:+0.0;-0.0;0.0} Z{dzCm:+0.0;-0.0;0.0}cm</b>  |  手柄: <color=#52E0FF><b>{ctrlTag}</b></color>";

            if (t.ctrl_left_connected && t.ctrl_left_low_battery && !_warnedLeftLowBat)
            {
                _warnedLeftLowBat = true;
                _showToast?.Invoke($"左手柄电量偏低（{t.ctrl_left_battery}%），请及时更换电池", true);
            }
            else if (!t.ctrl_left_low_battery)
            {
                _warnedLeftLowBat = false;
            }

            if (t.ctrl_right_connected && t.ctrl_right_low_battery && !_warnedRightLowBat)
            {
                _warnedRightLowBat = true;
                _showToast?.Invoke($"右手柄电量偏低（{t.ctrl_right_battery}%），请及时更换电池", true);
            }
            else if (!t.ctrl_right_low_battery)
            {
                _warnedRightLowBat = false;
            }
        }

        public void SyncControlsFromConfig()
        {
            if (_bridge == null) return;

            var hid = _bridge.HidConfig;
            var opt = _bridge.OpticsConfig;

            _vioToggleBtn?.SetSelected(hid.enable_stereo_vio_6dof);
            _vioToggleBtn?.SetLabel(hid.enable_stereo_vio_6dof ? "<b>6DoF：开启</b>" : "<b>6DoF：关(3DoF)</b>");

            _hapticsToggleBtn?.SetSelected(hid.enable_controller_haptics);
            _hapticsToggleBtn?.SetLabel(hid.enable_controller_haptics ? "<b>手柄震动：开</b>" : "<b>手柄震动：关</b>");

            _distortionToggleBtn?.SetSelected(opt.distortion_enabled);
            _distortionToggleBtn?.SetLabel(opt.distortion_enabled ? "<b>短焦反畸变：开启</b>" : "<b>短焦反畸变：关闭</b>");

            if (_pitchSlider != null && !_pitchSlider.IsDragging)
            {
                _pitchSlider.SetValueWithoutNotify(hid.mount_pitch_offset_deg);
                _pitchValText.text = $"{hid.mount_pitch_offset_deg:+0.0;-0.0;0.0}°";
            }

            if (_rollSlider != null && !_rollSlider.IsDragging)
            {
                _rollSlider.SetValueWithoutNotify(hid.mount_roll_offset_deg);
                _rollValText.text = $"{hid.mount_roll_offset_deg:+0.0;-0.0;0.0}°";
            }

            if (_k1Slider != null && !_k1Slider.IsDragging)
            {
                _k1Slider.SetValueWithoutNotify(opt.k1_green);
                _k1ValText.text = $"{opt.k1_green:F3}";
            }

            if (_centerXSlider != null && !_centerXSlider.IsDragging)
            {
                _centerXSlider.SetValueWithoutNotify(opt.lens_center_offset_x);
                _centerXValText.text = $"{opt.lens_center_offset_x:+0.000;-0.000;0.000}";
            }

            if (_centerYSlider != null && !_centerYSlider.IsDragging)
            {
                _centerYSlider.SetValueWithoutNotify(opt.lens_center_offset_y);
                _centerYValText.text = $"{opt.lens_center_offset_y:+0.000;-0.000;0.000}";
            }
        }

        private float _lastSliderFlushTime;
        private const float SliderWriteMinIntervalSec = 0.12f;

        private bool ShouldFlushLiveSlider()
        {
            float now = Time.unscaledTime;
            if (now - _lastSliderFlushTime < SliderWriteMinIntervalSec) return false;
            _lastSliderFlushTime = now;
            return true;
        }

        private void BuildUi(Transform parent)
        {
            var rootGo = new GameObject("CalibrationContent");
            rootGo.transform.SetParent(parent, false);
            var rootRt = rootGo.AddComponent<RectTransform>();
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = new Vector2(0f, -12f);
            rootRt.sizeDelta = new Vector2(1016f, 468f);
            Root = rootGo;

            // 顶部大字遥测栏
            RectTransform telBox = VrHomeUiStyle.CreatePanel(
                rootRt,
                "TelemetryCard",
                new Vector2(0f, 190f),
                new Vector2(1004f, 78f),
                VrHomeUiStyle.SubPanelBackground,
                true,
                false);

            _telemetrySummaryText = VrHomeUiStyle.CreateLabel(
                telBox,
                "TelSummary",
                "正在读取自研驱动遥测...",
                new Vector2(0f, 18f),
                new Vector2(972f, 32f),
                21,
                TextAnchor.MiddleLeft,
                VrHomeUiStyle.TextPrimary);

            _poseTelemetryText = VrHomeUiStyle.CreateLabel(
                telBox,
                "TelPose",
                string.Empty,
                new Vector2(0f, -18f),
                new Vector2(972f, 28f),
                20,
                TextAnchor.MiddleLeft,
                VrHomeUiStyle.TextSecondary);

            // 左卡：6DoF 与安装倾角
            RectTransform leftCard = VrHomeUiStyle.CreatePanel(
                rootRt,
                "TrackingCalCard",
                new Vector2(-252f, -38f),
                new Vector2(492f, 356f),
                VrHomeUiStyle.SubPanelBackground,
                true,
                false);

            VrHomeUiStyle.CreateLabel(
                leftCard,
                "LeftTitle",
                "<b>6DoF 追踪与安装倾角</b>",
                new Vector2(0f, 152f),
                new Vector2(456f, 32f),
                22,
                TextAnchor.MiddleLeft,
                VrHomeUiStyle.TextAccent);

            _vioToggleBtn = VrHomeUiStyle.CreateSpatialButton(
                leftCard,
                "BtnToggleVio",
                "<b>6DoF：开启</b>",
                new Vector2(-112f, 96f),
                new Vector2(218f, 48f),
                20,
                () =>
                {
                    bool next = !_bridge.HidConfig.enable_stereo_vio_6dof;
                    _bridge.SetStereoVioEnabled(next);
                    SyncControlsFromConfig();
                    _showToast?.Invoke(next ? "已开启 6DoF Stereo-VIO" : "已切至纯 3DoF IMU", false);
                },
                true);

            VrHomeUiStyle.CreateSpatialButton(
                leftCard,
                "BtnHwRecenter",
                "<b>6DoF 归零重居中</b>",
                new Vector2(114f, 96f),
                new Vector2(218f, 48f),
                20,
                () => _onHardwareRecenterRequested?.Invoke(),
                false);

            CreateSliderRow(
                leftCard,
                "安装俯仰角 (调高低)",
                20f,
                -20f,
                25f,
                _bridge.HidConfig.mount_pitch_offset_deg,
                out _pitchSlider,
                out _pitchValText,
                v =>
                {
                    _pitchValText.text = $"{v:+0.0;-0.0;0.0}°";
                    _bridge.HidConfig.mount_pitch_offset_deg = v;
                    if (ShouldFlushLiveSlider()) _bridge.SetMountOffsets(v, _bridge.HidConfig.mount_roll_offset_deg);
                },
                v =>
                {
                    _bridge.SetMountOffsets(v, _bridge.HidConfig.mount_roll_offset_deg);
                    _showToast?.Invoke($"安装俯仰角已保存：{v:+0.0;-0.0;0.0}°", false);
                });

            CreateSliderRow(
                leftCard,
                "安装横滚角 (调水平)",
                -66f,
                -10f,
                10f,
                _bridge.HidConfig.mount_roll_offset_deg,
                out _rollSlider,
                out _rollValText,
                v =>
                {
                    _rollValText.text = $"{v:+0.0;-0.0;0.0}°";
                    _bridge.HidConfig.mount_roll_offset_deg = v;
                    if (ShouldFlushLiveSlider()) _bridge.SetMountOffsets(_bridge.HidConfig.mount_pitch_offset_deg, v);
                },
                v =>
                {
                    _bridge.SetMountOffsets(_bridge.HidConfig.mount_pitch_offset_deg, v);
                    _showToast?.Invoke($"安装横滚角已保存：{v:+0.0;-0.0;0.0}°", false);
                });

            _hapticsToggleBtn = VrHomeUiStyle.CreateSpatialButton(
                leftCard,
                "BtnToggleHaptics",
                "<b>手柄震动：关</b>",
                new Vector2(-112f, -138f),
                new Vector2(218f, 48f),
                20,
                () =>
                {
                    bool next = !_bridge.HidConfig.enable_controller_haptics;
                    _bridge.SetControllerHapticsEnabled(next);
                    SyncControlsFromConfig();
                    _showToast?.Invoke(next ? "已开启手柄硬件震动" : "已关闭手柄硬件震动（静音）", false);
                },
                false);

            VrHomeUiStyle.CreateSpatialButton(
                leftCard,
                "BtnResetCv10",
                "<b>恢复推荐预设</b>",
                new Vector2(114f, -138f),
                new Vector2(218f, 48f),
                20,
                () =>
                {
                    _bridge.ResetToCv10RecommendedPreset();
                    SyncControlsFromConfig();
                    _showToast?.Invoke("已恢复 CV10 + CG012 推荐预设", false);
                },
                false);

            // 右卡：短焦光学畸变与光心
            RectTransform rightCard = VrHomeUiStyle.CreatePanel(
                rootRt,
                "OpticsCalCard",
                new Vector2(252f, -38f),
                new Vector2(492f, 356f),
                VrHomeUiStyle.SubPanelBackground,
                true,
                false);

            VrHomeUiStyle.CreateLabel(
                rightCard,
                "RightTitle",
                "<b>短焦镜片畸变与光心</b>",
                new Vector2(0f, 152f),
                new Vector2(456f, 32f),
                22,
                TextAnchor.MiddleLeft,
                VrHomeUiStyle.TextAccent);

            _distortionToggleBtn = VrHomeUiStyle.CreateSpatialButton(
                rightCard,
                "BtnToggleDistortion",
                "<b>短焦反畸变：开启</b>",
                new Vector2(0f, 96f),
                new Vector2(446f, 48f),
                20,
                () =>
                {
                    bool next = !_bridge.OpticsConfig.distortion_enabled;
                    _bridge.SetDistortion(next, _bridge.OpticsConfig.k1_green);
                    SyncControlsFromConfig();
                    _showToast?.Invoke(next ? "已开启短焦光学反畸变" : "已关闭反畸变（直通）", false);
                },
                true);

            CreateSliderRow(
                rightCard,
                "反畸变强度 k1",
                20f,
                0.00f,
                0.16f,
                _bridge.OpticsConfig.k1_green,
                out _k1Slider,
                out _k1ValText,
                v =>
                {
                    _k1ValText.text = $"{v:F3}";
                    if (ShouldFlushLiveSlider()) _bridge.SetDistortion(_bridge.OpticsConfig.distortion_enabled, v);
                },
                v =>
                {
                    _bridge.SetDistortion(_bridge.OpticsConfig.distortion_enabled, v);
                    _showToast?.Invoke($"已更新 k1 = {v:F3}", false);
                });

            CreateSliderRow(
                rightCard,
                "光学中心水平 (X / IPD)",
                -60f,
                -0.10f,
                0.10f,
                _bridge.OpticsConfig.lens_center_offset_x,
                out _centerXSlider,
                out _centerXValText,
                v =>
                {
                    _centerXValText.text = $"{v:+0.000;-0.000;0.000}";
                    _bridge.OpticsConfig.lens_center_offset_x = v;
                    if (ShouldFlushLiveSlider()) _bridge.SetLensCenterOffset(v, _bridge.OpticsConfig.lens_center_offset_y);
                },
                v =>
                {
                    _bridge.SetLensCenterOffset(v, _bridge.OpticsConfig.lens_center_offset_y);
                    _showToast?.Invoke($"已保存光心 X = {v:+0.000;-0.000;0.000}", false);
                });

            CreateSliderRow(
                rightCard,
                "光学中心垂直 (Y)",
                -134f,
                -0.10f,
                0.10f,
                _bridge.OpticsConfig.lens_center_offset_y,
                out _centerYSlider,
                out _centerYValText,
                v =>
                {
                    _centerYValText.text = $"{v:+0.000;-0.000;0.000}";
                    _bridge.OpticsConfig.lens_center_offset_y = v;
                    if (ShouldFlushLiveSlider()) _bridge.SetLensCenterOffset(_bridge.OpticsConfig.lens_center_offset_x, v);
                },
                v =>
                {
                    _bridge.SetLensCenterOffset(_bridge.OpticsConfig.lens_center_offset_x, v);
                    _showToast?.Invoke($"已保存光心 Y = {v:+0.000;-0.000;0.000}", false);
                });
        }

        private static void CreateSliderRow(
            Transform parent,
            string title,
            float rowY,
            float min,
            float max,
            float initial,
            out VrHomeSpatialSlider slider,
            out Text valueLabel,
            Action<float> onChanged,
            Action<float> onEnded)
        {
            VrHomeUiStyle.CreateLabel(
                parent,
                "Lbl_" + title,
                title,
                new Vector2(-62f, rowY + 20f),
                new Vector2(320f, 28f),
                19,
                TextAnchor.MiddleLeft,
                VrHomeUiStyle.TextPrimary);

            valueLabel = VrHomeUiStyle.CreateLabel(
                parent,
                "Val_" + title,
                initial.ToString("F2"),
                new Vector2(162f, rowY + 20f),
                new Vector2(124f, 28f),
                20,
                TextAnchor.MiddleRight,
                VrHomeUiStyle.TextAccent);

            slider = VrHomeSpatialSlider.Create(
                parent,
                "Slider_" + title,
                new Vector2(0f, rowY - 14f),
                new Vector2(446f, 36f),
                10f,
                min,
                max,
                initial);

            if (onChanged != null) slider.OnValueChanged += onChanged;
            if (onEnded != null) slider.OnDragEnded += onEnded;
        }
    }
}
