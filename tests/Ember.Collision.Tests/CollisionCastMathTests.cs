using Ember.Collision;
using NUnit.Framework;
using Unity.Mathematics;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// CollisionCastMath.Cast（扫掠球/圆回归）解析对照。纯数学，.NET 直接跑（无 UNITY 保护）。
    /// 约定：dir 由调用方归一化；Distance = 扫掠中心行程；Position = 目标表面接触点；
    /// Normal = 目标外法线。预期全部独立解析推出，不参考实现。
    /// 3D 形状（Sphere/Box/Capsule）传 XYZ；2D 形状（Circle/Box2D/Capsule2D/Polygon2D）传 XY。
    /// </summary>
    [TestFixture]
    public unsafe class CollisionCastMathTests
    {
        private const float Tol = 1e-4f;

        private static void AssertVec3(float3 actual, float3 expected, string what)
        {
            Assert.That(math.distance(actual, expected), Is.LessThan(Tol), what + ": got " + actual + ", want " + expected);
        }

        // ---- Sphere (XYZ)：中心扫掠相切 ----

        [Test]
        public void Sphere_CenterSweep_TangentHit()
        {
            // 球 R=2 在原点；扫掠球 r=0.5 从 (-5,0,0) 沿 +X。中心到达 (-2.5,0,0) 时距球心 2.5 = R+r，相切。
            var collider = Collider.Sphere(2f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol));
            AssertVec3(point, new float3(-2f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        [Test]
        public void Sphere_ZeroRadius_EqualsRaycast()
        {
            // r=0 退化为射线：球 R=1 在原点，从 (-3,0,0) 沿 +X，中心到达 (-1,0,0) 时触面（t=2）。
            var collider = Collider.Sphere(1f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-3f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2f).Within(Tol));
            AssertVec3(point, new float3(-1f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        [Test]
        public void Sphere_StartInside_OverlapZeroDistance()
        {
            // 起点 (-1,0,0) 在膨胀球（R+r=2.5）内：初始重叠 → distance=0、point=origin、normal 由表面指向 origin。
            var collider = Collider.Sphere(2f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-1f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(0f).Within(Tol));
            AssertVec3(point, new float3(-2f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        [Test]
        public void Sphere_Endpoint_HitsAtMaxDistance_ShortMisses()
        {
            var collider = Collider.Sphere(2f);
            // t=2.5 恰为 maxDistance → 命中（端点含）。
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 2.5f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.True);

            // maxDistance=2.4 < 2.5 → 未命中。
            hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 2.4f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        [Test]
        public void Sphere_RoundedApproach_Misses()
        {
            // 扫掠线 perp 距离 2.6 > R+r=2.5：接近球面但未触及 → 未命中（圆角接近未命中）。
            var collider = Collider.Sphere(2f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-5f, 2.6f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        // ---- Circle (XY) ----

        [Test]
        public void Circle_XY_Analytic()
        {
            var collider = Collider.Circle(2f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XY,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol));
            AssertVec3(point, new float3(-2f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        [Test]
        public void ScaledSphereAndCircleUseWorldRadius()
        {
            // 本地半径 1、pose.Scale=2 → 世界半径 2；扫掠半径 0.5 自 (-5,0,0) 沿 +X。
            // 接触时扫掠中心行程 2.5，目标表面接触点 (-2,0,0)。
            var pose = BodyPose.Identity;
            pose.Scale = 2f;

            var sphere = Collider.Sphere(1f);
            bool hit = CollisionCastMath.Cast(sphere, pose, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 10f, 0.5f,
                null, 0, out float distance, out float3 point, out _);
            Assert.That(hit, Is.True, "scaled sphere hit");
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol), "scaled sphere distance");
            AssertVec3(point, new float3(-2f, 0f, 0f), "scaled sphere point");

            var circle = Collider.Circle(1f);
            hit = CollisionCastMath.Cast(circle, pose, CollisionDimension.XY,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 10f, 0.5f,
                null, 0, out distance, out point, out _);
            Assert.That(hit, Is.True, "scaled circle hit");
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol), "scaled circle distance");
            AssertVec3(point, new float3(-2f, 0f, 0f), "scaled circle point");
        }

        // ---- Box2D (XY)：平面面接触 ----

        [Test]
        public void Box2D_FaceHit()
        {
            var collider = Collider.Box2D(new float2(1f, 1f));
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XY,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(3.5f).Within(Tol));
            AssertVec3(point, new float3(-1f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        // ---- Capsule (XYZ) / Capsule2D (XY)：圆柱段接触 ----

        [Test]
        public void Capsule_CylinderHit()
        {
            var collider = Collider.Capsule(1f, 2f, 1);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(3.5f).Within(Tol));
            AssertVec3(point, new float3(-1f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        [Test]
        public void Capsule2D_Analytic()
        {
            var collider = Collider.Capsule2D(1f, 2f, 1);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XY,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(3.5f).Within(Tol));
            AssertVec3(point, new float3(-1f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        // ---- Polygon2D (XY, 顶点池)：平面面接触 ----

        [Test]
        public void Polygon2D_FaceHit_UsesVertexPool()
        {
            // 局部方形 [0,2]x[-1,1]；扫掠圆 r=0.5 从 (-5,0) 沿 +X，触左边缘 x=0（t=4.5）。
            float3[] verts =
            {
                new float3(0f, -1f, 0f),
                new float3(2f, -1f, 0f),
                new float3(2f, 1f, 0f),
                new float3(0f, 1f, 0f),
            };
            var collider = Collider.Polygon2D(0, 4);
            bool hit;
            float distance = 0f;
            float3 point = default;
            float3 normal = default;
            fixed (float3* pool = verts)
            {
                hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XY,
                    new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                    pool, verts.Length, out distance, out point, out normal);
            }

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(4.5f).Within(Tol));
            AssertVec3(point, new float3(0f, 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        // ---- 旋转盒 (XYZ)：菱形截面角点接触 ----

        [Test]
        public void RotatedBox_CornerContact()
        {
            // 盒 half(1,1,1) 绕 Z 转 45°：XY 截面为菱形，最左顶点 (-√2,0)。
            // 扫掠球 r=0.5 从 (-5,0,0) 沿 +X，中心到达距顶点 0.5 处相切：t = 4.5 - √2。
            var pose = BodyPose.Identity;
            pose.Rotation = quaternion.RotateZ(math.PI / 4f);
            var collider = Collider.Box(new float3(1f, 1f, 1f));
            bool hit = CollisionCastMath.Cast(collider, pose, CollisionDimension.XYZ,
                new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);

            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(4.5f - math.sqrt(2f)).Within(Tol));
            AssertVec3(point, new float3(-math.sqrt(2f), 0f, 0f), "point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "normal");
        }

        // ---- 非法参数 ----

        [Test]
        public void ZeroDirection_Misses()
        {
            var collider = Collider.Sphere(1f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-3f, 0f, 0f), float3.zero, 100f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        [Test]
        public void NegativeRadius_Misses()
        {
            var collider = Collider.Sphere(1f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-3f, 0f, 0f), new float3(1f, 0f, 0f), 100f, -0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        [Test]
        public void NegativeMaxDistance_Misses()
        {
            var collider = Collider.Sphere(1f);
            bool hit = CollisionCastMath.Cast(collider, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-3f, 0f, 0f), new float3(1f, 0f, 0f), -1f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        // ---- 回归：Circle XY/XZ 大非活动轴差 → 法线该轴=0、命中位置该轴=起点 ----

        [Test]
        public void Circle_XY_XZ_InactiveAxisDifference()
        {
            var circle = Collider.Circle(2f);

            // XY：忽略 z。起点 z=500、目标中心 z=0 → 法线 z=0、命中位置 z=起点 z=500。
            bool hit = CollisionCastMath.Cast(circle, BodyPose.Identity, CollisionDimension.XY,
                new float3(-5f, 0f, 500f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);
            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol));
            AssertVec3(point, new float3(-2f, 0f, 500f), "XY point keeps origin z");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "XY normal z=0");

            // XZ：忽略 y。起点 y=900、目标中心 y=0 → 法线 y=0、命中位置 y=起点 y=900。
            hit = CollisionCastMath.Cast(circle, BodyPose.Identity, CollisionDimension.XZ,
                new float3(-5f, 900f, 0f), new float3(1f, 0f, 0f), 100f, 0.5f,
                null, 0, out distance, out point, out normal);
            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol));
            AssertVec3(point, new float3(-2f, 900f, 0f), "XZ point keeps origin y");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "XZ normal y=0");
        }

        // ---- 回归：Box 正面终点恰好接触 / 短 0.001 未命中 ----

        [Test]
        public void Box_FrontFace_EndpointExactlyHits_Short0001Misses()
        {
            var box = Collider.Box(new float3(1f, 1f, 1f));

            // 正面（-X 面，x=-1）：扫掠球 r=0.5 自 (-4,0,0) 沿 +X，中心行程 2.5 时距正面 0.5=r 相切。
            // maxDistance=2.5 恰含端点 → 命中；接触点 (-1,0,0)、法线 (-1,0,0)。
            bool hit = CollisionCastMath.Cast(box, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-4f, 0f, 0f), new float3(1f, 0f, 0f), 2.5f, 0.5f,
                null, 0, out float distance, out float3 point, out float3 normal);
            Assert.That(hit, Is.True);
            Assert.That(distance, Is.EqualTo(2.5f).Within(Tol));
            AssertVec3(point, new float3(-1f, 0f, 0f), "box front contact point");
            AssertVec3(normal, new float3(-1f, 0f, 0f), "box front normal");

            // 短 0.001（maxDistance=2.499）→ 未命中。
            hit = CollisionCastMath.Cast(box, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(-4f, 0f, 0f), new float3(1f, 0f, 0f), 2.499f, 0.5f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }

        // ---- 回归：远距离球擦边（大坐标）应 miss ----

        [Test]
        public void DistantSphere_GrazeMiss()
        {
            // 球心 (10000, 2.1, 0)、R=1；扫掠球 r=1；扫掠线沿 +X 在 y=0,z=0 → 垂距 2.1 > R+r=2.0 → miss。
            var sphere = Collider.Sphere(1f, new float3(10000f, 2.1f, 0f));
            bool hit = CollisionCastMath.Cast(sphere, BodyPose.Identity, CollisionDimension.XYZ,
                new float3(0f, 0f, 0f), new float3(1f, 0f, 0f), 20000f, 1f,
                null, 0, out _, out _, out _);
            Assert.That(hit, Is.False);
        }
    }
}
