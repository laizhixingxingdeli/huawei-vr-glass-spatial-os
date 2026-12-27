using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 面向所有 VR 业务软件暴露的统一输入服务接口。
    /// 业务代码只依赖此接口，即可自动在 华为 6DoF 双手柄、3DoF 单手柄、小米蓝牙语音遥控器、头瞄视线和电脑键鼠下无缝运行。
    /// </summary>
    public interface IHvrInputService
    {
        HvrTrackingMode ActiveTrackingMode { get; }

        /// <summary>头显在世界空间中的位置与朝向</summary>
        Vector3 HeadWorldPosition { get; }
        Quaternion HeadWorldRotation { get; }

        /// <summary>
        /// 当前主交互指针（6DoF 下为最近扣动扳机的活跃手，默认右手；3DoF 下为单手柄；无手柄时为空间鼠标或头瞄射线）。
        /// </summary>
        HvrPointerState PrimaryPointer { get; }

        /// <summary>
        /// 副交互指针（仅在 6DoF 双手柄均在线时有效）。
        /// </summary>
        HvrPointerState SecondaryPointer { get; }

        /// <summary>本帧任意输入源（6DoF 双手柄 B/Y 键、小米遥控器语音键、鼠标侧键4、F2）是否触发了眼镜语音键</summary>
        bool VoiceTriggerDown { get; }

        /// <summary>本帧任意输入源（6DoF 右摇杆按下、鼠标侧键5、Pause）是否触发了 3D 实景透视切换</summary>
        bool PassthroughToggleDown { get; }

        /// <summary>本帧捕获到的全局蓝牙遥控器/多媒体快捷键瞬时动作位（如小米蓝牙语音遥控器方向键/返回/主页/播控）</summary>
        HvrRemoteActionFlags RemoteActionsDown { get; }

        /// <summary>按指定手角色读取原始状态</summary>
        HvrPointerState GetPointer(HvrHandRole role);

        /// <summary>触发手柄震动反馈（3DoF 无震动或桌面模拟时自动安全忽略）</summary>
        void SendHapticImpulse(HvrHandRole role, float amplitude = 0.35f, float durationSeconds = 0.05f);
    }
}
