using HvrGlass.Core;

namespace HvrGlass.UI
{
    public enum HvrSettingsCategory
    {
        DisplayComfort = 0,
        ScreenSpace = 1,
        Stereo3D = 2,
        VoiceAi = 3,
        HardwareCalibration = 4
    }

    public struct HvrControlCenterSnapshot
    {
        public bool IsPlayerContext;
        public bool IsBrowserContext;

        // Level 1 Quick Island
        public bool LightsOut;
        public HvrPassthroughMode PassthroughMode;
        public bool ReclinedMode;
        public bool BareGlasses166g;
        public bool WakeWordEnabled;
        public float Brightness;       // 0.70 .. 1.50
        public float Volume01;         // 0.0 .. 1.0
        public float ScreenDistanceM;  // 1.45 .. 8.0

        // Display & Comfort
        public float Sharpness01;      // 0.0 .. 1.0
        public float LeftDiopterDeg;   // 0 .. 700
        public float RightDiopterDeg;  // 0 .. 700
        public float Contrast;         // 0.5 .. 2.0
        public float Saturation;       // 0.0 .. 2.0
        public float Gamma;            // 0.5 .. 2.0

        // Screen & Space
        public float ScreenWidthM;
        public float ScreenCurvatureDeg;
        public int WebZoomPercent;     // 85 .. 220
        public float PitchOffsetDeg;
        public float RollOffsetDeg;
        public float DomeZoom;
        public float FisheyeFovDeg;

        // Stereo 3D (Player Context)
        public int ProjectionModeIndex; // 0:2D, 1:180, 2:360, 3:Fisheye, 4:EAC
        public int StereoModeIndex;     // 0:Mono, 1:SBS, 2:TB
        public bool AutofocusEnabled;
        public bool SingleEyeMode;
        public bool SwapEyes;
        public float ConvergenceDeg;
        public float VerticalAlignDeg;

        // Voice & AI
        public bool AiConfigured;
        public string AiStatusSummary;

        // Hardware & Calibration
        public float EyeRenderScale;
        public float IpdMm;
        public bool DistortionEnabled;
        public float DistortionK1;
        public float LensCenterX;
        public float LensCenterY;
        public bool StereoVio6DofEnabled;
        public bool ControllerHapticsEnabled;
        public float MountPitchDeg;
        public float MountRollDeg;
        public string TelemetrySummary;
    }

    /// <summary>
    /// vr-home 与 vr-player 共同实现的全局控制中心宿主接口：
    /// 屏蔽两个工程的底层差异，让同一份 HvrControlCenterPanel 100% 驱动全部 30+ 项硬件/光学/画面/立体/语音控制。
    /// </summary>
    public interface IHvrControlCenterHost
    {
        HvrControlCenterSnapshot CaptureControlCenterSnapshot();

        void SetLightsOut(bool dimmed);
        void CyclePassthroughMode();
        void ToggleReclinedMode();
        void SetWakeWordEnabled(bool enabled);
        void TriggerRecenter();
        void ToggleVirtualKeyboard();
        void RequestExitOrHome();

        void SetBrightness(float value);
        void SetVolume(float volume01);
        void SetSharpness(float sharpness01);
        void SetColorTuning(float contrast, float saturation, float gamma);
        void SetDiopter(float leftDeg, float rightDeg);
        void ApplyVisualPreset(int presetIndex); // 0=标准, 1=高清锐化, 2=夜间护眼

        void SetScreenDistance(float meters);
        void CycleSizePreset();
        void SetScreenCurvature(float deg);
        void SetEnvironmentTheme(HvrEnvironmentTheme theme);
        void SetWebZoomPercent(int pct);
        void SetAdvancedSpaceOffsets(float pitchDeg, float rollDeg, float domeZoom, float fisheyeFov);

        // Player 3D & Stereo
        void SetProjectionMode(int modeIndex);
        void SetStereoMode(int stereoIndex);
        void SetAutofocusEnabled(bool enabled);
        void SetSingleEyeMode(bool enabled);
        void ToggleSwapEyes();
        void SetStereoFineTuning(float convergenceDeg, float verticalAlignDeg);
        void TriggerOpticalTestPattern();

        // Voice & AI
        void OpenAiConfigOnDesktop();
        void ClearAiMemory();

        // Hardware & Calibration
        void SetEyeRenderScale(float scale);
        void SetIpdMm(float ipdMm);
        void SetDistortion(bool enabled, float k1);
        void SetLensCenter(float cx, float cy);
        void SetStereoVio6Dof(bool enabled);
        void SetControllerHapticsEnabled(bool enabled);
        void SetMountAngles(float pitchDeg, float rollDeg);
        void ResetToRecommendedDefaults();
        void SetCalibrationBeaconVisible(bool visible);
    }
}
