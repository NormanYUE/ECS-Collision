namespace Ember.Collision
{
    /// <summary>
    /// 窄相 witness 缓存元素（紧凑版）：只保存单点流形的法线与接触点。
    ///
    /// 存在理由：计数趟（<see cref="ContactCountJob"/>）已经构建过流形，
    /// 收集趟（<see cref="ContactCollectJob"/>）原本要确定性重算同一几何内核。
    /// 本结构让计数趟把「单点流形」的结果留给收集趟直接复用，消除双算。
    ///
    /// 上界约束：只缓存 <c>Count == 1</c> 的流形；多点流形（当前未产生，
    /// 未来扩展多点时）与超出缓存容量的 pair 一律走收集趟重算回退，
    /// 因此本结构<b>不会丢数据</b>，只影响是否省掉一次重算。
    /// 元素总数由 <see cref="CollisionWorldView.PairWitnessHardCap"/> 硬上限约束，
    /// 不随 pair 容量无限增长。
    /// </summary>
    internal struct ContactManifoldWitness
    {
        /// <summary>接触面法线（A → B，与 <see cref="ContactManifold.Normal"/> 同语义）。</summary>
        public Unity.Mathematics.float3 Normal;

        /// <summary>唯一接触点（位置与分离量，负 = 穿透）。</summary>
        public ContactPoint Point;
    }
}
