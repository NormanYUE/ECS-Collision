#if UNITY_5_3_OR_NEWER
// ============================================================================
// TransformSpatialIntegrationTests —— 跨包集成回归测试（Unity PlayMode）。
// 单个 ECSManager、同一 ticker 依序注册 MotionSystemGroup →
// TransformSystemGroup → CollisionSystemGroup → SpatialSystemGroup；父实体带
// LinearVelocity，子实体带 ParentComponent + Collider.Sphere，子不手写
// LocalToWorld（由 TransformSystemGroup 同 Tick 托管）。验证真实调用链：
// 父运动 → 子 LocalToWorld / WorldBounds 到新位置 → SpatialTreeView.QueryBatch
// (Sphere) 与 CollisionWorldView.TryQueryBatch (OverlapAabb / 精确 Raycast)
// 命中新位置 → 下一步仍命中（DistanceSq==0 捕获滞后位置）/ 逐请求排除自身 /
// mask=0 / maxHits=0 截断语义。表现层未注册：模拟与显示隔离。
// 整文件用 UNITY_5_3_OR_NEWER 保护（native .NET CLI 空编译，Unity Test Runner
// 执行）。逐请求命中一律按 i * K 切片访问（请求 i 的命中从 hits[i * K] 起）。
// ============================================================================
using Ember;
using Ember.Core;
using Ember.Collision;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using Collider = Ember.Collision.Collider;

