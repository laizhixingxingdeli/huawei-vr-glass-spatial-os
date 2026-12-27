using System;
using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// 零卡顿多模态「所见即所问」画面采样器（vr-home 内置浏览器/电脑巨幕 与 vr-player 2D/3D/VR180 影院共享）：
    /// - 按需将当前网页/桌面/电影纹理 GPU 下采样至 <= 1152px 宽；
    /// - 自动校正 Windows WGC/DXGI 顶行优先纹理垂直翻转（flipVertical=true）；
    /// - 自动裁剪 SBS 左右 3D / TB 上下 3D 视频的单眼画面，避免双目挤压图干扰视觉大模型 OCR 与翻译。
    /// </summary>
    public static class HvrVisualFrameCapture
    {
        public static Rect ComputeSingleEyeCropRect(int stereoMode, bool swapEyes = false)
        {
            // stereoMode: 0 = Mono, 1 = SideBySide (SBS), 2 = TopBottom (TB)
            if (stereoMode == 1)
            {
                return swapEyes ? new Rect(0.5f, 0f, 0.5f, 1f) : new Rect(0f, 0f, 0.5f, 1f);
            }
            if (stereoMode == 2)
            {
                return swapEyes ? new Rect(0f, 0f, 1f, 0.5f) : new Rect(0f, 0.5f, 1f, 0.5f);
            }
            return new Rect(0f, 0f, 1f, 1f);
        }

        public static string CaptureTextureToJpegBase64(
            Texture source,
            int maxWidth = 1152,
            bool flipVertical = false,
            Rect uvCrop = default,
            int jpegQuality = 80)
        {
            if (source == null || source.width <= 1 || source.height <= 1)
            {
                return string.Empty;
            }

            if (uvCrop.width <= 0.01f || uvCrop.height <= 0.01f)
            {
                uvCrop = new Rect(0f, 0f, 1f, 1f);
            }

            float srcCropW = Mathf.Max(16f, source.width * uvCrop.width);
            float srcCropH = Mathf.Max(16f, source.height * uvCrop.height);
            float aspect = srcCropW / srcCropH;

            int outW = Mathf.Clamp(Mathf.RoundToInt(Mathf.Min(maxWidth, srcCropW)), 64, 1920);
            int outH = Mathf.Clamp(Mathf.RoundToInt(outW / Mathf.Max(0.25f, aspect)), 64, 1440);

            RenderTexture tempRt = RenderTexture.GetTemporary(
                outW,
                outH,
                0,
                RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.sRGB);

            RenderTexture prevActive = RenderTexture.active;
            Texture2D readbackTex = null;

            try
            {
                Vector2 scale = flipVertical
                    ? new Vector2(uvCrop.width, -uvCrop.height)
                    : new Vector2(uvCrop.width, uvCrop.height);
                Vector2 offset = flipVertical
                    ? new Vector2(uvCrop.x, uvCrop.y + uvCrop.height)
                    : new Vector2(uvCrop.x, uvCrop.y);

                Graphics.Blit(source, tempRt, scale, offset);

                RenderTexture.active = tempRt;
                readbackTex = new Texture2D(outW, outH, TextureFormat.RGB24, false, false);
                readbackTex.ReadPixels(new Rect(0f, 0f, outW, outH), 0, 0, false);
                readbackTex.Apply(false, false);

                byte[] jpgBytes = readbackTex.EncodeToJPG(Mathf.Clamp(jpegQuality, 40, 95));
                if (jpgBytes == null || jpgBytes.Length == 0)
                {
                    return string.Empty;
                }
                return Convert.ToBase64String(jpgBytes);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HvrVisualFrameCapture] 采集当前画面帧失败：{ex.Message}");
                return string.Empty;
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(tempRt);
                if (readbackTex != null)
                {
                    if (Application.isPlaying)
                    {
                        UnityEngine.Object.Destroy(readbackTex);
                    }
                    else
                    {
                        UnityEngine.Object.DestroyImmediate(readbackTex);
                    }
                }
            }
        }
    }
}
