using System;
using System.Numerics;
using Raylib_cs;
using Rl = Raylib_cs.Raylib;
using Ludots.Platform.Abstractions;

namespace Ludots.Raylib.Render
{
    /// <summary>
    /// 地面覆盖层与样条带的实心渲染：三角扇（Circle/Cone）、三角带（Ring/Line/条带路径）、
    /// 以 borderWidth 为世界宽度的窄条带边框。几何生成全部委托 GroundOverlayGeometry（纯函数）。
    /// </summary>
    public static class RaylibWorldOverlayRenderer
    {
        private const int RlTriangles = 0x0004;
        private const int MaxRlBatchVertices = 24576;
        private const float AlphaVisibilityThreshold = 0.01f;

        internal static readonly float[] UnitCircleCos;
        internal static readonly float[] UnitCircleSin;

        static RaylibWorldOverlayRenderer()
        {
            if (GroundOverlayGeometry.CircleSegments != GroundOverlayGeometry.RingSegments)
            {
                throw new InvalidOperationException(
                    $"GroundOverlayGeometry.CircleSegments ({GroundOverlayGeometry.CircleSegments}) must match RingSegments ({GroundOverlayGeometry.RingSegments}).");
            }

            int segments = GroundOverlayGeometry.CircleSegments;
            UnitCircleCos = new float[segments + 1];
            UnitCircleSin = new float[segments + 1];
            float step = MathF.PI * 2f / segments;
            for (int segment = 0; segment < segments; segment++)
            {
                float angle = segment * step;
                UnitCircleCos[segment] = MathF.Cos(angle);
                UnitCircleSin[segment] = MathF.Sin(angle);
            }

            UnitCircleCos[segments] = UnitCircleCos[0];
            UnitCircleSin[segments] = UnitCircleSin[0];
        }

        public static void DrawGroundOverlays(GroundOverlayBuffer overlays)
        {
            if (overlays == null)
            {
                throw new ArgumentNullException(nameof(overlays));
            }

            DrawGroundOverlaysCore(overlays, frustumValid: false, ReadOnlySpan<Vector4>.Empty);
        }

        public static void DrawGroundOverlays(GroundOverlayBuffer overlays, in Camera3D camera)
        {
            if (overlays == null)
            {
                throw new ArgumentNullException(nameof(overlays));
            }

            Span<Vector4> frustumPlanes = stackalloc Vector4[4];
            bool frustumValid = TryBuildSideFrustumPlanes(in camera, frustumPlanes);
            DrawGroundOverlaysCore(overlays, frustumValid, frustumPlanes);
        }

