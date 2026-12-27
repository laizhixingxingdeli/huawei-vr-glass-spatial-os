using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;

namespace HvrGlass.UI
{
    /// <summary>
    /// 华为 VR Glass 光学甜区（Sweet Spot）惰性跟随面板组件：
    /// - 当用户视线在中心舒适角（默认水平 ±25°）内移动时，面板在世界空间完全静止，避免锁头压迫感与瞄准抖动；
    /// - 当用户大幅转头超出舒适区或触发 Recenter 时，面板平滑滑入视线正前方最佳对焦距离（默认 1.8m）。
    /// </summary>
    public sealed class HvrSweetSpotCanvasFollow : MonoBehaviour
    {
        [SerializeField]
        [Tooltip("面板距离人眼的对焦距离（米），0 表示自动读取 HvrDeviceProfile.OptimalUiDistanceMeters (1.8m)")]
        private float _customDistanceMeters = 0f;

        [SerializeField]
        [Tooltip("垂直方向相对视平线的微调偏移（米），略微偏下 -0.06m 符合自然阅读俯角")]
        private float _verticalOffsetMeters = -0.06f;

        [SerializeField]
        [Tooltip("超出光学甜区后的平滑回中阻尼时间（秒）")]
        [Range(0.08f, 1.0f)]
        private float _smoothTimeSeconds = 0.28f;

        [SerializeField]
        [Tooltip("是否仅在水平偏航方向跟随（保持面板垂直于地面不倾斜，阅读文字更舒适）")]
        private bool _yawOnlyHorizonAligned = true;

        private IHvrInputService _inputService;
        private HvrDeviceProfile _profile;
        private HvrDisplayGovernor _displayGovernor;

