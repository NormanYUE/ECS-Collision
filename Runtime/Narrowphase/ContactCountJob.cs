using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 窄相第一阶段：每个候选 pair 独立判定，写出 0/1 个流形。
    /// 后续前缀和据此给每个命中 pair 分配确定性的输出位置。
    ///
    /// 命中且流形为单点时，把法线与接触点写入 witness 缓存
    /// （槽位 = pairIndex，硬上限 <see cref="CollisionWorldView.PairWitnessHardCap"/>），
    /// 收集趟据此直接复用、不再重算几何内核；缓存未命中（含多点 / 超上限）
    /// 时收集趟回退原重算路径，结果位级一致。
    /// </summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public unsafe struct ContactCountJob : IJobParallelFor
    {
        [NativeDisableUnsafePtrRestriction] public long PairsPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyPosesPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyCollidersPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyFiltersPtr;

        [NativeDisableUnsafePtrRestriction] public long BodyFlagsPtr;

        [NativeDisableUnsafePtrRestriction] public long VerticesPtr;

        [NativeDisableUnsafePtrRestriction] public long ContactCountsPtr;

        /// <summary>witness 缓存（槽位 = pairIndex）；为空（0）时不缓存，收集趟全部重算。</summary>
        [NativeDisableUnsafePtrRestriction] public long PairWitnessPtr;

        /// <summary>witness 有效位图（byte 0/1，长度 = PairWitnessCapacity）。</summary>
        [NativeDisableUnsafePtrRestriction] public long PairWitnessValidPtr;

        public int BodyCount;
        public int VertexCount;
        public int PairCapacity;

        /// <summary>witness 缓存元素数（= min(PairCapacity, PairWitnessHardCap)）。</summary>
        public int PairWitnessCapacity;
        public CollisionDimension Dimension;
        public bool SkipStaticPairs;

        public unsafe void Execute(int pairIndex)
        {
            var Pairs = (CandidatePair*)PairsPtr;
            var BodyPoses = (BodyPose*)BodyPosesPtr;
            var BodyColliders = (Collider*)BodyCollidersPtr;
            var BodyFilters = (CollisionFilter*)BodyFiltersPtr;
            var BodyFlags = (byte*)BodyFlagsPtr;
            var Vertices = (float3*)VerticesPtr;
            var ContactCounts = (int*)ContactCountsPtr;
            var PairWitness = (ContactManifoldWitness*)PairWitnessPtr;
            var PairWitnessValid = (byte*)PairWitnessValidPtr;
            ContactCounts[pairIndex] = 0;
            if (pairIndex < 0 || pairIndex >= PairCapacity) return;

            // witness 槽位 = pairIndex 1:1，且只在硬上限内。
            // 有效位在本趟<b>无条件</b>写（先清 0，命中且单点才写 1），
            // 覆盖上一帧残留，收集趟因此永远读不到跨帧陈旧数据。
            bool canCache = PairWitnessValid != null
                && PairWitness != null
                && pairIndex < PairWitnessCapacity;
            if (canCache) PairWitnessValid[pairIndex] = 0;

            CandidatePair pair = Pairs[pairIndex];
            int bodyA = pair.BodyA;
            int bodyB = pair.BodyB;
            if (bodyA < 0 || bodyB < 0 || bodyA >= BodyCount || bodyB >= BodyCount) return;
            if (!NarrowphaseMath.IsPairEligible(
                    BodyFilters[bodyA], BodyFlags[bodyA],
                    BodyFilters[bodyB], BodyFlags[bodyB], SkipStaticPairs))
                return;

            float3* vertexPool = VertexCount > 0 && Vertices != null
                ? (float3*)Vertices
                : null;
            if (!NarrowphaseMath.TryBuildManifold(
                BodyColliders[bodyA], BodyPoses[bodyA],
                BodyColliders[bodyB], BodyPoses[bodyB],
                Dimension, vertexPool, VertexCount, out ContactManifold manifold))
                return;

            ContactCounts[pairIndex] = 1;

            // 只缓存单点流形（当前几何内核的全部命中形态）；
            // Count != 1 的流形不缓存，收集趟走原重算回退——未来多点扩展不丢数据。
            if (canCache && manifold.Count == 1)
            {
                PairWitness[pairIndex] = new ContactManifoldWitness
                {
                    Normal = manifold.Normal,
                    Point = manifold.P0,
                };
                PairWitnessValid[pairIndex] = 1;
            }
        }
    }
}
