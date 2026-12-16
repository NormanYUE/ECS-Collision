using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 批量空间查询的单条命中。字段含义随 <see cref="CollisionBatchQueryKind"/> 变化：
    /// <list type="bullet">
    ///   <item><c>OverlapAabb</c>：仅 <see cref="Entity"/> 有效，其余字段为零。</item>
    ///   <item><c>Nearest</c>：<see cref="Distance"/> = 查询点到碰撞体世界中心的距离（按请求 Dimension 投影）；
    ///   世界中心 = <c>BodyPose.TransformPoint(Collider.Params.Center)</c>（Polygon2D 为配置的 Params.Center，
    ///   非顶点 AABB 中心）；<see cref="Position"/> = 该世界中心；<see cref="Normal"/> = 零。</item>
    ///   <item><c>Raycast</c>：与 <see cref="ShapeQuery.Raycast"/> 一致——<see cref="Distance"/> 为世界距离，
    ///   <see cref="Position"/> 为命中点，<see cref="Normal"/> 为指向射线来向的单位外法线（起点在形状内时距离 0）。</item>
    ///   <item><c>ShapeRange</c>：与 <see cref="ShapeQuery.ClosestPoint"/> 一致——<see cref="Distance"/> 为
    ///   查询中心到形状表面的有符号距离（外正内负），<see cref="Position"/> 为最近点，
    ///   <see cref="Normal"/> 为最近点指向查询中心的单位向量。</item>
    /// </list>
    /// </summary>
    public struct CollisionBatchHit
    {
        /// <summary>命中的实体（完整 Index + Version）。</summary>
        public Entity Entity;

        /// <summary>排序主键（Distance/ShapeRange 为世界距离；OverlapAabb 为 0）。</summary>
        public float Distance;

        /// <summary>世界空间位置（含义见类型注释）。</summary>
        public float3 Position;

        /// <summary>世界空间法线（含义见类型注释）。</summary>
        public float3 Normal;
    }
}
