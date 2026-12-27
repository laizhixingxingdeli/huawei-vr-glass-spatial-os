using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// 跨渲染管线（Built-in / URP / HDRP）安全材质工厂，避免新建项目切换管线时出现粉色丢失材质。
    /// </summary>
    public static class HvrShaderUtils
    {
        public static Material CreateUnlitTransparentMaterial(string name, Color color)
        {
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
            {
                shader = Shader.Find("Unlit/Color");
            }

            var mat = new Material(shader)
            {
                name = name,
                color = color
            };
            return mat;
        }

        public static Material CreateLitMaterial(string name, Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            bool isUrp = shader != null;

            if (!isUrp)
            {
                shader = Shader.Find("Standard");
            }

            if (shader == null)
            {
                shader = Shader.Find("Sprites/Default");
            }

            var mat = new Material(shader)
            {
                name = name
            };

            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", color);
            }

            if (mat.HasProperty("_Color"))
            {
                mat.SetColor("_Color", color);
            }

            return mat;
        }
    }
}
