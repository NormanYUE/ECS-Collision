using System;
using System.Collections.Generic;
using Ember;
using NUnit.Framework;
using Unity.Mathematics;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// witness 缓存（任务 C：消除命中几何双算）的 CLI 级对拍。
    ///
    /// 手动 Execute 两个真实生产 Job（ContactCountJob / ContactCollectJob），验证：
    /// 1. witness 命中路径与回退重算路径的输出<b>位级一致</b>（同一确定性内核）；
    /// 2. 计数趟对 witness 有效位<b>无条件</b>写（先清 0），收集趟永远读不到跨帧陈旧数据；
    /// 3. pairIndex 超出 PairWitnessCapacity（硬上限 16384 的缩比模拟）时静默回退重算，
    ///    输出仍正确——低命中率 / 超预算不为全部 pair 分配巨型缓存；
    /// 4. <see cref="CollisionState.FreezeEdges"/>（拒绝帧边沿冻结）的双位对齐语义。
    /// </summary>
    [TestFixture]
    public unsafe class ContactWitnessTests
    {
        private const float Eps = 1e-5f;

        private static BodyPose PoseAt(float3 position) => new BodyPose
        {
            Position = position,
            Rotation = quaternion.identity,
            Scale = 1f,
        };

        /// <summary>球-球心距 1.5（半径 1）→ 单点流形：Normal=(1,0,0)、Separation=-0.5、P0=(0.75,0,0)。</summary>
        private static void AssertSphereSphereManifold(ContactManifold manifold)
        {
            Assert.That(manifold.Count, Is.EqualTo(1));
            Assert.That(manifold.Normal, Is.EqualTo(new float3(1f, 0f, 0f)).Using(Float3Comparer.Within(Eps)));
            Assert.That(manifold.P0.Separation, Is.EqualTo(-0.5f).Within(Eps));
            Assert.That(manifold.P0.Position, Is.EqualTo(new float3(0.75f, 0f, 0f)).Using(Float3Comparer.Within(Eps)));
        }

        /// <summary>两体场景：pair = (0,1)。separation 决定重叠（1.5）或分离（3.0）。</summary>
        private static (CandidatePair[] pairs, BodyPose[] poses, Collider[] colliders,
            CollisionFilter[] filters, byte[] flags, Entity[] entities) MakeScene(float separation)
        {
            return (
                new[] { new CandidatePair { BodyA = 0, BodyB = 1 } },
                new[] { PoseAt(float3.zero), PoseAt(new float3(separation, 0f, 0f)) },
                new[] { Collider.Sphere(1f), Collider.Sphere(1f) },
                new[] { CollisionFilter.Default, CollisionFilter.Default },
                new byte[] { (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit),
                            (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit) },
                new Entity[2]);
        }

        private static ContactCountJob MakeCountJob(
            CandidatePair* pairs, BodyPose* poses, Collider* colliders, CollisionFilter* filters,
            byte* flags, int* counts, ContactManifoldWitness* witness, byte* valid,
            int pairCapacity, int witnessCapacity)
        {
            return new ContactCountJob
            {
                PairsPtr = (long)pairs,
                BodyPosesPtr = (long)poses,
                BodyCollidersPtr = (long)colliders,
                BodyFiltersPtr = (long)filters,
                BodyFlagsPtr = (long)flags,
                VerticesPtr = 0,
                ContactCountsPtr = (long)counts,
                PairWitnessPtr = witness == null ? 0 : (long)witness,
                PairWitnessValidPtr = valid == null ? 0 : (long)valid,
                BodyCount = 2,
                VertexCount = 0,
                PairCapacity = pairCapacity,
                PairWitnessCapacity = witnessCapacity,
                Dimension = CollisionDimension.XYZ,
                SkipStaticPairs = false,
            };
        }

        private static ContactCollectJob MakeCollectJob(
            CandidatePair* pairs, Entity* entities, BodyPose* poses, Collider* colliders,
            CollisionFilter* filters, byte* flags, int* counts, int* offsets, ContactManifold* contacts,
            ContactManifoldWitness* witness, byte* valid,
            int pairCapacity, int witnessCapacity, int outputLimit, int contactCapacity)
        {
            return new ContactCollectJob
            {
                PairsPtr = (long)pairs,
                BodyEntitiesPtr = (long)entities,
                BodyPosesPtr = (long)poses,
                BodyCollidersPtr = (long)colliders,
                BodyFiltersPtr = (long)filters,
                BodyFlagsPtr = (long)flags,
                VerticesPtr = 0,
                ContactCountsPtr = (long)counts,
                ContactOffsetsPtr = (long)offsets,
                ContactsPtr = (long)contacts,
                PairWitnessPtr = witness == null ? 0 : (long)witness,
                PairWitnessValidPtr = valid == null ? 0 : (long)valid,
                BodyCount = 2,
                VertexCount = 0,
                OutputLimit = outputLimit,
                PairCapacity = pairCapacity,
                PairWitnessCapacity = witnessCapacity,
                ContactCapacity = contactCapacity,
                Dimension = CollisionDimension.XYZ,
                SkipStaticPairs = false,
            };
        }

        [Test]
        public void WitnessHit_CountsAndCaches_SinglePointManifold()
        {
            var (pairs, poses, colliders, filters, flags, entities) = MakeScene(1.5f);
            var counts = new int[1];
            var witness = new ContactManifoldWitness[4];
            var valid = new byte[4];

            fixed (CandidatePair* p = pairs)
            fixed (BodyPose* po = poses)
            fixed (Collider* co = colliders)
            fixed (CollisionFilter* fi = filters)
            fixed (byte* fl = flags)
            fixed (int* c = counts)
            fixed (ContactManifoldWitness* w = witness)
            fixed (byte* v = valid)
            {
                MakeCountJob(p, po, co, fi, fl, c, w, v, 4, 4).Execute(0);

                Assert.That(counts[0], Is.EqualTo(1), "重叠球对应命中");
                Assert.That(valid[0], Is.EqualTo(1), "单点命中应写入 witness 有效位");
                Assert.That(witness[0].Normal, Is.EqualTo(new float3(1f, 0f, 0f)).Using(Float3Comparer.Within(Eps)));
                Assert.That(witness[0].Point.Separation, Is.EqualTo(-0.5f).Within(Eps));
                Assert.That(witness[0].Point.Position, Is.EqualTo(new float3(0.75f, 0f, 0f)).Using(Float3Comparer.Within(Eps)));
            }
        }

        [Test]
        public void WitnessPath_BitIdenticalToRecomputePath()
        {
            // 同一场景跑两条收集路径：witness 复用 vs 禁用 witness 重算。
            // 输出（含 A/B 实体填充约定）必须位级一致。
            var (pairs, poses, colliders, filters, flags, entities) = MakeScene(1.5f);
            var counts = new int[1] { 1 };
            var offsets = new int[1] { 0 };
            var witness = new ContactManifoldWitness[4];
            var valid = new byte[4];
            var contactsViaWitness = new ContactManifold[2];
            var contactsViaRecompute = new ContactManifold[2];

            fixed (CandidatePair* p = pairs)
            fixed (BodyPose* po = poses)
            fixed (Collider* co = colliders)
            fixed (CollisionFilter* fi = filters)
            fixed (byte* fl = flags)
            fixed (Entity* en = entities)
            fixed (int* c = counts)
            fixed (int* off = offsets)
            fixed (ContactManifoldWitness* w = witness)
            fixed (byte* v = valid)
            fixed (ContactManifold* cw = contactsViaWitness)
            fixed (ContactManifold* cr = contactsViaRecompute)
            {
                // 计数趟（写 witness）。
                MakeCountJob(p, po, co, fi, fl, c, w, v, 4, 4).Execute(0);
                Assert.That(valid[0], Is.EqualTo(1));

                // 收集趟 A：witness 命中路径。
                MakeCollectJob(p, en, po, co, fi, fl, c, off, cw, w, v, 4, 4, 2, 2).Execute(0);

                // 收集趟 B：禁用 witness（指针 = 0）→ 强制重算。
                MakeCollectJob(p, en, po, co, fi, fl, c, off, cr, null, null, 4, 4, 2, 2).Execute(0);
            }

            ContactManifold a = contactsViaWitness[0];
            ContactManifold b = contactsViaRecompute[0];
            Assert.That(NewBytes(a), Is.EqualTo(NewBytes(b)), "witness 路径与重算路径必须位级一致");
            AssertSphereSphereManifold(a);
            AssertSphereSphereManifold(b);
        }

        [Test]
        public void MissAfterHit_ValidBitCleared_NoStaleWitnessReadable()
        {
            // 帧 1 重叠 → valid=1；帧 2 分离 → 计数趟无条件清 0（不读旧值、不留陈旧位）。
            var (pairs, poses, colliders, filters, flags, entities) = MakeScene(1.5f);
            var counts = new int[1];
            var witness = new ContactManifoldWitness[4];
            var valid = new byte[4];

            fixed (CandidatePair* p = pairs)
            fixed (BodyPose* po = poses)
            fixed (Collider* co = colliders)
            fixed (CollisionFilter* fi = filters)
            fixed (byte* fl = flags)
            fixed (int* c = counts)
            fixed (ContactManifoldWitness* w = witness)
            fixed (byte* v = valid)
            {
                var job = MakeCountJob(p, po, co, fi, fl, c, w, v, 4, 4);
                job.Execute(0);
                Assert.That(valid[0], Is.EqualTo(1));

                // 帧 2：把 B 移开（同一指针缓冲内改值，模拟下一帧姿态更新）。
                poses[1] = PoseAt(new float3(3.0f, 0f, 0f));
                job.Execute(0);

                Assert.That(counts[0], Is.EqualTo(0), "分离后不应命中");
                Assert.That(valid[0], Is.EqualTo(0), "计数趟必须无条件清有效位，防止跨帧陈旧读取");
            }
        }

        [Test]
        public void MissFrame_CollectSkipsWrite_ContactsUntouched()
        {
            // 计数 0 的 pair：收集趟早退，不写 Contacts（不发布陈旧流形）。
            var (pairs, poses, colliders, filters, flags, entities) = MakeScene(3.0f); // 分离
            var counts = new int[1];
            var offsets = new int[1] { 0 };
            var witness = new ContactManifoldWitness[4];
            var valid = new byte[4];
            var contacts = new ContactManifold[2];
            contacts[0] = new ContactManifold { Count = 99 }; // 哨兵：若被改写即失败

            fixed (CandidatePair* p = pairs)
            fixed (BodyPose* po = poses)
            fixed (Collider* co = colliders)
            fixed (CollisionFilter* fi = filters)
            fixed (byte* fl = flags)
            fixed (Entity* en = entities)
            fixed (int* c = counts)
            fixed (int* off = offsets)
            fixed (ContactManifoldWitness* w = witness)
            fixed (byte* v = valid)
            fixed (ContactManifold* ct = contacts)
            {
                MakeCountJob(p, po, co, fi, fl, c, w, v, 4, 4).Execute(0);
                Assert.That(counts[0], Is.EqualTo(0));

                MakeCollectJob(p, en, po, co, fi, fl, c, off, ct, w, v, 4, 4, 2, 2).Execute(0);
            }

            Assert.That(contacts[0].Count, Is.EqualTo(99), "未命中 pair 不得写输出槽");
        }

        [Test]
        public void BeyondWitnessCapacity_SilentlyFallsBackToRecompute_OutputStillCorrect()
        {
            // PairWitnessCapacity=1（缩比模拟硬上限 16384）：pair0 在缓存内、pair1 超界。
            // pair1 不写 valid（保持 0），收集趟回退重算，输出仍与 pair0 位级一致。
            var (pairs, poses, colliders, filters, flags, entities) = MakeScene(1.5f);
            // pair1 与 pair0 指向同一对重叠球（相同几何，便于位级比对）。
            var pairs2 = new CandidatePair[2];
            pairs2[0] = new CandidatePair { BodyA = 0, BodyB = 1 };
            pairs2[1] = new CandidatePair { BodyA = 0, BodyB = 1 };

            var counts = new int[2];
            var offsets = new int[2] { 0, 1 };
            var witness = new ContactManifoldWitness[4];
            var valid = new byte[4];
            var contacts = new ContactManifold[4];

            fixed (CandidatePair* p = pairs2)
            fixed (BodyPose* po = poses)
            fixed (Collider* co = colliders)
            fixed (CollisionFilter* fi = filters)
            fixed (byte* fl = flags)
            fixed (Entity* en = entities)
            fixed (int* c = counts)
            fixed (int* off = offsets)
            fixed (ContactManifoldWitness* w = witness)
            fixed (byte* v = valid)
            fixed (ContactManifold* ct = contacts)
            {
                var countJob = MakeCountJob(p, po, co, fi, fl, c, w, v, 2, 1); // witnessCapacity=1
                countJob.Execute(0);
                countJob.Execute(1);

                Assert.That(counts[0], Is.EqualTo(1));
                Assert.That(counts[1], Is.EqualTo(1));
                Assert.That(valid[0], Is.EqualTo(1), "缓存内 pair 应写有效位");
                Assert.That(valid[1], Is.EqualTo(0), "超界 pair 不得写有效位");

                var collectJob = MakeCollectJob(p, en, po, co, fi, fl, c, off, ct, w, v, 2, 1, 4, 4);
                collectJob.Execute(0);
                collectJob.Execute(1);
            }

            Assert.That(NewBytes(contacts[0]), Is.EqualTo(NewBytes(contacts[1])),
                "超界回退重算的输出必须与缓存路径一致");
            AssertSphereSphereManifold(contacts[0]);
            AssertSphereSphereManifold(contacts[1]);
        }

        [Test]
        public void FreezeEdges_KeepsContact_HadEqualsHas_NoEdge()
        {
            // 接触中冻结：双位对齐 → HadContact == HasContact → 无 Enter/Exit 边沿。
            var state = default(CollisionState);
            state.HasContact = true;
            Assert.That(state.EnteredContact, Is.True); // 首次接触

            state.FreezeEdges();
            Assert.That(state.HasContact, Is.True, "冻结不得改变当前接触");
            Assert.That(state.HadContact, Is.True, "冻结后 HadContact 对齐 HasContact");
            Assert.That(state.EnteredContact, Is.False, "接触保持 → 不得再报 Enter");
            Assert.That(state.ExitedContact, Is.False);

            // 连续多帧冻结：边沿恒为假（拒绝帧不重放）。
            for (int i = 0; i < 5; i++)
            {
                state.FreezeEdges();
                Assert.That(state.EnteredContact, Is.False);
                Assert.That(state.ExitedContact, Is.False);
            }
        }

        [Test]
        public void FreezeEdges_NoContact_StaysNoContact_NoEdge()
        {
            // 未接触冻结：双位皆 0 → 仍无接触、无边沿。
            var state = default(CollisionState);
            state.FreezeEdges();
            Assert.That(state.HasContact, Is.False);
            Assert.That(state.HadContact, Is.False);
            Assert.That(state.EnteredContact, Is.False);
            Assert.That(state.ExitedContact, Is.False);
        }

        [Test]
        public void FreezeEdges_ThenRealFrame_EdgeSemanticsResume()
        {
            // 冻结后恢复真实帧：失去接触 → 报一次 Exit（正常边沿），
            // 之后 ShiftHistory 正常推进——冻结只影响冻结帧本身。
            var state = default(CollisionState);
            state.HasContact = true;
            state.FreezeEdges();
            Assert.That(state.ExitedContact, Is.False);

            state.HasContact = false; // 下一正常帧：真实失去接触
            Assert.That(state.ExitedContact, Is.True, "恢复真实帧后边沿语义照常");
            Assert.That(state.EnteredContact, Is.False);
        }

        /// <summary>blittable 结构按字节比较（覆盖 Normal/Count/P0-P3/A/B 全部字段）。</summary>
        private static byte[] NewBytes(ContactManifold manifold)
        {
            int size = System.Runtime.InteropServices.Marshal.SizeOf<ContactManifold>();
            var buffer = new byte[size];
            fixed (byte* dst = buffer)
            {
                // 源是调用方栈上的值参数：unsafe 上下文允许直接取址，
                // 编译器在调用期间自动钉住，无需再套一层 fixed（CS0213）。
                System.Buffer.MemoryCopy(&manifold, dst, size, size);
            }
            return buffer;
        }

        private class Float3Comparer : IEqualityComparer<float3>
        {
            private readonly float _tolerance;
            private Float3Comparer(float tolerance) => _tolerance = tolerance;
            public static Float3Comparer Within(float tolerance) => new Float3Comparer(tolerance);
            public bool Equals(float3 x, float3 y) => math.all(math.abs(x - y) <= _tolerance);
            public int GetHashCode(float3 obj) => obj.x.GetHashCode() ^ obj.y.GetHashCode() ^ obj.z.GetHashCode();
        }
    }
}
