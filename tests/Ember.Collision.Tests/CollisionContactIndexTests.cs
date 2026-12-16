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
