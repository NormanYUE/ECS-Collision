namespace Ember.Collision
{
    /// <summary>批量空间查询的请求类型。</summary>
    public enum CollisionBatchQueryKind : byte
    {
        /// <summary>
        /// 当前帧 LBVH 的 AABB 宽相重叠，结果集与 <see cref="CollisionWorldView.OverlapAabb"/> 一致
        /// （不排序，保留 BVH 遍历顺序）。
        /// </summary>
        OverlapAabb = 0,

        /// <summary>
        /// 按碰撞体世界中心距离升序取有界最近 K（Distance = 中心距离，Position = 世界中心，Normal 为零），
        /// 等距按 Entity.Index 再 Version 升序。世界中心按 <c>BodyPose.TransformPoint(Collider.Params.Center)</c>
        /// 计算（Polygon2D 取配置的 Params.Center，不是顶点 AABB 中心）；距离按请求的 Dimension 投影。
        /// 始终全量遍历当前帧 LBVH 以保证 Truncated 准确，内存仅保留容量内的 K 条。
        /// </summary>
        Nearest = 1,

        /// <summary>
        /// 整场景精确射线：遍历全部 AABB 候选并调用 <see cref="ShapeQuery.Raycast"/>，
        /// 支持 Polygon2D 顶点池与起点位于形状内，命中按 Distance 升序、等距按 Entity.Index/Version 升序。
        /// </summary>
        Raycast = 2,

        /// <summary>
        /// 整场景精确球/圆范围查询：调用 <see cref="ShapeQuery.ClosestPoint"/> 检验形状表面到查询中心的
        /// 有符号距离（外正内负），命中条件为 signedDistance &lt;= Radius；按 Distance 升序、等距按 Entity.Index/Version 升序。
        /// </summary>
        ShapeRange = 3,

        /// <summary>
        /// 3D 球扫掠：半径 radius 的球从 origin 沿 direction（活动平面内归一化）移动 maxDistance，
        /// 与每个碰撞体求首次接触（初始重叠时 Distance = 0）。宽相复用线段膨胀包围盒
        /// （各侧扩 radius），窄相由 CollisionCastMath.Cast 精确求解；命中按首次接触距离
        /// 升序、等距按 Entity.Index/Version 升序，截断语义同其他请求。仅 XYZ 维度有效。
        /// </summary>
        SphereCast = 4,

        /// <summary>2D 圆扫掠（XY / XZ 平面），语义同 SphereCast，方向在活动平面内归一化。</summary>
        CircleCast = 5,
    }
}