        private static void DrawGroundOverlaysCore(
            GroundOverlayBuffer overlays,
            bool frustumValid,
            ReadOnlySpan<Vector4> frustumPlanes)
        {
            ReadOnlySpan<GroundOverlayItem> span = overlays.GetSpan();
            if (span.IsEmpty)
            {
                return;
            }

            Span<Vector3> fillVertices = stackalloc Vector3[GroundOverlayGeometry.ConeFillVertices];
            Span<Vector3> borderVertices = stackalloc Vector3[GroundOverlayGeometry.ConeBorderVertices];

            // 与 RaylibSkyEnvironment 同款配对：实心贴地面片禁用背面剔除，画完恢复帧内默认开启态。
            Rl.rlDisableBackfaceCulling();
            RlTriangleBatch batch = default;
            try
            {
                for (int index = 0; index < span.Length; index++)
                {
                    ref readonly GroundOverlayItem item = ref span[index];
                    bool drawFill = item.FillColor.W > AlphaVisibilityThreshold;
                    bool drawBorder = item.BorderColor.W > AlphaVisibilityThreshold && item.BorderWidth > 0f;
                    if (!drawFill && !drawBorder)
                    {
                        continue;
                    }

                    if (frustumValid && !IsOverlayInsideFrustum(frustumPlanes, in item, drawBorder))
                    {
                        continue;
                    }

                    switch (item.Shape)
                    {
                        case GroundOverlayShape.Circle:
                            if (item.Radius <= 0f)
                            {
                                break;
                            }

                            if (drawFill)
                            {
                                batch.EmitCircleFill(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.GroundLiftMeters,
                                    item.Radius,
                                    ToRaylibColor(item.FillColor));
                            }

                            if (drawBorder)
                            {
                                float halfExtent = MathF.Min(item.BorderWidth * 0.5f, item.Radius);
                                batch.EmitAnnulusBand(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.BorderLiftMeters,
                                    item.Radius - halfExtent,
                                    item.Radius + halfExtent,
                                    ToRaylibColor(item.BorderColor));
                            }

                            break;
                        case GroundOverlayShape.Cone:
                            EmitConeOrLine(in item, drawFill, drawBorder, fillVertices, borderVertices, ref batch);
                            break;
                        case GroundOverlayShape.Ring:
                        {
                            float innerRadius = Math.Clamp(item.InnerRadius, 0f, item.Radius);
                            float outerRadius = MathF.Max(item.Radius, innerRadius);
                            if (outerRadius <= innerRadius)
                            {
                                break;
                            }

                            if (drawFill)
                            {
                                batch.EmitAnnulusBand(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.GroundLiftMeters,
                                    innerRadius,
                                    outerRadius,
                                    ToRaylibColor(item.FillColor));
                            }

                            if (drawBorder)
                            {
                                float halfExtent = MathF.Min(item.BorderWidth * 0.5f, (outerRadius - innerRadius) * 0.5f);
                                float borderY = item.Center.Y + GroundOverlayGeometry.BorderLiftMeters;
                                Color borderColor = ToRaylibColor(item.BorderColor);
                                batch.EmitAnnulusBand(
                                    in item.Center,
                                    borderY,
                                    outerRadius - halfExtent,
                                    outerRadius + halfExtent,
                                    borderColor);
                                if (innerRadius > halfExtent)
                                {
                                    batch.EmitAnnulusBand(
                                        in item.Center,
                                        borderY,
                                        innerRadius - halfExtent,
                                        innerRadius + halfExtent,
                                        borderColor);
                                }
                            }

                            break;
                        }
                        case GroundOverlayShape.Line:
                            EmitConeOrLine(in item, drawFill, drawBorder, fillVertices, borderVertices, ref batch);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(overlays), item.Shape, "Unknown GroundOverlayShape.");
                    }
                }
            }
            finally
            {
                batch.End();
                Rl.rlEnableBackfaceCulling();
            }
        }

        public static void DrawSplineRibbons(SplineRibbonBuffer splines)
        {
            if (splines == null)
            {
                throw new ArgumentNullException(nameof(splines));
            }

            ReadOnlySpan<float> p0x = splines.P0X;
            ReadOnlySpan<float> p0y = splines.P0Y;
            ReadOnlySpan<float> p0z = splines.P0Z;
            ReadOnlySpan<float> p1x = splines.P1X;
            ReadOnlySpan<float> p1y = splines.P1Y;
            ReadOnlySpan<float> p1z = splines.P1Z;
            ReadOnlySpan<float> p2x = splines.P2X;
            ReadOnlySpan<float> p2y = splines.P2Y;
            ReadOnlySpan<float> p2z = splines.P2Z;
            ReadOnlySpan<float> p3x = splines.P3X;
            ReadOnlySpan<float> p3y = splines.P3Y;
            ReadOnlySpan<float> p3z = splines.P3Z;
            ReadOnlySpan<float> width = splines.Width;
            ReadOnlySpan<float> borderWidth = splines.BorderWidth;
            ReadOnlySpan<float> fillR = splines.FillR;
            ReadOnlySpan<float> fillG = splines.FillG;
            ReadOnlySpan<float> fillB = splines.FillB;
            ReadOnlySpan<float> fillA = splines.FillA;
            ReadOnlySpan<float> borderR = splines.BorderR;
            ReadOnlySpan<float> borderG = splines.BorderG;
            ReadOnlySpan<float> borderB = splines.BorderB;
            ReadOnlySpan<float> borderA = splines.BorderA;

            Span<Vector3> path = stackalloc Vector3[GroundOverlayGeometry.SplineRibbonSamples + 1];
            Span<Vector3> strip = stackalloc Vector3[GroundOverlayGeometry.SplineRibbonStripVertices];

            Rl.rlDisableBackfaceCulling();
            RlTriangleBatch batch = default;
            try
            {
                for (int i = 0; i < splines.Count; i++)
                {
                    bool hasFill = fillA[i] > AlphaVisibilityThreshold;
                    bool hasBorder = borderA[i] > AlphaVisibilityThreshold;
                    if (!hasFill && !hasBorder)
                    {
                        continue;
                    }

                    Vector3 p0 = new(p0x[i], p0y[i], p0z[i]);
                    Vector3 p1 = new(p1x[i], p1y[i], p1z[i]);
                    Vector3 p2 = new(p2x[i], p2y[i], p2z[i]);
                    Vector3 p3 = new(p3x[i], p3y[i], p3z[i]);
                    for (int s = 0; s < path.Length; s++)
                    {
                        path[s] = EvaluateCubicBezier(p0, p1, p2, p3, s / (float)GroundOverlayGeometry.SplineRibbonSamples);
                    }

                    float drawWidth = MathF.Max(0.02f, width[i]);
                    float drawBorder = MathF.Max(0.01f, borderWidth[i]);
                    if (hasFill)
                    {
                        Color fill = ToRaylibColor(new Vector4(fillR[i], fillG[i], fillB[i], fillA[i]));
                        int count = GroundOverlayGeometry.WriteRibbonStrip(path, 0f, drawWidth, GroundOverlayGeometry.GroundLiftMeters, strip);
                        batch.EmitVertices(strip[..count], fill);
                    }

                    if (hasBorder)
                    {
                        Color border = ToRaylibColor(new Vector4(borderR[i], borderG[i], borderB[i], borderA[i]));
                        float edgeOffset = drawWidth * 0.5f;
                        int left = GroundOverlayGeometry.WriteRibbonStrip(path, edgeOffset, drawBorder, GroundOverlayGeometry.BorderLiftMeters, strip);
                        batch.EmitVertices(strip[..left], border);
                        int right = GroundOverlayGeometry.WriteRibbonStrip(path, -edgeOffset, drawBorder, GroundOverlayGeometry.BorderLiftMeters, strip);
                        batch.EmitVertices(strip[..right], border);
                    }
                }
            }
            finally
            {
                batch.End();
                Rl.rlEnableBackfaceCulling();
            }
        }

