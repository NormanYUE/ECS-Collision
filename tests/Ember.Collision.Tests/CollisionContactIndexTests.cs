using System;
using System.Text.RegularExpressions;
#if UNITY_5_3_OR_NEWER
using UnityEngine.TestTools;
#endif
using Ember;
using Ember.Core;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using Collider = Ember.Collision.Collider;

namespace Ember.Collision.Tests
{
    // 全部用例依赖 Unity Native* 容器（NativeList 输出 / RebuildFromPublished 内部 NativeList），
    // 按审计规则整文件用 UNITY_5_3_OR_NEWER 保护：dotnet CLI 空编译不跑，Unity Test Runner 执行。
#if UNITY_5_3_OR_NEWER
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public sealed class CollisionContactIndexTests
    {
        private static Entity Ent(int index, int version) => new Entity(index, version);

        private static ContactManifold Manifold(Entity a, Entity b)
        {
            ContactManifold m = default;
            m.A = a;
            m.B = b;
            m.Normal = new float3(0f, 1f, 0f);
            m.Count = 1;
            m.SetPoint(0, default);
            return m;
        }

        private static NativeList<ContactManifold> NewList() => new NativeList<ContactManifold>(Allocator.Persistent);

        // 默认 struct：未启用零成本，查询安全返回空。
        [Test]
        public void DefaultStruct_QueriesAreSafeEmpty()
        {
            CollisionContactIndex index = default;
            Assert.AreEqual(CollisionContactIndexStatus.NotReady, index.Status);
            Assert.AreEqual(0, index.Version);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            Assert.IsFalse(index.IsTouching(Ent(1, 0), Ent(2, 0)));
            NativeList<ContactManifold> output = NewList();
            try
            {
                Assert.IsFalse(index.GetContacts(Ent(1, 0), ref output));
                Assert.AreEqual(0, output.Length);
            }
            finally { output.Dispose(); }
            index.Dispose();
        }

        // 审计要点：预算拒绝帧 QueryReady 与 PublishRejected 同时为 1，必须先判拒绝。
        [Test]
        public void PublishRejected_IsCheckedBeforeReady()
        {
            ContactManifold[] manifolds = { Manifold(Ent(1, 0), Ent(2, 0)) };
            CollisionContactIndex index = default;
            CollisionContactIndexStatus status = index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: true, detectedContactCount: 0);
            Assert.AreEqual(CollisionContactIndexStatus.PublishRejected, status);
            Assert.AreEqual(CollisionContactIndexStatus.PublishRejected, index.Status);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            Assert.IsFalse(index.IsTouching(Ent(1, 0), Ent(2, 0)));
            index.Dispose();
        }

        [Test]
        public void EmptyFrame_IsValidEmpty()
        {
            CollisionContactIndex index = default;
            CollisionContactIndexStatus status = index.RebuildFromPublished(default, queryReady: true, publishRejected: false, detectedContactCount: 0);
            Assert.AreEqual(CollisionContactIndexStatus.ValidEmpty, status);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            index.Dispose();
        }

        [Test]
        public void TruncatedToZero_IsIncomplete()
        {
            CollisionContactIndex index = default;
            CollisionContactIndexStatus status = index.RebuildFromPublished(default, queryReady: true, publishRejected: false, detectedContactCount: 5);
            Assert.AreEqual(CollisionContactIndexStatus.Incomplete, status);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            index.Dispose();
        }

