using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 批量空间查询 Job：每个请求独立遍历当前帧 LBVH，把命中写入调用方预分配的固定切片
    /// （起点 = queryIndex * MaxHitsPerQuery）。每个 worker 使用自己的有界 stackalloc 栈，
    /// 不共享旧主线程栈；只读世界裸指针，不建树、不分配、不跨帧持有。
    /// 由 <see cref="CollisionWorldView.TryQueryBatch"/> 在主线程调度并立即 Complete。
    /// </summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct CollisionBatchQueryJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<CollisionBatchQuery> Queries;
        // 每个请求只写自己的 [index * MaxHitsPerQuery, ... ) 切片；并行范围互不相交，
        // 故显式关闭 Unity 的「只能写 Execute 下标」安全检查（保留 NativeArray 创建/长度检查）。
        [NativeDisableParallelForRestriction] public NativeArray<CollisionBatchHit> Hits;
        public NativeArray<CollisionBatchResult> Results;
        public int MaxHitsPerQuery;

        [NativeDisableUnsafePtrRestriction] public long NodesPtr;
        [NativeDisableUnsafePtrRestriction] public long OrderPtr;
        [NativeDisableUnsafePtrRestriction] public long EntitiesPtr;
        [NativeDisableUnsafePtrRestriction] public long BoundsPtr;
        [NativeDisableUnsafePtrRestriction] public long PosesPtr;
        [NativeDisableUnsafePtrRestriction] public long CollidersPtr;
        [NativeDisableUnsafePtrRestriction] public long FiltersPtr;
        [NativeDisableUnsafePtrRestriction] public long FlagsPtr;
        [NativeDisableUnsafePtrRestriction] public long VerticesPtr;

        public int BodyCount;
        public int LeafCapacity;
        public int VertexPoolLength;

        public unsafe void Execute(int index)
        {
            var result = new CollisionBatchResult
            {
                Count = 0,
                Truncated = false,
                Capacity = MaxHitsPerQuery,
                Status = CollisionBatchQueryStatus.Ok,
            };

            CollisionBatchQuery query = Queries[index];
            if (!CollisionBatchQueryMath.IsValidQuery(query))
            {
                result.Status = CollisionBatchQueryStatus.InvalidParameter;
                Results[index] = result;
                return;
            }

            // 容量为 0 或空场景：不解引用任何世界指针。
            if (MaxHitsPerQuery <= 0 || BodyCount <= 0)
            {
                Results[index] = result;
                return;
            }

            long offset = (long)index * MaxHitsPerQuery;
            var slice = (CollisionBatchHit*)NativeArrayUnsafeUtility.GetUnsafePtr(Hits) + offset;
            var nodes = (BvhNode*)NodesPtr;
            var order = (int*)OrderPtr;
            var entities = (Entity*)EntitiesPtr;
            var bounds = (Aabb*)BoundsPtr;
            var poses = (BodyPose*)PosesPtr;
            var colliders = (Collider*)CollidersPtr;
            var filters = (CollisionFilter*)FiltersPtr;
            var flags = (byte*)FlagsPtr;
            var vertices = (float3*)VerticesPtr;

            int stackCapacity = CollisionBatchQueryMath.MaxTraversalStackDepth;
            int* stack = stackalloc int[CollisionBatchQueryMath.MaxTraversalStackDepth];
            int root = BvhBuilder.RootIndex(LeafCapacity);
            int count = 0;
            bool truncated = false;
            bool overflow = false;

            switch (query.Kind)
            {
                case CollisionBatchQueryKind.OverlapAabb:
                {
                    if (query.Bounds.IsEmpty)
                        break;

                    int sp = 0;
                    stack[sp++] = root;
                    while (sp > 0)
                    {
                        int nodeIndex = stack[--sp];
                        ref BvhNode node = ref nodes[nodeIndex];
                        if (!Aabb.Overlaps(node.Bounds, query.Bounds))
                            continue;

                        if (node.Right < 0)
                        {
                            if (node.MaxLeaf < 0)
                                continue;
                            int body = order[node.MaxLeaf];
                            if (!CollisionBatchQueryMath.IsQueryable(
                                    body, BodyCount, query.BelongsToMask, filters, flags))
                                continue;
                            Entity entity = entities[body];
                            if (CollisionBatchQueryMath.IsExcluded(entity, query.Exclude))
                                continue;
                            if (count >= MaxHitsPerQuery)
                            {
                                truncated = true;
                                sp = 0;
                                break;
                            }
                            slice[count++] = new CollisionBatchHit { Entity = entity };
                            continue;
                        }

                        if (sp + 2 > stackCapacity)
                        {
                            overflow = true;
                            break;
                        }
                        stack[sp++] = node.Left;
                        stack[sp++] = node.Right;
                    }
                    break;
                }

                case CollisionBatchQueryKind.Nearest:
                {
                    // 已发布 order 是紧凑 body [0, BodyCount) 的排列，且 Nearest 不做任何 AABB
                    // 距离剪枝（须全量扫描才能保证 Truncated 与中心距离排序正确；Node.Bounds 对
                    // Polygon2D.Params.Center 也不是可靠下界）。因此直接顺序扫描紧凑 body 数组，
                    // 逐项过滤层掩码/参与位/版本排除后再读取 pose 与中心。
                    for (int body = 0; body < BodyCount; body++)
                    {
                        if (!CollisionBatchQueryMath.IsQueryable(
                                body, BodyCount, query.BelongsToMask, filters, flags))
                            continue;
                        Entity entity = entities[body];
                        if (CollisionBatchQueryMath.IsExcluded(entity, query.Exclude))
                            continue;
                        Collider collider = colliders[body];
                        BodyPose pose = poses[body];
                        float3 center = CollisionBatchQueryMath.GetColliderCenter(collider, pose);
                        float distanceSq = CollisionBatchQueryMath.DistanceSqPointCenter(
                            query.Point, center, query.Dimension);
                        float distance = math.sqrt(distanceSq);
                        var hit = new CollisionBatchHit
                        {
                            Entity = entity,
                            Distance = distance,
                            Position = center,
                            Normal = float3.zero,
                        };
                        CollisionBatchQueryMath.InsertSorted(
                            slice, MaxHitsPerQuery, ref count, ref truncated, hit);
                    }
                    break;
                }

                case CollisionBatchQueryKind.Raycast:
                {
                    float lengthSq = math.lengthsq(query.Direction);
                    float3 dir = query.Direction * math.rsqrt(lengthSq);
                    float3 end = query.Origin + dir * query.MaxDistance;
                    var segmentBounds = new Aabb(math.min(query.Origin, end), math.max(query.Origin, end));
                    segmentBounds = Aabb.InflateInactiveAxis(segmentBounds, query.Dimension);

                    int sp = 0;
                    stack[sp++] = root;
                    while (sp > 0)
                    {
                        int nodeIndex = stack[--sp];
                        ref BvhNode node = ref nodes[nodeIndex];
                        if (!Aabb.Overlaps(node.Bounds, segmentBounds))
                            continue;

                        if (node.Right < 0)
                        {
                            if (node.MaxLeaf < 0)
                                continue;
                            int body = order[node.MaxLeaf];
                            if (!CollisionBatchQueryMath.IsQueryable(
                                    body, BodyCount, query.BelongsToMask, filters, flags))
                                continue;
                            Entity entity = entities[body];
                            if (CollisionBatchQueryMath.IsExcluded(entity, query.Exclude))
                                continue;
                            Collider collider = colliders[body];
                            BodyPose pose = poses[body];
                            if (ShapeQuery.Raycast(
                                    collider, pose, query.Dimension, query.Origin, dir, query.MaxDistance,
                                    vertices, VertexPoolLength,
                                    out float distance, out float3 point, out float3 normal))
                            {
                                if (math.isnan(distance))
                                    continue;
                                var hit = new CollisionBatchHit
                                {
                                    Entity = entity,
                                    Distance = distance,
                                    Position = point,
                                    Normal = normal,
                                };
                                CollisionBatchQueryMath.InsertSorted(
                                    slice, MaxHitsPerQuery, ref count, ref truncated, hit);
                            }
                            continue;
                        }

                        if (sp + 2 > stackCapacity)
                        {
                            overflow = true;
                            break;
                        }
                        stack[sp++] = node.Left;
                        stack[sp++] = node.Right;
                    }
                    break;
                }

                case CollisionBatchQueryKind.ShapeRange:
                {
                    var rangeBounds = Aabb.FromCenterExtents(query.Point, new float3(query.Radius));
                    rangeBounds = Aabb.InflateInactiveAxis(rangeBounds, query.Dimension);

                    int sp = 0;
                    stack[sp++] = root;
                    while (sp > 0)
                    {
                        int nodeIndex = stack[--sp];
                        ref BvhNode node = ref nodes[nodeIndex];
                        if (!Aabb.Overlaps(node.Bounds, rangeBounds))
                            continue;

                        if (node.Right < 0)
                        {
                            if (node.MaxLeaf < 0)
                                continue;
                            int body = order[node.MaxLeaf];
                            if (!CollisionBatchQueryMath.IsQueryable(
                                    body, BodyCount, query.BelongsToMask, filters, flags))
                                continue;
                            Entity entity = entities[body];
                            if (CollisionBatchQueryMath.IsExcluded(entity, query.Exclude))
                                continue;
                            Collider collider = colliders[body];
                            BodyPose pose = poses[body];
                            float signedDistance = ShapeQuery.ClosestPoint(
                                collider, pose, query.Dimension, query.Point,
                                vertices, VertexPoolLength,
                                out float3 closest, out float3 normal);
                            if (!(signedDistance <= query.Radius))
                                continue;
                            var hit = new CollisionBatchHit
                            {
                                Entity = entity,
                                Distance = signedDistance,
                                Position = closest,
                                Normal = normal,
                            };
                            CollisionBatchQueryMath.InsertSorted(
                                slice, MaxHitsPerQuery, ref count, ref truncated, hit);
                            continue;
                        }

                        if (sp + 2 > stackCapacity)
                        {
                            overflow = true;
                            break;
                        }
                        stack[sp++] = node.Left;
                        stack[sp++] = node.Right;
                    }
                    break;
                }

                case CollisionBatchQueryKind.SphereCast:
                case CollisionBatchQueryKind.CircleCast:
                {
                    // 扫掠方向投影到活动平面后归一化（SphereCast 仅 XYZ、CircleCast 仅 XY/XZ，
                    // 合法性已由 IsValidQuery 校验，投影长度平方 > 1e-12）。
                    float3 planeDir;
                    switch (query.Dimension)
                    {
                        case CollisionDimension.XY:
                            planeDir = new float3(query.Direction.x, query.Direction.y, 0f);
                            break;
                        case CollisionDimension.XZ:
                            planeDir = new float3(query.Direction.x, 0f, query.Direction.z);
                            break;
                        default:
                            planeDir = query.Direction;
                            break;
                    }
                    float lengthSq = math.lengthsq(planeDir);
                    float3 dir = planeDir * math.rsqrt(lengthSq);
                    float3 end = query.Origin + dir * query.MaxDistance;

                    // 宽相：线段两端点包围盒各侧膨胀 radius，再按维度撑开无效轴（与 Raycast 同口径）。
                    float3 margin = new float3(query.Radius);
                    var sweepBounds = new Aabb(
                        math.min(query.Origin, end) - margin,
                        math.max(query.Origin, end) + margin);
                    sweepBounds = Aabb.InflateInactiveAxis(sweepBounds, query.Dimension);

                    int sp = 0;
                    stack[sp++] = root;
                    while (sp > 0)
                    {
                        int nodeIndex = stack[--sp];
                        ref BvhNode node = ref nodes[nodeIndex];
                        if (!Aabb.Overlaps(node.Bounds, sweepBounds))
                            continue;

                        if (node.Right < 0)
                        {
                            if (node.MaxLeaf < 0)
                                continue;
                            int body = order[node.MaxLeaf];
                            if (!CollisionBatchQueryMath.IsQueryable(
                                    body, BodyCount, query.BelongsToMask, filters, flags))
                                continue;
                            Entity entity = entities[body];
                            if (CollisionBatchQueryMath.IsExcluded(entity, query.Exclude))
                                continue;
                            Collider collider = colliders[body];
                            BodyPose pose = poses[body];
                            float distance;
                            float3 point;
                            float3 normal;
                            if (CollisionCastMath.Cast(
                                    collider, pose, query.Dimension, query.Origin, dir,
                                    query.MaxDistance, query.Radius,
                                    vertices, VertexPoolLength,
                                    out distance, out point, out normal))
                            {
                                var hit = new CollisionBatchHit
                                {
                                    Entity = entity,
                                    Distance = distance,
                                    Position = point,
                                    Normal = normal,
                                };
                                CollisionBatchQueryMath.InsertSorted(
                                    slice, MaxHitsPerQuery, ref count, ref truncated, hit);
                            }
                            continue;
                        }

                        if (sp + 2 > stackCapacity)
                        {
                            overflow = true;
                            break;
                        }
                        stack[sp++] = node.Left;
                        stack[sp++] = node.Right;
                    }
                    break;
                }

                default:
                    result.Status = CollisionBatchQueryStatus.InvalidParameter;
                    Results[index] = result;
                    return;
            }

            if (overflow)
            {
                result.Status = CollisionBatchQueryStatus.StackOverflow;
                result.Count = 0;
                result.Truncated = false;
            }
            else
            {
                result.Count = count;
                result.Truncated = truncated;
            }
            Results[index] = result;
        }
    }
}
