using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// VR 2D 巨幕表面（内置 WebView2 浏览器 / 曲面电脑屏）点击防抖锁点器：
    /// - 解决悬空拿 VR 手柄扣动扳机时手腕自然抖动（15~55px）导致 Chromium / Windows 误判为「拖拽封面/图标」而吞掉 click 的问题；
    /// - 按下扳机瞬间锁定落点 (DownU, DownV)，位移超过 VR 防抖死区（或长按后拖动进度条）才切换为拖拽；
    /// - 未进入拖拽态松手时，在精确锁定的 (DownU, DownV) 发出 LeftUp（零像素偏移，100% 触发网页 click），并严格保证 Move → Down 与 Up → Move 的事件顺序。
    /// </summary>
    public struct HvrSurfaceClickStabilizer
    {
        public const float VrDragThresholdPx = 52f;
        public const float VrLongHoldSeconds = 0.36f;
        public const float VrLongHoldDragThresholdPx = 20f;
        public const float MouseDragThresholdPx = 8f;
        public const float MouseLongHoldSeconds = 0.22f;
        public const float MouseLongHoldDragThresholdPx = 4f;
        public const float MoveEpsilonUv = 0.0005f;

        public struct Actions
        {
            public bool SendHoverMove;
            public float HoverU;
            public float HoverV;

            public bool SendLeftDown;
            public float DownU;
            public float DownV;

            public bool SendDragMove;
            public float DragU;
            public float DragV;

            public bool SendLeftUp;
            public float UpU;
            public float UpV;
        }

        private bool _hasHover;
        private bool _isPressed;
        private bool _isDragging;
        private float _downU;
        private float _downV;
        private float _downTime;
        private float _lastSentU;
        private float _lastSentV;

        public bool IsHovering => _hasHover;
        public bool IsPressed => _isPressed;
        public bool IsDragging => _isDragging;
        public float LastSentU => _lastSentU;
        public float LastSentV => _lastSentV;

        public void Reset()
        {
            _hasHover = false;
            _isPressed = false;
            _isDragging = false;
            _downU = 0f;
            _downV = 0f;
            _downTime = 0f;
            _lastSentU = -1f;
            _lastSentV = -1f;
        }

        public Actions UpdateOnSurface(
            float u,
            float v,
            bool selectDown,
            bool selectHeld,
            bool selectUp,
            bool isSpatialMouse,
            float surfaceWidthPx,
            float surfaceHeightPx,
            float nowTime)
        {
            u = Mathf.Clamp01(u);
            v = Mathf.Clamp01(v);
            float wPx = Mathf.Max(320f, surfaceWidthPx);
            float hPx = Mathf.Max(240f, surfaceHeightPx);

            var act = default(Actions);

            if (selectDown)
            {
                if (!_hasHover || Mathf.Abs(u - _lastSentU) > 0.0001f || Mathf.Abs(v - _lastSentV) > 0.0001f)
                {
                    act.SendHoverMove = true;
                    act.HoverU = u;
                    act.HoverV = v;
                }

                _hasHover = true;
                _isPressed = true;
                _isDragging = false;
                _downU = u;
                _downV = v;
                _downTime = nowTime;
                _lastSentU = u;
                _lastSentV = v;

                act.SendLeftDown = true;
                act.DownU = u;
                act.DownV = v;

                if (selectUp)
                {
                    _isPressed = false;
                    act.SendLeftUp = true;
                    act.UpU = u;
                    act.UpV = v;
                }
                return act;
            }

            if (_isPressed)
            {
                if (selectUp || !selectHeld)
                {
                    float releaseU = _isDragging ? u : _downU;
                    float releaseV = _isDragging ? v : _downV;
                    _isPressed = false;
                    _isDragging = false;
                    _lastSentU = releaseU;
                    _lastSentV = releaseV;

                    act.SendLeftUp = true;
                    act.UpU = releaseU;
                    act.UpV = releaseV;
                    return act;
                }

                if (!_isDragging)
                {
                    float dxPx = (u - _downU) * wPx;
                    float dyPx = (v - _downV) * hPx;
                    float distPx = Mathf.Sqrt(dxPx * dxPx + dyPx * dyPx);
                    float heldSec = Mathf.Max(0f, nowTime - _downTime);

                    float dragThreshPx = isSpatialMouse
                        ? (heldSec >= MouseLongHoldSeconds ? MouseLongHoldDragThresholdPx : MouseDragThresholdPx)
                        : (heldSec >= VrLongHoldSeconds ? VrLongHoldDragThresholdPx : VrDragThresholdPx);

                    if (distPx >= dragThreshPx)
                    {
                        _isDragging = true;
                        _lastSentU = u;
                        _lastSentV = v;
                        act.SendDragMove = true;
                        act.DragU = u;
                        act.DragV = v;
                    }
                    return act;
                }

                if (Mathf.Abs(u - _lastSentU) > MoveEpsilonUv || Mathf.Abs(v - _lastSentV) > MoveEpsilonUv)
                {
                    _lastSentU = u;
                    _lastSentV = v;
                    act.SendDragMove = true;
                    act.DragU = u;
                    act.DragV = v;
                }
                return act;
            }

            if (!_hasHover || Mathf.Abs(u - _lastSentU) > MoveEpsilonUv || Mathf.Abs(v - _lastSentV) > MoveEpsilonUv)
            {
                _hasHover = true;
                _lastSentU = u;
                _lastSentV = v;
                act.SendHoverMove = true;
                act.HoverU = u;
                act.HoverV = v;
            }

            return act;
        }

        public bool ReleaseOffSurface(bool selectHeld, out float upU, out float upV, out bool hadHover)
        {
            hadHover = _hasHover;
            _hasHover = false;

            if (_isPressed && !selectHeld)
            {
                upU = Mathf.Clamp01(_isDragging ? _lastSentU : _downU);
                upV = Mathf.Clamp01(_isDragging ? _lastSentV : _downV);
                _isPressed = false;
                _isDragging = false;
                return true;
            }

            upU = 0f;
            upV = 0f;
            return false;
        }
    }
}
