using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 批量空间查询的单个请求（blittable）。按 <see cref="Kind"/> 只读取对应字段，
    /// 其余字段忽略；使用静态工厂构造可保证字段填对。
    /// <see cref="Exclude"/> 仅在「有效实体」（Index &gt;= 0 且 Version &gt; 0）时生效，
    /// 按完整 Entity（Index + Version）比较；默认值 / <see cref="Entity.Null"/> 不排除任何实体。
    /// </summary>
    public struct CollisionBatchQuery
    {
        /// <summary>请求类型。</summary>
        public CollisionBatchQueryKind Kind;

        /// <summary>OverlapAabb：查询包围盒（空集返回 0 命中；不得含 NaN）。</summary>
        public Aabb Bounds;

        /// <summary>Nearest / ShapeRange：查询点或球/圆心。</summary>
        public float3 Point;

        /// <summary>Raycast：射线起点；SphereCast / CircleCast：扫掠起点（球/圆初始中心）。</summary>
        public float3 Origin;

        /// <summary>Raycast：射线方向（无需归一化；零长度或非有限视为非法参数）。
        /// SphereCast / CircleCast：扫掠方向（投影到活动平面后归一化；投影零长度或非有限视为非法参数）。</summary>
        public float3 Direction;

        /// <summary>Raycast：最大命中距离；SphereCast / CircleCast：扫掠行程（世界单位；负值或非有限视为非法参数）。</summary>
        public float MaxDistance;

        /// <summary>ShapeRange：球/圆半径；SphereCast / CircleCast：扫掠球/圆半径（必须 &gt;= 0 且有限）。</summary>
        public float Radius;

        /// <summary>层过滤掩码：要求 <c>CollisionFilter.BelongsTo</c> 与其有交集。</summary>
        public uint BelongsToMask;

        /// <summary>排除实体（按完整 Entity 比较；无效实体不生效）。</summary>
        public Entity Exclude;

        /// <summary>
        /// 2D 平面语义（XY / XZ）或全维 XYZ。<see cref="CollisionBatchQueryKind.OverlapAabb"/> 不读取本字段
        /// （宽相 body 包围盒已按配置维度撑开）。
        /// </summary>
        public CollisionDimension Dimension;

        /// <summary>AABB 宽相重叠请求。</summary>
        public static CollisionBatchQuery OverlapAabb(in Aabb bounds, uint belongsToMask, Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.OverlapAabb,
                Bounds = bounds,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = CollisionDimension.XYZ,
            };

        /// <summary>最近目标请求：按碰撞体世界中心（<c>BodyPose.TransformPoint(Collider.Params.Center)</c>，
        /// Polygon2D 为配置的 Params.Center）到 <paramref name="point"/> 的平面/空间距离升序。</summary>
        public static CollisionBatchQuery Nearest(
            float3 point,
            uint belongsToMask,
            CollisionDimension dimension = CollisionDimension.XYZ,
            Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.Nearest,
                Point = point,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = dimension,
            };

        /// <summary>精确射线请求（整场景，不按最近包围盒提前截断）。</summary>
        public static CollisionBatchQuery Raycast(
            float3 origin,
            float3 direction,
            float maxDistance,
            uint belongsToMask,
            CollisionDimension dimension = CollisionDimension.XYZ,
            Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.Raycast,
                Origin = origin,
                Direction = direction,
                MaxDistance = maxDistance,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = dimension,
            };

        /// <summary>精确球/圆范围请求。</summary>
        public static CollisionBatchQuery ShapeRange(
            float3 center,
            float radius,
            uint belongsToMask,
            CollisionDimension dimension = CollisionDimension.XYZ,
            Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.ShapeRange,
                Point = center,
                Radius = radius,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = dimension,
            };

        /// <summary>3D 球扫掠请求：半径 <paramref name="radius"/> 的球从 <paramref name="origin"/>
        /// 沿 <paramref name="direction"/>（内部归一化）移动 <paramref name="maxDistance"/>，
        /// 与场景碰撞体求首次接触；初始重叠时 Distance = 0。仅 XYZ 维度有效。</summary>
        public static CollisionBatchQuery SphereCast(
            float3 origin,
            float radius,
            float3 direction,
            float maxDistance,
            uint belongsToMask,
            Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.SphereCast,
                Origin = origin,
                Radius = radius,
                Direction = direction,
                MaxDistance = maxDistance,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = CollisionDimension.XYZ,
            };

        /// <summary>2D 圆扫掠请求（XY / XZ 平面）：语义同 SphereCast，方向在活动平面内归一化。</summary>
        public static CollisionBatchQuery CircleCast(
            float3 origin,
            float radius,
            float3 direction,
            float maxDistance,
            uint belongsToMask,
            CollisionDimension dimension,
            Entity exclude = default) =>
            new CollisionBatchQuery
            {
                Kind = CollisionBatchQueryKind.CircleCast,
                Origin = origin,
                Radius = radius,
                Direction = direction,
                MaxDistance = maxDistance,
                BelongsToMask = belongsToMask,
                Exclude = exclude,
                Dimension = dimension,
            };
    }
}
