#if UNITY_5_3_OR_NEWER
// ============================================================================
// CollisionBudgetIntegrationTests —— 真实 Unity 宿主级管线测试。
//
// 复用 ECSManager + Ticker + CollisionSystemGroup 的完整碰撞管线
// （Setup → Broadphase → Narrowphase → ContactEvent），在真实 World 上创建
// 实体、驱动 Tick，断言计数 / 流形 / 事件 / 空间查询 / 接触状态。
//
// 整文件用 UNITY_5_3_OR_NEWER 保护：dotnet CLI 不定义该符号 → 空编译，不影响
// dotnet test；Unity Test Runner 定义它 → 真实执行（不准 Ignore、不只写注释）。
// ============================================================================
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
    /// <summary>
    /// 预算 / 容量保护行为的宿主级集成测试。
    /// 覆盖：① MaxCandidatePairs 超预算保护性拒绝与恢复（无假 Enter/Exit）；
    /// ② 候选数跨 witness 硬上限时 contacts/events 完整；
    /// ③ MaxContacts 截断输出但保留全量检测计数与事件。
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public sealed class CollisionBudgetIntegrationTests
    {
        private const float Dt = 1f / 60f;

        private ECSManager m_Manager;
        private int m_Ticker;
        private World m_World;
        private Entity m_ConfigEntity;

        [SetUp]
        public void SetUp()
        {
            m_Manager = new ECSManager();
            ECSManager.Active = m_Manager;
            m_Ticker = m_Manager.CreateTicker();
            m_Manager.GetTicker(m_Ticker).Register<CollisionSystemGroup>();
            m_Manager.Start();
            m_World = m_Manager.World;

            m_ConfigEntity = m_World.GetOrCreateSingleton<CollisionConfig>();
            m_World.SetComponent(m_ConfigEntity, CollisionConfig.Default);
        }

        [TearDown]
        public void TearDown()
        {
            m_Manager?.Dispose();
            m_Manager = null;
            m_World = null;
        }

        // ------------------------------------------------------------------
        // 辅助
        // ------------------------------------------------------------------

        private void Tick() => m_Manager.Tick(m_Ticker, Dt);

        private void SetMaxCandidatePairs(int value)
        {
            ref var cfg = ref m_World.GetComponent<CollisionConfig>(m_ConfigEntity);
            cfg.MaxCandidatePairs = value;
        }

        private void SetMaxContacts(int value)
        {
            ref var cfg = ref m_World.GetComponent<CollisionConfig>(m_ConfigEntity);
            cfg.MaxContacts = value;
        }

        private Entity AddSphere(float x, float y, float z, float radius)
        {
            ComponentMask mask = new ComponentMask().With<LocalToWorld>().With<Collider>();
            Entity e = m_World.CreateEntity(mask);
            m_World.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(new float3(x, y, z)) });
            m_World.SetComponent(e, Collider.Sphere(radius));
            return e;
        }

        private Entity AddBox(float x, float y, float z, float3 halfExtents)
        {
            ComponentMask mask = new ComponentMask().With<LocalToWorld>().With<Collider>();
            Entity e = m_World.CreateEntity(mask);
            m_World.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(new float3(x, y, z)) });
            m_World.SetComponent(e, Collider.Box(halfExtents));
            return e;
        }

        private void MoveBody(Entity e, float x, float y, float z)
        {
            m_World.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(new float3(x, y, z)) });
        }

        private CollisionWorldView View => m_World.GetCollisionWorld();

        private unsafe ContactManifold[] ReadContacts(int expectedCount)
        {
            Assert.IsTrue(m_World.TryGetContacts(out long ptr, out int count), "TryGetContacts should succeed");
            Assert.AreEqual(expectedCount, count, "contact count mismatch");
            Assert.AreNotEqual(0L, ptr, "contact pointer should be non-null");
            var manifolds = new ContactManifold[count];
            var p = (ContactManifold*)ptr;
            for (int i = 0; i < count; i++) manifolds[i] = *p++;
            return manifolds;
        }

        private unsafe ContactEvent[] ReadEvents(int expectedCount)
        {
            Assert.IsTrue(m_World.TryGetContactEvents(out long ptr, out int count), "TryGetContactEvents should succeed");
            Assert.AreEqual(expectedCount, count, "event count mismatch");
            Assert.AreNotEqual(0L, ptr, "event pointer should be non-null");
            var events = new ContactEvent[count];
            var p = (ContactEvent*)ptr;
            for (int i = 0; i < count; i++) events[i] = *p++;
            return events;
        }

        private static bool IsPhase(ContactEvent e, ContactEventPhase phase) => e.Phase == phase;

        private static int CountPhase(ContactEvent[] events, ContactEventPhase phase)
        {
            int n = 0;
            for (int i = 0; i < events.Length; i++) if (events[i].Phase == phase) n++;
            return n;
        }

        // ------------------------------------------------------------------
        // 场景 1：MaxCandidatePairs 超预算 → 保护性拒绝 → 恢复 → 分离
        // ------------------------------------------------------------------

        [Test]
        public void MaxCandidatePairsExceeded_ProtectivelyRejects_ThenRecovers_AndExitsOnSeparation()
        {
            // 4 个球沿 x 轴微偏移（r=0.5，最大间距 0.3 < 1.0 → 全重叠），共 C(4,2)=6 对。
            Entity b0 = AddSphere(0.0f, 0f, 0f, 0.5f);
            Entity b1 = AddSphere(0.1f, 0f, 0f, 0.5f);
            Entity b2 = AddSphere(0.2f, 0f, 0f, 0.5f);
            Entity b3 = AddSphere(0.3f, 0f, 0f, 0.5f);
            Entity[] bodies = { b0, b1, b2, b3 };

            // ---- 帧 1：正常碰撞，6 对 / 6 流形 / 6 个 Enter ----
            Tick();
            CollisionWorldView view = View;
            Assert.AreEqual(4, view.BodyCount, "frame1 body count");
            Assert.AreEqual(6, view.CandidatePairCount, "frame1 candidate pairs");
            Assert.AreEqual(6, view.ContactCount, "frame1 contacts");
            Assert.AreEqual(6, view.DetectedContactCount, "frame1 detected");
            Assert.AreEqual(6, view.ContactEventCount, "frame1 events");
            Assert.IsFalse(view.IsPublishRejected, "frame1 not rejected");

            ContactManifold[] m1 = ReadContacts(6);
            for (int i = 0; i < m1.Length; i++)
            {
                Assert.AreNotEqual(m1[i].A.Index, m1[i].B.Index, $"manifold {i}: A != B");
                Assert.GreaterOrEqual(m1[i].Count, 1, $"manifold {i}: Count >= 1");
                Assert.Less(math.length(m1[i].Normal), 1.001f, $"manifold {i}: normal unit-ish");
                Assert.Greater(math.length(m1[i].Normal), 0.999f, $"manifold {i}: normal non-zero");
            }

            ContactEvent[] ev1 = ReadEvents(6);
            Assert.AreEqual(6, CountPhase(ev1, ContactEventPhase.Enter), "frame1 all Enter");
            foreach (var b in bodies)
            {
                CollisionState st = m_World.GetComponent<CollisionState>(b);
                Assert.IsTrue(st.HasContact, $"body {b.Index} HasContact frame1");
                Assert.IsTrue(st.EnteredContact, $"body {b.Index} first contact is Enter");
                Assert.IsFalse(st.ExitedContact, $"body {b.Index} not spurious Exit");
            }

            // ---- 帧 2：预算降到 1 → 超预算保护性拒绝 ----
            SetMaxCandidatePairs(1);
            LogAssert.Expect(UnityEngine.LogType.Error, new Regex("MaxCandidatePairs"));
            Tick();

            view = View;
            Assert.IsTrue(view.IsPublishRejected, "frame2 rejected");
            Assert.AreEqual(0, view.CandidatePairCount, "frame2 pairs=0");
            Assert.AreEqual(0, view.ContactCount, "frame2 contacts=0");
            Assert.AreEqual(0, view.DetectedContactCount, "frame2 detected=0");
            Assert.AreEqual(0, view.ContactEventCount, "frame2 events=0");
            Assert.AreEqual(6, view.PreviousContactPairCount, "frame2 previous pairs preserved");
            Assert.IsFalse(m_World.TryGetContacts(out _, out _), "frame2 no contacts published");
            Assert.IsFalse(m_World.TryGetContactEvents(out _, out _), "frame2 no events published");

            // 拒绝帧空间查询仍可用：大包围盒应命中全部 4 个体。
            var hits = new NativeList<Entity>(Allocator.Temp);
            try
            {
                Aabb queryBounds = new Aabb(new float3(-2f, -2f, -2f), new float3(2f, 2f, 2f));
                bool ok = view.OverlapAabb(queryBounds, ~0u, ref hits);
                Assert.IsTrue(ok, "frame2 query ok");
                Assert.AreEqual(4, hits.Length, "frame2 query returns all 4 bodies");
                var hitSet = new HashSet<int>();
                for (int i = 0; i < hits.Length; i++) hitSet.Add(hits[i].Index);
                foreach (var b in bodies)
                    Assert.IsTrue(hitSet.Contains(b.Index), $"frame2 body {b.Index} queryable");
            }
            finally
            {
                hits.Dispose();
            }

            // 拒绝帧不制造 Enter/Exit：接触状态保持。
            foreach (var b in bodies)
            {
                CollisionState st = m_World.GetComponent<CollisionState>(b);
                Assert.IsTrue(st.HasContact, $"body {b.Index} still HasContact on rejected frame");
                Assert.IsFalse(st.EnteredContact, $"body {b.Index} no Enter on rejected frame");
                Assert.IsFalse(st.ExitedContact, $"body {b.Index} no Exit on rejected frame");
            }

            // ---- 帧 3：恢复预算 → Stay（位置未变，无 Enter/Exit）----
            SetMaxCandidatePairs(1 << 22);
            Tick();

            view = View;
            Assert.IsFalse(view.IsPublishRejected, "frame3 recovered");
            Assert.AreEqual(6, view.CandidatePairCount, "frame3 pairs");
            Assert.AreEqual(6, view.ContactCount, "frame3 contacts");
            Assert.AreEqual(6, view.ContactEventCount, "frame3 events");

            ContactEvent[] ev3 = ReadEvents(6);
            Assert.AreEqual(6, CountPhase(ev3, ContactEventPhase.Stay), "frame3 all Stay");
            Assert.AreEqual(0, CountPhase(ev3, ContactEventPhase.Enter), "frame3 no Enter");
            Assert.AreEqual(0, CountPhase(ev3, ContactEventPhase.Exit), "frame3 no Exit");

            // ---- 帧 4：把 b0 移走 → 涉及 b0 的 3 对分离 → 3 个 Exit ----
            MoveBody(b0, 10f, 0f, 0f);
            Tick();

            view = View;
            Assert.AreEqual(3, view.ContactCount, "frame4 contacts (b0 separated)");
            Assert.AreEqual(3, view.DetectedContactCount, "frame4 detected");
            Assert.AreEqual(6, view.ContactEventCount, "frame4 events (3 Stay + 3 Exit)");

            ContactEvent[] ev4 = ReadEvents(6);
            Assert.AreEqual(3, CountPhase(ev4, ContactEventPhase.Stay), "frame4 three Stay");
            Assert.AreEqual(3, CountPhase(ev4, ContactEventPhase.Exit), "frame4 three Exit");
            Assert.AreEqual(0, CountPhase(ev4, ContactEventPhase.Enter), "frame4 no Enter");

            CollisionState s0 = m_World.GetComponent<CollisionState>(b0);
            Assert.IsFalse(s0.HasContact, "b0 no longer HasContact");
            Assert.IsTrue(s0.ExitedContact, "b0 ExitedContact");
            foreach (var b in new[] { b1, b2, b3 })
            {
                CollisionState st = m_World.GetComponent<CollisionState>(b);
                Assert.IsTrue(st.HasContact, $"body {b.Index} still HasContact frame4");
                Assert.IsFalse(st.ExitedContact, $"body {b.Index} not Exit frame4");
            }
        }

        // ------------------------------------------------------------------
        // 场景 2：184 个同位箱体 → 16836 候选，跨 witness 硬上限 16384
        // ------------------------------------------------------------------

        [Test]
        public void CoincidentBoxes_16836Pairs_CrossWitnessCap_KeepContactsAndEventsComplete()
        {
            const int n = 184; // C(184,2) = 16836 > 16384 (witness hard cap)
            var boxes = new Entity[n];
            float3 halfExtents = new float3(0.25f, 0.25f, 0.25f);
            for (int i = 0; i < n; i++)
                boxes[i] = AddBox(0f, 0f, 0f, halfExtents); // 全部同位

            Tick(); // 首帧即出接触

            CollisionWorldView view = View;
            Assert.AreEqual(n, view.BodyCount, "body count");
            Assert.AreEqual(16836, view.CandidatePairCount, "candidate pairs = C(184,2)");
            Assert.AreEqual(16836, view.ContactCount, "all contacts published");
            Assert.AreEqual(16836, view.DetectedContactCount, "all detected");
            Assert.AreEqual(16836, view.ContactEventCount, "all events");
            Assert.IsFalse(view.IsPublishRejected, "not rejected (16836 < MaxCandidatePairs)");

            // 事件全为 Enter（首帧）。
            ContactEvent[] ev = ReadEvents(16836);
            Assert.AreEqual(16836, CountPhase(ev, ContactEventPhase.Enter), "all Enter");

            // 首、末流形有效（末个 pairIndex >= 16384 走回退重算路径）。
            ContactManifold[] manifolds = ReadContacts(16836);
            ValidateManifold(manifolds[0], "first");
            ValidateManifold(manifolds[16835], "last");
            // 中间抽样。
            ValidateManifold(manifolds[16383], "mid-below-cap");
            ValidateManifold(manifolds[16384], "mid-above-cap");
        }

        private static void ValidateManifold(ContactManifold m, string which)
        {
            Assert.AreNotEqual(m.A.Index, m.B.Index, $"{which}: A != B");
            Assert.GreaterOrEqual(m.Count, 1, $"{which}: Count >= 1");
            float len = math.length(m.Normal);
            Assert.Greater(len, 0.999f, $"{which}: normal non-zero (len={len})");
            Assert.Less(len, 1.001f, $"{which}: normal unit-ish (len={len})");
            ContactPoint p0 = m.GetPoint(0);
            Assert.Less(p0.Separation, 0f, $"{which}: penetrating (sep={p0.Separation})");
        }

        // ------------------------------------------------------------------
        // 场景 3：MaxContacts=1 → 输出截断，但检测计数与事件仍完整
        // ------------------------------------------------------------------

        [Test]
        public void MaxContactsOne_TruncatesOutput_KeepsDetectedAndEventsComplete()
        {
            Entity b0 = AddSphere(0.0f, 0f, 0f, 0.5f);
            Entity b1 = AddSphere(0.1f, 0f, 0f, 0.5f);
            Entity b2 = AddSphere(0.2f, 0f, 0f, 0.5f);
            Entity b3 = AddSphere(0.3f, 0f, 0f, 0.5f);

            Tick(); // 正常帧：6 对 / 6 流形 / 6 Enter
            CollisionWorldView before = View;
            Assert.AreEqual(6, before.ContactCount, "baseline contacts");
            Assert.AreEqual(6, before.ContactEventCount, "baseline events");
            ContactEvent[] evBase = ReadEvents(6);
            Assert.AreEqual(6, CountPhase(evBase, ContactEventPhase.Enter), "baseline all Enter");

            // 降 MaxContacts 到 1 → 当帧流形被截断，但检测计数与事件不受影响。
            SetMaxContacts(1);
            LogAssert.Expect(UnityEngine.LogType.Error, new Regex("MaxContacts"));
            Tick();

            CollisionWorldView view = View;
            Assert.IsFalse(view.IsPublishRejected, "MaxContacts truncation is not a publish rejection");
            Assert.AreEqual(1, view.ContactCount, "published manifolds truncated to MaxContacts");
            Assert.AreEqual(6, view.DetectedContactCount, "detected count stays full");
            Assert.AreEqual(6, view.ContactEventCount, "events stay complete");

            ContactEvent[] ev = ReadEvents(6);
            Assert.AreEqual(6, CountPhase(ev, ContactEventPhase.Stay), "all 6 Stay preserved");
            Assert.AreEqual(0, CountPhase(ev, ContactEventPhase.Enter), "no Enter (continuing contact)");

            ContactManifold[] manifolds = ReadContacts(1);
            ValidateManifold(manifolds[0], "single published manifold");
        }
    }
}
#endif
