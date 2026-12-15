using System;
using Ember;
using NUnit.Framework;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Ember.Collision.Tests
{
    /// <summary>
    /// 批量空间查询纯函数内核测试：参数校验、过滤/排除、距离与平面投影、
    /// 等距排序与容量截断。可在 dotnet CLI 直接运行。
    /// </summary>
    [TestFixture]
    public unsafe class CollisionBatchQueryMathTests
    {
        private const byte Participation = (byte)(CollisionBody.EnabledBit | CollisionBody.ActiveBit);

#if UNITY_5_3_OR_NEWER
        // ---------- ValidateBatchArguments ----------

        private static NativeArray<T> View<T>(T* pointer, int length) where T : unmanaged =>
            NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(pointer, length, Allocator.None);

        [Test]
        public void Validate_UncreatedArrays_Throw()
        {
            CollisionBatchQuery* qp = stackalloc CollisionBatchQuery[1];
            CollisionBatchHit* hp = stackalloc CollisionBatchHit[1];
            CollisionBatchResult* rp = stackalloc CollisionBatchResult[1];
            var q = View(qp, 1);
            var h = View(hp, 1);
            var r = View(rp, 1);

            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(default, 1, h, r));
            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, 1, default, r));
            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, 1, h, default));
        }

        [Test]
        public void Validate_LengthMismatch_Throws()
        {
            CollisionBatchQuery* qp = stackalloc CollisionBatchQuery[2];
            CollisionBatchHit* hp = stackalloc CollisionBatchHit[2];
            CollisionBatchResult* rp = stackalloc CollisionBatchResult[1];
            var q = View(qp, 2);
            var h = View(hp, 2);
            var r = View(rp, 1);

            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, 1, h, r));
        }

        [Test]
        public void Validate_NegativeMaxHits_ThrowsOutOfRange()
        {
            CollisionBatchQuery* qp = stackalloc CollisionBatchQuery[1];
            CollisionBatchHit* hp = stackalloc CollisionBatchHit[1];
            CollisionBatchResult* rp = stackalloc CollisionBatchResult[1];
            var q = View(qp, 1);
            var h = View(hp, 1);
            var r = View(rp, 1);

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, -1, h, r));
        }

        [Test]
        public void Validate_HitsTooShortOrLongProductOverflow_Throws()
        {
            const int n = 100;
            CollisionBatchQuery* qp = stackalloc CollisionBatchQuery[n];
            CollisionBatchHit* hp = stackalloc CollisionBatchHit[1];
            CollisionBatchResult* rp = stackalloc CollisionBatchResult[n];
            var q = View(qp, n);
            var h = View(hp, 1);
            var r = View(rp, n);

            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, 2, h, r));
            // (long)n * int.MaxValue 不会溢出，但远超 hits.Length，必须抛异常而不是绕过。
            Assert.Throws<ArgumentException>(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, int.MaxValue, h, r));
        }

        [Test]
        public void Validate_ZeroMaxHitsWithEmptyHits_Valid()
        {
            CollisionBatchQuery* qp = stackalloc CollisionBatchQuery[2];
            CollisionBatchHit* hp = stackalloc CollisionBatchHit[1];
            CollisionBatchResult* rp = stackalloc CollisionBatchResult[2];
            var q = View(qp, 2);
            var h = View(hp, 0);
            var r = View(rp, 2);

            Assert.DoesNotThrow(() =>
                CollisionBatchQueryMath.ValidateBatchArguments(q, 0, h, r));
        }
