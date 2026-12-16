using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// Sweep-cast（SphereCast / CircleCast）数学：沿射线扫掠半径 <paramref name="radius"/> 的球/圆，
    /// 求与静止目标形状的首次接触参数。纯函数、Burst 兼容、无托管分配。
    ///
    /// 约定（与 <see cref="ShapeQuery"/> 同口径）：
    /// <list type="bullet">
    ///   <item><c>dimension</c> 决定 2D 形状平面（XY / XZ）；3D 形状（Sphere / Capsule / Box）忽略之。
    ///   caller 已完成投影、方向归一化与维度过滤，moving radius >= 0，目标静止。</item>
    ///   <item>接触谓词 P(t) = (signedDistance(origin + t*dir) &lt;= radius)，signedDistance 外正内负；
    ///   P 的真集合是半径 radius 邻域与射线之交 = 区间（凸形状 r-邻域为凸）。</item>
    ///   <item>起点已接触/重叠（P(0) 真：起点在形状内、表面或相切起步）：distance = 0、
    ///   point = 目标表面最近点、normal = 最近点→起点 的单位向量（起点恰在表面时即外法线）。</item>
    ///   <item>Sphere（3D）/ Circle（2D）解析：垂足法判别式——w = origin - center，b = dot(dir, w)，
    ///   wp = w - b*dir（垂足向量），h2 = dot(wp, wp)（垂距平方），disc = (R+radius)*(R+radius) - h2；
    ///   不用 |w|*|w| 减远距离两大数相减（远距擦边会误报）。|w| &lt;= R+radius 为重叠分支；
    ///   disc &lt; 0 不命中；t = -b - sqrt(disc)，t &lt; 0（接触区间首根在起点前）不命中，
    ///   t &gt; maxDistance 不命中；相切（disc == 0）算命中。命中 point/normal 取 C(t) 处径向
    ///   （表面最近点 + 外法线）。Circle 按 dimension 投影到平面（XY 忽略 z / XZ 忽略 y），
    ///   point 的非活动坐标恢复为 origin 对应坐标、normal 该轴 = 0。</item>
    ///   <item>半径 0：直接委托 <see cref="ShapeQuery.Raycast"/>（纯射线语义，起点在内 distance=0）。</item>
    ///   <item>其余形状（Box / Capsule / Box2D / Capsule2D / Polygon2D）：f(t) = max(sd(t), 0) - radius
    ///   在 [0, maxDistance] 上凸；三元搜索求最小点 m（比较真实 f 值，区间 &lt;= 1e-6 提前退出避免无意义迭代）：
    ///   f(m) &gt; 0 时先单独检查 maxDistance 端点恰好接触（P(maxDistance) 真 → 命中 distance = maxDistance），
    ///   否则不命中。f(m) &lt;= 0 时 f 在 [0, m] 非增，P 后缀真，二分最早根 a（区间 &lt;= 1e-6 提前退出），
    ///   distance = a，point / normal 取 C(a) 处 ClosestPoint 的最近点与「最近点→球心」单位向量（外法线）。</item>
    ///   <item>精度：解析路径仅受 float 舍入限制；迭代路径收敛到 1e-6 量级即早退；相切/端点由谓词 &lt;= 包含。
    ///   不做等距采样；旋转盒圆角、薄体、Polygon2D 与 3D 形状同一路径。</item>
    ///   <item>guard：maxDistance &lt; 0、radius &lt; 0、零向量方向、Polygon2D 缺顶点池 → 不命中；
    ///   不命中时 distance = 0、point = origin、normal = zero。</item>
    /// </list>
    /// </summary>
    internal static unsafe class CollisionCastMath
    {
        private const int SearchIterations = 40;
        private const float ConvergedEpsilon = 1e-6f;

        /// <summary>有符号距离 sd 与接触谓词值 f = max(sd, 0) - radius（复用 <see cref="ShapeQuery.ClosestPoint"/>）。</summary>
        private static float F(
            in Collider collider, in BodyPose pose, CollisionDimension dimension,
            float3 origin, float3 dir, float t, float radius, float3* vertices, int vertexPoolLength)
        {
            float3 closest; float3 normal;
            float sd = ShapeQuery.ClosestPoint(collider, pose, dimension, origin + t * dir,
                vertices, vertexPoolLength, out closest, out normal);
            return math.max(sd, 0f) - radius;
        }

        /// <summary>谓词 P(t)：t 处扫掠球/圆与目标接触（含重叠与相切）。</summary>
        private static bool Contact(
            in Collider collider, in BodyPose pose, CollisionDimension dimension,
            float3 origin, float3 dir, float t, float radius, float3* vertices, int vertexPoolLength)
            => F(collider, pose, dimension, origin, dir, t, radius, vertices, vertexPoolLength) <= 0f;

        /// <summary>
        /// Sphere / Circle 解析交（垂足法判别式）。Circle 按 dimension 投影平面并恢复非活动坐标。
        /// </summary>
        private static bool AnalyticCast(
            in Collider collider, in BodyPose pose, CollisionDimension dimension,
            float3 origin, float3 dir, float maxDistance, float radius,
            out float distance, out float3 point, out float3 normal)
        {
            distance = 0f;
            point = origin;
            normal = float3.zero;

            float R = math.abs(collider.Params.Radius * pose.Scale);
            float3 center = pose.TransformPoint(collider.Params.Center);
            float rsum = R + radius;

            if (collider.Type == ShapeType.Circle)
            {
                bool xy = dimension == CollisionDimension.XY;
                float2 o2 = xy ? origin.xy : origin.xz;
                float2 c2 = xy ? center.xy : center.xz;
                float2 d2 = xy ? dir.xy : dir.xz;
                float inv = xy ? origin.z : origin.y;
                float2 w2 = o2 - c2;
                float wlen = math.length(w2);

                if (wlen <= rsum)
                {
                    float2 u = wlen > 0f ? w2 / wlen : new float2(1f, 0f);
                    distance = 0f;
                    point = xy ? new float3(c2.x + R * u.x, c2.y + R * u.y, inv)
                               : new float3(c2.x + R * u.x, inv, c2.y + R * u.y);
                    normal = xy ? new float3(u.x, u.y, 0f) : new float3(u.x, 0f, u.y);
                    return true;
                }

                float b = math.dot(d2, w2);
                float2 wp2 = w2 - b * d2;
                float h2 = math.dot(wp2, wp2);
                float disc = rsum * rsum - h2;
                if (disc < 0f) return false;
                float t = -b - math.sqrt(disc);
                if (t < 0f || t > maxDistance) return false;
                float2 c = o2 + t * d2;
                float2 vc = c - c2;
                float vcl = math.length(vc);
                float2 u2 = vcl > 0f ? vc / vcl : new float2(1f, 0f);
                distance = t;
                point = xy ? new float3(c2.x + R * u2.x, c2.y + R * u2.y, inv)
                           : new float3(c2.x + R * u2.x, inv, c2.y + R * u2.y);
                normal = xy ? new float3(u2.x, u2.y, 0f) : new float3(u2.x, 0f, u2.y);
                return true;
            }

            // Sphere（3D）：垂足法判别式。
            float3 w = origin - center;
            float wlen3 = math.length(w);
            if (wlen3 <= rsum)
            {
                float3 u = wlen3 > 0f ? w / wlen3 : new float3(1f, 0f, 0f);
                distance = 0f;
                point = center + R * u;
                normal = u;
                return true;
            }
            float b3 = math.dot(dir, w);
            float3 wp = w - b3 * dir;
            float h23 = math.dot(wp, wp);
            float disc3 = rsum * rsum - h23;
            if (disc3 < 0f) return false;
            float t3 = -b3 - math.sqrt(disc3);
            if (t3 < 0f || t3 > maxDistance) return false;
            float3 c3 = origin + t3 * dir;
            float3 vc3 = c3 - center;
            float vcl3 = math.length(vc3);
            float3 u3 = vcl3 > 0f ? vc3 / vcl3 : new float3(1f, 0f, 0f);
            distance = t3;
            point = center + R * u3;
            normal = u3;
            return true;
        }

        /// <summary>
        /// Sweep-cast：最早接触参数。distance = 中心行程，point = 目标表面首次接触点，
        /// normal = 目标外法线（起点重叠时为最近点→起点口径）。
        /// </summary>
        public static bool Cast(
            in Collider collider,
            in BodyPose pose,
            CollisionDimension dimension,
            float3 origin,
            float3 dir,
            float maxDistance,
            float radius,
            float3* vertices,
            int vertexPoolLength,
            out float distance,
            out float3 point,
            out float3 normal)
        {
            distance = 0f;
            point = origin;
            normal = float3.zero;

            if (maxDistance < 0f || radius < 0f) return false;
            if (math.lengthsq(dir) == 0f) return false;
            if (collider.Type == ShapeType.Polygon2D && (vertices == null || vertexPoolLength <= 0))
                return false;

            float3 d = math.normalize(dir);

            // 半径 0：纯射线，委托 ShapeQuery.Raycast（起点在内 distance=0）。
            if (radius == 0f)
                return ShapeQuery.Raycast(collider, pose, dimension, origin, d, maxDistance,
                    vertices, vertexPoolLength, out distance, out point, out normal);

            // Sphere / Circle：解析交（垂足法判别式）。
            if (collider.Type == ShapeType.Sphere || collider.Type == ShapeType.Circle)
                return AnalyticCast(collider, pose, dimension, origin, d, maxDistance, radius,
                    out distance, out point, out normal);

            // 起点已接触/重叠：行程 0，表面最近点 + 最近点→起点法线。
            if (Contact(collider, pose, dimension, origin, d, 0f, radius, vertices, vertexPoolLength))
            {
                float3 c0; float3 n0;
                ShapeQuery.ClosestPoint(collider, pose, dimension, origin, vertices, vertexPoolLength, out c0, out n0);
                point = c0;
                normal = n0;
                return true;
            }

            // 凸 f 的三元最小点搜索（比较真实 f 值；区间收敛提前退出）。
            float lo = 0f;
            float hi = maxDistance;
            for (int i = 0; i < SearchIterations; i++)
            {
                if (hi - lo <= ConvergedEpsilon) break;
                float m1 = lo + (hi - lo) * (1f / 3f);
                float m2 = hi - (hi - lo) * (1f / 3f);
                if (F(collider, pose, dimension, origin, d, m1, radius, vertices, vertexPoolLength)
                    < F(collider, pose, dimension, origin, d, m2, radius, vertices, vertexPoolLength))
                    hi = m2;
                else
                    lo = m1;
            }
            float m = (lo + hi) * 0.5f;
            if (F(collider, pose, dimension, origin, d, m, radius, vertices, vertexPoolLength) > 0f)
            {
                // 内部无接触：单独检查 maxDistance 端点恰好接触。
                if (Contact(collider, pose, dimension, origin, d, maxDistance, radius, vertices, vertexPoolLength))
                {
                    float3 cl; float3 nm;
                    ShapeQuery.ClosestPoint(collider, pose, dimension, origin + maxDistance * d,
                        vertices, vertexPoolLength, out cl, out nm);
                    distance = maxDistance;
                    point = cl;
                    normal = nm;
                    return true;
                }
                return false;
            }

            // [0, m] 上 f 非增且 f(m) <= 0 → P 后缀真；二分最早根（端点接触包含、收敛提前退出）。
            float blo = 0f;
            float bhi = m;
            for (int i = 0; i < SearchIterations; i++)
            {
                if (bhi - blo <= ConvergedEpsilon) break;
                float mid = (blo + bhi) * 0.5f;
                if (F(collider, pose, dimension, origin, d, mid, radius, vertices, vertexPoolLength) <= 0f)
                    bhi = mid;
                else
                    blo = mid;
            }
            float a = bhi;

            float3 cl2; float3 nm2;
            ShapeQuery.ClosestPoint(collider, pose, dimension, origin + a * d, vertices, vertexPoolLength, out cl2, out nm2);
            distance = a;
            point = cl2;
            normal = nm2;
            return true;
        }
    }
}
