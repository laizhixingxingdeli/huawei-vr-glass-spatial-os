using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 单个射线指针/手柄在当前帧的标准化状态快照（屏蔽底层是 6DoF、3DoF、视线、小米蓝牙遥控器还是键鼠）。
    /// </summary>
    public struct HvrPointerState
    {
        public HvrHandRole Role;
        public bool IsConnected;
        public bool IsSixDofPositional;

        public Vector3 WorldPosition;
        public Quaternion WorldRotation;
        public Ray WorldRay;

        /// <summary>主确认键（扳机 Trigger / 鼠标左键 / 遥控器 OK / 头瞄空格）</summary>
        public bool SelectHeld;
        public bool SelectDown;
        public bool SelectUp;
        public float SelectValue;

        /// <summary>次级键（空间鼠标原生右键 / 6DoF A/X 键）</summary>
        public bool SecondaryHeld;
        public bool SecondaryDown;
        public bool SecondaryUp;

        /// <summary>当前次级键是否为原生鼠标右键（100% 释放给网页与 Windows 桌面使用）</summary>
        public bool IsRightClickNative;

        /// <summary>滚轮增量（正值向上滚，负值向下滚；每格约 +/-1.0）</summary>
        public float ScrollDelta;

        /// <summary>当前是否处于无手柄「VR 空间鼠标指针」模式（用鼠标自由指向，无需扭脖子瞄准）</summary>
        public bool IsSpatialMouse;

        /// <summary>侧握键/中键原始状态（6DoF Grip 抓屏 / 鼠标中键）</summary>
        public bool GripHeld;
        public bool GripDown;
        public bool GripUp;

        /// <summary>全系统统一语义：隐藏/唤出 UI（鼠标中键短按 &lt;0.42s / 6DoF A/X 键）</summary>
        public bool ToggleHudTriggered;

        /// <summary>全系统统一语义：重居中/吸天花板（鼠标中键长按 &gt;=0.42s / 6DoF 左摇杆按下 / 菜单键长按）</summary>
        public bool RecenterTriggered;

        /// <summary>长按重居中进度 0..1（驱动光标外圈冰蓝环形进度条）</summary>
        public float RecenterHoldProgress01;

        /// <summary>本帧指针是否发生有效移动（供纯观影模式 1.5s 静止自动隐身光标使用）</summary>
        public bool HasPointerMovedThisFrame;

        /// <summary>菜单/返回键</summary>
        public bool MenuDown;

        /// <summary>一键唤醒眼镜双麦语音（6DoF 手柄 B/Y 键 / 小米遥控器语音键 / 鼠标后退侧键 / F2）</summary>
        public bool VoiceTriggerDown;

        /// <summary>一键切换 3D 实景透视 / 桌面键鼠窗（6DoF 右摇杆按下 / 鼠标前进侧键 / Pause）</summary>
        public bool PassthroughToggleDown;

        /// <summary>触控板或摇杆二维输入 (-1..1)</summary>
        public Vector2 PrimaryAxis2D;
    }
}
