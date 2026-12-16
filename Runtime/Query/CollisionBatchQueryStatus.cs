namespace Ember.Collision
{
    /// <summary>批量空间查询每个请求的结果状态。</summary>
    public enum CollisionBatchQueryStatus : byte
    {
        /// <summary>请求已处理（Count 可能为 0，亦可能被 Truncated 截断）。</summary>
        Ok = 0,

        /// <summary>当帧宽相尚未发布（<see cref="CollisionWorldView.IsQueryReady"/> 为 false），整批未执行。</summary>
        QueryNotReady = 1,

        /// <summary>请求参数非法（NaN、无效维度、负距离/半径、零或非有限射线方向等），该请求无结果。</summary>
        InvalidParameter = 2,

        /// <summary>BVH 遍历栈溢出（理论上不会发生）；该请求无结果，不返回部分数据。</summary>
        StackOverflow = 3,
    }
}
