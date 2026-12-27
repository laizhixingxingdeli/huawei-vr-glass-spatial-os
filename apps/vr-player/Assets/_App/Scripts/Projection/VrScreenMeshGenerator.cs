using UnityEngine;

namespace HvrApps.VrPlayer.Projection
{
    /// <summary>
    /// 程序化 VR 观影几何体生成器：
    /// 1. 2D 平面 / 曲面 IMAX 巨幕网格（支持 0°~110° 实时无缝调节曲率，正面朝向 -Z 观察者）；
    /// 2. 高精度全景投影穹顶球体（配合 Shader Cull Front 内壁渲染，逐像素方向采样无 UV 极点畸变）。
    /// </summary>
    public static class VrScreenMeshGenerator
    {
        /// <summary>
        /// 构建面向观察者 (-Z) 的 2D 平面或水平向内环抱的曲面巨幕。
        /// 屏幕正中心始终锚定于局部原点 (0, 0, 0)，左右边缘随曲率向前包络。
        /// </summary>
        public static Mesh BuildCurvedScreenMesh(
            Mesh reusableMesh,
            float widthMeters,
            float heightMeters,
            float curvatureDeg,
            int horizontalSegments = 64,
            int verticalSegments = 2)
        {
            Mesh mesh = reusableMesh != null ? reusableMesh : new Mesh();
            mesh.name = "HvrCurvedCinemaScreen";

            int cols = Mathf.Clamp(horizontalSegments, 4, 128);
            int rows = Mathf.Clamp(verticalSegments, 1, 16);
            float w = Mathf.Max(0.4f, widthMeters);
            float h = Mathf.Max(0.25f, heightMeters);
            float curve = Mathf.Clamp(curvatureDeg, 0f, 130f);

            int vertCount = (cols + 1) * (rows + 1);
            var vertices = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var triangles = new int[cols * rows * 6];

            bool isCurved = curve > 0.5f;
            float totalRad = curve * Mathf.Deg2Rad;
            float radius = isCurved ? (w / totalRad) : 0f;

            int vIndex = 0;
            for (int r = 0; r <= rows; r++)
            {
                float v = (float)r / rows;
                float y = (v - 0.5f) * h;

                for (int c = 0; c <= cols; c++)
                {
                    float u = (float)c / cols;
                    float x;
                    float z;
                    Vector3 normal;

                    if (isCurved)
                    {
                        float angle = (u - 0.5f) * totalRad;
                        x = radius * Mathf.Sin(angle);
                        // cos(angle) - 1 <= 0，使巨幕两侧向 -Z（观众方向）优雅内弯
                        z = radius * (Mathf.Cos(angle) - 1f);
                        normal = new Vector3(-Mathf.Sin(angle), 0f, -Mathf.Cos(angle)).normalized;
                    }
                    else
                    {
                        x = (u - 0.5f) * w;
                        z = 0f;
                        normal = Vector3.back;
                    }

                    vertices[vIndex] = new Vector3(x, y, z);
                    normals[vIndex] = normal;
                    uvs[vIndex] = new Vector2(u, v);
                    vIndex++;
                }
            }

            int tIndex = 0;
            int stride = cols + 1;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int bl = r * stride + c;
                    int br = bl + 1;
                    int tl = bl + stride;
                    int tr = tl + 1;

                    // 观察者位于 -Z 朝 +Z 看，顺时针缠绕 (bl -> tl -> tr) & (bl -> tr -> br) 面向观察者
                    triangles[tIndex++] = bl;
                    triangles[tIndex++] = tl;
                    triangles[tIndex++] = tr;

                    triangles[tIndex++] = bl;
                    triangles[tIndex++] = tr;
                    triangles[tIndex++] = br;
                }
            }

            mesh.Clear();
            mesh.vertices = vertices;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>
        /// 构建用于 180° / 360° / 双鱼眼渲染的单位球体网格。
        /// 配合 Shader 的 Cull Front（或内翻剔除），相机位于球心即可无缝观看内壁画面。
        /// </summary>
        public static Mesh BuildProjectionSphereMesh(
            Mesh reusableMesh,
            float radius = 1f,
            int longitudeSegments = 64,
            int latitudeSegments = 32)
        {
            Mesh mesh = reusableMesh != null ? reusableMesh : new Mesh();
            mesh.name = "HvrProjectionDomeSphere";

            int lonSegs = Mathf.Clamp(longitudeSegments, 16, 128);
            int latSegs = Mathf.Clamp(latitudeSegments, 12, 64);

            int vertCount = (lonSegs + 1) * (latSegs + 1);
            var vertices = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var triangles = new int[lonSegs * latSegs * 6];

            int vIndex = 0;
            for (int lat = 0; lat <= latSegs; lat++)
            {
                float v = (float)lat / latSegs;
                float phi = (v - 0.5f) * Mathf.PI; // -PI/2 .. +PI/2
                float cosPhi = Mathf.Cos(phi);
                float sinPhi = Mathf.Sin(phi);

                for (int lon = 0; lon <= lonSegs; lon++)
                {
                    float u = (float)lon / lonSegs;
                    float theta = (u - 0.5f) * 2f * Mathf.PI; // -PI .. +PI，u=0.5 对齐 +Z
                    float sinTheta = Mathf.Sin(theta);
                    float cosTheta = Mathf.Cos(theta);

                    Vector3 dir = new Vector3(cosPhi * sinTheta, sinPhi, cosPhi * cosTheta);
                    vertices[vIndex] = dir * radius;
                    normals[vIndex] = dir;
                    uvs[vIndex] = new Vector2(u, v);
                    vIndex++;
                }
            }

            int tIndex = 0;
            int stride = lonSegs + 1;
            for (int lat = 0; lat < latSegs; lat++)
            {
                for (int lon = 0; lon < lonSegs; lon++)
                {
                    int bl = lat * stride + lon;
                    int br = bl + 1;
                    int tl = bl + stride;
                    int tr = tl + 1;

                    // 标准球体正面朝外，Shader 设置 CullMode = Front 后内部相机看到完全正确的内壁
                    triangles[tIndex++] = bl;
                    triangles[tIndex++] = br;
                    triangles[tIndex++] = tr;

                    triangles[tIndex++] = bl;
                    triangles[tIndex++] = tr;
                    triangles[tIndex++] = tl;
                }
            }

            mesh.Clear();
            mesh.vertices = vertices;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = triangles;
            // 扩大包围盒，避免头显 6DoF 头部偏移时触发意外视锥剔除
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * (radius * 4f));
            return mesh;
        }
    }
}
