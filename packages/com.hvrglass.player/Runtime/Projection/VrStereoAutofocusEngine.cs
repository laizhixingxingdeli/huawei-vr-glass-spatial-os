using System;
using HvrGlass.Player.Playback;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrGlass.Player.Projection
{
    /// <summary>
    /// HereSphere 级 2D 实时视线中心防斗鸡眼 & 双目垂直微对齐引擎 (V2)：
    /// - 以 ~8Hz 将当前视线中心 ±24°×±5° 的左右眼亮度写入 192×16 轻量纹理（R=左眼，G=右眼，B=lat方向校验）；
    /// - 通过 AsyncGPUReadback 零卡顿异步回读（90Hz 零掉帧）；
    /// - 沿水平 [-4° .. +15°]（覆盖 20cm 超近景特写！）与垂直 [-1.25° .. +1.25°] 执行 2D 归一化互相关 (NCC)
    ///   并做亚像素抛物线拟合，同时消除近景斗鸡眼重影与双目相机轻微高低错位重影。
    /// </summary>
    public sealed class VrStereoAutofocusEngine : MonoBehaviour
    {
        private const string StripShaderPath = "Shaders/HvrStereoDisparityStrip";
        public const int StripWidth = 192;
        public const int StripHeight = 16; // R=左眼亮度，G=右眼亮度，B=i.uv.y
        public const float HalfLonSpanDeg = 24f;
        public const float HalfLatSpanDeg = 5f;
        public const float DegPerPixel = (HalfLonSpanDeg * 2f) / StripWidth;      // 0.25 deg/px
        public const float VertDegPerPixel = (HalfLatSpanDeg * 2f) / StripHeight; // 0.625 deg/px
        private const float SampleIntervalSeconds = 0.12f;

        private static readonly int PropProjectionMode = Shader.PropertyToID("_ProjectionMode");
        private static readonly int PropStereoMode = Shader.PropertyToID("_StereoMode");
        private static readonly int PropSwapEyes = Shader.PropertyToID("_SwapEyes");
        private static readonly int PropFisheyeFovRad = Shader.PropertyToID("_FisheyeFovRad");
        private static readonly int PropDomeZoom = Shader.PropertyToID("_DomeZoom");
        private static readonly int PropGazeCenter = Shader.PropertyToID("_GazeCenter");

        private VrVideoProjectionRig _projectionRig;
        private IVrVideoBackend _backend;

        private Material _stripMaterial;
        private RenderTexture _stripRt;
        private bool _readbackInFlight;
        private float _sampleTimer;

        private bool _autofocusEnabled = true;
        private float _autofocusStrength = 0.88f;
        private float _verticalAlignStrength = 0.80f;

        private float _targetAutoConvergenceDeg;
        private float _currentAutoConvergenceDeg;
        private float _convergenceVelocity;

        private float _targetAutoVerticalDeg;
        private float _currentAutoVerticalDeg;
        private float _verticalVelocity;

        private float _lastConfidence;

        public bool AutofocusEnabled => _autofocusEnabled;
        public float CurrentAutoConvergenceDeg => _currentAutoConvergenceDeg;
        public float CurrentAutoVerticalDeg => _currentAutoVerticalDeg;
        public float LastConfidence => _lastConfidence;

        public void Initialize(VrVideoProjectionRig projectionRig, IVrVideoBackend backend)
        {
            _projectionRig = projectionRig;
            _backend = backend;

            Shader shader = Resources.Load<Shader>(StripShaderPath);
            if (shader == null)
            {
                shader = Shader.Find("HvrApps/VrPlayer/StereoDisparityStrip");
            }

            if (shader != null)
            {
                _stripMaterial = new Material(shader) { name = "HvrStereoAutofocusMat" };
            }

            _stripRt = new RenderTexture(StripWidth, StripHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            {
                name = "HvrAutofocusStripRT",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false
            };
            _stripRt.Create();
        }

        public void RebindBackend(IVrVideoBackend backend)
        {
            _backend = backend;
            _targetAutoConvergenceDeg = 0f;
            _currentAutoConvergenceDeg = 0f;
            _targetAutoVerticalDeg = 0f;
            _currentAutoVerticalDeg = 0f;
            _lastConfidence = 0f;
        }

        public void SetEnabled(bool enabled)
        {
            _autofocusEnabled = enabled;
            if (!enabled)
            {
                _targetAutoConvergenceDeg = 0f;
                _targetAutoVerticalDeg = 0f;
                _lastConfidence = 0f;
            }
        }

        public void ResetOffset()
        {
            _targetAutoConvergenceDeg = 0f;
            _currentAutoConvergenceDeg = 0f;
            _convergenceVelocity = 0f;
            _targetAutoVerticalDeg = 0f;
            _currentAutoVerticalDeg = 0f;
            _verticalVelocity = 0f;
            _lastConfidence = 0f;
            _projectionRig?.SetAutoStereoAlignmentDeg(0f, 0f);
        }

        private void Update()
        {
            if (_projectionRig == null)
            {
                return;
            }

            bool canMeasure = _autofocusEnabled
                              && _stripMaterial != null
                              && _stripRt != null
                              && _projectionRig.StereoMode != VrStereoMode.Mono
                              && _projectionRig.StereoEyeOverride == VrStereoEyeOverride.AutoXrStereo
                              && _projectionRig.ProjectionMode != VrProjectionMode.Eac360
                              && _projectionRig.ActiveTexture != null;

            if (!canMeasure)
            {
                _targetAutoConvergenceDeg = 0f;
                _targetAutoVerticalDeg = 0f;
            }
            else
            {
                _sampleTimer += Time.unscaledDeltaTime;
                if (_sampleTimer >= SampleIntervalSeconds && !_readbackInFlight)
                {
                    _sampleTimer = 0f;
                    DispatchDisparityReadback();
                }
            }

            float dt = Time.unscaledDeltaTime;
            _currentAutoConvergenceDeg = Mathf.SmoothDamp(
                _currentAutoConvergenceDeg,
                _targetAutoConvergenceDeg,
                ref _convergenceVelocity,
                _autofocusEnabled ? 0.28f : 0.20f,
                22f,
                dt);

            _currentAutoVerticalDeg = Mathf.SmoothDamp(
                _currentAutoVerticalDeg,
                _targetAutoVerticalDeg,
                ref _verticalVelocity,
                _autofocusEnabled ? 0.55f : 0.25f,
                6f,
                dt);

            if (Mathf.Abs(_currentAutoConvergenceDeg) < 0.01f && Mathf.Abs(_targetAutoConvergenceDeg) < 0.01f)
            {
                _currentAutoConvergenceDeg = 0f;
            }
            if (Mathf.Abs(_currentAutoVerticalDeg) < 0.005f && Mathf.Abs(_targetAutoVerticalDeg) < 0.005f)
            {
                _currentAutoVerticalDeg = 0f;
            }

            _projectionRig.SetAutoStereoAlignmentDeg(_currentAutoConvergenceDeg, _currentAutoVerticalDeg);
        }

        private void DispatchDisparityReadback()
        {
            Texture srcTex = _projectionRig.ActiveTexture;
            if (srcTex == null)
            {
                return;
            }

            Vector3 gazeLocalDir = _projectionRig.GetGazeDirectionInDomeLocalSpace();
            float gazeLon = Mathf.Atan2(gazeLocalDir.x, gazeLocalDir.z);
            float gazeLat = Mathf.Asin(Mathf.Clamp(gazeLocalDir.y, -0.95f, 0.95f));

            // 180° 模式下超出正面 ±75° 时不采样背面黑区
            if ((_projectionRig.ProjectionMode == VrProjectionMode.Hemisphere180 ||
                 _projectionRig.ProjectionMode == VrProjectionMode.Fisheye180) &&
                Mathf.Abs(gazeLon) > 75f * Mathf.Deg2Rad)
            {
                _targetAutoConvergenceDeg = 0f;
                _targetAutoVerticalDeg = 0f;
                return;
            }

            VrScreenSettings settings = _projectionRig.ScreenSettings;
            _stripMaterial.SetFloat(PropProjectionMode, (float)_projectionRig.ProjectionMode);
            _stripMaterial.SetFloat(PropStereoMode, (float)_projectionRig.StereoMode);
            _stripMaterial.SetFloat(PropSwapEyes, _projectionRig.SwapEyes ? 1f : 0f);
            _stripMaterial.SetFloat(PropFisheyeFovRad, settings.FisheyeFovDeg * Mathf.Deg2Rad);
            _stripMaterial.SetFloat(PropDomeZoom, settings.DomeZoom <= 0.01f ? 1f : settings.DomeZoom);
            _stripMaterial.SetVector(PropGazeCenter, new Vector4(
                gazeLon,
                gazeLat,
                HalfLonSpanDeg * Mathf.Deg2Rad,
                HalfLatSpanDeg * Mathf.Deg2Rad));

            RenderTexture prevActive = RenderTexture.active;
            Graphics.Blit(srcTex, _stripRt, _stripMaterial);
            RenderTexture.active = prevActive;
            _readbackInFlight = true;
            AsyncGPUReadback.Request(_stripRt, 0, TextureFormat.RGBA32, HandleReadbackCompleted);
        }

        private void HandleReadbackCompleted(AsyncGPUReadbackRequest req)
        {
            _readbackInFlight = false;
            if (req.hasError || !_autofocusEnabled || this == null)
            {
                return;
            }

            NativeArray<Color32> data = req.GetData<Color32>();
            if (data.Length < StripWidth * StripHeight)
            {
                return;
            }

            if (TryEstimateStereoAlignmentDeg(data, out float halfConvDeg, out float halfVertDeg, out float confidence))
            {
                _lastConfidence = confidence;
                // 强劲放松近景斗鸡眼视差（保留约 12% 自然立体纵深，同时允许轻微负偏移消除外斜视重影）
                _targetAutoConvergenceDeg = Mathf.Clamp(halfConvDeg * _autofocusStrength, -2.0f, 9.5f);
                // 自动微对齐左右眼镜头垂直高低误差（人眼几乎无垂直融合余量，0.3°~1° 错位即可产生明显重影）
                _targetAutoVerticalDeg = Mathf.Clamp(halfVertDeg * _verticalAlignStrength, -1.5f, 1.5f);
            }
        }

        /// <summary>
        /// 兼容旧版 3 参数接口：返回每只眼需要补偿的水平汇聚角（度）。
        /// </summary>
        public static bool TryEstimateHalfEyeConvergenceDeg(
            NativeArray<Color32> pixels,
            out float halfEyeConvergenceDeg,
            out float bestConfidence)
        {
            return TryEstimateStereoAlignmentDeg(pixels, out halfEyeConvergenceDeg, out _, out bestConfidence);
        }

        /// <summary>
        /// 在 192×16（R=左眼，G=右眼，B=lat单调性标记）亮度条上执行 2D 归一化互相关 (NCC) + 亚像素抛物线拟合：
        /// - 水平搜索范围 [-16 .. +60] px = [-4.0° .. +15.0°] 总视差（完美覆盖 20cm 超近景特写）；
        /// - 垂直搜索范围 [-2 .. +2] px = [-1.25° .. +1.25°] 垂直错位，彻底消除垂直重影。
        /// </summary>
        public static bool TryEstimateStereoAlignmentDeg(
            NativeArray<Color32> pixels,
            out float halfEyeConvergenceDeg,
            out float halfEyeVerticalDeg,
            out float bestConfidence)
        {
            halfEyeConvergenceDeg = 0f;
            halfEyeVerticalDeg = 0f;
            bestConfidence = 0f;

            if (!pixels.IsCreated || pixels.Length < StripWidth * StripHeight)
            {
                return false;
            }

            // 根据 B 通道自动检测 GPU 回读 Y 轴方向（0..255 递增 => row 递增对应 lat 增大，否则取反）
            byte bBot = pixels[StripWidth / 2].b;
            byte bTop = pixels[(StripHeight - 1) * StripWidth + StripWidth / 2].b;
            float yAxisToLatSign = (bTop < bBot) ? -1f : 1f;

            const int tplStartX = 64;
            const int tplEndX = 128;  // 64px 宽（±8° 视线中心核心区域）
            const int tplStartY = 3;
            const int tplEndY = 13;   // 10 行（±3.1° 视线中心垂直带）
            const int tplCount = (tplEndX - tplStartX) * (tplEndY - tplStartY);

            // 1. 计算左眼（R 通道）中心模板均值与方差
            float sumL = 0f;
            for (int y = tplStartY; y < tplEndY; y++)
            {
                int rowOffset = y * StripWidth;
                for (int x = tplStartX; x < tplEndX; x++)
                {
                    sumL += pixels[rowOffset + x].r * (1f / 255f);
                }
            }

            float meanL = sumL / tplCount;
            float varL = 0f;
            for (int y = tplStartY; y < tplEndY; y++)
            {
                int rowOffset = y * StripWidth;
                for (int x = tplStartX; x < tplEndX; x++)
                {
                    float dl = pixels[rowOffset + x].r * (1f / 255f) - meanL;
                    varL += dl * dl;
                }
            }

            if (varL < 0.0010f * tplCount)
            {
                return false;
            }

            // 2. 两阶段 2D 粗精搜索：覆盖水平 [-16..+60] px (-4°..+15°) & 垂直 [-2..+2] px (±1.25°)
            const int minShiftX = -16;
            const int maxShiftX = 60;
            const int maxShiftY = 2;

            float bestNcc = -1f;
            int bestShiftX = 0;
            int bestShiftY = 0;

            // Coarse pass: step 2 in X across dy in [-2..+2]
            for (int dy = -maxShiftY; dy <= maxShiftY; dy++)
            {
                for (int dx = minShiftX; dx <= maxShiftX; dx += 2)
                {
                    float ncc = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, dx, dy);
                    if (ncc > bestNcc)
                    {
                        bestNcc = ncc;
                        bestShiftX = dx;
                        bestShiftY = dy;
                    }
                }
            }

            // Fine pass: refine exact integer peak in +-2 neighborhood around coarse winner
            int refineMinX = Math.Max(minShiftX, bestShiftX - 2);
            int refineMaxX = Math.Min(maxShiftX, bestShiftX + 2);
            int refineMinY = Math.Max(-maxShiftY, bestShiftY - 1);
            int refineMaxY = Math.Min(maxShiftY, bestShiftY + 1);
            for (int dy = refineMinY; dy <= refineMaxY; dy++)
            {
                for (int dx = refineMinX; dx <= refineMaxX; dx++)
                {
                    float ncc = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, dx, dy);
                    if (ncc > bestNcc)
                    {
                        bestNcc = ncc;
                        bestShiftX = dx;
                        bestShiftY = dy;
                    }
                }
            }

            bestConfidence = bestNcc;
            if (bestNcc < 0.58f)
            {
                return false;
            }

            // 3. 亚像素抛物线拟合（消除 0.25° 阶梯跳变，使立体画面稳如磐石）
            float refinedX = bestShiftX;
            if (bestShiftX > minShiftX && bestShiftX < maxShiftX)
            {
                float nL = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, bestShiftX - 1, bestShiftY);
                float nR = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, bestShiftX + 1, bestShiftY);
                float denom = (nL - 2f * bestNcc + nR);
                if (Mathf.Abs(denom) > 1e-5f)
                {
                    refinedX += Mathf.Clamp(0.5f * (nL - nR) / denom, -0.5f, 0.5f);
                }
            }

            float refinedY = bestShiftY;
            if (bestShiftY > -maxShiftY && bestShiftY < maxShiftY)
            {
                float nD = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, bestShiftX, bestShiftY - 1);
                float nU = ComputePatchNcc(pixels, meanL, varL, tplStartX, tplEndX, tplStartY, tplEndY, tplCount, bestShiftX, bestShiftY + 1);
                float denom = (nD - 2f * bestNcc + nU);
                if (Mathf.Abs(denom) > 1e-5f)
                {
                    refinedY += Mathf.Clamp(0.5f * (nD - nU) / denom, -0.5f, 0.5f);
                }
            }

            halfEyeConvergenceDeg = (refinedX * DegPerPixel) * 0.5f;
            halfEyeVerticalDeg = (refinedY * yAxisToLatSign * VertDegPerPixel) * 0.5f;
            return true;
        }

        private static float ComputePatchNcc(
            NativeArray<Color32> pixels,
            float meanL,
            float varL,
            int x0,
            int x1,
            int y0,
            int y1,
            int count,
            int shiftX,
            int shiftY)
        {
            float sumR = 0f;
            for (int y = y0; y < y1; y++)
            {
                int rowR = (y - shiftY) * StripWidth;
                for (int x = x0; x < x1; x++)
                {
                    sumR += pixels[rowR + (x - shiftX)].g * (1f / 255f);
                }
            }
            float meanR = sumR / count;

            float cross = 0f;
            float varR = 0f;
            for (int y = y0; y < y1; y++)
            {
                int rowL = y * StripWidth;
                int rowR = (y - shiftY) * StripWidth;
                for (int x = x0; x < x1; x++)
                {
                    float dl = pixels[rowL + x].r * (1f / 255f) - meanL;
                    float dr = pixels[rowR + (x - shiftX)].g * (1f / 255f) - meanR;
                    cross += dl * dr;
                    varR += dr * dr;
                }
            }

            float denom = Mathf.Sqrt(varL * varR);
            return denom > 1e-5f ? (cross / denom) : -1f;
        }

        private void OnDestroy()
        {
            if (_stripMaterial != null) Destroy(_stripMaterial);
            if (_stripRt != null)
            {
                _stripRt.Release();
                Destroy(_stripRt);
            }
        }
    }
}
