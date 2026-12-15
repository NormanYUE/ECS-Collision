namespace Ember.Collision
{
    /// <summary>
    /// 候选 pair 预算的纯数学（CLI 可测，无 Unity 依赖）。
    ///
    /// 语义分层（务必区分）：
    /// - <b>物理容量</b>（<see cref="CollisionWorld.PairCapacity"/>）：buffer 实际长度，
    ///   允许超过有效上限（补跑扩容用它），但<b>永不</b>作为发布依据；
    /// - <b>有效上限</b>（<see cref="ResolveMaxCandidatePairs"/>）：配置语义的执行点，
    ///   超出即保护性拒绝本帧接触发布；
    /// - <b>实际发布数</b>（<see cref="CollisionWorld.CandidatePairCount"/>）：
    ///   拒绝帧为 0，正常帧为 min(精确 pair 数, 有效上限)。
    /// </summary>
    internal static class PairBudgetMath
    {
        /// <summary>
        /// 可表示的候选容量结构上限（2 的幂）。候选容量 P 会同时放大共享 int 的多个记录区
        /// （ContactCounts≈P、ContactOffsets≈2P、事件历史 3 个 ContactPairRecord 区），
        /// 受 BufferStore 单类型总元素上限 1&lt;&lt;30 约束，可表示的最大整 2 幂为 1&lt;&lt;28
        /// （再升一级 3×(1&lt;&lt;29) 即越限）。这是<b>结构保护</b>而非物理内存承诺，默认配置不受影响。
        /// </summary>
        internal const int MaxRepresentablePairs = 1 << 28;

        /// <summary>
        /// 解析配置值为有效上限。
        /// 旧版 config 可能未赋值（0）或写入非正值：&lt;= 0 一律回退
        /// <see cref="CollisionConfig.Default.MaxCandidatePairs"/>，
        /// 保证升级后不会把「未配置」误判成「每帧零候选」。
        /// 正数再夹到 <see cref="MaxRepresentablePairs"/>：超出结构上限的配置被收敛到上限，
        /// 使超预算在扩容之前就被拒绝，避免巨大预测容量进入 2 幂取整而触发倍增死循环。
        /// </summary>
        public static int ResolveMaxCandidatePairs(int configured)
        {
            if (configured <= 0) return CollisionConfig.Default.MaxCandidatePairs;
            return configured > MaxRepresentablePairs ? MaxRepresentablePairs : configured;
        }

        /// <summary>
        /// 下帧预测容量：上帧精确数的 2 倍，夹在 [minPairs, 有效上限]。
        /// 上帧数超过 int.MaxValue / 2 时不翻倍（防 int 溢出），直接用原值。
        /// </summary>
        public static int PredictPairCapacity(int lastPairCount, int effectiveCap, int minPairs)
        {
            int doubled = lastPairCount > int.MaxValue / 2 ? lastPairCount : lastPairCount * 2;
            int prediction = doubled < minPairs ? minPairs : doubled;
            return prediction > effectiveCap ? effectiveCap : prediction;
        }

        /// <summary>
        /// 本帧是否超出预算：精确 pair 数大于有效上限。
        /// 超出时调用方必须保护性拒绝本帧接触发布（不得把部分结果当完整帧）。
        /// </summary>
        public static bool ExceedsBudget(int exactPairCount, int effectiveCap) =>
            exactPairCount > effectiveCap;
    }
}
