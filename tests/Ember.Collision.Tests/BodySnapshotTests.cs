#if UNITY_5_3_OR_NEWER
// ============================================================================
// BodySnapshotTests —— N2 公开 body 快照的真实验收测试。
//
// 复用 ECSManager + Ticker + CollisionSystemGroup 的完整碰撞管线
// （Setup → Broadphase → Narrowphase → ContactEvent），在真实 World 上建球、
// 驱动 Tick，断言快照 guard 与快照内容。
//
// 整文件用 UNITY_5_3_OR_NEWER 保护：dotnet CLI 不定义该符号 → 空编译，
// 保留 CLI 编译且不影响 dotnet test；Unity Test Runner 定义它 → 真实执行
// （不再 Assert.Ignore）。
// ============================================================================
using Ember;
using Ember.Core;
using NUnit.Framework;
using Unity.Mathematics;
using Collider = Ember.Collision.Collider;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// 公开 body 快照验收：
    /// ① Ensure 后未 Tick 时真实 guard（IsQueryReady=false，快照访问器抛 InvalidOperationException）；
    /// ② 一帧宽相后快照长度 = BodyCount，且内容与实体 / Collider 按 Entity 对应
    ///    （dense 顺序不定，按 Entity 匹配；指针生命周期：Tick 后立即读取，不跨帧缓存）。
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public sealed class BodySnapshotTests
    {
        private const float Dt = 1f / 60f;
        private const float Eps = 1e-4f;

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

        private void Tick() => m_Manager.Tick(m_Ticker, Dt);

        private Entity AddSphere(float x, float y, float z, float radius)
        {
            ComponentMask mask = new ComponentMask().With<LocalToWorld>().With<Collider>();
            Entity e = m_World.CreateEntity(mask);
            m_World.SetComponent(e, new LocalToWorld { Value = float4x4.Translate(new float3(x, y, z)) });
            m_World.SetComponent(e, Collider.Sphere(radius));
            return e;
        }

        private CollisionWorldView View => m_World.GetCollisionWorld();

        [Test]
        public void Snapshot_BeforeQueryReady_Throws()
        {
            // 注册碰撞世界并初始化，但不跑宽相 → IsQueryReady == false。
            var view = m_World.EnsureCollisionWorld();
            Assert.That(view.IsQueryReady, Is.False, "broadphase has not published yet");

            // 真实 guard：所有公开快照访问器在 QueryReady 前必须抛 InvalidOperationException，
            // 而不是返回空指针或零长度视图。
            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var _ = view.BodyPosesPtr;
            });

            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var _ = view.BodyCollidersPtr;
            });

            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var _ = view.BodyFiltersPtr;
            });

            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var _ = view.BodyFlagsPtr;
            });

            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var _ = view.BodyContactFlagsPtr;
            });
        }

        [Test]
        public unsafe void Snapshot_MatchesBodyCount_AfterBroadphase()
        {
            // 三个位置、半径各异的球（dense 顺序不定，稍后按 Entity 匹配）。
            Entity sphereA = AddSphere(-3f, 0f, 0f, 0.5f);
            Entity sphereB = AddSphere(0f, 1.5f, 0f, 1.25f);
            Entity sphereC = AddSphere(4f, -2f, 1f, 2f);

            Tick(); // 一帧完整碰撞管线：Setup → Broadphase（发布快照）→ Narrowphase → ContactEvent

            var view = View;
            Assert.That(view.IsQueryReady, Is.True, "broadphase must publish after one frame");
            Assert.That(view.BodyCount, Is.EqualTo(3), "three collider entities become bodies");

            // ---- 快照数组有效性（指针生命周期：Tick 后立即读取，不跨帧缓存、不跨结构变更持有）----
            long posesPtr = view.BodyPosesPtr;
            long collidersPtr = view.BodyCollidersPtr;
            Assert.That(posesPtr, Is.Not.EqualTo(0L), "BodyPosesPtr must be non-null after publish");
            Assert.That(collidersPtr, Is.Not.EqualTo(0L), "BodyCollidersPtr must be non-null after publish");

            // BodyEntities 是 internal BufferHandle（InternalsVisibleTo("Ember.Collision.Tests")），
            // 经 World.GetBuffer 取只读 span。dense 顺序由 chunk 收集决定，不假定与创建序一致。
            Assert.That(m_World.TryGetSingleton<CollisionWorld>(out Entity owner), Is.True);
            ref var world = ref m_World.GetComponent<CollisionWorld>(owner);
            var entities = m_World.GetBuffer<Entity>(world.BodyEntities);
            // entities.Length 是物理容量（初始 16，Grow 按 2 的幂取整），不是逻辑数量；
            // 逻辑数量以 view.BodyCount 为准，容量必须容纳它。
            Assert.That(entities.Length, Is.GreaterThanOrEqualTo(view.BodyCount), "dense entity array capacity must cover BodyCount");

            BodyPose* poses = (BodyPose*)posesPtr;
            Collider* colliders = (Collider*)collidersPtr;

            // ---- 内容与实体 / Collider 对应（按 Entity 匹配）----
            (Entity entity, float3 position, float radius)[] expected =
            {
                (sphereA, new float3(-3f, 0f, 0f), 0.5f),
                (sphereB, new float3(0f, 1.5f, 0f), 1.25f),
                (sphereC, new float3(4f, -2f, 1f), 2f),
            };

            // seen[k] 证明每个期望球恰好出现一次：重复命中同一 k 会被 False 断言拦下，
            // 末尾全 True 断言保证三者均出现（不依赖计数，计数无法区分重复）。
            bool[] seen = new bool[expected.Length];
            for (int i = 0; i < view.BodyCount; i++)
            {
                Entity dense = entities[i];
                for (int k = 0; k < expected.Length; k++)
                {
                    if (expected[k].entity != dense) continue;

                    Assert.That(seen[k], Is.False, $"entity {dense} must not appear twice in the snapshot");
                    seen[k] = true;

                    BodyPose pose = poses[i];
                    Assert.That(math.length(pose.Position - expected[k].position), Is.LessThan(Eps),
                        $"body {i} (entity {dense}) position must match LocalToWorld translation");

                    Collider col = colliders[i];
                    Assert.That(col.Type, Is.EqualTo(ShapeType.Sphere), $"body {i} must carry the sphere collider");
                    Assert.That(col.Params.Radius, Is.EqualTo(expected[k].radius).Within(Eps),
                        $"body {i} (entity {dense}) collider radius must match Collider.Sphere");
                    break;
                }
            }

            for (int k = 0; k < seen.Length; k++)
                Assert.That(seen[k], Is.True, $"expected sphere {k} ({expected[k].entity}) must appear exactly once in the snapshot");
        }
    }
}
#endif