        internal static void EmitConeOrLine(
            in GroundOverlayItem item,
            bool drawFill,
            bool drawBorder,
            scoped Span<Vector3> fillVertices,
            scoped Span<Vector3> borderVertices,
            ref RlTriangleBatch batch)
        {
            if (item.Shape == GroundOverlayShape.Cone)
            {
                if (drawFill)
                {
                    int fillCount = GroundOverlayGeometry.WriteConeFill(in item, fillVertices);
                    if (fillCount > 0)
                    {
                        batch.EmitVertices(fillVertices[..fillCount], ToRaylibColor(item.FillColor));
                    }
                }

                if (drawBorder)
                {
                    int borderCount = GroundOverlayGeometry.WriteConeBorder(in item, borderVertices);
                    if (borderCount > 0)
                    {
                        batch.EmitVertices(borderVertices[..borderCount], ToRaylibColor(item.BorderColor));
                    }
                }

                return;
            }

            if (drawFill)
            {
                int fillCount = GroundOverlayGeometry.WriteLineFill(in item, fillVertices);
                if (fillCount > 0)
                {
                    batch.EmitVertices(fillVertices[..fillCount], ToRaylibColor(item.FillColor));
                }
            }

            if (drawBorder)
            {
                int borderCount = GroundOverlayGeometry.WriteLineBorder(in item, borderVertices);
                if (borderCount > 0)
                {
                    batch.EmitVertices(borderVertices[..borderCount], ToRaylibColor(item.BorderColor));
                }
            }
        }

