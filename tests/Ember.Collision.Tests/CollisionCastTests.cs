#if UNITY_5_3_OR_NEWER
// ============================================================================
// CollisionCastTests —— 扫掠（SphereCast/CircleCast）回归，真实 Unity 宿主级。
// 走 ECSManager + Ticker + CollisionSystemGroup 完整管线，经 World.TryQueryBatch
// 执行混合 SphereCast/CircleCast 批次，与独立解析预期对拍。整文件 UNITY 保护。
// 约定：Distance=扫掠中心行程；Position=目标表面接触点；Normal=外法线。
// 工厂参数序：SphereCast(origin, radius, direction, maxDistance, belongsToMask, exclude=default)；
// CircleCast(origin, radius, direction, maxDistance, belongsToMask, dimension, exclude=default)。
// ============================================================================
using System;
using System.Collections.Generic;
using Ember;
using Ember.Core;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine.TestTools;
using Collider = Ember.Collision.Collider;

namespace Ember.Collision.Tests
{
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public sealed class CollisionCastTests
    {
        private const float Dt = 1f / 60f;
        private const byte Participation = (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit);

        private ECSManager m_Manager;
        private int m_Ticker;
        private World m_World;
        private Entity m_ConfigEntity;
        private readonly List<(Entity Entity, Collider Shape, float3 Position, uint BelongsTo, bool Active)> m_Bodies =
            new List<(Entity, Collider, float3, uint, bool)>();

        [SetUp]
        public void SetUp()
        {
            m_Manager = new ECSManager();
            ECSManager.Active = m_Manager;
            m_Ticker = m_Manager.CreateTicker();
            m_Manager.GetTicker(m_Ticker).Register<CollisionSystemGroup>();
            m_Manager.Start();
            m_World = m_Manager.World;
            m_Bodies.Clear();
            m_ConfigEntity = m_World.GetOrCreateSingleton<CollisionConfig>();
            m_World.SetComponent(m_ConfigEntity, CollisionConfig.Default);
        }

        [TearDown]
        public void TearDown()
        {
            m_Manager?.Dispose();
            m_Manager = null;
            m_World = null;
            m_Bodies.Clear();
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private void Tick() => m_Manager.Tick(m_Ticker, Dt);

        private CollisionWorldView View => m_World.GetCollisionWorld();

        private void SetDimension(CollisionDimension dimension)
        {
            ref var cfg = ref m_World.GetComponent<CollisionConfig>(m_ConfigEntity);
            cfg.Dimension = dimension;
        }

        private Entity AddBody(float3 position, Collider shape, uint belongsTo = 1u, bool active = true)
        {
            byte flags = active ? Participation : CollisionBody.EnabledBit;
            ComponentMask mask = new ComponentMask()
                .With<LocalToWorld>()
                .With<Collider>()
                .With<CollisionFilter>()
                .With<CollisionBody>()
                .With<CollisionState>()
                .With<BoundingVolume>();
            Entity e = m_World.CreateEntity(mask);
            m_World.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(position) });
            m_World.SetComponent(e, shape);
            m_World.SetComponent(e, new CollisionFilter(belongsTo, ~0u));
            m_World.SetComponent(e, new CollisionBody { Self = e, Flags = flags });
            m_World.SetComponent(e, default(CollisionState));
            m_World.SetComponent(e, default(BoundingVolume));
            m_Bodies.Add((e, shape, position, belongsTo, active));
            return e;
        }

