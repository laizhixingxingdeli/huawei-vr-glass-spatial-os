using UnityEngine;

namespace HvrGlass.UI
{
    /// <summary>
    /// 跨 Unity 版本（2021 LTS / 2022 LTS / Unity 6）高清晰中文字体加载工具：
    /// Windows PCVR 下优先加载高衬度矢量系统字体 Microsoft YaHei UI / Microsoft YaHei，
    /// 解决内置 LegacyRuntime.ttf 在 VR 空间面板中中文笔画细、发虚的问题。
    /// </summary>
    public static class HvrFontUtils
    {
        private static Font s_CachedDefaultFont;

        public static Font GetBuiltinDefaultFont()
        {
            if (s_CachedDefaultFont != null)
            {
                return s_CachedDefaultFont;
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            try
            {
                s_CachedDefaultFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", "SimHei" },
                    32);
            }
            catch
            {
                // Fallback to Unity builtin font below
            }
#endif

            if (s_CachedDefaultFont == null)
            {
                try
                {
                    s_CachedDefaultFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                }
                catch
                {
                    // Unity 2021.3 fallback below
                }
            }

            if (s_CachedDefaultFont == null)
            {
                try
                {
                    s_CachedDefaultFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
                }
                catch
                {
                    // Final fallback
                }
            }

            return s_CachedDefaultFont;
        }
    }
}