        internal static bool TryBuildSideFrustumPlanes(in Camera3D camera, Span<Vector4> planes)
        {
            if (planes.Length < 4)
            {
                return false;
            }

            int screenWidth = Rl.GetScreenWidth();
            int screenHeight = Rl.GetScreenHeight();
            if (screenWidth <= 0 ||
                screenHeight <= 0 ||
                !float.IsFinite(camera.fovy) ||
                camera.fovy <= 0f ||
                Vector3.DistanceSquared(camera.position, camera.target) <= 1e-8f)
            {
                return false;
            }

            Vector3 up = camera.up;
            if (!float.IsFinite(up.X) ||
                !float.IsFinite(up.Y) ||
                !float.IsFinite(up.Z) ||
                up.LengthSquared() <= 1e-8f)
            {
                return false;
            }

            Vector3 forward = camera.target - camera.position;
            if (!float.IsFinite(forward.X) ||
                !float.IsFinite(forward.Y) ||
                !float.IsFinite(forward.Z) ||
                Vector3.Cross(forward, up).LengthSquared() <= 1e-8f)
            {
                return false;
            }

            float aspect = MathF.Max(0.001f, screenWidth / (float)screenHeight);
            Matrix4x4 view = Matrix4x4.CreateLookAt(camera.position, camera.target, up);
            Matrix4x4 proj = camera.projection == CameraProjection.CAMERA_ORTHOGRAPHIC
                ? Matrix4x4.CreateOrthographic(camera.fovy * aspect, camera.fovy, 0.05f, 100000f)
                : Matrix4x4.CreatePerspectiveFieldOfView(
                    Math.Clamp(camera.fovy * (MathF.PI / 180f), 0.001f, MathF.PI - 0.001f),
                    aspect,
                    0.05f,
                    100000f);
            Matrix4x4 viewProj = view * proj;

            Vector4 left = new(viewProj.M14 + viewProj.M11, viewProj.M24 + viewProj.M21, viewProj.M34 + viewProj.M31, viewProj.M44 + viewProj.M41);
            Vector4 right = new(viewProj.M14 - viewProj.M11, viewProj.M24 - viewProj.M21, viewProj.M34 - viewProj.M31, viewProj.M44 - viewProj.M41);
            Vector4 bottom = new(viewProj.M14 + viewProj.M12, viewProj.M24 + viewProj.M22, viewProj.M34 + viewProj.M32, viewProj.M44 + viewProj.M42);
            Vector4 top = new(viewProj.M14 - viewProj.M12, viewProj.M24 - viewProj.M22, viewProj.M34 - viewProj.M32, viewProj.M44 - viewProj.M42);

            if (!TryNormalizePlane(left, out planes[0]) ||
                !TryNormalizePlane(right, out planes[1]) ||
                !TryNormalizePlane(bottom, out planes[2]) ||
                !TryNormalizePlane(top, out planes[3]))
            {
                return false;
            }

            return true;
        }

        private static bool TryNormalizePlane(Vector4 plane, out Vector4 normalized)
        {
            float normalLength = MathF.Sqrt((plane.X * plane.X) + (plane.Y * plane.Y) + (plane.Z * plane.Z));
            if (!float.IsFinite(normalLength) || normalLength <= 1e-6f || !float.IsFinite(plane.W))
            {
                normalized = default;
                return false;
            }

            normalized = plane / normalLength;
            return true;
        }

        internal static bool IsOverlayInsideFrustum(
            ReadOnlySpan<Vector4> planes,
            in GroundOverlayItem item,
            bool drawBorder)
        {
            Vector3 center;
            float radius;
            float halfBorder = drawBorder ? MathF.Max(0f, item.BorderWidth) * 0.5f : 0f;
            switch (item.Shape)
            {
                case GroundOverlayShape.Circle:
                case GroundOverlayShape.Ring:
                case GroundOverlayShape.Cone:
                    center = item.Center;
                    radius = MathF.Max(0f, item.Radius) + halfBorder;
                    break;
                case GroundOverlayShape.Line:
                {
                    float length = item.Length > 0f ? item.Length : item.Radius;
                    if (length <= 0f)
                    {
                        return false;
                    }

                    float halfLength = length * 0.5f;
                    float halfWidth = MathF.Max(0f, item.Width) * 0.5f;
                    float cos = MathF.Cos(item.Rotation);
                    float sin = MathF.Sin(item.Rotation);
                    center = new Vector3(
                        item.Center.X + (cos * halfLength),
                        item.Center.Y,
                        item.Center.Z + (sin * halfLength));
                    float extentAlong = halfLength + halfBorder;
                    float extentAcross = halfWidth + halfBorder;
                    radius = MathF.Sqrt((extentAlong * extentAlong) + (extentAcross * extentAcross));
                    break;
                }
                default:
                    return true;
            }

            for (int planeIndex = 0; planeIndex < planes.Length; planeIndex++)
            {
                Vector4 plane = planes[planeIndex];
                if ((plane.X * center.X) + (plane.Y * center.Y) + (plane.Z * center.Z) + plane.W < -radius)
                {
                    return false;
                }
            }

            return true;
        }

        private static Vector3 EvaluateCubicBezier(in Vector3 p0, in Vector3 p1, in Vector3 p2, in Vector3 p3, float t)
        {
            float oneMinusT = 1f - t;
            float a = oneMinusT * oneMinusT * oneMinusT;
            float b = 3f * oneMinusT * oneMinusT * t;
            float c = 3f * oneMinusT * t * t;
            float d = t * t * t;
            return (p0 * a) + (p1 * b) + (p2 * c) + (p3 * d);
        }

        private static Color ToRaylibColor(in Vector4 c) => RaylibColorUtil.ToRaylibColor(in c);