        private bool RunBatch(CollisionBatchQuery[] queries, int maxHits,
            out CollisionBatchHit[] hits, out CollisionBatchResult[] results)
        {
            int hitLength = queries.Length * maxHits;
            var qa = new NativeArray<CollisionBatchQuery>(queries.Length, Allocator.TempJob);
            var ha = new NativeArray<CollisionBatchHit>(hitLength, Allocator.TempJob);
            var ra = new NativeArray<CollisionBatchResult>(queries.Length, Allocator.TempJob);
            try
            {
                for (int i = 0; i < queries.Length; i++) qa[i] = queries[i];
                bool ok = m_World.TryQueryBatch(qa, maxHits, ha, ra);
                hits = new CollisionBatchHit[hitLength];
                for (int i = 0; i < hitLength; i++) hits[i] = ha[i];
                results = new CollisionBatchResult[queries.Length];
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

        private static bool IsEligible(in Entity entity, uint belongsTo, bool active, uint mask, Entity exclude)
        {
            if (!active) return false;
            if ((belongsTo & mask) == 0) return false;
            if (exclude.Index >= 0 && exclude.Version > 0 &&
                entity.Index == exclude.Index && entity.Version == exclude.Version)
                return false;
            return true;
        }

        private static void SortHits(List<CollisionBatchHit> hits)
        {
            hits.Sort((a, b) =>
            {
                int c = a.Distance.CompareTo(b.Distance);
                if (c != 0) return c;
                c = a.Entity.Index.CompareTo(b.Entity.Index);
                if (c != 0) return c;
                return a.Entity.Version.CompareTo(b.Entity.Version);
            });
        }

        private static void AssertVecNear(in float3 actual, in float3 expected, string message, float eps = 1e-3f)
        {
            Assert.That(math.length(actual - expected), Is.LessThanOrEqualTo(eps),
                message + " actual=" + actual + " expected=" + expected);
        }

        private static void AssertHitNear(in CollisionBatchHit actual, in CollisionBatchHit expected, string message)
        {
            Assert.AreEqual(expected.Entity, actual.Entity, message + " entity");
            Assert.That(math.abs(actual.Distance - expected.Distance), Is.LessThanOrEqualTo(1e-3f),
                message + " distance actual=" + actual.Distance + " expected=" + expected.Distance);
            AssertVecNear(actual.Position, expected.Position, message + " position");
            AssertVecNear(actual.Normal, expected.Normal, message + " normal");
        }

        private static CollisionBatchHit Hit(Entity e, float distance, float3 position, float3 normal)
            => new CollisionBatchHit { Entity = e, Distance = distance, Position = position, Normal = normal };

        // 解析球扫掠（XYZ）/ 圆扫掠（2D）单体内预期：返回按行程排序、截断到 K 的命中列表。
        // 独立实现，不调用 CollisionCastMath。
        private static List<CollisionBatchHit> CastSphereOracles(
            float3 origin, float3 direction, float maxDistance, float radius,
            uint mask, Entity exclude,
            List<(Entity Entity, float3 Center, float Radius, uint BelongsTo, bool Active)> bodies)
        {
            var hits = new List<CollisionBatchHit>();
            float3 dir = math.normalizesafe(direction);
            for (int i = 0; i < bodies.Count; i++)
            {
                var b = bodies[i];
                if (!b.Active) continue;
                if ((b.BelongsTo & mask) == 0) continue;
                if (exclude.Index >= 0 && exclude.Version > 0 &&
                    b.Entity.Index == exclude.Index && b.Entity.Version == exclude.Version)
                    continue;

                float3 w = b.Center - origin;
                float tca = math.dot(w, dir);
                float d2 = math.dot(w, w) - tca * tca;
                float rr = (b.Radius + radius) * (b.Radius + radius);
                if (d2 > rr) continue; // 垂距过大，未命中

                float t;
                float3 point;
                float3 normal;
                if (tca < 0f)
                {
                    // 最近点在 t=0：仅当起点在膨胀体内（初始重叠）才算命中，行程 0。
                    if (math.lengthsq(origin - b.Center) > rr) continue;
                    t = 0f;
                    normal = math.normalizesafe(origin - b.Center, new float3(1f, 0f, 0f));
                    point = b.Center + b.Radius * normal;
                }
                else
                {
                    float thc = math.sqrt(rr - d2);
                    t = tca - thc;
                    if (t < 0f)
                    {
                        t = 0f;
                        normal = math.normalizesafe(origin - b.Center, new float3(1f, 0f, 0f));
                        point = b.Center + b.Radius * normal;
                    }
                    else if (t > maxDistance)
                    {
                        continue; // 超出最大行程
                    }
                    else
                    {
                        float3 sweepCenter = origin + t * dir;
                        normal = math.normalizesafe(sweepCenter - b.Center);
                        point = b.Center + normal * b.Radius;
                    }
                }

                hits.Add(new CollisionBatchHit
                {
                    Entity = b.Entity,
                    Distance = t,
                    Position = point,
                    Normal = normal,
                });
            }
            SortHits(hits);
            return hits;
        }

        private static void CompareCast(int queryIndex, int maxHits, CollisionBatchResult result,
            CollisionBatchHit[] hits, List<CollisionBatchHit> expected, string label)
        {
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, result.Status, label + " status");
            Assert.AreEqual(maxHits, result.Capacity, label + " capacity");
            int expectedCount = Math.Min(expected.Count, maxHits);
            Assert.AreEqual(expectedCount, result.Count, label + " count");
            Assert.AreEqual(expected.Count > maxHits, result.Truncated, label + " truncated");
            int offset = queryIndex * maxHits;
            for (int j = 0; j < expectedCount; j++)
                AssertHitNear(hits[offset + j], expected[j], label + " hit " + j);
        }

        // ------------------------------------------------------------------
        // 1. 混合批次：SphereCast(XYZ) + CircleCast(XY) 同批共存、各自独立预期
        // ------------------------------------------------------------------

        [Test]
        public void MixedBatch_SphereCastAndCircleCast_Ok()
        {
            Entity sphere = AddBody(new float3(4f, 0f, 0f), Collider.Sphere(1f), 1u);
            SetDimension(CollisionDimension.XY);
            Tick();
            // CircleCast 目标：XY 平面圆 R=1，中心 (4,0)；扫掠圆 r=0.5 沿 +X 自 (-? ) 起点 (0,0,0)。
            // 膨胀半径 R+r=1.5；中心行程 t = 4 - 1.5 = 2.5；接触点 (3,0,0)，外法线 (-1,0,0)。
            var sphereCast = CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            var circleCast = CollisionBatchQuery.CircleCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, CollisionDimension.XY);

            Assert.IsTrue(RunBatch(new[] { sphereCast, circleCast }, 2,
                out CollisionBatchHit[] hits, out CollisionBatchResult[] results));

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status, "sphereCast status");
            Assert.AreEqual(1, results[0].Count, "sphereCast count");
            Assert.AreEqual(sphere, hits[0].Entity, "sphereCast entity");
            Assert.That(math.abs(hits[0].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f), "sphereCast distance");
            AssertVecNear(hits[0].Position, new float3(3f, 0f, 0f), "sphereCast point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "sphereCast normal");

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[1].Status, "circleCast status");
            Assert.AreEqual(1, results[1].Count, "circleCast count");
            Assert.AreEqual(sphere, hits[2].Entity, "circleCast entity");
            Assert.That(math.abs(hits[2].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f), "circleCast distance");
            AssertVecNear(hits[2].Position, new float3(3f, 0f, 0f), "circleCast point");
            AssertVecNear(hits[2].Normal, new float3(-1f, 0f, 0f), "circleCast normal");
        }

        // ------------------------------------------------------------------
        // 2. 过滤：掩码 / 非激活 / 有效排除 / stale 版本
        // ------------------------------------------------------------------

        [Test]
        public void SphereCast_RespectsMaskActiveExclude()
        {
            Entity a = AddBody(new float3(4f, 0f, 0f), Collider.Sphere(1f), 1u);
            Entity b = AddBody(new float3(4f, 0f, 0f), Collider.Sphere(1f), 2u);
            Entity c = AddBody(new float3(4f, 0f, 0f), Collider.Sphere(1f), 1u, active: false);
            Entity d = AddBody(new float3(5f, 0f, 0f), Collider.Sphere(1f), 1u);
            Tick();

            var q = CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);

            // mask1：命中 active 的 a（行程 2.5）与 d（行程 3.5），按行程升序；b（layer2）、c（inactive）被过滤。
            Assert.IsTrue(RunBatch(new[] { q }, 4, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(a, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.AreEqual(d, hits[1].Entity);
            Assert.That(math.abs(hits[1].Distance - 3.5f), Is.LessThanOrEqualTo(1e-3f));

            // 有效实体排除 a → 只剩 d。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, a) }, 4,
                out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(d, hits[0].Entity);

            // mask2 → 只剩 b。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 2u) }, 4,
                out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(b, hits[0].Entity);

            // stale（同 Index 不同 Version）不排除 a。
            var stale = new Entity(a.Index, a.Version + 1);
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, stale) }, 4,
                out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.AreEqual(a, hits[0].Entity);
            Assert.AreEqual(d, hits[1].Entity);
        }

        // ------------------------------------------------------------------
        // 3. K=1 最近 + 截断；K=2 排序完整
        // ------------------------------------------------------------------

        [Test]
        public void SphereCast_K1_NearestTruncates_K2_SortedComplete()
        {
            Entity near = AddBody(new float3(2f, 0f, 0f), Collider.Sphere(1f), 1u);
            Entity far = AddBody(new float3(5f, 0f, 0f), Collider.Sphere(1f), 1u);
            Tick();

            var q = CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);

            // K=1：仅最近（near 行程 0.5），且 Truncated=true（还有 far 未报）。
            Assert.IsTrue(RunBatch(new[] { q }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(1, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
            Assert.AreEqual(near, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 0.5f), Is.LessThanOrEqualTo(1e-3f));

            // K=2：按行程升序完整报出 near(0.5)、far(3.5)，不截断。
            Assert.IsTrue(RunBatch(new[] { q }, 2, out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(near, hits[0].Entity);
            Assert.AreEqual(far, hits[1].Entity);
        }

        // ------------------------------------------------------------------
        // 4. 非法参数：InvalidParameter 隔离，批次继续
        // ------------------------------------------------------------------

        [Test]
        public void InvalidParams_InvalidParameter_Isolated()
        {
            Entity sphere = AddBody(new float3(4f, 0f, 0f), Collider.Sphere(1f), 1u);
            Tick();

            var validSphere = CollisionBatchQuery.SphereCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            var zeroDir = CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, float3.zero, 10f, 1u);
            var negRadius = CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), -0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            var negMaxDist = CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), -1f, 1u);
            var nanOrigin = CollisionBatchQuery.SphereCast(
                new float3(float.NaN, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            var badDim = CollisionBatchQuery.CircleCast(
                new float3(0f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, (CollisionDimension)99);

            var queries = new[] { validSphere, zeroDir, negRadius, negMaxDist, nanOrigin, badDim };
            Assert.IsTrue(RunBatch(queries, 2, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status, "valid sphere");
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(sphere, hits[0].Entity);
            for (int i = 1; i <= 5; i++)
            {
                Assert.AreEqual(CollisionBatchQueryStatus.InvalidParameter, results[i].Status, "query " + i);
                Assert.AreEqual(0, results[i].Count, "query " + i);
                Assert.AreEqual(2, results[i].Capacity, "query " + i);
                Assert.IsFalse(results[i].Truncated, "query " + i);
            }
        }

        // ------------------------------------------------------------------
        // 5. 随机球对照解析（种子 20261215）
        // ------------------------------------------------------------------

        [Test]
        public void RandomSphere_AnalyticMatch()
        {
            const int BodyCount = 64;
            const int QueryCount = 256;
            const int MaxHits = 4;
            var rng = new System.Random(20261215);

            var bodies = new List<(Entity Entity, float3 Center, float Radius, uint BelongsTo, bool Active)>(BodyCount);
            for (int i = 0; i < BodyCount; i++)
            {
                float3 center = new float3(
                    (float)(rng.NextDouble() * 20.0 - 2.0),
                    (float)(rng.NextDouble() * 12.0 - 6.0),
                    (float)(rng.NextDouble() * 12.0 - 6.0));
                float radius = 0.3f + (float)(rng.NextDouble() * 1.2);
                uint belongsTo = (uint)(1 << (i % 4));
                bool active = (i % 9) != 4;
                Entity e = AddBody(center, Collider.Sphere(radius), belongsTo, active);
                bodies.Add((e, center, radius, belongsTo, active));
            }
            Tick();

            var queries = new CollisionBatchQuery[QueryCount];
            var oracles = new List<CollisionBatchHit>[QueryCount];
            for (int i = 0; i < QueryCount; i++)
            {
                float3 origin = new float3(
                    (float)(rng.NextDouble() * 24.0 - 2.0),
                    (float)(rng.NextDouble() * 16.0 - 8.0),
                    (float)(rng.NextDouble() * 16.0 - 8.0));
                float3 dir = new float3(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0));
                if (math.lengthsq(dir) < 0.05f) dir = new float3(1f, 0.25f, -0.5f);
                float radius = 0.25f + (float)(rng.NextDouble() * 0.75f);
                float maxDistance = 20f;
                uint mask = (uint)(1 << (i % 4));
                Entity exclude = (i % 5 == 0) ? bodies[(i * 7) % BodyCount].Entity : default;
                queries[i] = CollisionBatchQuery.SphereCast(origin, radius, dir, maxDistance, mask, exclude);
                oracles[i] = CastSphereOracles(origin, dir, maxDistance, radius, mask, exclude, bodies);
            }

            Assert.IsTrue(RunBatch(queries, MaxHits, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(QueryCount, results.Length);
            for (int i = 0; i < QueryCount; i++)
                CompareCast(i, MaxHits, results[i], hits, oracles[i], "random sphere q=" + i);
        }

        // ------------------------------------------------------------------
        // 6. 初始重叠：行程 0、point=目标表面点、normal 指向 origin
        // ------------------------------------------------------------------

        [Test]
        public void SphereCast_StartOverlap_ZeroDistance()
        {
            Entity sphere = AddBody(float3.zero, Collider.Sphere(2f), 1u);
            Tick();

            // 起点 (-1,0,0) 在膨胀球（R+r=2.5）内：初始重叠 → distance=0、point=目标表面点、normal=(-1,0,0)。
            var q = CollisionBatchQuery.SphereCast(
                new float3(-1f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            Assert.IsTrue(RunBatch(new[] { q }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(sphere, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance), Is.LessThanOrEqualTo(1e-4f));
            AssertVecNear(hits[0].Position, new float3(-2f, 0f, 0f), "overlap point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "overlap normal");
        }

        // ------------------------------------------------------------------
        // 7. 相切命中 + 端点命中 / 短程未命中
        // ------------------------------------------------------------------

        [Test]
        public void SphereCast_TangentAndEndpoint()
        {
            Entity sphere = AddBody(float3.zero, Collider.Sphere(2f), 1u);
            Tick();

            // 中心扫掠相切：t=2.5（= R+r）。maxDistance=2.5 含端点 → 命中；2.4 → 未命中。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 2.5f, 1u) }, 1,
                out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(1, results[0].Count);
            Assert.That(math.abs(hits[0].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(-2f, 0f, 0f), "tangent point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "tangent normal");

            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 2.4f, 1u) }, 1,
                out hits, out results));
            Assert.AreEqual(0, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
        }

        // ------------------------------------------------------------------
        // 8. CircleCast XY：方向平面投影归一化 + 无效轴大坐标（棱柱语义）
        // ------------------------------------------------------------------

        [Test]
        public void CircleCast_XY_DirectionProjection_LargeInactiveAxis()
        {
            SetDimension(CollisionDimension.XY);
            Entity circle = AddBody(new float3(0f, 0f, 500f), Collider.Circle(2f), 1u);
            Tick();

            // 方向 (3,0,100) 投影到 XY 归一化为 (1,0,0)；起点 z=500 为棱柱无效轴，point 保留 z=500。
            // 圆 R=2、扫掠 r=0.5 → 膨胀 2.5；沿 +X 自 (-5,0,500) 行程 2.5 触面，接触点 (-2,0,500)，法线 (-1,0,0)。
            var q = CollisionBatchQuery.CircleCast(
                new float3(-5f, 0f, 500f), 0.5f, new float3(3f, 0f, 100f), 10f, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { q }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(circle, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(-2f, 0f, 500f), "projection point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "projection normal");
        }

        // ------------------------------------------------------------------
        // 9. CircleCast XZ：平面语义 + 无效轴（y）大坐标
        // ------------------------------------------------------------------

        [Test]
        public void CircleCast_XZ_PlaneSemantics()
        {
            SetDimension(CollisionDimension.XZ);
            Entity circle = AddBody(new float3(0f, 999f, 0f), Collider.Circle(2f), 1u);
            Tick();

            // XZ 平面忽略 y：起点 (-5,999,0)、方向 (1,0,0) 沿 +X，行程 2.5 触面。
            // point 保留 y=999；法线在平面内为 (-1,0,0)。
            var q = CollisionBatchQuery.CircleCast(
                new float3(-5f, 999f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, CollisionDimension.XZ);
            Assert.IsTrue(RunBatch(new[] { q }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(circle, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 2.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(-2f, 999f, 0f), "xz point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "xz normal");
        }

        // ------------------------------------------------------------------
        // 10. 胶囊(XYZ)/Box2D/Polygon2D(XY) 解析对照（混合批次）
        // ------------------------------------------------------------------

        [Test]
        public void Capsule_Box2D_Polygon2D_Analytic()
        {
            Entity capsule = AddBody(float3.zero, Collider.Capsule(1f, 2f, 1), 1u);
            SetDimension(CollisionDimension.XY);
            float3[] verts =
            {
                new float3(0f, -1f, 0f),
                new float3(2f, -1f, 0f),
                new float3(2f, 1f, 0f),
                new float3(0f, 1f, 0f),
            };
            int start = m_World.AppendVertices(verts);
            Entity polygon = AddBody(float3.zero, Collider.Polygon2D(start, 4), 2u);
            // Box2D 单独一批（与 Polygon2D 同维但形状不同），用独立批次验证。
            Tick();

            // 胶囊（XYZ，轴=Y 段）：扫掠球 r=0.5 自 (-5,0,0) 沿 +X，行程 3.5 触圆柱面，点 (-1,0,0)，法线 (-1,0,0)。
            var capsuleQ = CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            // Polygon2D（XY 方形 [0,2]x[-1,1]）：扫掠圆 r=0.5 自 (-5,0) 沿 +X，行程 4.5 触左缘 x=0，点 (0,0,0)，法线 (-1,0,0)。
            var polyQ = CollisionBatchQuery.CircleCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 2u, CollisionDimension.XY);

            Assert.IsTrue(RunBatch(new[] { capsuleQ, polyQ }, 1,
                out CollisionBatchHit[] hits, out CollisionBatchResult[] results));

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status, "capsule status");
            Assert.AreEqual(1, results[0].Count, "capsule count");
            Assert.AreEqual(capsule, hits[0].Entity, "capsule entity");
            Assert.That(math.abs(hits[0].Distance - 3.5f), Is.LessThanOrEqualTo(1e-3f), "capsule distance");
            AssertVecNear(hits[0].Position, new float3(-1f, 0f, 0f), "capsule point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "capsule normal");

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[1].Status, "polygon status");
            Assert.AreEqual(1, results[1].Count, "polygon count");
            Assert.AreEqual(polygon, hits[1].Entity, "polygon entity");
            Assert.That(math.abs(hits[1].Distance - 4.5f), Is.LessThanOrEqualTo(1e-3f), "polygon distance");
            AssertVecNear(hits[1].Position, new float3(0f, 0f, 0f), "polygon point");
            AssertVecNear(hits[1].Normal, new float3(-1f, 0f, 0f), "polygon normal");

            // Box2D（XY half(1,1)）：扫掠圆 r=0.5 自 (-5,0) 沿 +X，行程 3.5 触左缘 x=-1，点 (-1,0,0)，法线 (-1,0,0)。
            Entity box2d = AddBody(float3.zero, Collider.Box2D(new float2(1f, 1f)), 4u);
            Tick();
            var boxQ = CollisionBatchQuery.CircleCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 4u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { boxQ }, 1, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(box2d, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 3.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(-1f, 0f, 0f), "box2d point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "box2d normal");
        }

        // ------------------------------------------------------------------
        // 11. 旋转盒（XYZ）：菱形截面角点接触
        // ------------------------------------------------------------------

        [Test]
        public void RotatedBox_CornerContact()
        {
            // 盒 half(1,1,1) 绕 Z 转 45°：XY 截面菱形，最左顶点 (-√2,0)。扫掠球 r=0.5 自 (-5,0,0) 沿 +X，
            // 中心到达距顶点 0.5 处相切：行程 4.5-√2，接触点 (-√2,0,0)，法线 (-1,0,0)。
            Entity box = AddBody(float3.zero, Collider.Box(new float3(1f, 1f, 1f)), 1u);
            ref var lw = ref m_World.GetComponent<LocalToWorld>(box);
            lw.Value = float4x4.RotateZ(math.PI / 4f);
            Tick();

            var q = CollisionBatchQuery.SphereCast(
                new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u);
            Assert.IsTrue(RunBatch(new[] { q }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(box, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - (4.5f - math.sqrt(2f))), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(-math.sqrt(2f), 0f, 0f), "corner point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "corner normal");
        }

        // ------------------------------------------------------------------
        // 12. 查询只读：不改候选对/接触计数
        // ------------------------------------------------------------------

        [Test]
        public void CastQueries_DoNotMutateWorldState()
        {
            AddBody(float3.zero, Collider.Sphere(1f), 1u);
            AddBody(new float3(1f, 0f, 0f), Collider.Sphere(1f), 1u);
            Tick();
            CollisionWorldView view = View;
            int pairsBefore = view.CandidatePairCount;
            int contactsBefore = view.ContactCount;

            var queries = new[]
            {
                CollisionBatchQuery.SphereCast(new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u),
                CollisionBatchQuery.CircleCast(new float3(-5f, 0f, 0f), 0.5f, new float3(1f, 0f, 0f), 10f, 1u, CollisionDimension.XY),
            };
            Assert.IsTrue(RunBatch(queries, 2, out _, out _));

            Assert.AreEqual(pairsBefore, view.CandidatePairCount, "candidate pairs unchanged");
            Assert.AreEqual(contactsBefore, view.ContactCount, "contacts unchanged");
        }
    }
}
#endif
