using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Ember.Collision
{
    /// <summary>
    /// 批量空间查询的纯函数内核：参数校验、实体过滤、距离/排序与结果切片写入。
    /// 全部无状态，可在 Burst Job 与托管测试中复用。
    /// </summary>
    internal static class CollisionBatchQueryMath
    {
        /// <summary>BVH 遍历栈深度上限。完美树高度最多 30（LeafCapacity &lt;= 2^30），64 足够并留余量。</summary>
        internal const int MaxTraversalStackDepth = 64;

        /// <summary>射线方向长度平方下限（与 <see cref="ShapeQuery"/> 的 1e-6 阈值对齐）。</summary>
        internal const float DirectionEpsilonSq = 1e-12f;

        internal static bool IsValidDimension(CollisionDimension dimension) =>
            dimension == CollisionDimension.XY ||
            dimension == CollisionDimension.XZ ||
            dimension == CollisionDimension.XYZ;

        internal static bool HasNaN(float3 value) =>
            math.isnan(value.x) || math.isnan(value.y) || math.isnan(value.z);

        internal static bool IsFinite(float value) =>
            value >= -float.MaxValue && value <= float.MaxValue;

        internal static bool IsFinite(float3 value) =>
            IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

        internal static bool IsValidQuery(in CollisionBatchQuery query)
        {
            if (!IsValidDimension(query.Dimension))
                return false;

            switch (query.Kind)
            {
                case CollisionBatchQueryKind.OverlapAabb:
                    return !HasNaN(query.Bounds.Min) && !HasNaN(query.Bounds.Max);

                case CollisionBatchQueryKind.Nearest:
                    return IsFinite(query.Point);

                case CollisionBatchQueryKind.Raycast:
                    if (!IsFinite(query.Origin) || !IsFinite(query.Direction))
                        return false;
                    if (!IsFinite(query.MaxDistance) || query.MaxDistance < 0f)
                        return false;
                    float lengthSq = math.lengthsq(query.Direction);
                    return IsFinite(lengthSq) && lengthSq > DirectionEpsilonSq;

                case CollisionBatchQueryKind.ShapeRange:
                    return IsFinite(query.Point) &&
                           IsFinite(query.Radius) &&
                           query.Radius >= 0f;

                case CollisionBatchQueryKind.SphereCast:
                    return IsCastValid(query, twoDimensional: false);

                case CollisionBatchQueryKind.CircleCast:
                    return IsCastValid(query, twoDimensional: true);

                default:
                    return false;
            }
        }

        /// <summary>扫掠请求校验：原点/方向有限，半径与行程有限且非负；SphereCast 仅 XYZ、
        /// CircleCast 仅 XY/XZ；方向投影到活动平面后长度平方须大于 <see cref="DirectionEpsilonSq"/>。
        /// 归一化在 Job 内完成。</summary>
        private static bool IsCastValid(in CollisionBatchQuery query, bool twoDimensional)
        {
            if (!IsFinite(query.Origin) || !IsFinite(query.Direction) ||
                !IsFinite(query.Radius) || query.Radius < 0f ||
                !IsFinite(query.MaxDistance) || query.MaxDistance < 0f)
                return false;

            if (twoDimensional)
            {
                if (query.Dimension != CollisionDimension.XY &&
                    query.Dimension != CollisionDimension.XZ)
                    return false;
            }
            else if (query.Dimension != CollisionDimension.XYZ)
                return false;

            float lengthSq;
            switch (query.Dimension)
            {
                case CollisionDimension.XY:
                    lengthSq = query.Direction.x * query.Direction.x + query.Direction.y * query.Direction.y;
                    break;
                case CollisionDimension.XZ:
                    lengthSq = query.Direction.x * query.Direction.x + query.Direction.z * query.Direction.z;
                    break;
                default:
                    lengthSq = math.lengthsq(query.Direction);
                    break;
            }
            return IsFinite(lengthSq) && lengthSq > DirectionEpsilonSq;
        }

        internal static void ValidateBatchArguments(
            NativeArray<CollisionBatchQuery> queries,
            int maxHitsPerQuery,
            NativeArray<CollisionBatchHit> hits,
            NativeArray<CollisionBatchResult> results)
        {
            if (!queries.IsCreated)
                throw new ArgumentException("Queries NativeArray 未创建。", nameof(queries));
            if (!hits.IsCreated)
                throw new ArgumentException("Hits NativeArray 未创建。", nameof(hits));
            if (!results.IsCreated)
                throw new ArgumentException("Results NativeArray 未创建。", nameof(results));
            ValidateBatchArguments(queries.Length, maxHitsPerQuery, hits.Length, results.Length);
        }

        internal static void ValidateBatchArguments(
            int queryLength,
            int maxHitsPerQuery,
            int hitLength,
            int resultLength)
        {
            if (resultLength != queryLength)
                throw new ArgumentException(
                    "Results 长度必须等于 Queries 长度。", "results");
            if (maxHitsPerQuery < 0)
                throw new ArgumentOutOfRangeException(
                    "maxHitsPerQuery", maxHitsPerQuery, "每个请求的命中容量不能为负。");

            long requiredHits = (long)queryLength * maxHitsPerQuery;
            if (requiredHits > hitLength)
                throw new ArgumentException(
                    "Hits 长度必须至少为 Queries.Length * maxHitsPerQuery。", "hits");
        }

        internal static unsafe bool IsQueryable(
            int body,
            int bodyCount,
            uint belongsToMask,
            CollisionFilter* filters,
            byte* flags)
        {
            const byte participation = (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit);
            return body >= 0 &&
                   body < bodyCount &&
                   (filters[body].BelongsTo & belongsToMask) != 0 &&
                   (flags[body] & participation) == participation;
        }

        internal static bool IsExcluded(in Entity entity, in Entity exclude)
        {
            if (exclude.Index < 0 || exclude.Version <= 0)
                return false;
            return entity.Index == exclude.Index && entity.Version == exclude.Version;
        }

        internal static float3 GetColliderCenter(in Collider collider, in BodyPose pose) =>
            pose.TransformPoint(collider.Params.Center);

        internal static float AxisDistance(float point, float min, float max)
        {
            if (point < min)
                return min - point;
            if (point > max)
                return point - max;
            return 0f;
        }

        internal static float DistanceSqPointCenter(float3 point, float3 center, CollisionDimension dimension)
        {
            float dx = point.x - center.x;
            float dy = point.y - center.y;
            float dz = point.z - center.z;
            switch (dimension)
            {
                case CollisionDimension.XY:
                    return dx * dx + dy * dy;
                case CollisionDimension.XZ:
                    return dx * dx + dz * dz;
                default:
                    return dx * dx + dy * dy + dz * dz;
            }
        }

        internal static float DistanceSqPointBounds(float3 point, in Aabb bounds, CollisionDimension dimension)
        {
            float dx = AxisDistance(point.x, bounds.Min.x, bounds.Max.x);
            float dy = AxisDistance(point.y, bounds.Min.y, bounds.Max.y);
            float dz = AxisDistance(point.z, bounds.Min.z, bounds.Max.z);
            switch (dimension)
            {
                case CollisionDimension.XY:
                    return dx * dx + dy * dy;
                case CollisionDimension.XZ:
                    return dx * dx + dz * dz;
                default:
                    return dx * dx + dy * dy + dz * dz;
            }
        }

        internal static bool IsBetterHit(in CollisionBatchHit candidate, in CollisionBatchHit existing)
        {
            if (candidate.Distance < existing.Distance)
                return true;
            if (candidate.Distance > existing.Distance)
                return false;
            if (candidate.Entity.Index != existing.Entity.Index)
                return candidate.Entity.Index < existing.Entity.Index;
            return candidate.Entity.Version < existing.Entity.Version;
        }

        /// <summary>
        /// 将命中按升序插入有界切片；容量满时若命中优于末尾则替换末尾，且只要容量已满后仍有
        /// 匹配命中即置 <paramref name="truncated"/>（表示存在未写出的匹配）。
        /// </summary>
        internal static unsafe void InsertSorted(
            CollisionBatchHit* slice,
            int capacity,
            ref int count,
            ref bool truncated,
            in CollisionBatchHit hit)
        {
            if (capacity <= 0)
                return;

            if (count < capacity)
            {
                int pos = count;
                while (pos > 0 && IsBetterHit(hit, slice[pos - 1]))
                {
                    slice[pos] = slice[pos - 1];
                    pos--;
                }
                slice[pos] = hit;
                count++;
                return;
            }

            truncated = true;
            if (!IsBetterHit(hit, slice[capacity - 1]))
                return;

            int replacePos = capacity - 1;
            while (replacePos > 0 && IsBetterHit(hit, slice[replacePos - 1]))
            {
                slice[replacePos] = slice[replacePos - 1];
                replacePos--;
            }
            slice[replacePos] = hit;
        }

        internal static unsafe void AppendUnsorted(
            CollisionBatchHit* slice,
            int capacity,
            ref int count,
            ref bool truncated,
            in CollisionBatchHit hit)
        {
            if (capacity <= 0)
                return;
            if (count >= capacity)
            {
                truncated = true;
                return;
            }
            slice[count++] = hit;
        }

        internal static unsafe void FillNotReady(
            NativeArray<CollisionBatchResult> results, int capacity)
        {
            if (results.Length <= 0)
                return;
            var ptr = (CollisionBatchResult*)NativeArrayUnsafeUtility.GetUnsafePtr(results);
            FillNotReady(ptr, results.Length, capacity);
        }

        internal static unsafe void FillNotReady(
            CollisionBatchResult* results, int length, int capacity)
        {
            for (int i = 0; i < length; i++)
            {
                results[i] = new CollisionBatchResult
                {
                    Count = 0,
                    Truncated = false,
                    Capacity = capacity,
                    Status = CollisionBatchQueryStatus.QueryNotReady,
                };
            }
        }
    }
}
