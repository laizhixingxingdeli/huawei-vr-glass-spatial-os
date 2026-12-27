using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 3DoF 人体工学运动学解算器（颈部模型 + 肩肘手臂模型）。
    /// 让华为 VR Glass 在标配 3DoF 模式下依然拥有自然的头部微视差和符合直觉的手持射线起点。
    /// </summary>
    public static class HvrThreeDofKinematics
    {
        // 解剖学颈部枢轴到双眼的平均偏移（米）
        private const float NeckToEyeVertical = 0.08f;
        private const float NeckToEyeForward = 0.075f;

        // 肩肘模型默认尺寸（米）
        private static readonly Vector3 RightElbowLocalOffset = new Vector3(0.19f, -0.28f, 0.08f);
        private static readonly Vector3 LeftElbowLocalOffset = new Vector3(-0.19f, -0.28f, 0.08f);
        private const float ForearmLength = 0.32f;

        /// <summary>
        /// 根据 3DoF 头显旋转解算带颈部枢轴偏移的双眼局部坐标，减轻纯原地旋转带来的视觉僵硬感。
        /// </summary>
        public static Vector3 SolveHeadLocalPosition(Quaternion headLocalRotation, float baseEyeHeightMeters)
        {
            if (HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                return new Vector3(0f, baseEyeHeightMeters, 0f);
            }

            Vector3 fwd = headLocalRotation * Vector3.forward;
            float neckWeight = 1f;
            if (fwd.y > 0.56f)
            {
                neckWeight = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.56f, 0.82f, fwd.y));
            }

            Vector3 neckPivot = new Vector3(0f, baseEyeHeightMeters - NeckToEyeVertical, 0f);
            Vector3 eyeOffsetFromNeck = new Vector3(0f, NeckToEyeVertical, NeckToEyeForward);
            Vector3 rawPos = neckPivot + (headLocalRotation * eyeOffsetFromNeck) - new Vector3(0f, 0f, NeckToEyeForward);
            return Vector3.Lerp(new Vector3(0f, baseEyeHeightMeters, 0f), rawPos, neckWeight);
        }

        /// <summary>
        /// 根据头显水平朝向与 3DoF 手柄旋转，解算手柄腕部在 Rig 局部空间中的三维位置。
        /// </summary>
        public static Vector3 SolveControllerLocalPosition(
            Vector3 headLocalPosition,
            Quaternion headLocalRotation,
            Quaternion controllerLocalRotation,
            HvrHandRole handRole)
        {
            // 躯干水平朝向跟随头显 Yaw，但加入平滑躯干惯性感觉更自然
            Vector3 headForwardFlat = headLocalRotation * Vector3.forward;
            headForwardFlat.y = 0f;
            if (headForwardFlat.sqrMagnitude < 0.0001f)
            {
                headForwardFlat = Vector3.forward;
            }
            else
            {
                headForwardFlat.Normalize();
            }

            Quaternion torsoYaw = Quaternion.LookRotation(headForwardFlat, Vector3.up);
            Vector3 elbowOffset = handRole == HvrHandRole.LeftHand ? LeftElbowLocalOffset : RightElbowLocalOffset;
            Vector3 elbowPos = headLocalPosition + (torsoYaw * elbowOffset);

            Vector3 forearmVector = controllerLocalRotation * (Vector3.forward * ForearmLength);
            return elbowPos + forearmVector;
        }
    }
}
