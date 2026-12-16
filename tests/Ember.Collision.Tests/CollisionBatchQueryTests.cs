#if UNITY_5_3_OR_NEWER
// ============================================================================
// CollisionBatchQueryTests —— 批量空间查询的真实 Unity 宿主级测试。
// 使用 ECSManager + Ticker + CollisionSystemGroup 的完整碰撞管线驱动 Tick，
// 然后通过 World.TryQueryBatch 在同一批次中执行 OverlapAabb / Nearest /
// Raycast / ShapeRange 请求，并与旧 API / 暴力遍历结果对拍。
// 整文件用 UNITY_5_3_OR_NEWER 保护（dotnet CLI 空编译，Unity Test Runner 执行）。
// ============================================================================
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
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
    public sealed class CollisionBatchQueryTests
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

        private void SetMaxCandidatePairs(int value)
        {
            ref var cfg = ref m_World.GetComponent<CollisionConfig>(m_ConfigEntity);
            cfg.MaxCandidatePairs = value;
        }

        private Entity AddBody(
            float3 position,
            Collider shape,
            uint belongsTo = 1u,
            bool active = true)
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

        private bool RunBatch(
            CollisionBatchQuery[] queries,
            int maxHits,
            out CollisionBatchHit[] hits,
            out CollisionBatchResult[] results)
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

        private static BodyPose PoseAt(float3 position)
        {
            BodyPose pose = BodyPose.Identity;
            pose.Position = position;
            return pose;
        }

        private static bool IsEligible(
            in Entity entity, uint belongsTo, bool active, uint mask, Entity exclude)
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

        private List<CollisionBatchHit> BruteNearest(
            float3 point, uint mask, CollisionDimension dimension, Entity exclude)
        {
            var hits = new List<CollisionBatchHit>();
            for (int i = 0; i < m_Bodies.Count; i++)
            {
                var b = m_Bodies[i];
                if (!IsEligible(b.Entity, b.BelongsTo, b.Active, mask, exclude)) continue;
                float3 center = PoseAt(b.Position).TransformPoint(b.Shape.Params.Center);
                float dx = point.x - center.x;
                float dy = point.y - center.y;
                float dz = point.z - center.z;
                float distSq;
                if (dimension == CollisionDimension.XY) distSq = dx * dx + dy * dy;
                else if (dimension == CollisionDimension.XZ) distSq = dx * dx + dz * dz;
                else distSq = dx * dx + dy * dy + dz * dz;
                hits.Add(new CollisionBatchHit
                {
                    Entity = b.Entity,
                    Distance = math.sqrt(distSq),
                    Position = center,
                    Normal = float3.zero,
                });
            }
            SortHits(hits);
            return hits;
        }

        private List<CollisionBatchHit> BruteRaycast(
            float3 origin,
            float3 direction,
            float maxDistance,
            uint mask,
            CollisionDimension dimension,
            Entity exclude)
        {
            var hits = new List<CollisionBatchHit>();
            float lengthSq = math.lengthsq(direction);
            float3 unitDir = direction * math.rsqrt(lengthSq);
            for (int i = 0; i < m_Bodies.Count; i++)
            {
                var b = m_Bodies[i];
                if (!IsEligible(b.Entity, b.BelongsTo, b.Active, mask, exclude)) continue;
                if (b.Shape.Type == ShapeType.Polygon2D) continue;
                if (ShapeQuery.Raycast(b.Shape, PoseAt(b.Position), dimension, origin, unitDir, maxDistance,
                        out float distance, out float3 point, out float3 normal))
                {
                    if (math.isnan(distance)) continue;
                    hits.Add(new CollisionBatchHit
                    {
                        Entity = b.Entity,
                        Distance = distance,
                        Position = point,
                        Normal = normal,
                    });
                }
            }
            SortHits(hits);
            return hits;
        }

        private List<CollisionBatchHit> BruteShapeRange(
            float3 center, float radius, uint mask, CollisionDimension dimension, Entity exclude)
        {
            var hits = new List<CollisionBatchHit>();
            for (int i = 0; i < m_Bodies.Count; i++)
            {
                var b = m_Bodies[i];
                if (!IsEligible(b.Entity, b.BelongsTo, b.Active, mask, exclude)) continue;
                if (b.Shape.Type == ShapeType.Polygon2D) continue;
                float signedDistance = ShapeQuery.ClosestPoint(
                    b.Shape, PoseAt(b.Position), dimension, center,
                    out float3 closest, out float3 normal);
                if (!(signedDistance <= radius)) continue;
                hits.Add(new CollisionBatchHit
                {
                    Entity = b.Entity,
                    Distance = signedDistance,
                    Position = closest,
                    Normal = normal,
                });
            }
            SortHits(hits);
            return hits;
        }

        private static void CompareWithBrute(
            int queryIndex,
            int maxHits,
            CollisionBatchResult result,
            CollisionBatchHit[] hits,
            List<CollisionBatchHit> brute,
            string label)
        {
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, result.Status, label + " status");
            Assert.AreEqual(maxHits, result.Capacity, label + " capacity");
            int expectedCount = Math.Min(brute.Count, maxHits);
            Assert.AreEqual(expectedCount, result.Count, label + " count");
            Assert.AreEqual(brute.Count > maxHits, result.Truncated, label + " truncated");
            int offset = queryIndex * maxHits;
            for (int j = 0; j < expectedCount; j++)
                AssertHitNear(hits[offset + j], brute[j], label + " hit " + j);
        }

        // ------------------------------------------------------------------
        // 1. 未就绪 / 空场景 / 空集合 / maxHits == 0
        // ------------------------------------------------------------------

        [Test]
        public void NotReady_BeforeBroadphase_ReportsQueryNotReady()
        {
            var queries = new[]
            {
                CollisionBatchQuery.OverlapAabb(new Aabb(new float3(-1f, -1f, -1f), new float3(1f, 1f, 1f)), 1u),
            };

            bool ok = RunBatch(queries, 3, out _, out CollisionBatchResult[] results);
            Assert.IsFalse(ok);
            Assert.AreEqual(1, results.Length);
            Assert.AreEqual(CollisionBatchQueryStatus.QueryNotReady, results[0].Status);
            Assert.AreEqual(0, results[0].Count);
            Assert.AreEqual(3, results[0].Capacity);
            Assert.IsFalse(results[0].Truncated);

            // 单例已存在但尚未发布（未 Tick）仍为未就绪。
            CollisionWorldView view = m_World.EnsureCollisionWorld();
            Assert.IsFalse(view.IsQueryReady);
            ok = RunBatch(queries, 2, out _, out results);
            Assert.IsFalse(ok);
            Assert.AreEqual(CollisionBatchQueryStatus.QueryNotReady, results[0].Status);
            Assert.AreEqual(0, results[0].Count);
            Assert.AreEqual(2, results[0].Capacity);
            Assert.IsFalse(results[0].Truncated);
        }

        [Test]
        public void EmptyScene_AndEmptyBatch_AndZeroCapacity_ReturnOk()
        {
            Tick();
            CollisionWorldView view = View;
            Assert.IsTrue(view.IsQueryReady);
            Assert.AreEqual(0, view.BodyCount);

            var queries = new[]
            {
                CollisionBatchQuery.OverlapAabb(new Aabb(new float3(-1f, -1f, -1f), new float3(1f, 1f, 1f)), ~0u),
                CollisionBatchQuery.Nearest(float3.zero, ~0u),
                CollisionBatchQuery.Raycast(new float3(-1f, 0f, 0f), new float3(1f, 0f, 0f), 10f, ~0u),
                CollisionBatchQuery.ShapeRange(float3.zero, 1f, ~0u),
            };
            bool ok = RunBatch(queries, 4, out _, out CollisionBatchResult[] results);
            Assert.IsTrue(ok);
            for (int i = 0; i < results.Length; i++)
            {
                Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[i].Status, "query " + i);
                Assert.AreEqual(0, results[i].Count, "query " + i);
                Assert.AreEqual(4, results[i].Capacity, "query " + i);
                Assert.IsFalse(results[i].Truncated, "query " + i);
            }

            ok = RunBatch(new CollisionBatchQuery[0], 0, out CollisionBatchHit[] hits, out results);
            Assert.IsTrue(ok);
            Assert.AreEqual(0, hits.Length);
            Assert.AreEqual(0, results.Length);

            AddBody(float3.zero, Collider.Sphere(0.5f));
            Tick();
            Assert.AreEqual(1, View.BodyCount);
            ok = RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, ~0u) }, 0, out hits, out results);
            Assert.IsTrue(ok);
            Assert.AreEqual(0, hits.Length);
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(0, results[0].Count);
            Assert.AreEqual(0, results[0].Capacity);
            Assert.IsFalse(results[0].Truncated);
        }

        // ------------------------------------------------------------------
        // 2. OverlapAabb：与旧 API 一致、过滤/排除/截断、不写世界状态
        // ------------------------------------------------------------------

        [Test]
        public void OverlapAabb_MatchesLegacy_RespectsMaskActiveExcludeAndCapacity()
        {
            Entity a = AddBody(float3.zero, Collider.Sphere(1f), 1u);
            Entity b = AddBody(new float3(0.5f, 0f, 0f), Collider.Sphere(1f), 2u);
            Entity c = AddBody(new float3(0.6f, 0f, 0f), Collider.Sphere(1f), 1u, active: false);
            Entity d = AddBody(new float3(0.7f, 0f, 0f), Collider.Sphere(1f), 1u);
            Tick();

            CollisionWorldView view = View;
            Assert.AreEqual(4, view.BodyCount);
            int pairsBefore = view.CandidatePairCount;
            int contactsBefore = view.ContactCount;

            var bounds = new Aabb(new float3(-5f, -5f, -5f), new float3(5f, 5f, 5f));
            var legacy = new NativeList<Entity>(Allocator.Temp);
            try
            {
                Assert.IsTrue(view.OverlapAabb(bounds, 1u, ref legacy));
                Assert.AreEqual(2, legacy.Length, "legacy mask1");
                var legacySet = new HashSet<Entity>();
                for (int i = 0; i < legacy.Length; i++) legacySet.Add(legacy[i]);
                Assert.IsTrue(legacySet.Contains(a));
                Assert.IsTrue(legacySet.Contains(d));
                Assert.IsFalse(legacySet.Contains(b));
                Assert.IsFalse(legacySet.Contains(c));

                bool ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, 1u) }, 4,
                    out CollisionBatchHit[] hits, out CollisionBatchResult[] results);
                Assert.IsTrue(ok);
                Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
                Assert.AreEqual(2, results[0].Count);
                Assert.IsFalse(results[0].Truncated);
                var batchSet = new HashSet<Entity>();
                for (int i = 0; i < results[0].Count; i++)
                {
                    batchSet.Add(hits[i].Entity);
                    Assert.IsTrue(legacySet.Contains(hits[i].Entity), "batch entity must match legacy set");
                }
                Assert.IsTrue(batchSet.Contains(a));
                Assert.IsTrue(batchSet.Contains(d));

                // mask ~0：包含 B（layer2），排除 C（inactive）与 A 的 exclude 场景分别验证。
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u) }, 4,
                    out hits, out results);
                Assert.IsTrue(ok);
                Assert.AreEqual(3, results[0].Count);
                Assert.IsFalse(results[0].Truncated);
                batchSet.Clear();
                for (int i = 0; i < results[0].Count; i++) batchSet.Add(hits[i].Entity);
                Assert.IsTrue(batchSet.Contains(a));
                Assert.IsTrue(batchSet.Contains(b));
                Assert.IsTrue(batchSet.Contains(d));
                Assert.IsFalse(batchSet.Contains(c));

                // 有效实体排除：按完整 Entity 排除 A。
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u, a) }, 4,
                    out hits, out results);
                Assert.AreEqual(2, results[0].Count);
                batchSet.Clear();
                for (int i = 0; i < results[0].Count; i++) batchSet.Add(hits[i].Entity);
                Assert.IsFalse(batchSet.Contains(a));
                Assert.IsTrue(batchSet.Contains(b));
                Assert.IsTrue(batchSet.Contains(d));

                // 同 Index 不同 Version 的 stale 实体不排除 A。
                var stale = new Entity(a.Index, a.Version + 1);
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u, stale) }, 4,
                    out hits, out results);
                Assert.AreEqual(3, results[0].Count);
                batchSet.Clear();
                for (int i = 0; i < results[0].Count; i++) batchSet.Add(hits[i].Entity);
                Assert.IsTrue(batchSet.Contains(a));

                // default(Entity) 不排除任何实体。
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u, default(Entity)) }, 4,
                    out hits, out results);
                Assert.AreEqual(3, results[0].Count);

                // 截断：maxHits=2 → Count=2 / Truncated=true / Capacity=2；maxHits=3 → 完整。
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u) }, 2,
                    out hits, out results);
                Assert.IsTrue(ok);
                Assert.AreEqual(2, results[0].Count);
                Assert.AreEqual(2, results[0].Capacity);
                Assert.IsTrue(results[0].Truncated);
                batchSet.Clear();
                for (int i = 0; i < results[0].Count; i++)
                {
                    Assert.IsTrue(batchSet.Add(hits[i].Entity), "truncated hits must be distinct");
                    Assert.IsTrue(hits[i].Entity == a || hits[i].Entity == b || hits[i].Entity == d);
                }

                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, ~0u) }, 3,
                    out hits, out results);
                Assert.AreEqual(3, results[0].Count);
                Assert.IsFalse(results[0].Truncated);

                // 空包围盒：无命中且不截断。
                var empty = new Aabb(new float3(float.PositiveInfinity), new float3(float.NegativeInfinity));
                ok = RunBatch(new[] { CollisionBatchQuery.OverlapAabb(empty, ~0u) }, 4,
                    out hits, out results);
                Assert.IsTrue(ok);
                Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
                Assert.AreEqual(0, results[0].Count);
                Assert.IsFalse(results[0].Truncated);
            }
            finally
            {
                legacy.Dispose();
            }

            // 查询不修改世界状态。
            Assert.AreEqual(pairsBefore, View.CandidatePairCount);
            Assert.AreEqual(contactsBefore, View.ContactCount);
        }

        // ------------------------------------------------------------------
        // 3. Nearest：中心偏移、等距 Index/Version、截断、Truncated 准确性、Polygon center
        // ------------------------------------------------------------------

        [Test]
        public void Nearest_OrdersByCenterDistance_TieIndexVersion_AndTruncates()
        {
            Entity e1 = AddBody(new float3(5f, 0f, 0f), Collider.Sphere(0.1f));
            Entity e2 = AddBody(new float3(1f, 0f, 0f), Collider.Sphere(0.1f, new float3(0f, 0f, 2f)));
            Entity e3 = AddBody(new float3(2f, 0f, 0f), Collider.Sphere(0.1f, new float3(0f, 0f, 1f)));
            Entity e4 = AddBody(new float3(3f, 0f, 0f), Collider.Sphere(0.1f));
            Tick();

            CollisionBatchQuery q = CollisionBatchQuery.Nearest(float3.zero, 1u);
            Assert.IsTrue(RunBatch(new[] { q }, 3, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(3, results[0].Count);
            Assert.AreEqual(3, results[0].Capacity);
            Assert.IsTrue(results[0].Truncated);

            // E2/E3 等距 sqrt(5)，按 Entity.Index 升序；E4 距离 3；E1 距离 5 被截断。
            Assert.AreEqual(e2, hits[0].Entity);
            Assert.AreEqual(e3, hits[1].Entity);
            Assert.AreEqual(e4, hits[2].Entity);
            AssertVecNear(hits[0].Position, new float3(1f, 0f, 2f), "e2 center");
            AssertVecNear(hits[1].Position, new float3(2f, 0f, 1f), "e3 center");
            AssertVecNear(hits[2].Position, new float3(3f, 0f, 0f), "e4 center");
            Assert.That(math.abs(hits[0].Distance - math.sqrt(5f)), Is.LessThanOrEqualTo(1e-4f));
            Assert.That(math.abs(hits[1].Distance - math.sqrt(5f)), Is.LessThanOrEqualTo(1e-4f));
            Assert.That(math.abs(hits[2].Distance - 3f), Is.LessThanOrEqualTo(1e-4f));
            AssertVecNear(hits[0].Normal, float3.zero, "nearest normal zero");
            AssertVecNear(hits[1].Normal, float3.zero, "nearest normal zero");

            List<CollisionBatchHit> brute = BruteNearest(float3.zero, 1u, CollisionDimension.XYZ, default);
            CompareWithBrute(0, 3, results[0], hits, brute, "nearest K3");

            Assert.IsTrue(RunBatch(new[] { q }, 10, out hits, out results));
            Assert.AreEqual(4, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            CompareWithBrute(0, 10, results[0], hits, brute, "nearest K10");

            // 排除最近实体后，次近者成为第一。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, 1u, CollisionDimension.XYZ, e2) }, 2,
                out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
            Assert.AreEqual(e3, hits[0].Entity);
            Assert.AreEqual(e4, hits[1].Entity);
        }

        [Test]
        public void Nearest_TruncatedFlag_OnlyWhenMoreEligibleThanCapacity_AndActiveFiltered()
        {
            Entity near = AddBody(new float3(1f, 0f, 0f), Collider.Sphere(0.1f), 1u);
            Entity farther = AddBody(new float3(2f, 0f, 0f), Collider.Sphere(0.1f), 1u);
            Entity layer2 = AddBody(new float3(8f, 0f, 0f), Collider.Sphere(0.1f), 2u);
            Entity inactive = AddBody(new float3(0.5f, 0f, 0f), Collider.Sphere(0.1f), 1u, active: false);
            Tick();

            // 两个符合项、K=1 → 截断；更远分支（layer2/未选中的 farther）不得被距离剪枝掉。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, 1u) }, 1,
                out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(1, results[0].Count);
            Assert.IsTrue(results[0].Truncated, "two eligible bodies with K=1 must report truncated");
            Assert.AreEqual(near, hits[0].Entity);
            Assert.AreEqual(2, BruteNearest(float3.zero, 1u, CollisionDimension.XYZ, default).Count);

            // 恰好 K 个符合项 → 不截断（layer2 被掩码过滤，inactive 被参与位过滤）。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, 1u) }, 2,
                out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated, "exactly K eligible must not report truncated");
            Assert.AreEqual(near, hits[0].Entity);
            Assert.AreEqual(farther, hits[1].Entity);

            // 过滤后恰好 K 个（整体有 3 个 active，mask1 过滤 layer2 后剩 2 个，K=2）。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, ~0u) }, 2,
                out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.IsTrue(results[0].Truncated, "3 active bodies with K=2 must truncate");

            // 过滤后只剩恰好 K=1 个（mask2 只匹配 layer2）→ 不截断。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, 2u) }, 1,
                out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(layer2, hits[0].Entity);

            // 层掩码 + active：inactive 不在任何查询结果中，Raycast 命中的是 active 的 near。
            var ray = CollisionBatchQuery.Raycast(new float3(-2f, 0f, 0f), new float3(1f, 0f, 0f), 5f, 1u);
            Assert.IsTrue(RunBatch(new[] { ray }, 4, out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.AreEqual(near, hits[0].Entity);
            Assert.AreEqual(farther, hits[1].Entity);
            Assert.That(inactive.Index, Is.Not.EqualTo(hits[0].Entity.Index));

            // ShapeRange 只看 active：半径 0.6 仅覆盖 inactive 的 0.4 距离，active near 距离 0.9 → 无命中。
            var range = CollisionBatchQuery.ShapeRange(float3.zero, 0.6f, 1u);
            Assert.IsTrue(RunBatch(new[] { range }, 4, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(0, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
        }

        [Test]
        public void Nearest_Polygon2D_UsesConfiguredCenter_EvenWhenOutsideVertexBounds()
        {
            SetDimension(CollisionDimension.XY);
            float3[] vertices =
            {
                new float3(10f, -0.5f, 0f),
                new float3(11f, -0.5f, 0f),
                new float3(11f, 0.5f, 0f),
                new float3(10f, 0.5f, 0f),
            };
            int start = m_World.AppendVertices(vertices);
            // Params.Center = 0（默认），顶点几何 AABB 在局部 x∈[10,11]：中心不在顶点 AABB 内。
            Entity poly = AddBody(float3.zero, Collider.Polygon2D(start, 4));
            Entity circle = AddBody(new float3(5f, 0f, 0f), Collider.Circle(0.5f));
            Tick();

            CollisionBatchQuery q1 = CollisionBatchQuery.Nearest(float3.zero, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { q1 }, 1, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
            Assert.AreEqual(poly, hits[0].Entity, "configured center distance is 0, must beat circle at 5");
            Assert.That(math.abs(hits[0].Distance), Is.LessThanOrEqualTo(1e-5f));
            AssertVecNear(hits[0].Position, float3.zero, "polygon configured center");

            Assert.IsTrue(RunBatch(new[] { q1 }, 2, out hits, out results));
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(poly, hits[0].Entity);
            Assert.AreEqual(circle, hits[1].Entity);
            Assert.That(math.abs(hits[1].Distance - 5f), Is.LessThanOrEqualTo(1e-4f));
        }

        [Test]
        public void Nearest_NonPowerOfTwo_Scrambled_MultiMask_MatchesDeterministicOracle()
        {
            const int BodyCount = 37; // 非 2 次幂，且与 48/1000 批量场景不同
            uint[] layerMasks = { 1u, 2u, 4u, 8u, 1u | 4u, 2u | 8u };
            for (int i = 0; i < BodyCount; i++)
            {
                // 乘法取模是 [0, BodyCount) 的置换：创建顺序与空间位置乱序。
                int s = (i * 15 + 7) % BodyCount;
                float3 position;
                if (i == 0) position = new float3(2f, 0f, 0f);
                else if (i == 1) position = new float3(-2f, 0f, 0f);
                else
                {
                    position = new float3(
                        ((s % 13) - 6) * 1.15f,
                        (((s * 5) % 11) - 5) * 0.85f,
                        (((s * 7) % 17) - 8) * 0.65f);
                }

                Collider shape;
                if (i < 2)
                {
                    // 0/1 号关于原点对称且 Params.Center 相同：同距离时按 Entity.Index 决胜。
                    shape = Collider.Sphere(0.25f);
                }
                else
                {
                    switch (i % 4)
                    {
                        case 0:
                            shape = Collider.Sphere(
                                0.2f + (i % 3) * 0.05f,
                                new float3(0f, (i % 3) * 0.1f - 0.1f, 0.05f));
                            break;
                        case 1:
                            shape = Collider.Box(
                                new float3(0.3f, 0.4f, 0.2f), new float3(0.15f, -0.1f, 0.05f));
                            break;
                        case 2:
                            shape = Collider.Capsule(
                                0.2f, 0.4f, (byte)(i % 3), new float3(0f, 0.2f, -0.1f));
                            break;
                        default:
                            shape = Collider.Box(
                                new float3(0.25f, 0.2f, 0.35f), new float3(-0.1f, 0.05f, 0.2f));
                            break;
                    }
                }

                AddBody(position, shape, layerMasks[i % layerMasks.Length], active: i % 9 != 4);
            }
            Tick();

            uint[] queryMasks = { 1u, 2u, 4u, 8u, 1u | 2u, 1u | 4u, ~0u, 0u };
            CollisionDimension[] dimensions =
            {
                CollisionDimension.XYZ, CollisionDimension.XY, CollisionDimension.XZ,
            };
            float3[] points =
            {
                float3.zero,
                new float3(0.4f, -0.7f, 50f),   // XY 忽略大 z
                new float3(-2.5f, 3.2f, 1.1f),
                new float3(6f, 125f, -3f),      // XZ 忽略大 y
                new float3(-1f, 0.25f, 0.5f),
            };

            var queryList = new List<CollisionBatchQuery>();
            for (int m = 0; m < queryMasks.Length; m++)
            {
                for (int d = 0; d < dimensions.Length; d++)
                {
                    int seed = m * 3 + d;
                    float3 point = points[seed % points.Length];
                    Entity exclude = default;
                    if (seed % 3 == 0)
                        exclude = m_Bodies[(seed * 7) % m_Bodies.Count].Entity;
                    else if (seed % 3 == 1)
                        exclude = new Entity(m_Bodies[0].Entity.Index, m_Bodies[0].Entity.Version + 1);
                    queryList.Add(CollisionBatchQuery.Nearest(point, queryMasks[m], dimensions[d], exclude));
                }
            }

            CollisionBatchQuery[] queries = queryList.ToArray();
            int[] kValues = { 1, 4, 11, BodyCount + 3 };
            for (int k = 0; k < kValues.Length; k++)
            {
                int maxHits = kValues[k];
                Assert.IsTrue(RunBatch(queries, maxHits, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
                for (int q = 0; q < queries.Length; q++)
                {
                    CollisionBatchQuery query = queries[q];
                    List<CollisionBatchHit> brute = BruteNearest(
                        query.Point, query.BelongsToMask, query.Dimension, query.Exclude);
                    CompareWithBrute(
                        q, maxHits, results[q], hits, brute,
                        "nearest oracle q=" + q + " mask=" + query.BelongsToMask +
                        " dim=" + query.Dimension + " K=" + maxHits);
                }
            }
        }

        // ------------------------------------------------------------------
        // 4. 精确 Raycast
        // ------------------------------------------------------------------

        [Test]
        public void Raycast_Exact_ThroughAabbButMissesShape_HitsFartherShape_AndMatchesBrute()
        {
            Entity nearSphere = AddBody(new float3(2f, 0f, 0f), Collider.Sphere(1f));
            Entity farSphere = AddBody(new float3(5f, 0.99f, 0.99f), Collider.Sphere(0.5f));
            Entity box = AddBody(new float3(7f, 0.99f, 0.99f), Collider.Box(new float3(0.5f, 0.3f, 0.3f)));
            AddBody(new float3(5f, 2f, 0f), Collider.Sphere(0.5f));
            Tick();

            // nearSphere AABB x∈[1,3]，y/z∈[-1,1]；射线在 y=z=0.99 处穿过其 AABB 但离球心 > 1，
            // 不得提前命中；应命中 farSphere（x=4.5）与 box（x=6.5）。方向 (2,0,0) 验证内部归一化。
            var q = CollisionBatchQuery.Raycast(new float3(0f, 0.99f, 0.99f), new float3(2f, 0f, 0f), 10f, 1u);
            Assert.IsTrue(RunBatch(new[] { q }, 5, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(farSphere, hits[0].Entity);
            Assert.AreEqual(box, hits[1].Entity);
            Assert.That(math.abs(hits[0].Distance - 4.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(4.5f, 0.99f, 0.99f), "far sphere hit point");
            Assert.That(math.abs(hits[1].Distance - 6.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(nearSphere.Index, Is.Not.EqualTo(hits[0].Entity.Index));

            List<CollisionBatchHit> brute = BruteRaycast(
                new float3(0f, 0.99f, 0.99f), new float3(2f, 0f, 0f), 10f, 1u, CollisionDimension.XYZ, default);
            CompareWithBrute(0, 5, results[0], hits, brute, "raycast exact");

            // K=1 截断。
            Assert.IsTrue(RunBatch(new[] { q }, 1, out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
            Assert.AreEqual(farSphere, hits[0].Entity);

            // maxDistance 小于 4.5 → 无命中。
            var shortRay = CollisionBatchQuery.Raycast(new float3(0f, 0.99f, 0.99f), new float3(2f, 0f, 0f), 4.4f, 1u);
            Assert.IsTrue(RunBatch(new[] { shortRay }, 5, out hits, out results));
            Assert.AreEqual(0, results[0].Count);
            Assert.IsFalse(results[0].Truncated);

            // 起点在 farSphere 内部：distance = 0、point = origin，并给出内法线。
            var insideRay = CollisionBatchQuery.Raycast(new float3(5f, 0.99f, 0.99f), new float3(1f, 0f, 0f), 10f, 1u);
            Assert.IsTrue(RunBatch(new[] { insideRay }, 5, out hits, out results));
            Assert.IsTrue(results[0].Count >= 1);
            Assert.AreEqual(0f, hits[0].Distance);
            AssertVecNear(hits[0].Position, new float3(5f, 0.99f, 0.99f), "inside origin point");
            Assert.That(math.length(hits[0].Normal), Is.GreaterThan(0.9f));
        }

        [Test]
        public void Raycast_Polygon2D_UsesVertexPool()
        {
            SetDimension(CollisionDimension.XY);
            float3[] vertices =
            {
                new float3(-0.5f, -0.5f, 0f),
                new float3(0.5f, -0.5f, 0f),
                new float3(0.5f, 0.5f, 0f),
                new float3(-0.5f, 0.5f, 0f),
            };
            int start = m_World.AppendVertices(vertices);
            Entity poly = AddBody(new float3(4f, 0f, 0f), Collider.Polygon2D(start, 4));
            Tick();

            var q = CollisionBatchQuery.Raycast(new float3(0f, 0f, 0f), new float3(1f, 0f, 0f), 10f, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { q }, 2, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(poly, hits[0].Entity);
            Assert.That(math.abs(hits[0].Distance - 3.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(3.5f, 0f, 0f), "polygon hit point");
            AssertVecNear(hits[0].Normal, new float3(-1f, 0f, 0f), "polygon hit normal");
        }

        // ------------------------------------------------------------------
        // 5. 精确 ShapeRange
        // ------------------------------------------------------------------

        [Test]
        public void ShapeRange_MatchesClosestPointBrute_IncludingSurfaceBoundaryAndInterior()
        {
            Entity sphere = AddBody(new float3(3f, 0f, 0f), Collider.Sphere(1f));
            Entity box = AddBody(new float3(0f, 0f, 2f), Collider.Box(new float3(0.5f, 0.5f, 0.5f)));
            AddBody(new float3(0f, 4f, 0f), Collider.Sphere(1f));
            Tick();

            // radius=2：box 最近表面距离 1.5；sphere 表面距离 2（<= 边界纳入）；远处球 3 排除。
            var q = CollisionBatchQuery.ShapeRange(float3.zero, 2f, 1u);
            Assert.IsTrue(RunBatch(new[] { q }, 5, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(box, hits[0].Entity);
            Assert.AreEqual(sphere, hits[1].Entity);
            Assert.That(math.abs(hits[0].Distance - 1.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(math.abs(hits[1].Distance - 2f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[0].Position, new float3(0f, 0f, 1.5f), "box closest point");
            AssertVecNear(hits[0].Normal, new float3(0f, 0f, -1f), "box normal");
            AssertVecNear(hits[1].Position, new float3(2f, 0f, 0f), "sphere closest point");
            AssertVecNear(hits[1].Normal, new float3(-1f, 0f, 0f), "sphere normal");

            List<CollisionBatchHit> brute = BruteShapeRange(float3.zero, 2f, 1u, CollisionDimension.XYZ, default);
            CompareWithBrute(0, 5, results[0], hits, brute, "shape range r2");

            // 1.9 排除恰在 2.0 的球；只命中 box。
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.ShapeRange(float3.zero, 1.9f, 1u) }, 5,
                out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(box, hits[0].Entity);
            Assert.AreEqual(1, BruteShapeRange(float3.zero, 1.9f, 1u, CollisionDimension.XYZ, default).Count);

            // 查询中心位于球内部：有符号距离为负，排序最前；K=1 截断。
            var inside = CollisionBatchQuery.ShapeRange(new float3(3.3f, 0f, 0f), 4f, 1u);
            Assert.IsTrue(RunBatch(new[] { inside }, 1, out hits, out results));
            Assert.AreEqual(1, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
            Assert.AreEqual(sphere, hits[0].Entity);
            Assert.That(hits[0].Distance, Is.LessThan(0f));
            List<CollisionBatchHit> insideBrute =
                BruteShapeRange(new float3(3.3f, 0f, 0f), 4f, 1u, CollisionDimension.XYZ, default);
            CompareWithBrute(0, 1, results[0], hits, insideBrute, "shape range inside");
        }

        // ------------------------------------------------------------------
        // 6. 2D 平面语义 + 无效轴大坐标
        // ------------------------------------------------------------------

        [Test]
        public void DimensionXY_PlaneSemantics_LargeInactiveAxis_AndPolygon()
        {
            SetDimension(CollisionDimension.XY);
            Entity a = AddBody(new float3(1f, 0f, 100f), Collider.Circle(0.5f));
            Entity b = AddBody(new float3(1f, 0f, -100f), Collider.Circle(0.5f));
            Entity c = AddBody(new float3(4f, 0f, 0f), Collider.Circle(1f));
            float3[] verts =
            {
                new float3(-0.5f, -0.5f, 0f),
                new float3(0.5f, -0.5f, 0f),
                new float3(0.5f, 0.5f, 0f),
                new float3(-0.5f, 0.5f, 0f),
            };
            int start = m_World.AppendVertices(verts);
            Entity poly = AddBody(new float3(7f, 0f, 0f), Collider.Polygon2D(start, 4));
            Entity p = AddBody(new float3(12f, 0f, 0f), Collider.Circle(0.5f));
            Tick();

            // Nearest：忽略 z 差异（A/B 等距 1，按 Index 排序），Polygon 中心距离 7，P 距离 12。
            var nearest = CollisionBatchQuery.Nearest(new float3(0f, 0f, 500f), 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { nearest }, 10, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(5, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(a, hits[0].Entity);
            Assert.AreEqual(b, hits[1].Entity);
            Assert.AreEqual(c, hits[2].Entity);
            Assert.AreEqual(poly, hits[3].Entity);
            Assert.AreEqual(p, hits[4].Entity);
            CompareWithBrute(0, 10, results[0], hits,
                BruteNearest(new float3(0f, 0f, 500f), 1u, CollisionDimension.XY, default), "nearest XY");

            // Raycast（沿平面，原点在大 z=300）：A/B 0.5，C 3，Polygon 6.5；P 超出 maxDistance=10。
            var ray = CollisionBatchQuery.Raycast(
                new float3(0f, 0f, 300f), new float3(2f, 0f, 0f), 10f, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { ray }, 5, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(4, results[0].Count);
            Assert.IsFalse(results[0].Truncated);
            Assert.AreEqual(a, hits[0].Entity);
            Assert.AreEqual(b, hits[1].Entity);
            Assert.AreEqual(c, hits[2].Entity);
            Assert.AreEqual(poly, hits[3].Entity);
            Assert.That(math.abs(hits[0].Distance - 0.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(math.abs(hits[1].Distance - 0.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(math.abs(hits[2].Distance - 3f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(math.abs(hits[3].Distance - 6.5f), Is.LessThanOrEqualTo(1e-3f));
            AssertVecNear(hits[3].Position, new float3(6.5f, 0f, 300f), "polygon ray point");
            AssertVecNear(hits[3].Normal, new float3(-1f, 0f, 0f), "polygon ray normal");

            // 射线垂直平面：P 的 AABB 覆盖该平面点（半径 0.5，查询点距圆心 0.566 在盒内但圆外），
            // 2D 求解器判为无交点。
            var perpendicular = CollisionBatchQuery.Raycast(
                new float3(12.4f, 0.4f, 0f), new float3(0f, 0f, 1f), 10f, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { perpendicular }, 5, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(0, results[0].Count);

            // ShapeRange（查询中心在 z=123）：A/B 平面距离为 0 → 在圆内 signed=-0.5；其余排除。
            var range = CollisionBatchQuery.ShapeRange(new float3(1f, 0f, 123f), 0.25f, 1u, CollisionDimension.XY);
            Assert.IsTrue(RunBatch(new[] { range }, 5, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.AreEqual(a, hits[0].Entity);
            Assert.AreEqual(b, hits[1].Entity);
            Assert.That(math.abs(hits[0].Distance + 0.5f), Is.LessThanOrEqualTo(1e-3f));
            Assert.That(math.abs(hits[1].Distance + 0.5f), Is.LessThanOrEqualTo(1e-3f));
        }

        [Test]
        public void DimensionXZ_PlaneSemantics_And3DShapesKeepFullDimension()
        {
            SetDimension(CollisionDimension.XZ);
            Entity c1 = AddBody(new float3(2f, 5f, 0f), Collider.Circle(0.5f));
            Entity c2 = AddBody(new float3(2f, -5f, 0f), Collider.Circle(0.5f));
            Entity sphere = AddBody(new float3(5f, 0f, 0f), Collider.Sphere(0.5f));
            Tick();

            var nearest = CollisionBatchQuery.Nearest(new float3(0f, -999f, 0f), 1u, CollisionDimension.XZ);
            Assert.IsTrue(RunBatch(new[] { nearest }, 5, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(3, results[0].Count);
            Assert.AreEqual(c1, hits[0].Entity);
            Assert.AreEqual(c2, hits[1].Entity);
            Assert.AreEqual(sphere, hits[2].Entity);
            Assert.AreEqual(2f, hits[0].Distance, 1e-3f);
            Assert.AreEqual(2f, hits[1].Distance, 1e-3f);
            Assert.AreEqual(5f, hits[2].Distance, 1e-3f);
            CompareWithBrute(0, 5, results[0], hits,
                BruteNearest(new float3(0f, -999f, 0f), 1u, CollisionDimension.XZ, default), "nearest XZ");

            // 2D 圆忽略 y，命中距离 1.5；3D 球仍按完整 XYZ 求交，ray 在 y=999 处不命中球。
            var ray = CollisionBatchQuery.Raycast(
                new float3(0f, 999f, 0f), new float3(1f, 0f, 0f), 10f, 1u, CollisionDimension.XZ);
            Assert.IsTrue(RunBatch(new[] { ray }, 5, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.AreEqual(c1, hits[0].Entity);
            Assert.AreEqual(c2, hits[1].Entity);
            Assert.AreEqual(1.5f, hits[0].Distance, 1e-3f);
            Assert.AreEqual(1.5f, hits[1].Distance, 1e-3f);

            // 2D 圆按 XZ 平面距离（外表面距离 1.5）；3D 球按完整 3D 距离远离 → 只命中圆。
            var range = CollisionBatchQuery.ShapeRange(
                new float3(0f, 123f, 0f), 2f, 1u, CollisionDimension.XZ);
            Assert.IsTrue(RunBatch(new[] { range }, 5, out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.AreEqual(c1, hits[0].Entity);
            Assert.AreEqual(c2, hits[1].Entity);
            Assert.AreEqual(1.5f, hits[0].Distance, 1e-3f);
            Assert.AreEqual(1.5f, hits[1].Distance, 1e-3f);
        }

        // ------------------------------------------------------------------
        // 7. 非法参数、参数校验异常、拒绝帧仍可查询
        // ------------------------------------------------------------------

        [Test]
        public void InvalidRequests_AreIsolated_AndArgumentErrorsThrow()
        {
            Entity sphere = AddBody(float3.zero, Collider.Sphere(1f));
            Tick();
            CollisionWorldView view = View;
            Assert.IsTrue(view.IsQueryReady);

            CollisionBatchQuery validOverlap =
                CollisionBatchQuery.OverlapAabb(new Aabb(new float3(-2f, -2f, -2f), new float3(2f, 2f, 2f)), 1u);
            CollisionBatchQuery zeroDir =
                CollisionBatchQuery.Raycast(new float3(-5f, 0f, 0f), float3.zero, 10f, 1u);
            CollisionBatchQuery negRadius =
                CollisionBatchQuery.ShapeRange(float3.zero, -1f, 1u);
            CollisionBatchQuery nanPoint =
                CollisionBatchQuery.Nearest(new float3(float.NaN, 0f, 0f), 1u);
            CollisionBatchQuery badDimension =
                CollisionBatchQuery.Nearest(float3.zero, 1u, (CollisionDimension)99);
            CollisionBatchQuery negMaxDistance =
                CollisionBatchQuery.Raycast(float3.zero, new float3(1f, 0f, 0f), -1f, 1u);
            CollisionBatchQuery validRay =
                CollisionBatchQuery.Raycast(new float3(-5f, 0f, 0f), new float3(1f, 0f, 0f), 10f, 1u);
            CollisionBatchQuery validRange =
                CollisionBatchQuery.ShapeRange(float3.zero, 2f, 1u);

            var queries = new[]
            {
                validOverlap, zeroDir, negRadius, nanPoint, badDimension, negMaxDistance, validRay, validRange,
            };
            Assert.IsTrue(RunBatch(queries, 2, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));

            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(1, results[0].Count);
            Assert.AreEqual(sphere, hits[0].Entity);
            for (int i = 1; i <= 5; i++)
            {
                Assert.AreEqual(CollisionBatchQueryStatus.InvalidParameter, results[i].Status, "query " + i);
                Assert.AreEqual(0, results[i].Count, "query " + i);
                Assert.AreEqual(2, results[i].Capacity, "query " + i);
                Assert.IsFalse(results[i].Truncated, "query " + i);
            }
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[6].Status);
            Assert.AreEqual(1, results[6].Count);
            Assert.That(math.abs(hits[6 * 2].Distance - 4f), Is.LessThanOrEqualTo(1e-3f));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[7].Status);
            Assert.AreEqual(1, results[7].Count);
            Assert.AreEqual(sphere, hits[7 * 2].Entity);

            // 参数校验异常（Queries/Hits/Results 长度与创建状态）。
            var q2 = new NativeArray<CollisionBatchQuery>(2, Allocator.TempJob);
            var h1 = new NativeArray<CollisionBatchHit>(1, Allocator.TempJob);
            var h3 = new NativeArray<CollisionBatchHit>(3, Allocator.TempJob);
            var r1 = new NativeArray<CollisionBatchResult>(1, Allocator.TempJob);
            var r2 = new NativeArray<CollisionBatchResult>(2, Allocator.TempJob);
            try
            {
                q2[0] = validOverlap;
                q2[1] = validRange;
                var q1a = new NativeArray<CollisionBatchQuery>(1, Allocator.TempJob);
                try
                {
                    q1a[0] = validOverlap;
                    var uncreatedQ = default(NativeArray<CollisionBatchQuery>);
                    var uncreatedH = default(NativeArray<CollisionBatchHit>);
                    var uncreatedR = default(NativeArray<CollisionBatchResult>);
                    Assert.Throws<ArgumentException>(() => view.TryQueryBatch(uncreatedQ, 1, h1, r1));
                    Assert.Throws<ArgumentException>(() => view.TryQueryBatch(q1a, 1, uncreatedH, r1));
                    Assert.Throws<ArgumentException>(() => view.TryQueryBatch(q1a, 1, h1, uncreatedR));
                    // results 长度与 queries 不匹配。
                    Assert.Throws<ArgumentException>(() => view.TryQueryBatch(q1a, 1, h1, r2));
                    // 负数容量。
                    Assert.Throws<ArgumentOutOfRangeException>(() => view.TryQueryBatch(q1a, -1, h1, r1));
                    // Hits 长度不足（2 * 2 = 4 > 3）。
                    Assert.Throws<ArgumentException>(() => view.TryQueryBatch(q2, 2, h3, r2));
                    // 长度乘法使用 long：int.MaxValue * 2 溢出 int 仍应被拒绝。
                    Assert.Throws<ArgumentException>(() =>
                        CollisionBatchQueryMath.ValidateBatchArguments(int.MaxValue, 2, 0, int.MaxValue));
                }
                finally
                {
                    q1a.Dispose();
                }
            }
            finally
            {
                q2.Dispose();
                h1.Dispose();
                h3.Dispose();
                r1.Dispose();
                r2.Dispose();
            }
        }

        [Test]
        public void RejectedPublishFrame_QueryReadyRemainsTrue_AndBatchStillQueries()
        {
            AddBody(new float3(0f, 0f, 0f), Collider.Sphere(0.5f));
            AddBody(new float3(0.1f, 0f, 0f), Collider.Sphere(0.5f));
            AddBody(new float3(0.2f, 0f, 0f), Collider.Sphere(0.5f));
            AddBody(new float3(0.3f, 0f, 0f), Collider.Sphere(0.5f));
            SetMaxCandidatePairs(1);
            LogAssert.Expect(UnityEngine.LogType.Error, new Regex("MaxCandidatePairs"));
            Tick();

            CollisionWorldView view = View;
            Assert.IsTrue(view.IsQueryReady);
            Assert.IsTrue(view.IsPublishRejected);

            var bounds = new Aabb(new float3(-2f, -2f, -2f), new float3(2f, 2f, 2f));
            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.OverlapAabb(bounds, 1u) }, 10,
                out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(4, results[0].Count);
            Assert.IsFalse(results[0].Truncated);

            Assert.IsTrue(RunBatch(new[] { CollisionBatchQuery.Nearest(float3.zero, 1u) }, 2,
                out hits, out results));
            Assert.AreEqual(CollisionBatchQueryStatus.Ok, results[0].Status);
            Assert.AreEqual(2, results[0].Count);
            Assert.IsTrue(results[0].Truncated);
        }

        // ------------------------------------------------------------------
        // 8. 1000 请求批量：切片对齐、并行一致性、与暴力/旧 API 对拍
        // ------------------------------------------------------------------

        [Test]
        public void Batch1000_ConsistentWithSingleRunsAndBruteForce()
        {
            for (int i = 0; i < 48; i++)
            {
                float x = (i % 8) * 2f;
                float y = ((i / 8) % 3) * 2f;
                float z = (i / 24) * 2f;
                Collider shape;
                switch (i % 3)
                {
                    case 0:
                        shape = Collider.Sphere(0.5f, new float3(0f, (i % 4) * 0.1f, 0f));
                        break;
                    case 1:
                        shape = Collider.Box(new float3(0.4f, 0.5f, 0.3f), new float3(0f, 0.1f, 0f));
                        break;
                    default:
                        shape = Collider.Capsule(0.3f, 0.5f, (byte)(i % 3));
                        break;
                }
                uint belongsTo = (i % 2 == 0) ? 1u : 2u;
                bool active = (i % 7) != 3;
                AddBody(new float3(x, y, z), shape, belongsTo, active);
            }
            Tick();
            CollisionWorldView view = View;
            Assert.AreEqual(48, view.BodyCount);

            const int QueryCount = 1000;
            const int MaxHits = 4;
            var queries = new CollisionBatchQuery[QueryCount];
            var rng = new System.Random(20261215);
            for (int i = 0; i < QueryCount; i++)
            {
                float x = (float)(rng.NextDouble() * 18.0 - 2.0);
                float y = (float)(rng.NextDouble() * 6.0 - 1.0);
                float z = (float)(rng.NextDouble() * 4.0 - 1.0);
                var pos = new float3(x, y, z);
                uint mask = (i % 3 == 0) ? 1u : ((i % 3 == 1) ? 2u : 3u);
                Entity exclude = (i % 5 == 0) ? m_Bodies[i % m_Bodies.Count].Entity : default;
                switch (i % 4)
                {
                    case 0:
                        queries[i] = CollisionBatchQuery.OverlapAabb(
                            Aabb.FromCenterExtents(pos, new float3(2f, 1f, 2f)), mask, exclude);
                        break;
                    case 1:
                        queries[i] = CollisionBatchQuery.Nearest(pos, mask, CollisionDimension.XYZ, exclude);
                        break;
                    case 2:
                    {
                        var dir = new float3(
                            (float)(rng.NextDouble() * 2.0 - 1.0),
                            (float)(rng.NextDouble() * 2.0 - 1.0),
                            (float)(rng.NextDouble() * 2.0 - 1.0));
                        if (math.lengthsq(dir) < 0.05f) dir = new float3(1f, 0.25f, -0.5f);
                        queries[i] = CollisionBatchQuery.Raycast(pos, dir, 15f, mask, CollisionDimension.XYZ, exclude);
                        break;
                    }
                    default:
                        queries[i] = CollisionBatchQuery.ShapeRange(pos, 2.5f, mask, CollisionDimension.XYZ, exclude);
                        break;
                }
            }

            Assert.IsTrue(RunBatch(queries, MaxHits, out CollisionBatchHit[] hits, out CollisionBatchResult[] results));
            Assert.AreEqual(QueryCount, results.Length);
            Assert.AreEqual(QueryCount * MaxHits, hits.Length);

            var legacy = new NativeList<Entity>(Allocator.Temp);
            try
            {
                for (int i = 0; i < QueryCount; i++)
                {
                    CollisionBatchQuery q = queries[i];
                    CollisionBatchResult r = results[i];
                    string label = "batch query " + i + " kind " + q.Kind;
                    Assert.AreEqual(CollisionBatchQueryStatus.Ok, r.Status, label);
                    Assert.AreEqual(MaxHits, r.Capacity, label);
                    Assert.That(r.Count, Is.InRange(0, MaxHits), label);
                    int offset = i * MaxHits;

                    switch (q.Kind)
                    {
                        case CollisionBatchQueryKind.OverlapAabb:
                        {
                            legacy.Clear();
                            Assert.IsTrue(view.OverlapAabb(q.Bounds, q.BelongsToMask, ref legacy), label);
                            var expected = new List<Entity>();
                            for (int j = 0; j < legacy.Length; j++)
                            {
                                Entity e = legacy[j];
                                if (q.Exclude.Index >= 0 && q.Exclude.Version > 0 &&
                                    e.Index == q.Exclude.Index && e.Version == q.Exclude.Version)
                                    continue;
                                expected.Add(e);
                            }
                            int expectedCount = Math.Min(expected.Count, MaxHits);
                            Assert.AreEqual(expectedCount, r.Count, label);
                            Assert.AreEqual(expected.Count > MaxHits, r.Truncated, label);
                            for (int j = 0; j < expectedCount; j++)
                                Assert.AreEqual(expected[j], hits[offset + j].Entity, label + " hit " + j);
                            break;
                        }

                        case CollisionBatchQueryKind.Nearest:
                        {
                            List<CollisionBatchHit> brute =
                                BruteNearest(q.Point, q.BelongsToMask, q.Dimension, q.Exclude);
                            CompareWithBrute(i, MaxHits, r, hits, brute, label);
                            break;
                        }

                        case CollisionBatchQueryKind.Raycast:
                        {
                            List<CollisionBatchHit> brute = BruteRaycast(
                                q.Origin, q.Direction, q.MaxDistance, q.BelongsToMask, q.Dimension, q.Exclude);
                            CompareWithBrute(i, MaxHits, r, hits, brute, label);
                            break;
                        }

                        case CollisionBatchQueryKind.ShapeRange:
                        {
                            List<CollisionBatchHit> brute = BruteShapeRange(
                                q.Point, q.Radius, q.BelongsToMask, q.Dimension, q.Exclude);
                            CompareWithBrute(i, MaxHits, r, hits, brute, label);
                            break;
                        }
                    }
                }
            }
            finally
            {
                legacy.Dispose();
            }

            // 同一批并行重复执行：结果必须完全一致。
            Assert.IsTrue(RunBatch(queries, MaxHits, out CollisionBatchHit[] hits2, out CollisionBatchResult[] results2));
            for (int i = 0; i < QueryCount; i++)
            {
                Assert.AreEqual(results[i].Status, results2[i].Status, "repeat status " + i);
                Assert.AreEqual(results[i].Count, results2[i].Count, "repeat count " + i);
                Assert.AreEqual(results[i].Truncated, results2[i].Truncated, "repeat truncated " + i);
                Assert.AreEqual(results[i].Capacity, results2[i].Capacity, "repeat capacity " + i);
                for (int j = 0; j < results[i].Count; j++)
                    AssertHitNear(hits2[i * MaxHits + j], hits[i * MaxHits + j], "repeat hit " + i + "/" + j);
            }

            // 单请求独立批次 vs 大批次切片：验证切片偏移对齐、无串写。
            for (int i = 0; i < QueryCount; i += 37)
            {
                Assert.IsTrue(RunBatch(new[] { queries[i] }, MaxHits,
                    out CollisionBatchHit[] singleHits, out CollisionBatchResult[] singleResults));
                Assert.AreEqual(results[i].Status, singleResults[0].Status, "single status " + i);
                Assert.AreEqual(results[i].Count, singleResults[0].Count, "single count " + i);
                Assert.AreEqual(results[i].Truncated, singleResults[0].Truncated, "single truncated " + i);
                for (int j = 0; j < results[i].Count; j++)
                    AssertHitNear(singleHits[j], hits[i * MaxHits + j], "single hit " + i + "/" + j);
            }
        }
    }
}
#endif
