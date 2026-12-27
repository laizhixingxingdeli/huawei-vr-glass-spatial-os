using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome.Spatial
{
    /// <summary>
    /// VR 空间桌面柔和影院光晕大厅（底层直接复用 com.hvrglass.ui 共享的 HvrAmbientCinemaEnvironment）：
    /// - 默认「暗夜影院光晕」，支持一键切换「静谧星空」「纯黑熄灯」与实时屏幕主色呼吸光晕；
    /// - 6DoF 参考晶格日常隐藏，仅在打开「设置 → 硬件与标定」时浮现。
    /// </summary>
    public sealed class VrHomeHallEnvironment : MonoBehaviour
    {
        private HvrAmbientCinemaEnvironment _sharedEnv;

        public HvrEnvironmentTheme ActiveTheme =>
            _sharedEnv != null ? _sharedEnv.ActiveTheme : HvrUiPreferences.EnvironmentTheme;

        public bool IsLightsOut => _sharedEnv != null && _sharedEnv.IsLightsOut;

        private void Awake()
        {
            EnsureBuilt();
        }

        public void EnsureBuilt()
        {
            if (_sharedEnv == null)
            {
                _sharedEnv = GetComponent<HvrAmbientCinemaEnvironment>();
                if (_sharedEnv == null)
                {
                    _sharedEnv = gameObject.AddComponent<HvrAmbientCinemaEnvironment>();
                }
            }
            _sharedEnv.EnsureBuilt();
        }

        public void SetTheme(HvrEnvironmentTheme theme)
        {
            EnsureBuilt();
            _sharedEnv.SetTheme(theme);
        }

        public void SetBeaconVisible(bool visible)
        {
            EnsureBuilt();
            _sharedEnv.SetCalibrationBeaconVisible(visible);
        }

        public void SetLightsDimmed(bool dimmed)
        {
            EnsureBuilt();
            _sharedEnv.SetLightsDimmed(dimmed);
        }

        public void UpdateSixDofBeacon(Vector3 headDeltaMeters, bool isSixDofActive)
        {
            EnsureBuilt();
            _sharedEnv.UpdateSixDofBeacon(headDeltaMeters, isSixDofActive);
        }

        public void SampleAmbientFromScreenTexture(Texture screenTex, Vector3 screenWorldDir)
        {
            EnsureBuilt();
            _sharedEnv.SetGlowDirection(screenWorldDir);
            _sharedEnv.SampleAmbientFromScreenTexture(screenTex);
        }

        public void SetAmbientGlowColor(Color color)
        {
            EnsureBuilt();
            _sharedEnv.SetAmbientGlowColor(color);
        }
    }
}
