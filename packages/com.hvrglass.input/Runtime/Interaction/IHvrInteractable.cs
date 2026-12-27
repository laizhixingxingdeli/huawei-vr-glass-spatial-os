using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 3D 交互物体统一接口（任何实现此接口并带有 Collider 的物体均可响应华为 VR Glass 3DoF/6DoF/视线/键鼠射线）。
    /// </summary>
    public interface IHvrInteractable
    {
        bool IsInteractable { get; }
        void OnPointerHoverEnter(HvrPointerState pointer, RaycastHit hit);
        void OnPointerHoverStay(HvrPointerState pointer, RaycastHit hit);
        void OnPointerHoverExit(HvrPointerState pointer);
        void OnPointerSelectDown(HvrPointerState pointer, RaycastHit hit);
        void OnPointerSelectUp(HvrPointerState pointer);
        void OnPointerClick(HvrPointerState pointer, RaycastHit hit);
    }
}