        internal ref struct RlTriangleBatch
        {
            private bool _active;
            private int _vertexCount;

            public bool HasEmitted { get; private set; }

            public void EmitVertices(scoped ReadOnlySpan<Vector3> vertices, Color color)
            {
                int offset = 0;
                while (offset < vertices.Length)
                {
                    int chunkVertices = Math.Min(MaxRlBatchVertices, vertices.Length - offset);
                    chunkVertices -= chunkVertices % 3;
                    if (chunkVertices <= 0)
                    {
                        break;
                    }

                    EnsureCapacity(chunkVertices);
                    Rl.rlColor4ub(color.r, color.g, color.b, color.a);
                    int end = offset + chunkVertices;
                    for (int index = offset; index < end; index++)
                    {
                        ref readonly Vector3 vertex = ref vertices[index];
                        Rl.rlVertex3f(vertex.X, vertex.Y, vertex.Z);
                    }

                    _vertexCount += chunkVertices;
                    HasEmitted = true;
                    offset = end;
                }
            }

            public void EmitCircleFill(in Vector3 center, float liftedY, float radius, Color color)
            {
                int segments = GroundOverlayGeometry.CircleSegments;
                int requiredVertices = segments * 3;
                EnsureCapacity(requiredVertices);
                Rl.rlColor4ub(color.r, color.g, color.b, color.a);

                float centerX = center.X;
                float centerZ = center.Z;
                float[] cosLut = UnitCircleCos;
                float[] sinLut = UnitCircleSin;
                for (int segment = 0; segment < segments; segment++)
                {
                    float x0 = centerX + (cosLut[segment] * radius);
                    float z0 = centerZ + (sinLut[segment] * radius);
                    float x1 = centerX + (cosLut[segment + 1] * radius);
                    float z1 = centerZ + (sinLut[segment + 1] * radius);
                    Rl.rlVertex3f(centerX, liftedY, centerZ);
                    Rl.rlVertex3f(x1, liftedY, z1);
                    Rl.rlVertex3f(x0, liftedY, z0);
                }

                _vertexCount += requiredVertices;
                HasEmitted = true;
            }

            public void EmitAnnulusBand(
                in Vector3 center,
                float liftedY,
                float innerRadius,
                float outerRadius,
                Color color)
            {
                if (outerRadius <= 0f || outerRadius <= innerRadius)
                {
                    return;
                }

                int segments = GroundOverlayGeometry.RingSegments;
                int requiredVertices = segments * 6;
                EnsureCapacity(requiredVertices);
                Rl.rlColor4ub(color.r, color.g, color.b, color.a);

                float centerX = center.X;
                float centerZ = center.Z;
                float[] cosLut = UnitCircleCos;
                float[] sinLut = UnitCircleSin;
                bool hasInnerHole = innerRadius > 0f;
                for (int segment = 0; segment < segments; segment++)
                {
                    float cos0 = cosLut[segment];
                    float sin0 = sinLut[segment];
                    float cos1 = cosLut[segment + 1];
                    float sin1 = sinLut[segment + 1];
                    float outerX0 = centerX + (cos0 * outerRadius);
                    float outerZ0 = centerZ + (sin0 * outerRadius);
                    float outerX1 = centerX + (cos1 * outerRadius);
                    float outerZ1 = centerZ + (sin1 * outerRadius);
                    float innerX0 = hasInnerHole ? centerX + (cos0 * innerRadius) : centerX;
                    float innerZ0 = hasInnerHole ? centerZ + (sin0 * innerRadius) : centerZ;
                    float innerX1 = hasInnerHole ? centerX + (cos1 * innerRadius) : centerX;
                    float innerZ1 = hasInnerHole ? centerZ + (sin1 * innerRadius) : centerZ;

                    Rl.rlVertex3f(outerX1, liftedY, outerZ1);
                    Rl.rlVertex3f(outerX0, liftedY, outerZ0);
                    Rl.rlVertex3f(innerX0, liftedY, innerZ0);

                    Rl.rlVertex3f(outerX1, liftedY, outerZ1);
                    Rl.rlVertex3f(innerX0, liftedY, innerZ0);
                    Rl.rlVertex3f(innerX1, liftedY, innerZ1);
                }

                _vertexCount += requiredVertices;
                HasEmitted = true;
            }

            private void EnsureCapacity(int verticesNeeded)
            {
                if (_active)
                {
                    if (_vertexCount + verticesNeeded <= MaxRlBatchVertices)
                    {
                        return;
                    }

                    Rl.rlEnd();
                    Rl.rlDrawRenderBatchActive();
                    Rl.rlBegin(RlTriangles);
                    _vertexCount = 0;
                    return;
                }

                Rl.rlBegin(RlTriangles);
                _active = true;
                _vertexCount = 0;
            }

            public void End()
            {
                if (!_active)
                {
                    return;
                }

                Rl.rlEnd();
                _active = false;
                _vertexCount = 0;
            }
        }
    }

    /// <summary>
    /// 宿主与帧渲染器持有的地面覆盖层实例化渲染器：对 Circle / Ring 的填充与边框复用单一 48 段单位圆环网格，
    /// 通过 Rl.DrawMeshInstanced 合并提交并经四侧视锥球剔除；Cone / Line 走批量 rlBegin(RL_TRIANGLES)。
    /// 原生 Mesh/Shader/Material 全部经 RaylibNativeResources 记账并在 Dispose 卸载，零台账泄漏。
    /// </summary>
    public sealed unsafe class RaylibGroundOverlayBatchRenderer : IDisposable
    {
        private const int MaxInstancesPerDraw = 32768;
        private const float AlphaVisibilityThreshold = 0.01f;

        private const string AnnulusInstancedVs = @"#version 330
layout(location = 0) in vec3 vertexPosition;
layout(location = 9) in mat4 instanceTransform;
uniform mat4 mvp;
out vec4 fragColor;
void main()
{
    float radius = mix(instanceTransform[0].y, instanceTransform[0].x, vertexPosition.y);
    vec3 worldPos = vec3(
        instanceTransform[2].x + vertexPosition.x * radius,
        instanceTransform[2].y,
        instanceTransform[2].z + vertexPosition.z * radius);
    fragColor = instanceTransform[1];
    gl_Position = mvp * vec4(worldPos, 1.0);
}
";

        private const string AnnulusInstancedFs = @"#version 330
in vec4 fragColor;
out vec4 finalColor;
void main()
{
    finalColor = fragColor;
}
";

        private bool _initialized;
        private bool _disposed;
        private Mesh _annulusMesh;
        private Shader _shader;
        private Material _material;
        private RaylibMatrix[] _fillInstances = new RaylibMatrix[256];
        private RaylibMatrix[] _borderInstances = new RaylibMatrix[256];
        private int _fillCount;
        private int _borderCount;

        public void DrawGroundOverlays(GroundOverlayBuffer overlays)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (overlays == null)
            {
                throw new ArgumentNullException(nameof(overlays));
            }

            DrawGroundOverlaysCore(overlays, frustumValid: false, ReadOnlySpan<Vector4>.Empty);
        }

        public void DrawGroundOverlays(GroundOverlayBuffer overlays, in Camera3D camera)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (overlays == null)
            {
                throw new ArgumentNullException(nameof(overlays));
            }

            Span<Vector4> frustumPlanes = stackalloc Vector4[4];
            bool frustumValid = RaylibWorldOverlayRenderer.TryBuildSideFrustumPlanes(in camera, frustumPlanes);
            DrawGroundOverlaysCore(overlays, frustumValid, frustumPlanes);
        }

        private void DrawGroundOverlaysCore(
            GroundOverlayBuffer overlays,
            bool frustumValid,
            ReadOnlySpan<Vector4> frustumPlanes)
        {
            ReadOnlySpan<GroundOverlayItem> span = overlays.GetSpan();
            if (span.IsEmpty)
            {
                return;
            }

            _fillCount = 0;
            _borderCount = 0;

            Span<Vector3> coneOrLineFill = stackalloc Vector3[GroundOverlayGeometry.ConeFillVertices];
            Span<Vector3> coneOrLineBorder = stackalloc Vector3[GroundOverlayGeometry.ConeBorderVertices];

            Rl.rlDisableBackfaceCulling();
            RaylibWorldOverlayRenderer.RlTriangleBatch immediateBatch = default;
            try
            {
                for (int index = 0; index < span.Length; index++)
                {
                    ref readonly GroundOverlayItem item = ref span[index];
                    bool drawFill = item.FillColor.W > AlphaVisibilityThreshold;
                    bool drawBorder = item.BorderColor.W > AlphaVisibilityThreshold && item.BorderWidth > 0f;
                    if (!drawFill && !drawBorder)
                    {
                        continue;
                    }

                    if (frustumValid && !RaylibWorldOverlayRenderer.IsOverlayInsideFrustum(frustumPlanes, in item, drawBorder))
                    {
                        continue;
                    }

                    switch (item.Shape)
                    {
                        case GroundOverlayShape.Circle:
                            if (item.Radius <= 0f)
                            {
                                break;
                            }

                            if (drawFill)
                            {
                                AddFillInstance(PackAnnulusInstance(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.GroundLiftMeters,
                                    innerRadius: 0f,
                                    outerRadius: item.Radius,
                                    in item.FillColor));
                            }

                            if (drawBorder)
                            {
                                float halfExtent = MathF.Min(item.BorderWidth * 0.5f, item.Radius);
                                AddBorderInstance(PackAnnulusInstance(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.BorderLiftMeters,
                                    innerRadius: item.Radius - halfExtent,
                                    outerRadius: item.Radius + halfExtent,
                                    in item.BorderColor));
                            }

                            break;
                        case GroundOverlayShape.Ring:
                        {
                            float innerRadius = Math.Clamp(item.InnerRadius, 0f, item.Radius);
                            float outerRadius = MathF.Max(item.Radius, innerRadius);
                            if (outerRadius <= innerRadius)
                            {
                                break;
                            }

                            if (drawFill)
                            {
                                AddFillInstance(PackAnnulusInstance(
                                    in item.Center,
                                    item.Center.Y + GroundOverlayGeometry.GroundLiftMeters,
                                    innerRadius,
                                    outerRadius,
                                    in item.FillColor));
                            }

                            if (drawBorder)
                            {
                                float halfExtent = MathF.Min(item.BorderWidth * 0.5f, (outerRadius - innerRadius) * 0.5f);
                                float borderY = item.Center.Y + GroundOverlayGeometry.BorderLiftMeters;
                                AddBorderInstance(PackAnnulusInstance(
                                    in item.Center,
                                    borderY,
                                    outerRadius - halfExtent,
                                    outerRadius + halfExtent,
                                    in item.BorderColor));
                                if (innerRadius > halfExtent)
                                {
                                    AddBorderInstance(PackAnnulusInstance(
                                        in item.Center,
                                        borderY,
                                        innerRadius - halfExtent,
                                        innerRadius + halfExtent,
                                        in item.BorderColor));
                                }
                            }

                            break;
                        }
                        case GroundOverlayShape.Cone:
                        case GroundOverlayShape.Line:
                            RaylibWorldOverlayRenderer.EmitConeOrLine(
                                in item,
                                drawFill,
                                drawBorder,
                                coneOrLineFill,
                                coneOrLineBorder,
                                ref immediateBatch);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(overlays), item.Shape, "Unknown GroundOverlayShape.");
                    }
                }

                immediateBatch.End();
                if (_fillCount > 0 || _borderCount > 0)
                {
                    if (immediateBatch.HasEmitted)
                    {
                        Rl.rlDrawRenderBatchActive();
                    }

                    EnsureInitialized();
                    DrawInstanceBuffer(_fillInstances, _fillCount);
                    DrawInstanceBuffer(_borderInstances, _borderCount);
                }
            }
            finally
            {
                _fillCount = 0;
                _borderCount = 0;
                immediateBatch.End();
                Rl.rlEnableBackfaceCulling();
            }
        }

        private void DrawInstanceBuffer(RaylibMatrix[] buffer, int count)
        {
            if (count <= 0)
            {
                return;
            }

            fixed (RaylibMatrix* transforms = buffer)
            {
                for (int offset = 0; offset < count; offset += MaxInstancesPerDraw)
                {
                    int chunkCount = Math.Min(MaxInstancesPerDraw, count - offset);
                    Rl.DrawMeshInstanced(_annulusMesh, _material, transforms + offset, chunkCount);
                }
            }
        }

        private void AddFillInstance(in RaylibMatrix instance)
        {
            if (_fillCount >= _fillInstances.Length)
            {
                Array.Resize(ref _fillInstances, _fillInstances.Length * 2);
            }

            _fillInstances[_fillCount++] = instance;
        }

        private void AddBorderInstance(in RaylibMatrix instance)
        {
            if (_borderCount >= _borderInstances.Length)
            {
                Array.Resize(ref _borderInstances, _borderInstances.Length * 2);
            }

            _borderInstances[_borderCount++] = instance;
        }

        private static RaylibMatrix PackAnnulusInstance(
            in Vector3 center,
            float liftedY,
            float innerRadius,
            float outerRadius,
            in Vector4 color)
        {
            return new RaylibMatrix
            {
                m0 = outerRadius,
                m1 = innerRadius,
                m2 = 0f,
                m3 = 0f,
                m4 = Math.Clamp(color.X, 0f, 1f),
                m5 = Math.Clamp(color.Y, 0f, 1f),
                m6 = Math.Clamp(color.Z, 0f, 1f),
                m7 = Math.Clamp(color.W, 0f, 1f),
                m8 = center.X,
                m9 = liftedY,
                m10 = center.Z,
                m11 = 1f,
                m12 = 0f,
                m13 = 0f,
                m14 = 0f,
                m15 = 1f,
            };
        }

        private void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }

            Mesh mesh = CreateUnitAnnulusMesh();
            Shader shader = RaylibNativeResources.LoadShaderFromMemory(AnnulusInstancedVs, AnnulusInstancedFs);
            if (shader.id == 0)
            {
                RaylibNativeResources.UnloadMesh(mesh);
                throw new InvalidOperationException(
                    $"{nameof(RaylibGroundOverlayBatchRenderer)} failed to compile instanced annulus shader (shader.id == 0).");
            }

            int locVertexPosition = Rl.GetShaderLocationAttrib(shader, "vertexPosition");
            int locInstance = Rl.GetShaderLocationAttrib(shader, "instanceTransform");
            int locMvp = Rl.GetShaderLocation(shader, "mvp");
            if (locVertexPosition < 0 || locInstance < 0 || locMvp < 0)
            {
                RaylibNativeResources.UnloadShader(shader);
                RaylibNativeResources.UnloadMesh(mesh);
                throw new InvalidOperationException(
                    $"{nameof(RaylibGroundOverlayBatchRenderer)} missing required shader locations (vertexPosition={locVertexPosition}, instanceTransform={locInstance}, mvp={locMvp}).");
            }

            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_POSITION] = locVertexPosition;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_TEXCOORD01] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_TEXCOORD02] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_NORMAL] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_TANGENT] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VERTEX_COLOR] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MATRIX_MVP] = locMvp;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MATRIX_VIEW] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MATRIX_PROJECTION] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MATRIX_MODEL] = locInstance;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MATRIX_NORMAL] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_VECTOR_VIEW] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_COLOR_DIFFUSE] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_COLOR_SPECULAR] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_COLOR_AMBIENT] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MAP_ALBEDO] = -1;
            shader.locs[(int)Rl.ShaderLocationIndex.SHADER_LOC_MAP_METALNESS] = -1;

            Material material = RaylibNativeResources.LoadMaterialDefault();
            material.shader = shader;

            _annulusMesh = mesh;
            _shader = shader;
            _material = material;
            _initialized = true;
        }

        private static Mesh CreateUnitAnnulusMesh()
        {
            int segments = GroundOverlayGeometry.RingSegments;
            int triangleCount = segments * 2;
            int vertexCount = triangleCount * 3;
            Mesh mesh = new()
            {
                vertexCount = vertexCount,
                triangleCount = triangleCount,
            };

            float* vertices = (float*)Rl.MemAlloc(sizeof(float) * vertexCount * 3);
            float[] cosLut = RaylibWorldOverlayRenderer.UnitCircleCos;
            float[] sinLut = RaylibWorldOverlayRenderer.UnitCircleSin;
            int cursor = 0;
            for (int segment = 0; segment < segments; segment++)
            {
                float cos0 = cosLut[segment];
                float sin0 = sinLut[segment];
                float cos1 = cosLut[segment + 1];
                float sin1 = sinLut[segment + 1];

                vertices[cursor++] = cos1; vertices[cursor++] = 1f; vertices[cursor++] = sin1;
                vertices[cursor++] = cos0; vertices[cursor++] = 1f; vertices[cursor++] = sin0;
                vertices[cursor++] = cos0; vertices[cursor++] = 0f; vertices[cursor++] = sin0;

                vertices[cursor++] = cos1; vertices[cursor++] = 1f; vertices[cursor++] = sin1;
                vertices[cursor++] = cos0; vertices[cursor++] = 0f; vertices[cursor++] = sin0;
                vertices[cursor++] = cos1; vertices[cursor++] = 0f; vertices[cursor++] = sin1;
            }

            mesh.vertices = vertices;
            RaylibNativeResources.UploadMesh(ref mesh, false);
            return mesh;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_initialized)
            {
                return;
            }

            _material.shader = default;
            RaylibNativeResources.UnloadMaterial(_material);
            _material = default;
            if (_shader.id != 0)
            {
                RaylibNativeResources.UnloadShader(_shader);
                _shader = default;
            }

            if (_annulusMesh.vertexCount > 0)
            {
                RaylibNativeResources.UnloadMesh(_annulusMesh);
                _annulusMesh = default;
            }

            _initialized = false;
        }
    }
}