        [Test]
        public void PartialPublish_IsIncomplete()
        {
            ContactManifold[] manifolds = { Manifold(Ent(1, 0), Ent(2, 0)), Manifold(Ent(1, 0), Ent(3, 0)) };
            CollisionContactIndex index = default;
            CollisionContactIndexStatus status = index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: false, detectedContactCount: 5);
            Assert.AreEqual(CollisionContactIndexStatus.Incomplete, status);
            Assert.AreEqual(2, index.GetContactCount(Ent(1, 0)));
            Assert.AreEqual(1, index.GetContactCount(Ent(2, 0)));
            Assert.IsTrue(index.IsTouching(Ent(1, 0), Ent(2, 0)));
            index.Dispose();
        }

        [Test]
        public void CompleteFrame_IsComplete()
        {
            ContactManifold[] manifolds = { Manifold(Ent(1, 0), Ent(2, 0)), Manifold(Ent(1, 0), Ent(3, 0)), Manifold(Ent(2, 0), Ent(3, 0)) };
            CollisionContactIndex index = default;
            CollisionContactIndexStatus status = index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: false, detectedContactCount: 3);
            Assert.AreEqual(CollisionContactIndexStatus.Complete, status);
            Assert.AreEqual(2, index.GetContactCount(Ent(1, 0)));
            Assert.AreEqual(2, index.GetContactCount(Ent(2, 0)));
            Assert.AreEqual(2, index.GetContactCount(Ent(3, 0)));
            index.Dispose();
        }

        [Test]
        public void NotReady_ClearsIndex()
        {
            ContactManifold[] manifolds = { Manifold(Ent(1, 0), Ent(2, 0)) };
            CollisionContactIndex index = default;
            index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: false, detectedContactCount: 1);
            CollisionContactIndexStatus status = index.RebuildFromPublished(manifolds, queryReady: false, publishRejected: false, detectedContactCount: 1);
            Assert.AreEqual(CollisionContactIndexStatus.NotReady, status);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            index.Dispose();
        }

        // 稳定原始顺序 + A/B 两侧都索引；3 个流形。
        [Test]
        public void StableOrder_BothSidesIndexed()
        {
            Entity a = Ent(1, 0), b = Ent(2, 0);
            ContactManifold m0 = Manifold(a, b);
            ContactManifold m1 = Manifold(a, b);
            ContactManifold m2 = Manifold(b, a);
            ContactManifold[] manifolds = { m0, m1, m2 };
            CollisionContactIndex index = default;
            index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: false, detectedContactCount: 3);

            Assert.AreEqual(3, index.GetContactCount(a));
            Assert.AreEqual(3, index.GetContactCount(b));
            NativeList<ContactManifold> outA = NewList();
            try
            {
                Assert.IsTrue(index.GetContacts(a, ref outA));
                Assert.AreEqual(3, outA.Length);
                // 稳定原始顺序：前两条 (a,b)，第三条为反向 (b,a)，a 在 B 侧。
                Assert.AreEqual(a, outA[0].A);
                Assert.AreEqual(a, outA[1].A);
                Assert.AreEqual(b, outA[2].A);
                Assert.AreEqual(a, outA[2].B);
            }
            finally { outA.Dispose(); }
            NativeList<ContactManifold> outB = NewList();
            try
            {
                Assert.IsTrue(index.GetContacts(b, ref outB));
                Assert.AreEqual(3, outB.Length);
                // 第三条反向 (b,a)，b 在 A 侧，保持原始顺序。
                Assert.AreEqual(b, outB[2].A);
                Assert.AreEqual(a, outB[2].B);
            }
            finally { outB.Dispose(); }
            Assert.IsTrue(index.IsTouching(a, b));
            Assert.IsTrue(index.IsTouching(b, a));
            Assert.IsFalse(index.IsTouching(a, a));
            Assert.IsFalse(index.IsTouching(b, b));
            index.Dispose();
        }

        // 完整 Index+Version 区分：同 Index 不同 Version 是两个实体。
        [Test]
        public void IndexVersion_DistinctEntities()
        {
            Entity e1 = Ent(7, 0), e2 = Ent(7, 1);
            ContactManifold[] manifolds = { Manifold(e1, e2) };
            CollisionContactIndex index = default;
            index.RebuildFromPublished(manifolds, queryReady: true, publishRejected: false, detectedContactCount: 1);
            Assert.AreEqual(1, index.GetContactCount(e1));
            Assert.AreEqual(1, index.GetContactCount(e2));
            Assert.IsTrue(index.IsTouching(e1, e2));
            Assert.IsTrue(index.IsTouching(e2, e1));
            Assert.IsFalse(index.IsTouching(e1, Ent(7, 2)));
            index.Dispose();
        }

        // 5 个流形、增长后缩小、相同帧重复重建，均不得死循环。
        [Test]
        public void FiveManifolds_GrowShrink_RepeatedSameFrame()
        {
            Entity[] ents = { Ent(1, 0), Ent(2, 0), Ent(3, 0), Ent(4, 0), Ent(5, 0) };
            ContactManifold[] five = { Manifold(ents[0], ents[1]), Manifold(ents[1], ents[2]), Manifold(ents[2], ents[3]), Manifold(ents[3], ents[4]), Manifold(ents[4], ents[0]) };
            CollisionContactIndex index = default;
            index.RebuildFromPublished(five, true, false, 5);
            Assert.AreEqual(2, index.GetContactCount(ents[0]));
            Assert.AreEqual(2, index.GetContactCount(ents[2]));

            int versionBefore = index.Version;
            index.RebuildFromPublished(five, true, false, 5);
            Assert.AreEqual(versionBefore + 1, index.Version);
            Assert.AreEqual(2, index.GetContactCount(ents[0]));

            ContactManifold[] three = { Manifold(ents[0], ents[1]), Manifold(ents[1], ents[2]), Manifold(ents[2], ents[0]) };
            index.RebuildFromPublished(three, true, false, 3);
            Assert.AreEqual(2, index.GetContactCount(ents[0]));
            Assert.AreEqual(2, index.GetContactCount(ents[1]));
            Assert.AreEqual(2, index.GetContactCount(ents[2]));
            Assert.AreEqual(0, index.GetContactCount(ents[3]));
            Assert.AreEqual(0, index.GetContactCount(ents[4]));
            index.Dispose();
        }

        [Test]
        public void Dispose_ThenQueriesSafe_ThenRebuildWorks()
        {
            ContactManifold[] manifolds = { Manifold(Ent(1, 0), Ent(2, 0)) };
            CollisionContactIndex index = default;
            index.RebuildFromPublished(manifolds, true, false, 1);
            index.Dispose();
            Assert.AreEqual(CollisionContactIndexStatus.NotReady, index.Status);
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            Assert.IsFalse(index.IsTouching(Ent(1, 0), Ent(2, 0)));
            NativeList<ContactManifold> output = NewList();
            try
            {
                Assert.IsFalse(index.GetContacts(Ent(1, 0), ref output));
            }
            finally { output.Dispose(); }
            index.RebuildFromPublished(manifolds, true, false, 1);
            Assert.AreEqual(1, index.GetContactCount(Ent(1, 0)));
            index.Dispose();
        }

        [Test]
        public void TwoInstances_AreIndependent()
        {
            CollisionContactIndex one = default, two = default;
            one.RebuildFromPublished(new[] { Manifold(Ent(1, 0), Ent(2, 0)) }, true, false, 1);
            two.RebuildFromPublished(new[] { Manifold(Ent(3, 0), Ent(4, 0)) }, true, false, 1);
            Assert.AreEqual(1, one.GetContactCount(Ent(1, 0)));
            Assert.AreEqual(0, one.GetContactCount(Ent(3, 0)));
            Assert.AreEqual(1, two.GetContactCount(Ent(3, 0)));
            Assert.AreEqual(0, two.GetContactCount(Ent(1, 0)));
            one.Dispose();
            two.Dispose();
        }

        // =================================================================══
        // 真实 Unity 宿主级用例（ECSManager+Ticker+CollisionSystemGroup 驱动）。
        // =================================================================══

        [Test]
        public void Native_RejectedFrame_PublishRejectedCheckedFirst()
        {
            ECSManager manager = null;
            try
            {
                manager = new ECSManager();
                ECSManager.Active = manager;
                int ticker = manager.CreateTicker();
                manager.GetTicker(ticker).Register<CollisionSystemGroup>();
                manager.Start();
                World world = manager.World;
                Entity config = world.GetOrCreateSingleton<CollisionConfig>();
                world.SetComponent(config, CollisionConfig.Default);
                ref var cfg = ref world.GetComponent<CollisionConfig>(config);
                cfg.MaxCandidatePairs = 1; // 3 个重叠体 → 3 pair > 1 → 预算拒绝
                // 预算拒绝帧打印保护性 error 日志，精确预期，不忽略。
                LogAssert.Expect(UnityEngine.LogType.Error, new Regex("MaxCandidatePairs"));

                Entity a = AddBody(world, new float3(0f, 0f, 0f));
                Entity b = AddBody(world, new float3(0.5f, 0f, 0f));
                Entity c = AddBody(world, new float3(1f, 0f, 0f));
                manager.Tick(ticker, 1f / 60f);

                CollisionContactIndex index = default;
                CollisionContactIndexStatus status = index.Rebuild(world);
                Assert.AreEqual(CollisionContactIndexStatus.PublishRejected, status);
                Assert.AreEqual(0, index.GetContactCount(a));
                Assert.AreEqual(0, index.GetContactCount(b));
                Assert.IsFalse(index.IsTouching(a, b));
                index.Dispose();
            }
            finally { manager?.Dispose(); }
        }

        [Test]
        public void Native_EmptyFrame_ValidEmpty()
        {
            ECSManager manager = null;
            try
            {
                manager = new ECSManager();
                ECSManager.Active = manager;
                int ticker = manager.CreateTicker();
                manager.GetTicker(ticker).Register<CollisionSystemGroup>();
                manager.Start();
                World world = manager.World;
                Entity config = world.GetOrCreateSingleton<CollisionConfig>();
                world.SetComponent(config, CollisionConfig.Default);
                Entity a = AddBody(world, new float3(0f, 0f, 0f));
                Entity b = AddBody(world, new float3(5f, 0f, 0f)); // 分离，无接触
                manager.Tick(ticker, 1f / 60f);

                CollisionContactIndex index = default;
                CollisionContactIndexStatus status = index.Rebuild(world);
                Assert.AreEqual(CollisionContactIndexStatus.ValidEmpty, status);
                Assert.AreEqual(0, index.GetContactCount(a));
                Assert.IsFalse(index.IsTouching(a, b));
                index.Dispose();
            }
            finally { manager?.Dispose(); }
        }

        [Test]
        public void Native_Overlapping_CompleteAndTouching()
        {
            ECSManager manager = null;
            try
            {
                manager = new ECSManager();
                ECSManager.Active = manager;
                int ticker = manager.CreateTicker();
                manager.GetTicker(ticker).Register<CollisionSystemGroup>();
                manager.Start();
                World world = manager.World;
                Entity config = world.GetOrCreateSingleton<CollisionConfig>();
                world.SetComponent(config, CollisionConfig.Default);
                Entity a = AddBody(world, new float3(0f, 0f, 0f));
                Entity b = AddBody(world, new float3(1f, 0f, 0f));
                manager.Tick(ticker, 1f / 60f);

                CollisionContactIndex index = default;
                CollisionContactIndexStatus status = index.Rebuild(world);
                Assert.AreEqual(CollisionContactIndexStatus.Complete, status);
                Assert.IsTrue(index.IsTouching(a, b));
                Assert.IsTrue(index.IsTouching(b, a));
                Assert.AreEqual(1, index.GetContactCount(a));
                Assert.AreEqual(1, index.GetContactCount(b));
                NativeList<ContactManifold> outA = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(a, ref outA));
                    Assert.AreEqual(1, outA.Length);
                    Assert.IsTrue((outA[0].A == a && outA[0].B == b) || (outA[0].A == b && outA[0].B == a));
                }
                finally { outA.Dispose(); }
                index.Dispose();
            }
            finally { manager?.Dispose(); }
        }

        [Test]
        public void Native_MaxContactsTruncated_Incomplete()
        {
            ECSManager manager = null;
            try
            {
                manager = new ECSManager();
                ECSManager.Active = manager;
                int ticker = manager.CreateTicker();
                manager.GetTicker(ticker).Register<CollisionSystemGroup>();
                manager.Start();
                World world = manager.World;
                Entity config = world.GetOrCreateSingleton<CollisionConfig>();
                world.SetComponent(config, CollisionConfig.Default);
                ref var cfg = ref world.GetComponent<CollisionConfig>(config);
                cfg.MaxContacts = 1; // 至少 3 个重叠 → detected>1、仅发布 1 → 不完整
                // MaxContacts 截断打印保护性 error 日志，精确预期，不忽略。
                LogAssert.Expect(UnityEngine.LogType.Error, new Regex("MaxContacts"));

                Entity a = AddBody(world, new float3(0f, 0f, 0f));
                Entity b = AddBody(world, new float3(0.5f, 0f, 0f));
                Entity c = AddBody(world, new float3(1f, 0f, 0f));
                manager.Tick(ticker, 1f / 60f);

                CollisionWorldView view = world.GetCollisionWorld();
                Assert.That(view.DetectedContactCount, Is.GreaterThan(view.ContactCount));
                Assert.That(view.ContactCount, Is.EqualTo(1));

                CollisionContactIndex index = default;
                try
                {
                    CollisionContactIndexStatus status = index.Rebuild(world);
                    Assert.AreEqual(CollisionContactIndexStatus.Incomplete, status);

                    // 截断后仅发布一对：读取该对，正反向 IsTouching、两端计数=1、第三者计数=0，
                    // 且三对中只有该对被索引（另两对涉及第三者，未索引）。
                    unsafe
                    {
                        ContactManifold pair = ((ContactManifold*)view.ContactPtr)[0];
                        Assert.IsTrue(index.IsTouching(pair.A, pair.B));
                        Assert.IsTrue(index.IsTouching(pair.B, pair.A));
                        Assert.AreEqual(1, index.GetContactCount(pair.A));
                        Assert.AreEqual(1, index.GetContactCount(pair.B));
                        Entity third = pair.A == a ? (pair.B == b ? c : b)
                                     : pair.A == b ? (pair.B == a ? c : a)
                                     : (pair.B == a ? b : a);
                        Assert.AreEqual(0, index.GetContactCount(third));
                        Assert.IsFalse(index.IsTouching(third, pair.A));
                        Assert.IsFalse(index.IsTouching(third, pair.B));
                    }
                }
                finally { index.Dispose(); }
            }
            finally { manager?.Dispose(); }
        }

        [Test]
        public void Native_NotReady_BeforeFirstTick()
        {
            ECSManager manager = null;
            try
            {
                manager = new ECSManager();
                ECSManager.Active = manager;
                int ticker = manager.CreateTicker();
                manager.GetTicker(ticker).Register<CollisionSystemGroup>();
                manager.Start();
                World world = manager.World;
                world.EnsureCollisionWorld(); // 初始化但未 tick：QueryReady=0
                Entity a = AddBody(world, new float3(0f, 0f, 0f));
                Entity b = AddBody(world, new float3(1f, 0f, 0f));

                CollisionContactIndex index = default;
                CollisionContactIndexStatus status = index.Rebuild(world);
                Assert.AreEqual(CollisionContactIndexStatus.NotReady, status);
                Assert.AreEqual(0, index.GetContactCount(a));
                Assert.IsFalse(index.IsTouching(a, b));
                index.Dispose();
            }
            finally { manager?.Dispose(); }
        }

        // ===== P2 回归：单份流形快照 / 哈希 / 稠密索引（暴力参考逐项核对） =====

        // 简单托管暴力参考：按输入顺序把每个流形同时挂到 A、B 两端。
        private static int RefCount(ContactManifold[] manifolds, Entity e)
        {
            int n = 0;
            foreach (var m in manifolds) if (m.A == e || m.B == e) n++;
            return n;
        }

        private static bool RefTouching(ContactManifold[] manifolds, Entity a, Entity b)
        {
            foreach (var m in manifolds)
                if ((m.A == a && m.B == b) || (m.A == b && m.B == a)) return true;
            return false;
        }

        private static ContactManifold[] RefContacts(ContactManifold[] manifolds, Entity e)
        {
            var list = new System.Collections.Generic.List<ContactManifold>();
            foreach (var m in manifolds) if (m.A == e || m.B == e) list.Add(m);
            return list.ToArray();
        }

        // 大批扩容→缩小重建→空→拒绝→再次增大：每步与暴力参考一致，缩小/空/拒绝后无陈旧。
        [Test]
        public void DenseIndex_ExpandShrinkEmptyRejectRegrow_NoStale()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity h = Ent(100, 0), a = Ent(1, 0), b = Ent(2, 0), c = Ent(3, 0);
                ContactManifold[] big = { Manifold(h, a), Manifold(h, b), Manifold(h, c), Manifold(a, b), Manifold(b, c), Manifold(c, a) };
                index.RebuildFromPublished(big, true, false, big.Length);
                foreach (var e in new[] { h, a, b, c })
                {
                    Assert.AreEqual(RefCount(big, e), index.GetContactCount(e));
                    Assert.AreEqual(RefTouching(big, e, h), index.IsTouching(e, h));
                }

                ContactManifold[] mid = { Manifold(h, a), Manifold(h, b), Manifold(h, c) };
                index.RebuildFromPublished(mid, true, false, mid.Length);
                Assert.AreEqual(3, index.GetContactCount(h));
                Assert.AreEqual(1, index.GetContactCount(a));
                Assert.AreEqual(1, index.GetContactCount(b)); // mid 含 (h,a),(h,b),(h,c)：a/b/c 各 1
                Assert.AreEqual(1, index.GetContactCount(c));

                ContactManifold[] empty = { };
                index.RebuildFromPublished(empty, true, false, 0);
                Assert.AreEqual(CollisionContactIndexStatus.ValidEmpty, index.Status);
                foreach (var e in new[] { h, a, b, c }) Assert.AreEqual(0, index.GetContactCount(e));

                // 空帧后：大容量帧撑开 capacity，再塞仅 1 条有效帧，验证 shrink 后只返回当前数据（无陈旧）。
                index.RebuildFromPublished(big, true, false, big.Length);
                ContactManifold[] one = { Manifold(h, a) };
                index.RebuildFromPublished(one, true, false, 1);
                Assert.AreEqual(1, index.GetContactCount(h));
                Assert.AreEqual(1, index.GetContactCount(a));
                Assert.AreEqual(0, index.GetContactCount(b)); // b 不在 1 条帧 → 清空
                Assert.AreEqual(0, index.GetContactCount(c));
                NativeList<ContactManifold> outOne = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(h, ref outOne));
                    Assert.AreEqual(1, outOne.Length);
                    Assert.AreEqual(h, outOne[0].A);
                    Assert.AreEqual(a, outOne[0].B);
                }
                finally { outOne.Dispose(); }

                index.RebuildFromPublished(big, true, true, 0); // 拒绝帧
                Assert.AreEqual(CollisionContactIndexStatus.PublishRejected, index.Status);
                foreach (var e in new[] { h, a, b, c }) Assert.AreEqual(0, index.GetContactCount(e));

                index.RebuildFromPublished(big, true, false, big.Length); // 再次增大
                foreach (var e in new[] { h, a, b, c })
                {
                    Assert.AreEqual(RefCount(big, e), index.GetContactCount(e));
                    // RefTouching 按双向精确匹配（A==e&&B==h 或 A==h&&B==e，含 Version），e==h 时为 false。
                    Assert.AreEqual(RefTouching(big, e, h), index.IsTouching(e, h));
                }
            }
            finally { index.Dispose(); }
        }

        // 稀疏高 Index、同 Index 不同 Version：是两个实体，互不串扰。
        [Test]
        public void SparseHighIndex_SameIndexDiffVersion_Distinct()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity lo = Ent(9000, 0), hi = Ent(9000, 1);
                ContactManifold[] manifolds = { Manifold(lo, Ent(5000, 0)), Manifold(hi, Ent(5000, 0)) };
                index.RebuildFromPublished(manifolds, true, false, manifolds.Length);
                Assert.AreEqual(1, index.GetContactCount(lo));
                Assert.AreEqual(1, index.GetContactCount(hi));
                Assert.IsTrue(index.IsTouching(lo, Ent(5000, 0)));
                Assert.IsTrue(index.IsTouching(hi, Ent(5000, 0)));
                Assert.IsFalse(index.IsTouching(lo, hi)); // 同 Index 不同 Version 不相触
                Assert.IsFalse(index.IsTouching(lo, Ent(9000, 2)));
            }
            finally { index.Dispose(); }
        }

        // 小规模重复 + 反向：重复对各自计数，反向 (b,a) 仍命中，顺序保持原始发布序。
        [Test]
        public void SmallDuplicateReverse_BothSidesOrdered()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity a = Ent(1, 0), b = Ent(2, 0);
                ContactManifold[] manifolds = { Manifold(a, b), Manifold(a, b), Manifold(b, a) };
                index.RebuildFromPublished(manifolds, true, false, manifolds.Length);
                Assert.AreEqual(RefCount(manifolds, a), index.GetContactCount(a));
                Assert.AreEqual(RefCount(manifolds, b), index.GetContactCount(b));
                Assert.IsTrue(index.IsTouching(a, b));
                Assert.IsTrue(index.IsTouching(b, a));
                NativeList<ContactManifold> outA = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(a, ref outA));
                    Assert.AreEqual(3, outA.Length);
                    // 原始顺序：(a,b),(a,b),(b,a)；两端各见全部三条。
                    Assert.AreEqual(a, outA[0].A); Assert.AreEqual(b, outA[0].B);
                    Assert.AreEqual(a, outA[1].A); Assert.AreEqual(b, outA[1].B);
                    Assert.AreEqual(b, outA[2].A); Assert.AreEqual(a, outA[2].B);
                    // 非键字段：Normal/Count/point 为源值。
                    Assert.AreEqual(new float3(0f, 1f, 0f), outA[0].Normal);
                    Assert.AreEqual(1, outA[0].Count);
                }
                finally { outA.Dispose(); }
            }
            finally { index.Dispose(); }
        }

        // 星形多接触：hub 对多 leaf，发布顺序保持；leaf 各 1 条且指向 hub。
        [Test]
        public void StarMultiContacts_HubOrdered_LeavesPointToHub()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity hub = Ent(10, 0);
                Entity l0 = Ent(1, 0), l1 = Ent(2, 0), l2 = Ent(3, 0), l3 = Ent(4, 0);
                ContactManifold[] manifolds = { Manifold(hub, l0), Manifold(hub, l1), Manifold(hub, l2), Manifold(hub, l3) };
                index.RebuildFromPublished(manifolds, true, false, manifolds.Length);
                Assert.AreEqual(4, index.GetContactCount(hub));
                NativeList<ContactManifold> outHub = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(hub, ref outHub));
                    Assert.AreEqual(4, outHub.Length);
                    for (int i = 0; i < 4; i++) Assert.AreEqual(hub, outHub[i].A);
                    Assert.AreEqual(l0, outHub[0].B);
                    Assert.AreEqual(l1, outHub[1].B);
                    Assert.AreEqual(l2, outHub[2].B);
                    Assert.AreEqual(l3, outHub[3].B);
                }
                finally { outHub.Dispose(); }
                foreach (var leaf in new[] { l0, l1, l2, l3 })
                {
                    Assert.AreEqual(1, index.GetContactCount(leaf));
                    Assert.IsTrue(index.IsTouching(leaf, hub));
                    Assert.IsTrue(index.IsTouching(hub, leaf));
                    NativeList<ContactManifold> outLeaf = NewList();
                    try
                    {
                        Assert.IsTrue(index.GetContacts(leaf, ref outLeaf));
                        Assert.AreEqual(1, outLeaf.Length);
                        Assert.IsTrue((outLeaf[0].A == hub && outLeaf[0].B == leaf) || (outLeaf[0].A == leaf && outLeaf[0].B == hub));
                    }
                    finally { outLeaf.Dispose(); }
                }
            }
            finally { index.Dispose(); }
        }

        // 修改源数据后读回仍为原快照：Build 已把流形复制进 native bucket，源数组改动不影响索引。
        [Test]
        public void MutateSource_AfterRebuild_OriginalSnapshot()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity a = Ent(1, 0), b = Ent(2, 0);
                ContactManifold[] manifolds = { Manifold(a, b) };
                index.RebuildFromPublished(manifolds, true, false, 1);
                // 发布后篡改源流形（改 B、改 Normal、改 Count）。
                manifolds[0].B = Ent(3, 0);
                manifolds[0].Normal = new float3(9f, 9f, 9f);
                manifolds[0].Count = 7;
                // 读回应为原快照：B 仍是 b、Normal (0,1,0)、Count 1。
                Assert.AreEqual(1, index.GetContactCount(a));
                Assert.IsTrue(index.IsTouching(a, b));
                Assert.IsFalse(index.IsTouching(a, Ent(3, 0)));
                NativeList<ContactManifold> outA = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(a, ref outA));
                    Assert.AreEqual(1, outA.Length);
                    Assert.AreEqual(b, outA[0].B);
                    Assert.AreEqual(new float3(0f, 1f, 0f), outA[0].Normal);
                    Assert.AreEqual(1, outA[0].Count);
                }
                finally { outA.Dispose(); }
            }
            finally { index.Dispose(); }
        }

        // 输出追加保持原前缀：GetContacts 追加到既有 NativeList，不清空已有内容。
        [Test]
        public void GetContacts_Append_PreservesExistingPrefix()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity a = Ent(1, 0), b = Ent(2, 0);
                ContactManifold[] manifolds = { Manifold(a, b) };
                index.RebuildFromPublished(manifolds, true, false, 1);
                NativeList<ContactManifold> outList = NewList();
                try
                {
                    ContactManifold prefix = Manifold(Ent(99, 0), Ent(98, 0));
                    outList.Add(prefix); // 预置前缀
                    Assert.IsTrue(index.GetContacts(a, ref outList));
                    Assert.AreEqual(2, outList.Length);
                    Assert.AreEqual(prefix.A, outList[0].A); // 原前缀保留
                    Assert.AreEqual(prefix.B, outList[0].B);
                    Assert.AreEqual(a, outList[1].A); // 追加的接触
                    Assert.AreEqual(b, outList[1].B);
                }
                finally { outList.Dispose(); }
            }
            finally { index.Dispose(); }
        }

        // Dispose finally：释放后查询安全返回空，且可再次 Rebuild 复用。
        [Test]
        public void DisposeFinally_QueriesSafe_Reusable()
        {
            CollisionContactIndex index = default;
            try
            {
                Entity a = Ent(1, 0), b = Ent(2, 0);
                ContactManifold[] manifolds = { Manifold(a, b) };
                index.RebuildFromPublished(manifolds, true, false, 1);
                Assert.AreEqual(1, index.GetContactCount(a));
            }
            finally { index.Dispose(); }
            Assert.AreEqual(0, index.GetContactCount(Ent(1, 0)));
            Assert.IsFalse(index.IsTouching(Ent(1, 0), Ent(2, 0)));
            NativeList<ContactManifold> outList = NewList();
            try { Assert.IsFalse(index.GetContacts(Ent(1, 0), ref outList)); }
            finally { outList.Dispose(); }
            // Dispose 后可再次 Rebuild 复用。
            index.RebuildFromPublished(new[] { Manifold(Ent(1, 0), Ent(2, 0)) }, true, false, 1);
            Assert.AreEqual(1, index.GetContactCount(Ent(1, 0)));
            index.Dispose();
        }


        // 哈希冲突回归：空哈希表初槽（capacity=8 → shift 61，高3位相同即同桶）里两个不同实体同槽，
        // 只传 1 个流形 A-B；随后同索引重建几十对新实体迫使数组从小扩容，核对新数据与旧实体清空。
        [Test]
        public void HashCollision_SameSlot_ThenGrowNoStale()
        {
            CollisionContactIndex index = default;
            try
            {
                // 固定 Version，枚举 Index 找同桶（散列公式 key*0x9E3779B97F4A7C15 >> 61）。
                const ulong golden = 0x9E3779B97F4A7C15UL;
                const int version = 0;
                Entity a = default(Entity), b = default(Entity);
                int slotA = -1;
                for (int idx = 0; idx <= 256; idx++)
                {
                    Entity e = new Entity(idx, version);
                    ulong key = ((ulong)(uint)e.Index << 32) | (uint)e.Version;
                    int slot = (int)((key * golden) >> 61);
                    if (slotA < 0) { slotA = slot; a = e; }
                    else if (slot == slotA) { b = e; break; }
                }
                Assert.GreaterOrEqual(slotA, 0);
                Assert.AreNotEqual(default(Entity), b); // 找到同桶的一对 A、B

                // 空哈希表只传 1 个流形 A-B：两端计数均 1，双向 IsTouching、GetContacts 准确。
                ContactManifold[] one = { Manifold(a, b) };
                index.RebuildFromPublished(one, true, false, 1);
                Assert.AreEqual(1, index.GetContactCount(a));
                Assert.AreEqual(1, index.GetContactCount(b));
                Assert.IsTrue(index.IsTouching(a, b));
                Assert.IsTrue(index.IsTouching(b, a));
                NativeList<ContactManifold> outA = NewList();
                try
                {
                    Assert.IsTrue(index.GetContacts(a, ref outA));
                    Assert.AreEqual(1, outA.Length);
                    Assert.AreEqual(a, outA[0].A);
                    Assert.AreEqual(b, outA[0].B);
                }
                finally { outA.Dispose(); }

                // 同索引上重建几十对新实体（不同 Index/Version），迫使数组从小扩容。
                var pairs = new System.Collections.Generic.List<ContactManifold>();
                for (int i = 0; i < 40; i++)
                    pairs.Add(Manifold(new Entity(1000 + i, 1), new Entity(2000 + i, 1)));
                index.RebuildFromPublished(pairs.ToArray(), true, false, pairs.Count);

                // 新实体：各 1 条、互触、GetContacts 准确。
                for (int i = 0; i < 40; i++)
                {
                    Entity x = new Entity(1000 + i, 1);
                    Entity y = new Entity(2000 + i, 1);
                    Assert.AreEqual(1, index.GetContactCount(x));
                    Assert.AreEqual(1, index.GetContactCount(y));
                    Assert.IsTrue(index.IsTouching(x, y));
                    Assert.IsTrue(index.IsTouching(y, x));
                }
                // 旧实体（第一帧的 a、b 不在新帧）已清空：计数 0、不相触。
                Assert.AreEqual(0, index.GetContactCount(a));
                Assert.AreEqual(0, index.GetContactCount(b));
                Assert.IsFalse(index.IsTouching(a, b));
                Assert.IsFalse(index.IsTouching(b, a));
            }
            finally { index.Dispose(); }
        }


        private static Entity AddBody(World world, float3 position)
        {
            ComponentMask mask = new ComponentMask()
                .With<LocalToWorld>()
                .With<Collider>()
                .With<CollisionFilter>()
                .With<CollisionBody>()
                .With<CollisionState>()
                .With<BoundingVolume>();
            Entity e = world.CreateEntity(mask);
            world.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(position) });
            world.SetComponent(e, Collider.Sphere(1f));
            world.SetComponent(e, new CollisionFilter(1u, ~0u));
            world.SetComponent(e, new CollisionBody { Self = e, Flags = CollisionBody.EnabledBit | CollisionBody.ActiveBit });
            world.SetComponent(e, default(CollisionState));
            world.SetComponent(e, default(BoundingVolume));
            return e;
        }
    }
#endif
}
