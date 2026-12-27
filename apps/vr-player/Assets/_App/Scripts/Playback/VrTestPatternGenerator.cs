using UnityEngine;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// 内置程序化 VR 光学与立体投影校准测试图生成器：
    /// 无需准备外部视频文件，即可在头显或桌面模拟器中立即验证：
    /// - 2D 平面/曲面巨幕的畸变与曲率；
    /// - 180° 半球 / 360° 全景 / 双鱼眼的方位网格与极点对齐；
    /// - SBS 左右分屏 / TB 上下分屏的左眼（青蓝标记）与右眼（琥珀标记）立体分离效果；
    /// - 华为 VR Glass 中心 ±25° 光学甜区参考框与清晰度测试。
    /// </summary>
    public static class VrTestPatternGenerator
    {
        public static Texture2D CreatePattern(VrProjectionMode projection, VrStereoMode stereo, int width = 1024, int height = 512)
        {
            if (projection == VrProjectionMode.Flat2D && stereo == VrStereoMode.Mono)
            {
                width = 1280;
                height = 720;
            }
            else if (stereo == VrStereoMode.TopBottom)
            {
                width = 1024;
                height = 1024;
            }

            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, false)
            {
                name = $"VrCalibration_{projection}_{stereo}",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            Color32[] pixels = new Color32[width * height];

            for (int y = 0; y < height; y++)
            {
                float vFull = (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                {
                    float uFull = (x + 0.5f) / width;
                    Color c = EvaluatePixel(uFull, vFull, projection, stereo);
                    pixels[y * width + x] = (Color32)c;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private static Color EvaluatePixel(float uFull, float vFull, VrProjectionMode projection, VrStereoMode stereo)
        {
            float u = uFull;
            float v = vFull;
            bool isRightEye = false;

            if (stereo == VrStereoMode.SideBySide)
            {
                isRightEye = uFull >= 0.5f;
                u = isRightEye ? (uFull - 0.5f) * 2f : uFull * 2f;
            }
            else if (stereo == VrStereoMode.TopBottom)
            {
                // Unity 纹理 v=1 为顶部（左眼），v=0 为底部（右眼）
                isRightEye = vFull < 0.5f;
                v = isRightEye ? vFull * 2f : (vFull - 0.5f) * 2f;
            }

            // 护眼深蓝灰底色，左眼偏冷青、右眼偏暖琥珀以便一眼验证双眼分离
            Color eyeTint = stereo == VrStereoMode.Mono
                ? new Color(0.18f, 0.58f, 0.92f)
                : (isRightEye ? new Color(0.95f, 0.52f, 0.22f) : new Color(0.16f, 0.78f, 0.95f));

            Color baseBg = Color.Lerp(new Color(0.05f, 0.07f, 0.11f), new Color(0.09f, 0.12f, 0.18f), v);

            // 双鱼眼圆形有效区域高亮
            if (projection == VrProjectionMode.Fisheye180)
            {
                Vector2 centered = new Vector2(u - 0.5f, v - 0.5f) * 2f;
                float r = centered.magnitude;
                if (r > 1.0f)
                {
                    return new Color(0.02f, 0.02f, 0.03f, 1f);
                }

                bool ring = Mathf.Abs(r - 0.98f) < 0.012f ||
                            Mathf.Abs(r - 0.66f) < 0.008f ||
                            Mathf.Abs(r - 0.33f) < 0.008f;
                if (ring)
                {
                    return Color.Lerp(eyeTint, Color.white, 0.25f);
                }
            }

            // 经纬网格线
            int cols = projection == VrProjectionMode.Sphere360 ? 24 : 12;
            int rows = 12;
            float gx = Mathf.Abs(Mathf.Repeat(u * cols + 0.5f, 1f) - 0.5f);
            float gy = Mathf.Abs(Mathf.Repeat(v * rows + 0.5f, 1f) - 0.5f);

            Color col = baseBg;
            if (gx < 0.018f || gy < 0.018f)
            {
                col = Color.Lerp(baseBg, eyeTint, 0.42f);
            }

            // 地平线（v = 0.5）与正前方中轴线（u = 0.5）
            if (Mathf.Abs(v - 0.5f) < 0.004f || Mathf.Abs(u - 0.5f) < 0.003f)
            {
                col = Color.Lerp(eyeTint, Color.white, 0.45f);
            }

            // 中心 ±25° 甜区参考环 / 框（中心点 (0.5, 0.5)）
            float du = u - 0.5f;
            float dv = v - 0.5f;
            float sweetHalfU = projection == VrProjectionMode.Sphere360 ? (25f / 360f) : (projection == VrProjectionMode.Hemisphere180 ? (25f / 180f) : 0.26f);
            float sweetHalfV = projection == VrProjectionMode.Flat2D ? 0.26f : (15f / 180f);

            bool onSweetBorderX = Mathf.Abs(Mathf.Abs(du) - sweetHalfU) < 0.0045f && Mathf.Abs(dv) <= sweetHalfV;
            bool onSweetBorderY = Mathf.Abs(Mathf.Abs(dv) - sweetHalfV) < 0.0045f && Mathf.Abs(du) <= sweetHalfU;
            if (onSweetBorderX || onSweetBorderY)
            {
                col = new Color(0.32f, 0.96f, 0.68f, 1f);
            }

            // 在中心上方绘制眼别识别色块（左眼偏左，右眼偏右，提供真实立体视差参照）
            float stereoParallaxOffset = stereo == VrStereoMode.Mono ? 0f : (isRightEye ? -0.012f : 0.012f);
            float markerU = u - (0.5f + stereoParallaxOffset);
            float markerV = v - 0.56f;
            if (Mathf.Abs(markerU) < 0.045f && Mathf.Abs(markerV) < 0.028f)
            {
                col = eyeTint;
            }

            // 绘制底部灰阶标尺条（便于测试亮度/对比度/Gamma Shader 效果）
            if (v > 0.08f && v < 0.14f && u > 0.2f && u < 0.8f)
            {
                float step = Mathf.Floor(((u - 0.2f) / 0.6f) * 10f) / 9f;
                col = new Color(step, step, step, 1f);
            }

            // 外框边界
            if (u < 0.006f || u > 0.994f || v < 0.006f || v > 0.994f)
            {
                col = eyeTint;
            }

            col.a = 1f;
            return col;
        }
    }
}
