using System.Collections.Generic;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 升级版 World Space Canvas 统一空间交互桥接器：
    /// - 支持 Click / Hover / Drag（滑块、Window Bar 抓手、滚动列表）/ Scroll（鼠标滚轮与手柄摇杆顺滑滚 UI）；
    /// - 实时将指针世界落点透传给悬停的 HvrSpatialButton / HvrGlassGraphic，驱动 visionOS 指针追光镜面高光；
    /// - 支持 6DoF 双手柄副手同步点击（SteamVR 2.0 式双光束虚拟软键盘打字）；
    /// - 支持蓝牙遥控器方向键 Focus Ring 焦点导航（无射线时在可见按钮间平滑跳焦点，OK 键确认）。
    /// </summary>
    [RequireComponent(typeof(Canvas))]
    [DefaultExecutionOrder(-320)]
    public sealed class HvrWorldCanvasPointerBridge : MonoBehaviour
    {
        private static readonly List<HvrWorldCanvasPointerBridge> s_ActiveBridges = new List<HvrWorldCanvasPointerBridge>(12);
        private static int s_LastEvaluatedFrame = -1;

        private struct CachedGraphicEntry
        {
            public Graphic Graphic;
            public RectTransform Rect;
            public GameObject Handler;
        }

        [SerializeField]
        private float _maxUiInteractDistance = 12f;

        private Canvas _canvas;
        private RectTransform _canvasRect;
        private CanvasGroup _canvasGroup;
        private readonly List<Graphic> _canvasGraphics = new List<Graphic>(48);
        private readonly List<CachedGraphicEntry> _cachedEntries = new List<CachedGraphicEntry>(48);
        private bool _graphicsCacheDirty = true;
        private int _lastCacheBuildFrame = -999;

        private static IHvrInputService s_InputService;
        private static HvrPointerRaycaster s_PhysicsRaycaster;
        private static HvrLaserPointerView s_LaserView;
        private static EventSystem s_EventSystem;
        private static PointerEventData s_PointerEventData;
        private static PointerEventData s_SecondaryPointerEventData;

        // Primary pointer state
        private static GameObject s_CurrentHoveredGo;
        private static GameObject s_CurrentPressedGo;
        private static GameObject s_CurrentDraggedGo;
        private static HvrWorldCanvasPointerBridge s_CurrentOwnerBridge;
        private static HvrSpatialButton s_HoveredSpatialBtn;
        private static Vector3 s_PressStartWorldPos;
        private static bool s_DragStarted;

        // Secondary 6DoF pointer state (for dual-laser virtual keyboard typing)
        private static GameObject s_SecHoveredGo;
        private static GameObject s_SecPressedGo;
        private static HvrWorldCanvasPointerBridge s_SecOwnerBridge;

        // Bluetooth remote Focus Ring state
        private static HvrSpatialButton s_FocusedRemoteButton;
        private static readonly List<HvrSpatialButton> s_RemoteButtonCache = new List<HvrSpatialButton>(64);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            s_ActiveBridges.Clear();
            s_LastEvaluatedFrame = -1;
            s_InputService = null;
            s_PhysicsRaycaster = null;
            s_LaserView = null;
            s_EventSystem = null;
            s_PointerEventData = null;
            s_SecondaryPointerEventData = null;
            s_CurrentHoveredGo = null;
            s_CurrentPressedGo = null;
            s_CurrentDraggedGo = null;
            s_CurrentOwnerBridge = null;
            s_HoveredSpatialBtn = null;
            s_DragStarted = false;
            s_SecHoveredGo = null;
            s_SecPressedGo = null;
            s_SecOwnerBridge = null;
            s_FocusedRemoteButton = null;
        }

        private void Awake()
        {
            _canvas = GetComponent<Canvas>();
            _canvasRect = _canvas.GetComponent<RectTransform>();
            _canvasGroup = GetComponent<CanvasGroup>();
        }

        private void OnEnable()
        {
            _graphicsCacheDirty = true;
            if (!s_ActiveBridges.Contains(this))
            {
                s_ActiveBridges.Add(this);
            }
        }

        private void OnTransformChildrenChanged()
        {
            _graphicsCacheDirty = true;
        }

        public void InvalidateGraphicCache()
        {
            _graphicsCacheDirty = true;
        }

        private void OnDisable()
        {
            s_ActiveBridges.Remove(this);
            if (s_CurrentOwnerBridge == this)
            {
                ClearUiSelection();
            }
            if (s_SecOwnerBridge == this)
            {
                ClearSecondarySelection();
            }

            if (s_ActiveBridges.Count == 0 && s_PhysicsRaycaster != null)
            {
                s_PhysicsRaycaster.IsExternalUiHovered = false;
                s_PhysicsRaycaster.ExternalUiOverrideDistance = -1f;
            }
        }

        private void Update()
        {
            if (s_LastEvaluatedFrame == Time.frameCount)
            {
                return;
            }
            s_LastEvaluatedFrame = Time.frameCount;

            EvaluateAllBridgesThisFrame();
        }

        private static bool IsServiceDead(object svc)
        {
            return svc == null || (svc is UnityEngine.Object uo && uo == null);
        }

        private static void EvaluateAllBridgesThisFrame()
        {
            if (IsServiceDead(s_InputService))
            {
                s_InputService = null;
                if (!HvrServiceRegistry.TryResolve(out s_InputService))
                {
                    return;
                }
            }

            if (s_PhysicsRaycaster == null) HvrServiceRegistry.TryResolve(out s_PhysicsRaycaster);
            if (s_LaserView == null) HvrServiceRegistry.TryResolve(out s_LaserView);

            EnsureEventSystemAvailable();

            // 1. Evaluate Primary Pointer
            HvrPointerState pointer = s_InputService.PrimaryPointer;
            if (!pointer.IsConnected)
            {
                ClearUiSelection();
                UpdatePhysicsRaycasterOverride(false, -1f);
            }
            else
            {
                EvaluatePrimaryPointer(pointer);
            }

            // 2. Evaluate Secondary 6DoF Pointer (enables dual-beam virtual keyboard typing & UI taps)
            HvrPointerState sec = s_InputService.SecondaryPointer;
            if (sec.IsConnected && sec.Role != HvrHandRole.HeadGaze && !sec.IsSpatialMouse)
            {
                EvaluateSecondaryPointer(sec);
            }
            else
            {
                ClearSecondarySelection();
                if (s_LaserView != null)
                {
                    s_LaserView.SecondaryUiHovered = false;
                    s_LaserView.SecondaryUiHitDistance = -1f;
                }
            }

            // 3. Evaluate Bluetooth Remote D-pad Focus Ring navigation across active UI
            EvaluateRemoteFocusNavigation(s_InputService.RemoteActionsDown);
        }

        private static void EvaluatePrimaryPointer(HvrPointerState pointer)
        {
            if (TryFindBestBridgeHit(pointer.WorldRay, out HvrWorldCanvasPointerBridge bestBridge, out GameObject bestTarget, out float bestDistance, out Vector3 bestWorldPoint))
            {
                UpdatePhysicsRaycasterOverride(true, bestDistance);
                DispatchPrimaryPointerEvents(bestBridge, bestTarget, bestWorldPoint, bestDistance, pointer);
            }
            else
            {
                // Continue active drag smoothly even if ray drifts outside the rect (e.g., dragging Window Bar or slider)
                if (s_CurrentDraggedGo != null && pointer.SelectHeld && s_CurrentOwnerBridge != null)
                {
                    Plane dragPlane = new Plane(s_CurrentOwnerBridge._canvasRect.forward, s_CurrentOwnerBridge._canvasRect.position);
                    if (dragPlane.Raycast(pointer.WorldRay, out float enterDist) && enterDist > 0.05f && enterDist < 15f)
                    {
                        Vector3 pt = pointer.WorldRay.GetPoint(enterDist);
                        s_PointerEventData.pointerCurrentRaycast = new RaycastResult
                        {
                            gameObject = s_CurrentDraggedGo,
                            distance = enterDist,
                            worldPosition = pt,
                            worldNormal = -s_CurrentOwnerBridge._canvasRect.forward
                        };
                        ExecuteEvents.ExecuteHierarchy(s_CurrentDraggedGo, s_PointerEventData, ExecuteEvents.dragHandler);
                        UpdatePhysicsRaycasterOverride(true, enterDist);
                        return;
                    }
                }

                UpdatePhysicsRaycasterOverride(false, -1f);
                if (pointer.SelectUp)
                {
                    EndPrimaryPressAndDrag();
                }
                ClearHoverOnly();
            }
        }

        private static void EvaluateSecondaryPointer(HvrPointerState sec)
        {
            if (TryFindBestBridgeHit(sec.WorldRay, out HvrWorldCanvasPointerBridge bestBridge, out GameObject bestTarget, out float bestDistance, out Vector3 bestWorldPoint))
            {
                if (s_LaserView != null)
                {
                    s_LaserView.SecondaryUiHovered = true;
                    s_LaserView.SecondaryUiHitDistance = bestDistance;
                }

                if (s_SecondaryPointerEventData == null)
                {
                    s_SecondaryPointerEventData = new PointerEventData(s_EventSystem);
                }

                s_SecondaryPointerEventData.Reset();
                s_SecondaryPointerEventData.button = PointerEventData.InputButton.Left;
                s_SecondaryPointerEventData.pointerCurrentRaycast = new RaycastResult
                {
                    gameObject = bestTarget,
                    distance = bestDistance,
                    worldPosition = bestWorldPoint,
                    worldNormal = -bestBridge._canvasRect.forward
                };

                if (s_SecHoveredGo != bestTarget)
                {
                    if (s_SecHoveredGo != null && s_SecHoveredGo != s_CurrentHoveredGo)
                    {
                        ExecuteEvents.ExecuteHierarchy(s_SecHoveredGo, s_SecondaryPointerEventData, ExecuteEvents.pointerExitHandler);
                    }
                    s_SecHoveredGo = bestTarget;
                    s_SecOwnerBridge = bestBridge;
                    if (s_SecHoveredGo != null && s_SecHoveredGo != s_CurrentHoveredGo)
                    {
                        ExecuteEvents.ExecuteHierarchy(s_SecHoveredGo, s_SecondaryPointerEventData, ExecuteEvents.pointerEnterHandler);
                    }
                }

                if (sec.SelectDown && s_SecHoveredGo != null)
                {
                    s_SecondaryPointerEventData.pointerPressRaycast = s_SecondaryPointerEventData.pointerCurrentRaycast;
                    GameObject pressed = ExecuteEvents.ExecuteHierarchy(s_SecHoveredGo, s_SecondaryPointerEventData, ExecuteEvents.pointerDownHandler);
                    if (pressed == null) pressed = ExecuteEvents.GetEventHandler<IPointerClickHandler>(s_SecHoveredGo);
                    s_SecPressedGo = pressed;
                    if (s_SecPressedGo != null) s_InputService.SendHapticImpulse(sec.Role, 0.36f, 0.025f);
                }

                if (sec.SelectUp && s_SecPressedGo != null)
                {
                    ExecuteEvents.ExecuteHierarchy(s_SecPressedGo, s_SecondaryPointerEventData, ExecuteEvents.pointerUpHandler);
                    GameObject clickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(s_SecHoveredGo);
                    if (s_SecPressedGo == clickHandler && clickHandler != null)
                    {
                        ExecuteEvents.Execute(clickHandler, s_SecondaryPointerEventData, ExecuteEvents.pointerClickHandler);
                    }
                    s_SecPressedGo = null;
                }
            }
            else
            {
                if (s_LaserView != null)
                {
                    s_LaserView.SecondaryUiHovered = false;
                    s_LaserView.SecondaryUiHitDistance = -1f;
                }
                ClearSecondarySelection();
            }
        }

        private static bool TryFindBestBridgeHit(
            Ray ray,
            out HvrWorldCanvasPointerBridge bestBridge,
            out GameObject bestTarget,
            out float bestDistance,
            out Vector3 bestWorldPoint)
        {
            bestBridge = null;
            bestTarget = null;
            bestDistance = float.MaxValue;
            bestWorldPoint = Vector3.zero;
            int bestSortOrder = int.MinValue;

            for (int i = 0; i < s_ActiveBridges.Count; i++)
            {
                var bridge = s_ActiveBridges[i];
                if (bridge == null || !bridge.isActiveAndEnabled || bridge._canvas == null)
                {
                    continue;
                }

                // Respect CanvasGroup.blocksRaycasts when panels are fading out (cached ref avoids per-frame GetComponent)
                var cg = bridge._canvasGroup != null ? bridge._canvasGroup : (bridge._canvasGroup = bridge.GetComponent<CanvasGroup>());
                if (cg != null && (!cg.blocksRaycasts || cg.alpha <= 0.02f))
                {
                    continue;
                }

                if (bridge.TryRaycastCanvas(ray, out GameObject hitGo, out float hitDist, out Vector3 worldPt))
                {
                    int sort = bridge._canvas.sortingOrder;
                    bool closer = hitDist < bestDistance - 0.015f;
                    bool samePlaneHigherOrder = Mathf.Abs(hitDist - bestDistance) <= 0.015f && sort > bestSortOrder;
                    if (closer || samePlaneHigherOrder)
                    {
                        bestDistance = hitDist;
                        bestSortOrder = sort;
                        bestTarget = hitGo;
                        bestBridge = bridge;
                        bestWorldPoint = worldPt;
                    }
                }
            }

            return bestTarget != null;
        }

        private bool TryRaycastCanvas(Ray worldRay, out GameObject topInteractiveObject, out float distance, out Vector3 hitWorldPoint)
        {
            topInteractiveObject = null;
            distance = float.MaxValue;
            hitWorldPoint = Vector3.zero;

            if (_canvas.renderMode != RenderMode.WorldSpace || _canvasRect == null)
            {
                return false;
            }

            Plane canvasPlane = new Plane(_canvasRect.forward, _canvasRect.position);
            if (!canvasPlane.Raycast(worldRay, out float enterDist) || enterDist <= 0.02f || enterDist > _maxUiInteractDistance)
            {
                return false;
            }

            hitWorldPoint = worldRay.GetPoint(enterDist);
            Vector3 localOnCanvas = _canvasRect.InverseTransformPoint(hitWorldPoint);
            if (!_canvasRect.rect.Contains(new Vector2(localOnCanvas.x, localOnCanvas.y)))
            {
                return false;
            }

            if (_graphicsCacheDirty || (Time.frameCount - _lastCacheBuildFrame) >= 30)
            {
                RebuildGraphicCache();
            }

            int bestDepth = -1;
            GameObject bestCandidate = null;

            for (int i = 0; i < _cachedEntries.Count; i++)
            {
                CachedGraphicEntry entry = _cachedEntries[i];
                Graphic g = entry.Graphic;
                if (g == null)
                {
                    _graphicsCacheDirty = true;
                    continue;
                }
                if (!g.isActiveAndEnabled || !g.raycastTarget || g.canvasRenderer.cull || g.depth < bestDepth)
                {
                    continue;
                }

                RectTransform rt = entry.Rect;
                Vector3 localPt = rt.InverseTransformPoint(hitWorldPoint);
                if (!rt.rect.Contains(new Vector2(localPt.x, localPt.y)))
                {
                    continue;
                }

                bestDepth = g.depth;
                bestCandidate = entry.Handler != null ? entry.Handler : g.gameObject;
            }

            topInteractiveObject = bestCandidate != null ? bestCandidate : gameObject;
            distance = enterDist;
            return true;
        }

        private void RebuildGraphicCache()
        {
            _graphicsCacheDirty = false;
            _lastCacheBuildFrame = Time.frameCount;
            if (_canvasGroup == null) _canvasGroup = GetComponent<CanvasGroup>();

            _canvasGraphics.Clear();
            // Include inactive children (e.g. switched settings tabs / disclosure sections) so tab flips respond on frame 0!
            GetComponentsInChildren(true, _canvasGraphics);
            _cachedEntries.Clear();

            for (int i = 0; i < _canvasGraphics.Count; i++)
            {
                Graphic g = _canvasGraphics[i];
                if (g == null || !g.raycastTarget) continue;

                GameObject handler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(g.gameObject);
                if (handler == null) handler = ExecuteEvents.GetEventHandler<IDragHandler>(g.gameObject);
                if (handler == null) handler = ExecuteEvents.GetEventHandler<IScrollHandler>(g.gameObject);
                if (handler == null) handler = ExecuteEvents.GetEventHandler<IPointerEnterHandler>(g.gameObject);

                _cachedEntries.Add(new CachedGraphicEntry
                {
                    Graphic = g,
                    Rect = g.rectTransform,
                    Handler = handler
                });
            }
        }

        private static void DispatchPrimaryPointerEvents(
            HvrWorldCanvasPointerBridge ownerBridge,
            GameObject target,
            Vector3 worldPoint,
            float distance,
            HvrPointerState pointer)
        {
            if (s_PointerEventData == null)
            {
                s_PointerEventData = new PointerEventData(s_EventSystem);
            }

            s_PointerEventData.Reset();
            s_PointerEventData.button = PointerEventData.InputButton.Left;
            s_PointerEventData.pointerCurrentRaycast = new RaycastResult
            {
                gameObject = target,
                distance = distance,
                worldPosition = worldPoint,
                worldNormal = -ownerBridge._canvasRect.forward
            };

            if (s_CurrentHoveredGo != target)
            {
                if (s_CurrentHoveredGo != null)
                {
                    ExecuteEvents.ExecuteHierarchy(s_CurrentHoveredGo, s_PointerEventData, ExecuteEvents.pointerExitHandler);
                }

                s_CurrentHoveredGo = target;
                s_CurrentOwnerBridge = ownerBridge;
                s_HoveredSpatialBtn = target != null ? target.GetComponentInParent<HvrSpatialButton>() : null;

                if (s_CurrentHoveredGo != null)
                {
                    ExecuteEvents.ExecuteHierarchy(s_CurrentHoveredGo, s_PointerEventData, ExecuteEvents.pointerEnterHandler);
                    if (ExecuteEvents.GetEventHandler<IPointerClickHandler>(s_CurrentHoveredGo) != null)
                    {
                        s_InputService.SendHapticImpulse(pointer.Role, 0.12f, 0.018f);
                    }
                }
            }

            // Live visionOS pointer specular sheen tracking
            if (s_HoveredSpatialBtn != null)
            {
                s_HoveredSpatialBtn.UpdateSpecularPointer(worldPoint);
            }

            // Mouse wheel or controller thumbstick Y scroll forwarding to UI scroll views & sliders
            float wheel = pointer.ScrollDelta;
            if (Mathf.Abs(wheel) < 0.01f && Mathf.Abs(pointer.PrimaryAxis2D.y) > 0.35f)
            {
                wheel = pointer.PrimaryAxis2D.y * Time.unscaledDeltaTime * 5.0f;
            }
            if (Mathf.Abs(wheel) > 0.005f && s_CurrentHoveredGo != null)
            {
                s_PointerEventData.scrollDelta = new Vector2(0f, wheel);
                ExecuteEvents.ExecuteHierarchy(s_CurrentHoveredGo, s_PointerEventData, ExecuteEvents.scrollHandler);
            }

            if (pointer.SelectDown && s_CurrentHoveredGo != null)
            {
                ClearRemoteFocus();
                s_PointerEventData.pointerPressRaycast = s_PointerEventData.pointerCurrentRaycast;
                s_PressStartWorldPos = worldPoint;
                s_DragStarted = false;

                GameObject pressed = ExecuteEvents.ExecuteHierarchy(s_CurrentHoveredGo, s_PointerEventData, ExecuteEvents.pointerDownHandler);
                if (pressed == null) pressed = ExecuteEvents.GetEventHandler<IPointerClickHandler>(s_CurrentHoveredGo);
                s_CurrentPressedGo = pressed;

                s_CurrentDraggedGo = ExecuteEvents.GetEventHandler<IDragHandler>(s_CurrentHoveredGo);
                if (s_CurrentPressedGo != null || s_CurrentDraggedGo != null)
                {
                    s_InputService.SendHapticImpulse(pointer.Role, 0.38f, 0.03f);
                }
            }

            if (pointer.SelectHeld && s_CurrentDraggedGo != null)
            {
                // 按钮嵌套在滚动容器（HvrGlassScrollView）内部时，需要明确拖移（2.8cm / ~1°）才切入滚动，避免手抖或鼠标微动吞掉按钮点击；
                // 滑块与窗口抓手本身即 IDragHandler，保持 4mm 灵敏起拖。
                bool isButtonInsideScrollContainer = s_CurrentPressedGo != null && s_CurrentPressedGo != s_CurrentDraggedGo;
                float dragThresholdMeters = isButtonInsideScrollContainer ? 0.028f : 0.004f;
                if (!s_DragStarted && Vector3.Distance(worldPoint, s_PressStartWorldPos) > dragThresholdMeters)
                {
                    s_DragStarted = true;
                    ExecuteEvents.ExecuteHierarchy(s_CurrentDraggedGo, s_PointerEventData, ExecuteEvents.beginDragHandler);
                }
                if (s_DragStarted)
                {
                    ExecuteEvents.ExecuteHierarchy(s_CurrentDraggedGo, s_PointerEventData, ExecuteEvents.dragHandler);
                }
            }

            if (pointer.SelectUp)
            {
                EndPrimaryPressAndDrag();
            }
        }

        private static void EndPrimaryPressAndDrag()
        {
            if (s_CurrentDraggedGo != null && s_DragStarted && s_PointerEventData != null)
            {
                ExecuteEvents.ExecuteHierarchy(s_CurrentDraggedGo, s_PointerEventData, ExecuteEvents.endDragHandler);
            }

            if (s_CurrentPressedGo != null && s_PointerEventData != null)
            {
                ExecuteEvents.ExecuteHierarchy(s_CurrentPressedGo, s_PointerEventData, ExecuteEvents.pointerUpHandler);
                if (!s_DragStarted && s_CurrentHoveredGo != null)
                {
                    GameObject clickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(s_CurrentHoveredGo);
                    if (s_CurrentPressedGo == clickHandler && clickHandler != null)
                    {
                        ExecuteEvents.Execute(clickHandler, s_PointerEventData, ExecuteEvents.pointerClickHandler);
                    }
                }
            }

            s_CurrentPressedGo = null;
            s_CurrentDraggedGo = null;
            s_DragStarted = false;
        }

        private static void EvaluateRemoteFocusNavigation(HvrRemoteActionFlags acts)
        {
            if (acts == HvrRemoteActionFlags.None || s_ActiveBridges.Count == 0) return;

            bool navLeft = (acts & HvrRemoteActionFlags.Left) != 0;
            bool navRight = (acts & HvrRemoteActionFlags.Right) != 0;
            bool navUp = (acts & HvrRemoteActionFlags.Up) != 0;
            bool navDown = (acts & HvrRemoteActionFlags.Down) != 0;
            bool ok = (acts & HvrRemoteActionFlags.Ok) != 0;

            if (!navLeft && !navRight && !navUp && !navDown && !ok) return;

            if (ok && s_FocusedRemoteButton != null && s_FocusedRemoteButton.isActiveAndEnabled)
            {
                s_FocusedRemoteButton.TriggerFocusClick();
                return;
            }

            if (!navLeft && !navRight && !navUp && !navDown) return;

            s_RemoteButtonCache.Clear();
            for (int i = 0; i < s_ActiveBridges.Count; i++)
            {
                var br = s_ActiveBridges[i];
                if (br == null || !br.isActiveAndEnabled) continue;
                var cg = br.GetComponent<CanvasGroup>();
                if (cg != null && (!cg.blocksRaycasts || cg.alpha < 0.2f)) continue;
                var btns = br.GetComponentsInChildren<HvrSpatialButton>(false);
                for (int b = 0; b < btns.Length; b++)
                {
                    if (btns[b] != null && btns[b].isActiveAndEnabled) s_RemoteButtonCache.Add(btns[b]);
                }
            }

            if (s_RemoteButtonCache.Count == 0) return;

            if (s_FocusedRemoteButton == null || !s_RemoteButtonCache.Contains(s_FocusedRemoteButton))
            {
                SetRemoteFocus(s_RemoteButtonCache[0]);
                return;
            }

            // Spatial directional nearest-neighbor focus jump (Apple TV / Steam Deck style)
            Transform curTr = s_FocusedRemoteButton.transform;
            Vector3 curPos = curTr.position;
            Vector3 desiredDir = navRight ? curTr.right : (navLeft ? -curTr.right : (navUp ? curTr.up : -curTr.up));

            HvrSpatialButton best = null;
            float bestScore = float.MaxValue;
            for (int i = 0; i < s_RemoteButtonCache.Count; i++)
            {
                HvrSpatialButton cand = s_RemoteButtonCache[i];
                if (cand == s_FocusedRemoteButton) continue;
                Vector3 delta = cand.transform.position - curPos;
                float along = Vector3.Dot(delta, desiredDir);
                if (along <= 0.01f) continue;
                float perp = (delta - desiredDir * along).magnitude;
                float score = along + perp * 2.4f;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = cand;
                }
            }

            if (best != null)
            {
                SetRemoteFocus(best);
            }
        }

        private static void SetRemoteFocus(HvrSpatialButton next)
        {
            if (s_FocusedRemoteButton != null) s_FocusedRemoteButton.SetFocused(false);
            s_FocusedRemoteButton = next;
            if (s_FocusedRemoteButton != null) s_FocusedRemoteButton.SetFocused(true);
        }

        public static void ClearRemoteFocus()
        {
            if (s_FocusedRemoteButton != null)
            {
                s_FocusedRemoteButton.SetFocused(false);
                s_FocusedRemoteButton = null;
            }
        }

        private static void UpdatePhysicsRaycasterOverride(bool hovered, float dist)
        {
            if (s_PhysicsRaycaster != null)
            {
                s_PhysicsRaycaster.IsExternalUiHovered = hovered;
                s_PhysicsRaycaster.ExternalUiOverrideDistance = dist;
            }
        }

        private static void ClearHoverOnly()
        {
            if (s_CurrentHoveredGo != null && s_PointerEventData != null)
            {
                ExecuteEvents.ExecuteHierarchy(s_CurrentHoveredGo, s_PointerEventData, ExecuteEvents.pointerExitHandler);
            }
            s_CurrentHoveredGo = null;
            s_CurrentOwnerBridge = null;
            s_HoveredSpatialBtn = null;
        }

        private static void ClearUiSelection()
        {
            EndPrimaryPressAndDrag();
            ClearHoverOnly();
        }

        private static void ClearSecondarySelection()
        {
            if (s_SecPressedGo != null && s_SecondaryPointerEventData != null)
            {
                ExecuteEvents.ExecuteHierarchy(s_SecPressedGo, s_SecondaryPointerEventData, ExecuteEvents.pointerUpHandler);
            }
            if (s_SecHoveredGo != null && s_SecHoveredGo != s_CurrentHoveredGo && s_SecondaryPointerEventData != null)
            {
                ExecuteEvents.ExecuteHierarchy(s_SecHoveredGo, s_SecondaryPointerEventData, ExecuteEvents.pointerExitHandler);
            }
            s_SecPressedGo = null;
            s_SecHoveredGo = null;
            s_SecOwnerBridge = null;
        }

        private static void EnsureEventSystemAvailable()
        {
            if (s_EventSystem != null) return;
            s_EventSystem = EventSystem.current;
            if (s_EventSystem == null)
            {
                var esGo = new GameObject("HvrEventSystem");
                s_EventSystem = esGo.AddComponent<EventSystem>();
            }
        }
    }
}