namespace Ember.Collision.Tests
{
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public sealed class TransformSpatialIntegrationTests
    {
        private const float Dt = 1f / 60f;
        private const float Radius = 0.5f;
        private const int K = 4;

        private ECSManager m_Manager;
        private int m_Ticker;
        private World m_World;
        private Entity m_Parent;
        private Entity m_Child;

        [SetUp]
        public void SetUp()
        {
            m_Manager = new ECSManager();
            ECSManager.Active = m_Manager;
            m_Ticker = m_Manager.CreateTicker();
            var ticker = m_Manager.GetTicker(m_Ticker);
            ticker.Register<MotionSystemGroup>();
            ticker.Register<TransformSystemGroup>();
            ticker.Register<CollisionSystemGroup>();
            ticker.Register<SpatialSystemGroup>();
            m_Manager.Start();
            m_World = m_Manager.World;

            // 单例写完整默认值（零值单例 Dimension=XY 会让碰撞不正常）
            m_World.SetComponent(m_World.GetOrCreateSingleton<CollisionConfig>(), CollisionConfig.Default);

            // 父：速度实体（无 Collider，不进碰撞管线）
            m_Parent = m_World.CreateEntity();
            m_World.AddComponent(m_Parent, new LocalTransform(float3.zero, quaternion.identity, 1f));
            m_World.AddComponent(m_Parent, new LinearVelocity(new float3(6f, 0f, 0f)));

            // 子：ParentComponent + Collider.Sphere；LocalToWorld / 碰撞组件 / WorldBounds 均由系统补齐
            m_Child = m_World.CreateEntity();
            m_World.AddComponent(m_Child, new LocalTransform(float3.zero, quaternion.identity, 1f));
            m_World.AddComponent(m_Child, new ParentComponent { Entity = m_Parent, Tag = 0 });
            m_World.AddComponent(m_Child, Collider.Sphere(Radius));
        }

        [TearDown]
        public void TearDown()
        {
            m_Manager?.Dispose(); // Dispose 会在 Active == this 时清除 Active
            m_Manager = null;
            m_World = null;
        }

        private void Tick() => m_Manager.Tick(m_Ticker, Dt);

        // ------------------------------------------------------------------
        // 测试 1：第一 Tick —— 父运动、子托管矩阵/包围盒、空间树命中 + 逐请求排除
        // ------------------------------------------------------------------
        [Test]
        public void FirstTick_ParentMotion_SpatialBatch_HitAndExclude()
        {
            Tick();
            float3 expected = new float3(6f * Dt, 0f, 0f);

            // 父运动：MovementSystem 同 Tick 积分 LocalTransform（无 WorldTime 单例时 dt 取 ctx.DeltaTime）
            ref var parentLt = ref m_World.GetComponent<LocalTransform>(m_Parent);
            AssertNear(parentLt.Position, expected, "parent LocalTransform.Position");

            // 子 LocalToWorld 由 TransformSystemGroup 托管：parentWorld * local，同 Tick 生效
            ref var childL2W = ref m_World.GetComponent<LocalToWorld>(m_Child);
            AssertNear(childL2W.Position, expected, "child LocalToWorld.Position");

            // WorldBounds：WorldBoundsSystem 由 LocalToWorld + BoundingVolume 换算
            ref var wb = ref m_World.GetComponent<WorldBounds>(m_Child);
            AssertNear(wb.Center, expected, "child WorldBounds.Center");
            AssertNear(wb.Extents, new float3(Radius), "child WorldBounds.Extents");

            // SpatialTreeView.QueryBatch：球查询命中新位置；逐请求 Exclude 自身 → 0 命中
            var reqs = new[]
            {
                SpatialQueryRequest.Sphere(expected, Radius),
                SpatialQueryRequest.Sphere(expected, Radius, m_Child),
            };
            RunSpatialBatch(reqs, K, out var hits, out var counts, out var truncated);
            Assert.That(counts[0], Is.EqualTo(1));
            Assert.That(truncated[0], Is.False);
            Assert.That(hits[0 * K].Entity, Is.EqualTo(m_Child));
            Assert.That(hits[0 * K].DistanceSq, Is.EqualTo(0f).Within(1e-6f));
            Assert.That(counts[1], Is.EqualTo(0));
            Assert.That(truncated[1], Is.False);

            // maxHits=0：不写命中，counts 恒 0，仅经 truncated 报告有命中
            RunSpatialBatch(new[] { SpatialQueryRequest.Sphere(expected, Radius) }, 0,
                out var h0, out var c0, out var t0);
            Assert.That(c0[0], Is.EqualTo(0));
            Assert.That(t0[0], Is.True);
        }

        // ------------------------------------------------------------------
        // 测试 2：第二 Tick —— 碰撞批量仍命中、排除自身、mask=0、maxHits=0
        // ------------------------------------------------------------------
        [Test]
        public void SecondTick_CollisionBatch_StillHit_Exclude_Mask0_MaxHits0()
        {
            Tick();
            Tick();
            float3 expected = new float3(12f * Dt, 0f, 0f);

            // 下一步仍命中：树元素原地更新到新位置；DistanceSq==0 捕获滞后旧位置
            RunSpatialBatch(new[] { SpatialQueryRequest.Sphere(expected, Radius) }, K,
                out var sh, out var sc, out var st);
            Assert.That(sc[0], Is.EqualTo(1));
            Assert.That(sh[0 * K].Entity, Is.EqualTo(m_Child));
            Assert.That(sh[0 * K].DistanceSq, Is.EqualTo(0f).Within(1e-6f));
            Assert.That(st[0], Is.False);

            CollisionWorldView view = m_World.GetCollisionWorld();
            Assert.That(view.IsQueryReady, Is.True);

            // OverlapAabb（宽相语义）+ 精确 Raycast 命中新位置；排除自身 → 0；mask=0 → 0
            float3 rayOrigin = expected - new float3(1.5f, 0f, 0f);
            Aabb bounds = new Aabb(expected - new float3(0.6f), expected + new float3(0.6f));
            var queries = new[]
            {
                CollisionBatchQuery.OverlapAabb(bounds, 1u),
                CollisionBatchQuery.Raycast(rayOrigin, new float3(1f, 0f, 0f), 3f, 1u),
                CollisionBatchQuery.OverlapAabb(bounds, 1u, m_Child),
                CollisionBatchQuery.OverlapAabb(bounds, 0u),
            };
            bool ok = RunCollisionBatch(queries, K, out var hits, out var results);
            Assert.That(ok, Is.True);
            for (int i = 0; i < results.Length; i++)
                Assert.That(results[i].Status, Is.EqualTo(CollisionBatchQueryStatus.Ok));

            Assert.That(results[0].Count, Is.EqualTo(1));
            Assert.That(hits[0 * K].Entity, Is.EqualTo(m_Child));
            Assert.That(results[1].Count, Is.EqualTo(1));
            Assert.That(hits[1 * K].Entity, Is.EqualTo(m_Child));
            // 精确射线：起点距球心 1.5、半径 0.5 → 命中距离 1.0，命中点在世界表面，法线指向射线来向
            Assert.That(hits[1 * K].Distance, Is.EqualTo(1f).Within(1e-4f));
            AssertNear(hits[1 * K].Position, expected - new float3(0.5f, 0f, 0f), "raycast hit Position");
            AssertNear(hits[1 * K].Normal, new float3(-1f, 0f, 0f), "raycast hit Normal");
            Assert.That(results[2].Count, Is.EqualTo(0)); // 排除自身
            Assert.That(results[3].Count, Is.EqualTo(0)); // mask=0 不匹配任何层

            // maxHits=0：不遍历，合法请求 Ok / Count 0 / Truncated false
            RunCollisionBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, 1u) }, 0,
                out var h0, out var r0);
            Assert.That(r0[0].Status, Is.EqualTo(CollisionBatchQueryStatus.Ok));
            Assert.That(r0[0].Count, Is.EqualTo(0));
            Assert.That(r0[0].Truncated, Is.False);
        }

        // ------------------------------------------------------------------
        // helpers（NativeArray TempJob + finally 释放；结果拷贝为托管数组再断言）
        // ------------------------------------------------------------------

        private static void AssertNear(float3 actual, float3 expected, string what) =>
            Assert.That(math.all(math.abs(actual - expected) <= 1e-4f), Is.True,
                what + ": actual=" + actual + " expected=" + expected);

        private void RunSpatialBatch(SpatialQueryRequest[] requests, int maxHits,
            out SpatialQueryHit[] hits, out int[] counts, out bool[] truncated)
        {
            var reqs = new NativeArray<SpatialQueryRequest>(requests.Length, Allocator.TempJob);
            var hs = new NativeArray<SpatialQueryHit>(requests.Length * maxHits, Allocator.TempJob);
            var cs = new NativeArray<int>(requests.Length, Allocator.TempJob);
            var ts = new NativeArray<bool>(requests.Length, Allocator.TempJob);
            try
            {
                for (int i = 0; i < requests.Length; i++) reqs[i] = requests[i];
                m_World.GetSpatialTree().QueryBatch(reqs, maxHits, hs, cs, ts);
                hits = new SpatialQueryHit[hs.Length];
                counts = new int[requests.Length];
                truncated = new bool[requests.Length];
                for (int i = 0; i < hs.Length; i++) hits[i] = hs[i];
                for (int i = 0; i < requests.Length; i++)
                {
                    counts[i] = cs[i];
                    truncated[i] = ts[i];
                }
            }
            finally
            {
                reqs.Dispose();
                hs.Dispose();
                cs.Dispose();
                ts.Dispose();
            }
        }

        private bool RunCollisionBatch(CollisionBatchQuery[] queries, int maxHits,
            out CollisionBatchHit[] hits, out CollisionBatchResult[] results)
        {
            var qa = new NativeArray<CollisionBatchQuery>(queries.Length, Allocator.TempJob);
            var ha = new NativeArray<CollisionBatchHit>(queries.Length * maxHits, Allocator.TempJob);
            var ra = new NativeArray<CollisionBatchResult>(queries.Length, Allocator.TempJob);
            try
            {
                for (int i = 0; i < queries.Length; i++) qa[i] = queries[i];
                bool ok = m_World.TryQueryBatch(qa, maxHits, ha, ra);
                hits = new CollisionBatchHit[ha.Length];
                results = new CollisionBatchResult[queries.Length];
                for (int i = 0; i < ha.Length; i++) hits[i] = ha[i];
                for (int i = 0; i < queries.Length; i++) results[i] = ra[i];
                return ok;
            }
            finally
            {
                qa.Dispose();
                ha.Dispose();
                ra.Dispose();
            }
        }
    }
}
#endif
