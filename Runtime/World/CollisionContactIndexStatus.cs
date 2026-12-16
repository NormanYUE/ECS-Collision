namespace Ember.Collision
{
    /// <summary>
    /// <see cref="CollisionContactIndex"/> 单次重建后的快照状态。
    /// 索引只表示"重建当帧已发布"的流形，不表示世界全量接触。
    /// </summary>
    public enum CollisionContactIndexStatus
    {
        /// <summary>未就绪：碰撞世界未初始化或本帧宽相尚未发布（且非保护拒绝帧）。</summary>
        NotReady = 0,

        /// <summary>有效空：已发布且本帧确实没有任何接触流形（detected == 0）。</summary>
        ValidEmpty = 1,

        /// <summary>本帧接触发布被保护性拒绝（候选 pair 超预算）：无流形可索引，不发布陈旧数据。</summary>
        PublishRejected = 2,

        /// <summary>不完整：流形按 MaxContacts 截断（detected > count，含截断到 0）。
        /// 索引仅覆盖已发布子集，标记为不完整，绝不冒充全量。</summary>
        Incomplete = 3,

        /// <summary>完整：本帧检测到的流形全部发布（detected <= count 且 count > 0）。</summary>
        Complete = 4,
    }
}