#endif

        // ---------- IsValidQuery ----------

        [Test]
        public void IsValidQuery_RejectsNaNAndBadShapes()
        {
            float nan = float.NaN;
            float inf = float.PositiveInfinity;

            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.OverlapAabb(new Aabb(float3.zero, new float3(1, 1, 1)), 1u)), Is.True);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.OverlapAabb(new Aabb(new float3(nan, 0, 0), new float3(1f, 1f, 1f)), 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.OverlapAabb(Aabb.Empty, 1u)), Is.True);

            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Nearest(float3.zero, 1u)), Is.True);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Nearest(new float3(inf, 0, 0), 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Nearest(new float3(nan, 0, 0), 1u)), Is.False);

            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(float3.zero, new float3(0, 0, 1), 10f, 1u)), Is.True);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(float3.zero, new float3(0, 0, 0), 10f, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(float3.zero, new float3(1e-7f, 0, 0), 10f, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(float3.zero, new float3(0, 0, 1), -1f, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(float3.zero, new float3(0, 0, 1), inf, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.Raycast(new float3(0, nan, 0), new float3(0, 0, 1), 10f, 1u)), Is.False);

            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.ShapeRange(float3.zero, 0f, 1u)), Is.True);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.ShapeRange(float3.zero, -0.1f, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.ShapeRange(float3.zero, nan, 1u)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsValidQuery(
                CollisionBatchQuery.ShapeRange(new float3(0, 0, inf), 1f, 1u)), Is.False);

            CollisionBatchQuery badDim = CollisionBatchQuery.Nearest(float3.zero, 1u);
            badDim.Dimension = (CollisionDimension)99;
            Assert.That(CollisionBatchQueryMath.IsValidQuery(badDim), Is.False);

            CollisionBatchQuery badKind = CollisionBatchQuery.Nearest(float3.zero, 1u);
            badKind.Kind = (CollisionBatchQueryKind)99;
            Assert.That(CollisionBatchQueryMath.IsValidQuery(badKind), Is.False);
        }

        // ---------- IsQueryable / IsExcluded ----------

        [Test]
        public void IsQueryable_ChecksRangeMaskAndParticipation()
        {
            CollisionFilter* filters = stackalloc CollisionFilter[2];
            byte* flags = stackalloc byte[2];
            filters[0] = CollisionFilter.Default;
            filters[1] = new CollisionFilter(2u, ~0u);
            flags[0] = Participation;
            flags[1] = (byte)CollisionBody.EnabledBit;

            Assert.That(CollisionBatchQueryMath.IsQueryable(-1, 2, 1u, filters, flags), Is.False);
            Assert.That(CollisionBatchQueryMath.IsQueryable(2, 2, 1u, filters, flags), Is.False);
            Assert.That(CollisionBatchQueryMath.IsQueryable(0, 2, 1u, filters, flags), Is.True);
            Assert.That(CollisionBatchQueryMath.IsQueryable(0, 2, 2u, filters, flags), Is.False);
            Assert.That(CollisionBatchQueryMath.IsQueryable(1, 2, 2u, filters, flags), Is.False);
            flags[1] = Participation;
            Assert.That(CollisionBatchQueryMath.IsQueryable(1, 2, 2u, filters, flags), Is.True);
            flags[0] = 0;
            Assert.That(CollisionBatchQueryMath.IsQueryable(0, 2, 1u, filters, flags), Is.False);
        }

        [Test]
        public void IsExcluded_RequiresValidExcludeAndFullEntityMatch()
        {
            var entity = new Entity(3, 7);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, new Entity(3, 7)), Is.True);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, new Entity(3, 6)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, new Entity(4, 7)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, default), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(new Entity(0, 0), default), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(new Entity(0, 1), default), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, new Entity(-1, 7)), Is.False);
            Assert.That(CollisionBatchQueryMath.IsExcluded(entity, new Entity(3, 0)), Is.False);
        }

        // ---------- 距离 / 中心 ----------

        [Test]
        public void ColliderCenter_UsesPoseTransformAndParamsCenter()
        {
            Collider sphere = Collider.Sphere(1f, new float3(1f, 2f, 3f));
            var pose = BodyPose.Identity;
            pose.Position = new float3(10f, 0f, 0f);
            pose.Scale = 2f;
            float3 center = CollisionBatchQueryMath.GetColliderCenter(sphere, pose);
            Assert.That(center.x, Is.EqualTo(12f).Within(1e-5f));
            Assert.That(center.y, Is.EqualTo(4f).Within(1e-5f));
            Assert.That(center.z, Is.EqualTo(6f).Within(1e-5f));
        }

        [Test]
        public void Distance_RespectsCollisionDimension()
        {
            var point = new float3(3f, 4f, 12f);
            float3 center = float3.zero;
            Assert.That(CollisionBatchQueryMath.DistanceSqPointCenter(point, center, CollisionDimension.XYZ),
                Is.EqualTo(169f));
            Assert.That(CollisionBatchQueryMath.DistanceSqPointCenter(point, center, CollisionDimension.XY),
                Is.EqualTo(25f));
            Assert.That(CollisionBatchQueryMath.DistanceSqPointCenter(point, center, CollisionDimension.XZ),
                Is.EqualTo(153f));

            var bounds = new Aabb(float3.zero, new float3(2f, 2f, 2f));
            var p2 = new float3(5f, 4f, -1f);
            Assert.That(CollisionBatchQueryMath.DistanceSqPointBounds(p2, bounds, CollisionDimension.XYZ),
                Is.EqualTo(14f));
            Assert.That(CollisionBatchQueryMath.DistanceSqPointBounds(p2, bounds, CollisionDimension.XY),
                Is.EqualTo(13f));
            Assert.That(CollisionBatchQueryMath.DistanceSqPointBounds(p2, bounds, CollisionDimension.XZ),
                Is.EqualTo(10f));
            Assert.That(CollisionBatchQueryMath.DistanceSqPointBounds(
                new float3(1f, 1f, 1f), bounds, CollisionDimension.XYZ), Is.EqualTo(0f));
        }

        // ---------- 排序 / 截断 ----------

        [Test]
        public void IsBetterHit_OrderByDistanceThenIndexThenVersion()
        {
            var a = new CollisionBatchHit { Distance = 2f, Entity = new Entity(2, 1) };
            var closer = new CollisionBatchHit { Distance = 1f, Entity = new Entity(9, 1) };
            var lowerIndex = new CollisionBatchHit { Distance = 2f, Entity = new Entity(1, 5) };
            var higherIndex = new CollisionBatchHit { Distance = 2f, Entity = new Entity(3, 0) };
            var lowerVersion = new CollisionBatchHit { Distance = 2f, Entity = new Entity(2, 0) };
            var higherVersion = new CollisionBatchHit { Distance = 2f, Entity = new Entity(2, 2) };

            Assert.That(CollisionBatchQueryMath.IsBetterHit(closer, a), Is.True);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(a, closer), Is.False);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(lowerIndex, a), Is.True);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(higherIndex, a), Is.False);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(lowerVersion, a), Is.True);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(higherVersion, a), Is.False);
            Assert.That(CollisionBatchQueryMath.IsBetterHit(a, a), Is.False);
        }

        [Test]
        public void InsertSorted_TruncatesAndReplacesWorst()
        {
            CollisionBatchHit* slice = stackalloc CollisionBatchHit[4];
            int count = 0;
            bool truncated = false;

            CollisionBatchQueryMath.InsertSorted(slice, 3, ref count, ref truncated,
                new CollisionBatchHit { Distance = 5f, Entity = new Entity(0, 1) });
            CollisionBatchQueryMath.InsertSorted(slice, 3, ref count, ref truncated,
                new CollisionBatchHit { Distance = 1f, Entity = new Entity(1, 1) });
            CollisionBatchQueryMath.InsertSorted(slice, 3, ref count, ref truncated,
                new CollisionBatchHit { Distance = 3f, Entity = new Entity(2, 1) });

            Assert.That(count, Is.EqualTo(3));
            Assert.That(truncated, Is.False);
            Assert.That(slice[0].Distance, Is.EqualTo(1f));
            Assert.That(slice[1].Distance, Is.EqualTo(3f));
            Assert.That(slice[2].Distance, Is.EqualTo(5f));

            CollisionBatchQueryMath.InsertSorted(slice, 3, ref count, ref truncated,
                new CollisionBatchHit { Distance = 7f, Entity = new Entity(3, 1) });
            Assert.That(count, Is.EqualTo(3));
            Assert.That(truncated, Is.True);
            Assert.That(slice[2].Distance, Is.EqualTo(5f));

            CollisionBatchQueryMath.InsertSorted(slice, 3, ref count, ref truncated,
                new CollisionBatchHit { Distance = 0f, Entity = new Entity(4, 1) });
            Assert.That(count, Is.EqualTo(3));
            Assert.That(slice[0].Distance, Is.EqualTo(0f));
            Assert.That(slice[1].Distance, Is.EqualTo(1f));
            Assert.That(slice[2].Distance, Is.EqualTo(3f));
        }

        [Test]
        public void InsertSorted_EqualDistanceOrdersByIndexAndVersion()
        {
            CollisionBatchHit* slice = stackalloc CollisionBatchHit[4];
            int count = 0;
            bool truncated = false;
            CollisionBatchQueryMath.InsertSorted(slice, 4, ref count, ref truncated,
                new CollisionBatchHit { Distance = 2f, Entity = new Entity(2, 1) });
            CollisionBatchQueryMath.InsertSorted(slice, 4, ref count, ref truncated,
                new CollisionBatchHit { Distance = 2f, Entity = new Entity(1, 9) });
            CollisionBatchQueryMath.InsertSorted(slice, 4, ref count, ref truncated,
                new CollisionBatchHit { Distance = 2f, Entity = new Entity(2, 0) });
            CollisionBatchQueryMath.InsertSorted(slice, 4, ref count, ref truncated,
                new CollisionBatchHit { Distance = 2f, Entity = new Entity(0, 5) });

            Assert.That(slice[0].Entity, Is.EqualTo(new Entity(0, 5)));
            Assert.That(slice[1].Entity, Is.EqualTo(new Entity(1, 9)));
            Assert.That(slice[2].Entity, Is.EqualTo(new Entity(2, 0)));
            Assert.That(slice[3].Entity, Is.EqualTo(new Entity(2, 1)));
        }

        [Test]
        public void InsertSorted_ZeroCapacity_NoOp()
        {
            CollisionBatchHit* slice = stackalloc CollisionBatchHit[1];
            int count = 0;
            bool truncated = false;
            CollisionBatchQueryMath.InsertSorted(slice, 0, ref count, ref truncated,
                new CollisionBatchHit { Distance = 1f, Entity = new Entity(0, 1) });
            Assert.That(count, Is.EqualTo(0));
            Assert.That(truncated, Is.False);
        }

        [Test]
        public void AppendUnsorted_StopsAtCapacityAndFlagsTruncated()
        {
            CollisionBatchHit* slice = stackalloc CollisionBatchHit[2];
            int count = 0;
            bool truncated = false;
            CollisionBatchQueryMath.AppendUnsorted(slice, 2, ref count, ref truncated,
                new CollisionBatchHit { Entity = new Entity(0, 1) });
            CollisionBatchQueryMath.AppendUnsorted(slice, 2, ref count, ref truncated,
                new CollisionBatchHit { Entity = new Entity(1, 1) });
            Assert.That(count, Is.EqualTo(2));
            Assert.That(truncated, Is.False);
            CollisionBatchQueryMath.AppendUnsorted(slice, 2, ref count, ref truncated,
                new CollisionBatchHit { Entity = new Entity(2, 1) });
            Assert.That(count, Is.EqualTo(2));
            Assert.That(truncated, Is.True);
            Assert.That(slice[0].Entity, Is.EqualTo(new Entity(0, 1)));
            Assert.That(slice[1].Entity, Is.EqualTo(new Entity(1, 1)));

            int countZero = 0;
            bool truncatedZero = false;
            CollisionBatchQueryMath.AppendUnsorted(slice, 0, ref countZero, ref truncatedZero,
                new CollisionBatchHit { Entity = new Entity(3, 1) });
            Assert.That(countZero, Is.EqualTo(0));
            Assert.That(truncatedZero, Is.False);
        }

