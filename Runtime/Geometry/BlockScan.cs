namespace Ember.Collision
{
    /// <summary>
    /// 分块前缀和（工具类，静态豁免，裸指针，Burst 可编译且 <b>CLI 可测</b>）。
    ///
    /// 用途：把「每叶候选 pair 数」「每 pair 流形数」这类可变长输出转成
    /// 互不重叠的连续写区间。这是「并行写入无需加锁、无需原子操作、
    /// 输出顺序完全确定」的全部依据。
    ///
    /// 三步：块内独占前缀(P) → 块前缀(S) → 叠加块基址(P)。
    ///
    /// 溢出防护：三步的累加一律走 <see cref="SaturatingAdd"/>（饱和到 int.MaxValue）。
    /// 源值均非负（pair 计数经 PairCountNormalizeJob 归零负值、流形计数只写 0/1），
    /// 部分和单调 → 饱和只在真实总和超过 int.MaxValue 时触发，此时最终总和恰为
    /// int.MaxValue：宽相 host 端 ExceedsBudget(int.MaxValue, 有效上限) 为真 →
    /// 保护性拒绝本帧；饱和后的 offset ≥ PairCapacity 时收集趟的
    /// limit = PairCapacity - offset &lt;= 0 检查跳过写入 → 无越界写。
    /// 溢出在 Job 内部即被防住，不依赖 host 事后检测。
    /// </summary>
    public static class BlockScan
    {
        /// <summary>块起始下标。</summary>
        public static int BlockStart(int block, int blockSize) => block * blockSize;

        /// <summary>块结束下标（不含）。</summary>
        public static int BlockEnd(int block, int blockSize, int count)
        {
            int end = (block + 1) * blockSize;
            return end < count ? end : count;
        }

        /// <summary>块数量。</summary>
        public static int BlockCount(int count, int blockSize) =>
            count <= 0 ? 1 : (count + blockSize - 1) / blockSize;

        /// <summary>
        /// 步骤 1：块内独占前缀和写入 <paramref name="destination"/>，
        /// 块总和写入 <paramref name="blockTotals"/>[block]。
        /// </summary>
        public static unsafe void ScanBlock(
            int* source,
            int* destination,
            int block,
            int start,
            int end,
            int* blockTotals)
        {
            int running = 0;
            for (int i = start; i < end; i++)
            {
                int value = source[i];
                destination[i] = running;
                running = SaturatingAdd(running, value);
            }

            blockTotals[block] = running;
        }

        /// <summary>
        /// 步骤 2：块总和独占前缀和（原地），总和写入
        /// <paramref name="blockTotals"/>[blockCount]。串行成本仅与块数相关。
        /// </summary>
        public static unsafe void PrefixBlockTotals(int* blockTotals, int blockCount)
        {
            int running = 0;
            for (int b = 0; b < blockCount; b++)
            {
                int total = blockTotals[b];
                blockTotals[b] = running;
                running = SaturatingAdd(running, total);
            }

            blockTotals[blockCount] = running;
        }

        /// <summary>步骤 3：把块的全局基址叠加到块内前缀上。</summary>
        public static unsafe void AddBlockBase(
            int* destination,
            int block,
            int start,
            int end,
            int* blockTotals)
        {
            int baseValue = blockTotals[block];
            if (baseValue == 0) return;
            for (int i = start; i < end; i++)
                destination[i] = SaturatingAdd(destination[i], baseValue);
        }

        /// <summary>
        /// 饱和加法：a + b 超过 int.MaxValue 时钳到 int.MaxValue。
        /// b &lt;= 0 时 a + b 不可能上溢，直接相加（守卫本身不会溢出：
        /// b &gt; 0 时 int.MaxValue - b 在 [0, int.MaxValue) 内）。
        /// </summary>
        private static int SaturatingAdd(int a, int b) =>
            b > 0 && a > int.MaxValue - b ? int.MaxValue : a + b;

        /// <summary>
        /// 单线程完整扫描（仅供测试与小规模对拍）。返回元素总数
        /// （真实总和超过 int.MaxValue 时返回饱和值 int.MaxValue）。
        /// </summary>
        public static unsafe int ScanSerial(
            int* source, int* destination, int count, int blockSize, int* blockTotals)
        {
            int blocks = BlockCount(count, blockSize);
            for (int b = 0; b < blocks; b++)
            {
                ScanBlock(source, destination, b, BlockStart(b, blockSize), BlockEnd(b, blockSize, count),
                    blockTotals);
            }

            PrefixBlockTotals(blockTotals, blocks);

            for (int b = 0; b < blocks; b++)
            {
                AddBlockBase(destination, b, BlockStart(b, blockSize), BlockEnd(b, blockSize, count),
                    blockTotals);
            }

            return blockTotals[blocks];
        }
    }
}
