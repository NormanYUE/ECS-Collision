using System;
using NUnit.Framework;
using Unity.Mathematics;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// 候选 pair 预算数学（PairBudgetMath）与 BlockScan 前缀和的 int 溢出防护。
    /// 预算数学是纯函数；溢出防护用「构造超 int.MaxValue 的源值 → 断言饱和而非回绕」验证：
    /// 饱和后 host 端 ExceedsBudget(int.MaxValue, cap) 必为真 → 保护性拒绝，
    /// 且所有 offset 非负、单调不减（收集趟的 limit 检查据此跳过越界写）。
    /// </summary>
    [TestFixture]
    public unsafe class PairBudgetTests
    {
        // ---------- ResolveMaxCandidatePairs ----------

        [Test]
        public void Resolve_PositiveBelowCap_ReturnsItself()
        {
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(4096), Is.EqualTo(4096));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(1), Is.EqualTo(1));
        }

        [Test]
        public void Resolve_PositiveAboveCap_ClampsToMaxRepresentable()
        {
            // 结构上限 1<<28：正数配置超过即收敛到上限，防止巨大预测容量进入倍增死循环。
            const int cap = PairBudgetMath.MaxRepresentablePairs;
            Assert.That(cap, Is.EqualTo(1 << 28));
            // just below / at / above。
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(cap - 1), Is.EqualTo(cap - 1));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(cap), Is.EqualTo(cap));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(cap + 1), Is.EqualTo(cap));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(int.MaxValue), Is.EqualTo(cap));
        }

        [Test]
        public void Resolve_IntMaxConfig_SaturatedTotal_MustReject()
        {
            // MaxCandidatePairs=int.MaxValue 收敛到结构上限后，饱和总数（int.MaxValue）必判超
            // → 保护性拒绝发生在任何扩容之前（不会再进入 Grow 的 2 幂倍增）。
            int effectiveCap = PairBudgetMath.ResolveMaxCandidatePairs(int.MaxValue);
            Assert.That(effectiveCap, Is.EqualTo(PairBudgetMath.MaxRepresentablePairs));
            Assert.That(PairBudgetMath.ExceedsBudget(int.MaxValue, effectiveCap), Is.True,
                "饱和总数对收敛后的结构上限必判超");
        }

        [Test]
        public void NextPowerOfTwo_BeyondStructuralCap_Throws()
        {
            // 结构上限 1<<30（BufferStore.MaxCapacity）：恰等于上限不抛，超过即抛，防倍增死循环。
            Assert.That(CollisionWorldView.NextPowerOfTwo(1 << 30), Is.EqualTo(1 << 30));
            Assert.That(() => CollisionWorldView.NextPowerOfTwo((1 << 30) + 1),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => CollisionWorldView.NextPowerOfTwo(int.MaxValue),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            // 正常路径不变（纯数字，不做任何巨量分配）。
            Assert.That(CollisionWorldView.NextPowerOfTwo(0), Is.EqualTo(1));
            Assert.That(CollisionWorldView.NextPowerOfTwo(1), Is.EqualTo(1));
            Assert.That(CollisionWorldView.NextPowerOfTwo(5), Is.EqualTo(8));
        }

        [Test]
        public void Resolve_NonPositiveValue_FallsBackToDefault()
        {
            int expected = CollisionConfig.Default.MaxCandidatePairs;
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(0), Is.EqualTo(expected));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(-1), Is.EqualTo(expected));
            Assert.That(PairBudgetMath.ResolveMaxCandidatePairs(int.MinValue), Is.EqualTo(expected));
        }

        // ---------- PredictPairCapacity ----------

        [Test]
        public void Predict_DoublesLastCount_WhenBelowFloorAndCap()
        {
            Assert.That(PairBudgetMath.PredictPairCapacity(1000, 1 << 22, 1024), Is.EqualTo(2000));
        }

        [Test]
        public void Predict_ClampsUpToMinPairs()
        {
            Assert.That(PairBudgetMath.PredictPairCapacity(10, 1 << 22, 1024), Is.EqualTo(1024));
            Assert.That(PairBudgetMath.PredictPairCapacity(0, 1 << 22, 1024), Is.EqualTo(1024));
        }

        [Test]
        public void Predict_ClampsDownToEffectiveCap()
        {
            // 预算被动态调低时，预测容量绝不越过有效上限（审计②的帧间守卫）。
            Assert.That(PairBudgetMath.PredictPairCapacity(100000, 4096, 16), Is.EqualTo(4096));
        }

        [Test]
        public void Predict_DoesNotOverflow_WhenLastCountNearIntMax()
        {
            // last > int.MaxValue / 2：不翻倍（防 int 溢出），直接用原值再夹断。
            int last = int.MaxValue / 2 + 1;
            int result = PairBudgetMath.PredictPairCapacity(last, int.MaxValue, 1024);
            Assert.That(result, Is.EqualTo(last));
            Assert.That(result, Is.GreaterThan(0), "溢出回绕会变成负数");

            // last = int.MaxValue 同理。
            Assert.That(PairBudgetMath.PredictPairCapacity(int.MaxValue, int.MaxValue, 1024),
                Is.EqualTo(int.MaxValue));
        }

        // ---------- ExceedsBudget ----------

        [Test]
        public void ExceedsBudget_StrictlyGreaterOnly()
        {
            Assert.That(PairBudgetMath.ExceedsBudget(4097, 4096), Is.True);
            Assert.That(PairBudgetMath.ExceedsBudget(4096, 4096), Is.False, "恰好等于上限不算超预算");
            Assert.That(PairBudgetMath.ExceedsBudget(1, 4096), Is.False);
            // 饱和后的总和（int.MaxValue）对任何合理上限都判超 → 保护性拒绝必然触发。
            Assert.That(PairBudgetMath.ExceedsBudget(int.MaxValue, 4096), Is.True);
        }

        // ---------- BlockScan 饱和 ----------

        [Test]
        public void ScanSerial_Saturates_WhenTrueTotalExceedsIntMax()
        {
            const int count = 4;
            const int blockSize = 2;
            var source = new int[count];
            var destination = new int[count];
            var totals = new int[BlockScan.BlockCount(count, blockSize) + 1];
            source[0] = int.MaxValue;
            source[1] = int.MaxValue;
            source[2] = int.MaxValue;
            source[3] = 1;

            int total;
            fixed (int* s = source)
            fixed (int* d = destination)
            fixed (int* t = totals)
            {
                total = BlockScan.ScanSerial(s, d, count, blockSize, t);
            }

            // 真实总和 = 3 * int.MaxValue + 1 > int.MaxValue → 饱和值。
            Assert.That(total, Is.EqualTo(int.MaxValue));
            AssertNoWrapAround(destination, count);
        }

        [Test]
        public void ScanSerial_ExactSums_WhenBelowIntMax()
        {
            // 常规路径回归：饱和加法不得改变未溢出时的结果。
            const int count = 6;
            const int blockSize = 4;
            var source = new int[count] { 1, 2, 3, 4, 5, 6 };
            var destination = new int[count];
            var totals = new int[BlockScan.BlockCount(count, blockSize) + 1];

            int total;
            fixed (int* s = source)
            fixed (int* d = destination)
            fixed (int* t = totals)
            {
                total = BlockScan.ScanSerial(s, d, count, blockSize, t);
            }

            Assert.That(total, Is.EqualTo(21));
            // 独占前缀和：[0, 1, 1+2, 1+2+3, …+4] 跨块再叠加块基址 10。
            Assert.That(destination, Is.EqualTo(new[] { 0, 1, 3, 6, 10, 15 }));
        }

        [Test]
        public void ScanBlock_SingleBlockOverflow_StaysSaturated()
        {
            // 单块内两个 int.MaxValue：running 饱和，块总和 = int.MaxValue，
            // 块内前缀 = [0, int.MaxValue]（第二个元素的偏移已饱和，非回绕负数）。
            const int count = 2;
            var source = new int[count] { int.MaxValue, int.MaxValue };
            var destination = new int[count];
            var totals = new int[2];

            fixed (int* s = source)
            fixed (int* d = destination)
            fixed (int* t = totals)
            {
                BlockScan.ScanBlock(s, d, 0, 0, count, t);
                BlockScan.PrefixBlockTotals(t, 1);
                BlockScan.AddBlockBase(d, 0, 0, count, t);
            }

            Assert.That(destination[0], Is.EqualTo(0));
            Assert.That(destination[1], Is.EqualTo(int.MaxValue));
            Assert.That(totals[1], Is.EqualTo(int.MaxValue));
            AssertNoWrapAround(destination, count);
        }

        /// <summary>饱和不变量：offset 序列非负、单调不减（越界写由收集趟 limit 检查拦截）。</summary>
        private static void AssertNoWrapAround(int[] destination, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Assert.That(destination[i], Is.GreaterThanOrEqualTo(0), $"下标 {i} 的 offset 为负 = int 溢出回绕");
                if (i > 0)
                    Assert.That(destination[i], Is.GreaterThanOrEqualTo(destination[i - 1]),
                        $"下标 {i} 的 offset 小于前一元素 = 区间重叠");
            }
        }
    }
}