#if UNITY_5_3_OR_NEWER
        [Test]
        public void FillNotReady_MarksEveryResult()
        {
            // Unity 下 ConvertExistingDataToNativeArray 伪造的容器没有安全句柄，
            // GetUnsafePtr 会 NRE；该调用不调度 Job，使用真实 Temp NativeArray 即可。
            using var results = new NativeArray<CollisionBatchResult>(2, Allocator.Temp);
            CollisionBatchQueryMath.FillNotReady(results, 5);
            for (int i = 0; i < results.Length; i++)
            {
                Assert.That(results[i].Status, Is.EqualTo(CollisionBatchQueryStatus.QueryNotReady));
                Assert.That(results[i].Count, Is.EqualTo(0));
                Assert.That(results[i].Truncated, Is.False);
                Assert.That(results[i].Capacity, Is.EqualTo(5));
            }
        }
#else
        [Test]
        public void FillNotReady_MarksEveryResult()
        {
            const int length = 2;
            CollisionBatchResult* results = stackalloc CollisionBatchResult[length];
            CollisionBatchQueryMath.FillNotReady(results, length, 5);
            for (int i = 0; i < length; i++)
            {
                Assert.That(results[i].Status, Is.EqualTo(CollisionBatchQueryStatus.QueryNotReady));
                Assert.That(results[i].Count, Is.EqualTo(0));
                Assert.That(results[i].Truncated, Is.False);
                Assert.That(results[i].Capacity, Is.EqualTo(5));
            }
        }
#endif
    }
}
