using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// 每款华为 VR Glass 软件的统一启动引导器（挂载于首场景，自动跨场景常驻）。
    /// 自动初始化并向 HvrServiceRegistry 注册：
    /// - HvrDeviceProfile
    /// - HvrDisplayGovernor (90Hz & 分辨率管理 & Recenter)
    /// - HvrTrackingModeDetector (3DoF/6DoF/桌面模拟动态探测)
    /// - HvrComfortFader & HvrSceneRouter (防眩晕异步切场景)
    /// </summary>
    [DefaultExecutionOrder(-500)]
    public sealed class HvrAppBootstrap : MonoBehaviour
    {
        private static HvrAppBootstrap s_Instance;

        [SerializeField]
        [Tooltip("可选：指定当前软件专属的硬件光学与追踪配置文件；留空则使用华为 VR Glass 标准默认配置")]
        private HvrDeviceProfile _deviceProfile;

        [SerializeField]
        [Tooltip("切换场景时是否保持核心框架常驻")]
        private bool _persistAcrossScenes = true;

        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;
        private HvrComfortFader _comfortFader;
        private HvrSceneRouter _sceneRouter;
        private float _pollTimer;

        public HvrDeviceProfile Profile => _deviceProfile;
        public HvrDisplayGovernor DisplayGovernor => _displayGovernor;
        public HvrTrackingModeDetector TrackingDetector => _trackingDetector;
        public HvrSceneRouter SceneRouter => _sceneRouter;

        private void Awake()
        {
            if (s_Instance != null && s_Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            s_Instance = this;
            if (_persistAcrossScenes)
            {
                DontDestroyOnLoad(gameObject);
            }

            if (_deviceProfile == null)
            {
                _deviceProfile = HvrDeviceProfile.CreateRuntimeDefault();
            }

            _displayGovernor = new HvrDisplayGovernor();
            _displayGovernor.Initialize(_deviceProfile);

            _trackingDetector = new HvrTrackingModeDetector();
            _trackingDetector.Initialize(_deviceProfile, _displayGovernor);

            var faderGo = new GameObject("HvrComfortFader");
            faderGo.transform.SetParent(transform, false);
            _comfortFader = faderGo.AddComponent<HvrComfortFader>();
            if (Camera.main != null)
            {
                _comfortFader.AttachToCamera(Camera.main);
            }

            _sceneRouter = gameObject.AddComponent<HvrSceneRouter>();
            _sceneRouter.Initialize(_deviceProfile, _comfortFader);

            HvrServiceRegistry.Register(_deviceProfile);
            HvrServiceRegistry.Register(_displayGovernor);
            HvrServiceRegistry.Register(_trackingDetector);
            HvrServiceRegistry.Register(_comfortFader);
            HvrServiceRegistry.Register(_sceneRouter);
            HvrServiceRegistry.Register(this);
        }

        private void Update()
        {
            _pollTimer += Time.unscaledDeltaTime;
            if (_pollTimer >= 0.25f)
            {
                _pollTimer = 0f;
                _displayGovernor.RefreshStatus();
                _trackingDetector.EvaluateNow();
            }
        }

        private void OnDestroy()
        {
            if (s_Instance == this)
            {
                HvrServiceRegistry.Unregister(_deviceProfile);
                HvrServiceRegistry.Unregister(_displayGovernor);
                HvrServiceRegistry.Unregister(_trackingDetector);
                HvrServiceRegistry.Unregister(_comfortFader);
                HvrServiceRegistry.Unregister(_sceneRouter);
                HvrServiceRegistry.Unregister(this);
                s_Instance = null;
            }
        }
    }
}