        private Vector3 _targetPosition;
        private Vector3 _velocity;
        private bool _isRecenteringToGaze;
        private bool _initializedPose;
        private bool _hasLockedPitch;
        private float _lockedPitchDeg;

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _profile);
            HvrServiceRegistry.TryResolve(out _displayGovernor);

            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered += SnapToViewImmediate;
            }
            HvrPassthroughRuntimeBridge.OnReclinedModeChanged += HandleReclinedModeChanged;

            SnapToViewImmediate();
        }

        private void HandleReclinedModeChanged(bool reclined)
        {
            if (_initializedPose)
            {
                SnapToViewImmediate();
            }
        }

        private void OnEnable()
        {
            if (_initializedPose)
            {
                SnapToViewImmediate();
            }
        }

        private void OnDestroy()
        {
            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered -= SnapToViewImmediate;
            }
            HvrPassthroughRuntimeBridge.OnReclinedModeChanged -= HandleReclinedModeChanged;
        }

        /// <summary>
        /// 无万向节死锁（Gimbal-Free）上方向参考向量：
        /// - 平视/微抬头（|fwd.y| <= 0.55，即 ±33° 内）保持世界地平线 Vector3.up，避免轻微歪头导致文字倾斜；
        /// - 躺看/天花板大仰角（|fwd.y| -> 1.0，即 85°~90° 垂直朝向天花板）平滑过渡至头部真实上方 headRot * Vector3.up，
        ///   彻底根除 90° 平躺看天花板时 UI 与屏幕天旋地转/上下颠倒的万向节奇点！
        /// </summary>
        public static Vector3 ComputeGimbalFreeUpVector(Vector3 forwardDir, Quaternion headRot)
        {
            Vector3 fwd = forwardDir.sqrMagnitude > 0.0001f ? forwardDir.normalized : Vector3.forward;
            Vector3 headUp = headRot * Vector3.up;
            Vector3 orthoHeadUp = Vector3.ProjectOnPlane(headUp, fwd);
            if (orthoHeadUp.sqrMagnitude < 0.0001f)
            {
                orthoHeadUp = Vector3.up;
            }
            else
            {
                orthoHeadUp.Normalize();
            }

            float absY = Mathf.Abs(fwd.y);
            if (absY >= 0.88f)
            {
                return orthoHeadUp;
            }

            Vector3 orthoWorldUp = Vector3.ProjectOnPlane(Vector3.up, fwd);
            if (orthoWorldUp.sqrMagnitude < 0.0001f)
            {
                return orthoHeadUp;
            }
            orthoWorldUp.Normalize();

            if (absY <= 0.52f)
            {
                return orthoWorldUp;
            }

            float t = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.52f, 0.88f, absY));
            return Vector3.Slerp(orthoWorldUp, orthoHeadUp, t).normalized;
        }

        /// <summary>
        /// 平躺垂直仰望天花板（fwd.y > 0.78）时的无奇点水平朝向提取：
        /// 当人平躺在床上直视天花板时，视线在地面投影趋近于 0，此时头顶方向 -(headRot * Vector3.up) 正好水平指向床尾（脚尖方向），
        /// 据此锚定巨幕底部朝脚、顶部朝床头，彻底杜绝 90° 仰角下屏幕绕天花板随机旋转！
        /// </summary>
        public static float ComputeStableCeilingYawDeg(Quaternion headRot)
        {
            Vector3 rawFwd = headRot * Vector3.forward;
            Vector3 flatFwd = new Vector3(rawFwd.x, 0f, rawFwd.z);
            Vector3 headToFeet = -(headRot * Vector3.up);
            Vector3 flatFeet = new Vector3(headToFeet.x, 0f, headToFeet.z);

            if (rawFwd.y > 0.72f && flatFeet.sqrMagnitude > 0.01f)
            {
                flatFeet.Normalize();
                if (flatFwd.sqrMagnitude > 0.002f)
                {
                    float blend = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.72f, 0.94f, rawFwd.y));
                    Vector3 mixed = Vector3.Slerp(flatFwd.normalized, flatFeet, blend);
                    if (mixed.sqrMagnitude > 0.001f)
                    {
                        return Mathf.Atan2(mixed.x, mixed.z) * Mathf.Rad2Deg;
                    }
                }
                return Mathf.Atan2(flatFeet.x, flatFeet.z) * Mathf.Rad2Deg;
            }

            if (flatFwd.sqrMagnitude > 0.0001f)
            {
                return Mathf.Atan2(flatFwd.x, flatFwd.z) * Mathf.Rad2Deg;
            }
            return 0f;
        }

        private bool IsSphericalCeilingFollowActive(Quaternion headRot)
        {
            if (!_yawOnlyHorizonAligned || HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                return true;
            }
            Vector3 rawFwd = headRot * Vector3.forward;
            return rawFwd.y > 0.58f; // 仰角 > 35.5° 自动解锁三维天花板甜区跟随
        }

        public void SetCustomDistance(float distanceMeters)
        {
            _customDistanceMeters = Mathf.Clamp(distanceMeters, 0.8f, 4.0f);
            if (_initializedPose)
            {
                SnapToViewImmediate();
            }
        }

        public void SnapToViewImmediate()
        {
            SnapToViewImmediate(includePitch: false);
        }

        public void SnapToViewImmediate(bool includePitch)
        {
            if (!TryGetHeadPose(out Vector3 headPos, out Quaternion headRot))
            {
                return;
            }

            if (includePitch)
            {
                Vector3 rawFwd = (headRot * Vector3.forward).normalized;
                float pitchUpDeg = Mathf.Asin(Mathf.Clamp(rawFwd.y, -0.999f, 0.999f)) * Mathf.Rad2Deg;
                if (Mathf.Abs(pitchUpDeg) < 3.5f && !HvrPassthroughRuntimeBridge.IsReclinedMode)
                {
                    _hasLockedPitch = false;
                    _lockedPitchDeg = 0f;
                }
                else
                {
                    _hasLockedPitch = true;
                    _lockedPitchDeg = Mathf.Clamp(pitchUpDeg, -55f, 88f);
                }
            }
            else if (!HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                // 保持用户已通过长按中键锁定的高低倾角（仅当未主动锁定时归零）
            }

            _targetPosition = ComputeIdealPanelPosition(headPos, headRot);
            transform.position = _targetPosition;
            transform.rotation = ComputePanelFacingRotation(headPos, headRot, _targetPosition);
            _velocity = Vector3.zero;
            _isRecenteringToGaze = false;
            _initializedPose = true;
        }

        private void LateUpdate()
        {
            if (!TryGetHeadPose(out Vector3 headPos, out Quaternion headRot))
            {
                return;
            }

            if (!_initializedPose)
            {
                SnapToViewImmediate();
                return;
            }

            Vector3 toPanel = transform.position - headPos;
            if (toPanel.sqrMagnitude < 0.001f)
            {
                SnapToViewImmediate();
                return;
            }

            bool sphericalFollow = IsSphericalCeilingFollowActive(headRot);
            bool useElevatedPitch = !sphericalFollow && _hasLockedPitch;
            Vector3 forwardRef = GetReferenceForward(headRot, sphericalFollow, useElevatedPitch, _lockedPitchDeg);
            Vector3 toPanelDir = (!sphericalFollow && !useElevatedPitch)
                ? new Vector3(toPanel.x, 0f, toPanel.z).normalized
                : toPanel.normalized;

            float maxHalfAngle = _profile != null ? _profile.SweetSpotHorizontalHalfAngleDeg : 25f;
            float currentAngle = Vector3.Angle(forwardRef, toPanelDir);

            float targetDist = GetTargetDistance();
            float distError = Mathf.Abs(toPanel.magnitude - targetDist);
            float heightError = (sphericalFollow || useElevatedPitch)
                ? 0f
                : Mathf.Abs(transform.position.y - (headPos.y + _verticalOffsetMeters));

            if (currentAngle > maxHalfAngle || distError > 0.65f || heightError > 0.35f)
            {
                _isRecenteringToGaze = true;
            }

            if (_isRecenteringToGaze)
            {
                _targetPosition = ComputeIdealPanelPosition(headPos, headRot);
                if (currentAngle < 2.0f && distError < 0.05f && heightError < 0.04f)
                {
                    _isRecenteringToGaze = false;
                }
            }

            transform.position = Vector3.SmoothDamp(
                transform.position,
                _targetPosition,
                ref _velocity,
                _smoothTimeSeconds,
                Mathf.Infinity,
                Time.unscaledDeltaTime);

            Quaternion desiredRot = ComputePanelFacingRotation(headPos, headRot, transform.position);
            transform.rotation = Quaternion.Slerp(
                transform.rotation,
                desiredRot,
                1f - Mathf.Exp(-12f * Time.unscaledDeltaTime));
        }

        private Vector3 ComputeIdealPanelPosition(Vector3 headPos, Quaternion headRot)
        {
            bool sphericalFollow = IsSphericalCeilingFollowActive(headRot);
            bool useElevatedPitch = !sphericalFollow && _hasLockedPitch;
            Vector3 forward = GetReferenceForward(headRot, sphericalFollow, useElevatedPitch, _lockedPitchDeg);
            float dist = GetTargetDistance();
            Vector3 upAxis = (sphericalFollow || useElevatedPitch) ? ComputeGimbalFreeUpVector(forward, headRot) : Vector3.up;
            return headPos + (forward * dist) + (upAxis * _verticalOffsetMeters);
        }

        private Quaternion ComputePanelFacingRotation(Vector3 headPos, Quaternion headRot, Vector3 panelPos)
        {
            bool sphericalFollow = IsSphericalCeilingFollowActive(headRot);
            bool useElevatedPitch = !sphericalFollow && _hasLockedPitch;
            Vector3 lookDir = panelPos - headPos;
            if (!sphericalFollow && !useElevatedPitch)
            {
                lookDir.y = 0f;
            }

            if (lookDir.sqrMagnitude < 0.0001f)
            {
                lookDir = Vector3.forward;
            }

            Vector3 dirNorm = lookDir.normalized;
            Vector3 upAxis = (sphericalFollow || useElevatedPitch) ? ComputeGimbalFreeUpVector(dirNorm, headRot) : Vector3.up;
            return Quaternion.LookRotation(dirNorm, upAxis);
        }

        private static Vector3 GetReferenceForward(Quaternion headRot, bool sphericalFollow, bool useLockedPitch = false, float lockedPitchDeg = 0f)
        {
            Vector3 fwd = headRot * Vector3.forward;
            if (sphericalFollow)
            {
                return fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;
            }

            Vector3 flat = new Vector3(fwd.x, 0f, fwd.z);
            if (flat.sqrMagnitude < 0.0001f)
            {
                flat = Vector3.forward;
            }
            flat.Normalize();

            if (useLockedPitch)
            {
                float rad = Mathf.Clamp(lockedPitchDeg, -55f, 88f) * Mathf.Deg2Rad;
                float cosP = Mathf.Cos(rad);
                float sinP = Mathf.Sin(rad);
                return new Vector3(flat.x * cosP, sinP, flat.z * cosP).normalized;
            }

            return flat;
        }

        private float GetTargetDistance()
        {
            if (_customDistanceMeters > 0.3f)
            {
                return _customDistanceMeters;
            }

            return _profile != null ? _profile.OptimalUiDistanceMeters : 1.8f;
        }

        private bool TryGetHeadPose(out Vector3 pos, out Quaternion rot)
        {
            if (_inputService == null)
            {
                HvrServiceRegistry.TryResolve(out _inputService);
            }

            if (_inputService != null)
            {
                pos = _inputService.HeadWorldPosition;
                rot = _inputService.HeadWorldRotation;
                return true;
            }

            if (Camera.main != null)
            {
                pos = Camera.main.transform.position;
                rot = Camera.main.transform.rotation;
                return true;
            }

            pos = Vector3.zero;
            rot = Quaternion.identity;
            return false;
        }
    }
}
