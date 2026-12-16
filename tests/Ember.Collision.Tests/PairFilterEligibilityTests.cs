using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// 成对过滤提前（任务 B）的判定源对拍。
    ///
    /// 两层验证：
    /// 1. <see cref="NarrowphaseMath.IsCandidateEligible"/>（宽相 BVH 与窄相共用的单一判定源）
    ///    的全组合矩阵：参与位开关 × 静态-静态开关 × 层掩码方向 × 零掩码。
    /// 2. BvhBuilder 带过滤重载的「计数趟 == 收集趟」一致性，以及与暴力枚举
    ///    （同一判定函数逐对应用）的集合一致——既不漏（漏检 = 穿模）也不多（多余 = 浪费）。
    ///
    /// 注：候选过滤是维度无关的纯布尔判定（2D / 3D 共用同一函数），
    /// 因此无需按 CollisionDimension 分用例；几何维度的对拍在 NarrowphaseMathTests。
    /// </summary>
    [TestFixture]
    public unsafe class PairFilterEligibilityTests
    {
        private const byte Participation = (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit);

        private static CollisionFilter Filter(uint belongsTo, uint collidesWith) =>
            new CollisionFilter(belongsTo, collidesWith);

        // ---------- IsCandidateEligible 矩阵 ----------

        [Test]
        public void Eligible_BothActive_MasksAllow_BothSwitchesOff_ReturnsTrue()
        {
            var a = Filter(1u, ~0u);
            var b = Filter(1u, ~0u);
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, b, Participation, false, false),
                Is.True);
        }

        [Test]
        public void Inactive_SideFailsParticipation_OnlyWhenSwitchOn()
        {
            var a = Filter(1u, ~0u);
            var b = Filter(1u, ~0u);
            byte inactive = CollisionBody.StaticBit; // 无 Enabled/Active 位

            // skipInactivePairs = true → 任一侧缺参与位即拒绝。
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, b, inactive, true, false),
                Is.False);
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, inactive, b, Participation, true, false),
                Is.False);

            // skipInactivePairs = false → 不做参与位检查（与宽相传 0 参与位的旧行为一致）。
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, b, inactive, false, false),
                Is.True);
        }

        [Test]
        public void StaticStatic_RejectedOnlyWhenSwitchOn()
        {
            var a = Filter(1u, ~0u);
            var b = Filter(1u, ~0u);
            byte bothStatic = (byte)(Participation | CollisionBody.StaticBit);
            byte oneStatic = (byte)(Participation | CollisionBody.StaticBit);

            // 双静态：skipStaticPairs = true 拒绝，false 放行。
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, bothStatic, b, bothStatic, true, true),
                Is.False);
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, bothStatic, b, bothStatic, true, false),
                Is.True);

            // 单静态：开关如何都放行（SkipStaticPairs 语义只针对「双静态」）。
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, oneStatic, b, Participation, true, true),
                Is.True);
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, b, oneStatic, true, true),
                Is.True);
        }

        [Test]
        public void LayerMasks_CheckedBidirectionally()
        {
            // a 允许 layer1，b 属于 layer1；但 b 不允许 layer0（a 属于 layer0）→ 单向放行、双向拒绝。
            var a = Filter(1u << 0, 1u << 1);
            var b = Filter(1u << 1, ~(1u << 0));
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, b, Participation, true, false),
                Is.False, "只满足单向掩码不算通过");

            // 双向都满足 → 通过。
            var c = Filter(1u << 1, 1u << 0);
            Assert.That(NarrowphaseMath.IsCandidateEligible(a, Participation, c, Participation, true, false),
                Is.True);
        }

        [Test]
        public void ZeroMask_AlwaysRejected()
        {
            var zero = Filter(0u, 0u);
            var normal = Filter(1u, ~0u);
            Assert.That(NarrowphaseMath.IsCandidateEligible(zero, Participation, normal, Participation, true, false),
                Is.False);
            Assert.That(NarrowphaseMath.IsCandidateEligible(normal, Participation, zero, Participation, true, false),
                Is.False);
        }

        [Test]
        public void PublicIsPairEligible_ForwardsWithParticipationAlwaysOn()
        {
            // 公开旧签名 == IsCandidateEligible(skipInactivePairs: true)。
            var a = Filter(1u, ~0u);
            var b = Filter(1u, ~0u);
            byte inactive = CollisionBody.StaticBit;

            Assert.That(NarrowphaseMath.IsPairEligible(a, Participation, b, inactive, false),
                Is.False);
            Assert.That(NarrowphaseMath.IsPairEligible(a, Participation, b, Participation, false),
                Is.True);
            Assert.That(NarrowphaseMath.IsPairEligible(a, Participation, b, Participation, true),
                Is.True, "单静态不受 SkipStaticPairs 影响");
        }

        // ---------- BvhBuilder 带过滤重载：计数 == 收集 == 暴力 ----------

        /// <summary>在 4×4 栅格上建 BVH（半径 1、间距 0.5 → 大量相邻重叠），逐叶对拍。</summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void BvhFiltered_CountEqualsCollectEqualsBruteForce(bool skipStaticPairs, bool skipInactivePairs)
        {
            const int side = 4;
            const int count = side * side;
            const float spacing = 0.5f;

            var positions = new float3[count];
            for (int i = 0; i < count; i++)
                positions[i] = new float3(
                    (i % side) * spacing,
                    (i / side) * spacing,
                    0f);

            // 过滤器布局：偶数下标属 layer0 只允许 layer1；奇数下标属 layer1 只允许 layer0；
            // 再留一组零掩码体（下标 %7==3）验证「掩码拒绝」确实进入候选集差异。
            var filters = new CollisionFilter[count];
            var flags = new byte[count];
            for (int i = 0; i < count; i++)
            {
                if (i % 7 == 3)
                {
                    filters[i] = Filter(0u, 0u); // 零掩码：任何对手都被拒
                    flags[i] = Participation;
                }
                else if (i % 2 == 0)
                {
                    filters[i] = Filter(1u << 0, 1u << 1);
                    flags[i] = (byte)(Participation | (i % 5 == 0 ? CollisionBody.StaticBit : 0));
                }
                else
                {
                    filters[i] = Filter(1u << 1, 1u << 0);
                    flags[i] = (byte)(Participation | (i % 5 == 2 ? CollisionBody.StaticBit : 0));
                }
            }
            // 非活动体（缺 Enabled/Active 位）：只在 skipInactivePairs=false 时可能进入候选。
            flags[5] = CollisionBody.StaticBit;
            flags[11] = 0;

            WithFilteredTree(count, positions, (nodes, bounds, order, stack, leafCapacity, root) =>
            {
                fixed (CollisionFilter* f = filters)
                fixed (byte* fl = flags)
                {
                    byte participationBits = skipInactivePairs ? Participation : (byte)0;
                    var expected = BruteForceFilteredPairs(bounds, count, f, fl,
                        participationBits, skipStaticPairs, skipInactivePairs);

                    for (int i = 0; i < count; i++)
                    {
                        // 计数趟（新重载）。
                        var countResult = BvhBuilder.CountHierarchyOverlaps(
                            nodes, root, i, &bounds[order[i]], stack, 512, order, fl,
                            participationBits, f, skipStaticPairs, skipInactivePairs);
                        Assert.That(countResult.Overflow, Is.False, $"叶 {i} 遍历栈溢出");

                        // 收集趟（新重载，同一判定源）。
                        var hits = new CandidatePair[leafCapacity];
                        fixed (CandidatePair* outPairs = hits)
                        {
                            var collectResult = BvhBuilder.CollectPairsInto(
                                nodes, root, i, &bounds[order[i]], stack, 512, order,
                                outPairs, 0, leafCapacity, fl, participationBits,
                                f, skipStaticPairs, skipInactivePairs);
                            Assert.That(collectResult.Overflow, Is.False, $"叶 {i} 输出溢出");
                            Assert.That(collectResult.Count, Is.EqualTo(countResult.Count),
                                $"叶 {i} 计数趟与收集趟不一致（提前过滤破坏了两趟同源性）");

                            var collected = new List<(int, int)>();
                            for (int h = 0; h < collectResult.Count; h++)
                                collected.Add((hits[h].BodyA, hits[h].BodyB));
                            collected.Sort();

                            // 叶 i 只向「排序位置更大」的对手产出 pair（MaxLeaf > leafIndex 剪枝），
                            // order 为恒等时即 j > i；归一化后 pair 恒为 (i, j)。
                            var leafExpected = new List<(int, int)>();
                            foreach (var pair in expected)
                                if (pair.Item1 == order[i])
                                    leafExpected.Add(pair);
                            leafExpected.Sort();

                            Assert.That(collected, Is.EqualTo(leafExpected),
                                $"叶 {i} 的候选集与暴力对拍不一致（skipStatic={skipStaticPairs} skipInactive={skipInactivePairs}）；collected=[{string.Join(",", collected)}] expected=[{string.Join(",", leafExpected)}]");
                        }
                    }
                }
            });
        }

        [Test]
        public void BvhNullFilters_BehavesExactlyLikeLegacyPath()
        {
            // bodyFilters=null + 开关默认 → 与旧签名（无过滤参数）逐叶一致：
            // 新重载不得在无过滤器时改变任何历史行为。
            const int count = 16;
            var positions = new float3[count];
            for (int i = 0; i < count; i++)
                positions[i] = new float3(i % 4 * 0.5f, i / 4 * 0.5f, 0f);

            WithFilteredTree(count, positions, (nodes, bounds, order, stack, leafCapacity, root) =>
            {
                for (int i = 0; i < count; i++)
                {
                    var legacy = BvhBuilder.CountHierarchyOverlaps(
                        nodes, root, i, &bounds[order[i]], stack, 512, order, null, 0);
                    var forwarded = BvhBuilder.CountHierarchyOverlaps(
                        nodes, root, i, &bounds[order[i]], stack, 512, order, null, 0,
                        null, false, true);
                    Assert.That(forwarded.Count, Is.EqualTo(legacy.Count));
                    Assert.That(forwarded.Overflow, Is.EqualTo(legacy.Overflow));
                }
            });
        }

        /// <summary>暴力对拍：与 BvhBuilder 叶分支完全同源的判定（参与位 + 单一判定源）。</summary>
        private static List<(int A, int B)> BruteForceFilteredPairs(
            Aabb* bounds, int count, CollisionFilter* filters, byte* flags,
            byte participationBits, bool skipStaticPairs, bool skipInactivePairs)
        {
            var pairs = new List<(int, int)>();
            for (int i = 0; i < count; i++)
            {
                if (participationBits != 0 && (flags[i] & participationBits) != participationBits)
                    continue; // 自身未参与 → 不产出（与 IsParticipating 同语义）
                for (int j = i + 1; j < count; j++)
                {
                    if (!Aabb.Overlaps(bounds[i], bounds[j])) continue;
                    if (participationBits != 0 && (flags[j] & participationBits) != participationBits)
                        continue;
                    if (!NarrowphaseMath.IsCandidateEligible(
                            filters[i], flags[i], filters[j], flags[j],
                            skipInactivePairs, skipStaticPairs))
                        continue;
                    pairs.Add((i, j));
                }
            }
            return pairs;
        }

        private delegate void FilteredTreeBody(
            BvhNode* nodes, Aabb* bounds, int* order, int* stack, int leafCapacity, int root);

        /// <summary>在栅格位置上建 LBVH 并执行指针逻辑（仿 BvhBuilderTests.WithTree）。</summary>
        private static void WithFilteredTree(int count, float3[] positions, FilteredTreeBody body)
        {
            const int maxNodes = 4 * 512;
            const int stackDepth = 512;
            var nodeStore = new BvhNode[maxNodes];
            var boundsStore = new Aabb[count];
            var orderStore = new int[count];
            var stackStore = new int[stackDepth];

            fixed (BvhNode* nodes = nodeStore)
            fixed (Aabb* bounds = boundsStore)
            fixed (int* order = orderStore)
            fixed (int* stack = stackStore)
            {
                int leafCapacity = 1;
                while (leafCapacity < count) leafCapacity <<= 1;

                for (int i = 0; i < count; i++)
                {
                    order[i] = i;
                    bounds[i] = Aabb.FromCenterExtents(positions[i], new float3(1f));
                }

                BvhBuilder.BuildLeaves(nodes, bounds, order, count, leafCapacity);

                int levelStart = 0;
                int levelCount = leafCapacity;
                int parentStart = leafCapacity;
                while (levelCount > 1)
                {
                    int parentCount = levelCount >> 1;
                    BvhBuilder.MergeLevel(nodes, levelStart, levelCount, parentStart);
                    levelStart = parentStart;
                    levelCount = parentCount;
                    parentStart += parentCount;
                }

                body(nodes, bounds, order, stack, leafCapacity, levelStart);
            }
        }
    }
}
