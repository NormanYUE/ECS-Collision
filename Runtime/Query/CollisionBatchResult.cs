namespace Ember.Collision
{
    /// <summary>批量空间查询每个请求的处理结果。命中写入调用方切片
    /// <c>[queryIndex * capacity, queryIndex * capacity + Count)</c>。</summary>
    public struct CollisionBatchResult
    {
        /// <summary>实际写入切片的命中数（0..<see cref="Capacity"/>）。</summary>
        public int Count;

        /// <summary>匹配命中超过容量而被截断时为 true（仅报告已写入的前 <see cref="Capacity"/> 条）。</summary>
        public bool Truncated;

        /// <summary>该请求的输出切片容量（= 调用的 maxHitsPerQuery）。</summary>
        public int Capacity;

        /// <summary>请求状态；非 <see cref="CollisionBatchQueryStatus.Ok"/> 时 <see cref="Count"/> 必为 0。</summary>
        public CollisionBatchQueryStatus Status;
    }
}
