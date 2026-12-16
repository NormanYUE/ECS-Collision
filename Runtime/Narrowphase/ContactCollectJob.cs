using Ember;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 窄相第二阶段：按前缀和给出的唯一 offset 写入流形。
    ///
    /// 计数趟写入 witness 缓存的单点流形在此直接复用（消除几何内核双算）；
    /// witness 未启用、pair 超出缓存硬上限或流形非单点时，回退确定性重算，
    /// 两条路径的输出位级一致（同一内核、同一输入、同一 A/B 填充约定）。
    /// </summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public unsafe struct ContactCollectJob : IJobParallelFor
    {
        [NativeDisableUnsafePtrRestriction] public long PairsPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyEntitiesPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyPosesPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyCollidersPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyFiltersPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyFlagsPtr;

        [NativeDisableUnsafePtrRestriction] public long VerticesPtr;

        [NativeDisableUnsafePtrRestriction] public long ContactCountsPtr;

        [NativeDisableUnsafePtrRestriction] public long ContactOffsetsPtr;

        [NativeDisableUnsafePtrRestriction] public long ContactsPtr;

        /// <summary>witness 缓存（槽位 = pairIndex，由计数趟写入）；为空（0）时全部重算。</summary>
        [NativeDisableUnsafePtrRestriction] public long PairWitnessPtr;

        /// <summary>witness 有效位图（byte 0/1，长度 = PairWitnessCapacity）。</summary>
        [NativeDisableUnsafePtrRestriction] public long PairWitnessValidPtr;

        public int BodyCount;
        public int VertexCount;
        public int OutputLimit;
        public int PairCapacity;

        /// <summary>witness 缓存元素数（= min(PairCapacity, PairWitnessHardCap)）。</summary>
        public int PairWitnessCapacity;
        public int ContactCapacity;
        public CollisionDimension Dimension;
        public bool SkipStaticPairs;

        public unsafe void Execute(int pairIndex)
        {
            var Pairs = (CandidatePair*)PairsPtr;
            var BodyEntities = (Entity*)BodyEntitiesPtr;
            var BodyPoses = (BodyPose*)BodyPosesPtr;
            var BodyColliders = (Collider*)BodyCollidersPtr;
            var BodyFilters = (CollisionFilter*)BodyFiltersPtr;
            var BodyFlags = (byte*)BodyFlagsPtr;
            var Vertices = (float3*)VerticesPtr;
            var ContactCounts = (int*)ContactCountsPtr;
            var ContactOffsets = (int*)ContactOffsetsPtr;
            var Contacts = (ContactManifold*)ContactsPtr;
            var PairWitness = (ContactManifoldWitness*)PairWitnessPtr;
            var PairWitnessValid = (byte*)PairWitnessValidPtr;
            if (pairIndex < 0 || pairIndex >= PairCapacity || ContactCounts[pairIndex] <= 0) return;

            int output = ContactOffsets[pairIndex];
            if (output < 0 || output >= OutputLimit || output >= ContactCapacity)
                return;

            CandidatePair pair = Pairs[pairIndex];
            int bodyA = pair.BodyA;
            int bodyB = pair.BodyB;
            if (bodyA < 0 || bodyB < 0 || bodyA >= BodyCount || bodyB >= BodyCount) return;
            if (!NarrowphaseMath.IsPairEligible(
                    BodyFilters[bodyA], BodyFlags[bodyA],
                    BodyFilters[bodyB], BodyFlags[bodyB], SkipStaticPairs))
                return;

            ContactManifold manifold;
            bool fromWitness = PairWitnessValid != null
                && PairWitness != null
                && pairIndex < PairWitnessCapacity
                && PairWitnessValid[pairIndex] != 0;

            if (fromWitness)
            {
                // 计数趟已构建过同一确定性几何内核：单点流形直接复用，零重算。
                // A / B 仍按本趟约定填充（计数趟不写实体句柄）。
                ContactManifoldWitness witness = PairWitness[pairIndex];
                manifold = default;
                manifold.Normal = witness.Normal;
                manifold.Count = 1;
                manifold.P0 = witness.Point;
            }
            else
            {
                // 回退：witness 未启用 / 超上限 / 非单点流形 → 原重算路径，
                // 输出与历史版本位级一致（同一确定性内核、同一输入）。
                float3* vertexPool = VertexCount > 0 && Vertices != null
                    ? (float3*)Vertices
                    : null;
                if (!NarrowphaseMath.TryBuildManifold(
                        BodyColliders[bodyA], BodyPoses[bodyA],
                        BodyColliders[bodyB], BodyPoses[bodyB],
                        Dimension, vertexPool, VertexCount, out manifold))
                    return;
            }

            manifold.A = BodyEntities[bodyA];
            manifold.B = BodyEntities[bodyB];
            Contacts[output] = manifold;
        }
    }
}
