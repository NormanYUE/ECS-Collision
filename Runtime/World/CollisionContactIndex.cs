using System;
using Unity.Collections;
using Ember;

namespace Ember.Collision
{
    /// <summary>
    /// 按实体查询接触的可选索引（调用者所有、可复用、<see cref="IDisposable"/>）。
    /// <see cref="Rebuild"/> 把当帧已发布的 <see cref="ContactManifold"/> 安全复制进自有
    /// native 容器并建立双向索引：不持有 world 原始指针，不用时无成本（默认 struct
    /// 零 native 分配，查询安全返回空）。O(n) 建表，单实体查询 O(degree)。
    /// 索引只表示"重建当帧已发布"的流形子集；MaxContacts 截断时标记
    /// <see cref="CollisionContactIndexStatus.Incomplete"/>，绝不冒充全量。
    /// 值类型语义：以可变局部变量持有结构体实例，显式 Dispose 释放；
    /// 不可复制（拷贝会共享 native 句柄导致双释放/句柄错乱）；Dispose 后可 Rebuild 复用。
    /// </summary>
    public struct CollisionContactIndex : IDisposable
    {
        /// <summary>已发布流形，按实体拼接（每实体区段内保持原始发布顺序）。容量只扩不缩。</summary>
        private NativeArray<ContactManifold> m_Buckets;

        private int m_BucketCapacity;

        /// <summary>去重实体表（首次出现顺序），完整 Index+Version 作键。</summary>
        private NativeList<Entity> m_Entities;

        /// <summary>每实体接触流形数（与 <see cref="m_Entities"/> 同下标）。</summary>
        private NativeList<int> m_Counts;

        /// <summary>每实体在 <see cref="m_Buckets"/> 中的起始偏移（长度 = 实体数 + 1）。</summary>
        private NativeList<int> m_Offsets;

        /// <summary>拼接写入游标（重建时从偏移起步）。</summary>
        private NativeList<int> m_Cursors;

        /// <summary>开放寻址槽表：entityIndex+1，0 = 空槽；容量恒为 2 的幂，只扩不缩。</summary>
        private NativeArray<int> m_Slots;

        private int m_SlotCapacity;
        private CollisionContactIndexStatus m_Status;
        private int m_Version;
        private bool m_Disposed;

        /// <summary>最近一次重建的快照状态。Dispose 后恒为 <see cref="CollisionContactIndexStatus.NotReady"/>。</summary>
        public CollisionContactIndexStatus Status =>
            m_Disposed ? CollisionContactIndexStatus.NotReady : m_Status;

        /// <summary>重建代数：每次 <see cref="Rebuild"/> 递增，供调用方检测旧代失效。</summary>
        public int Version => m_Version;

        /// <summary>从 world 当帧已发布流形重建。碰撞未启用/未初始化时安全地置为未就绪。</summary>
        public CollisionContactIndexStatus Rebuild(World world)
        {
            return world.TryGetCollisionWorld(out CollisionWorldView view)
                ? Rebuild(view)
                : RebuildFromPublished(default, false, false, 0);
        }

        /// <summary>
        /// 从碰撞世界视图重建。视图须来自 <c>TryGetCollisionWorld</c>（保证已初始化）。
        /// 世界内存以 unsafe 指针同步读取，仅本次建表期间有效，绝不释放世界 ptr。
        /// </summary>
        public unsafe CollisionContactIndexStatus Rebuild(CollisionWorldView view)
        {
            bool ready = view.IsQueryReady;
            bool rejected = view.IsPublishRejected;
            int count = view.ContactCount;
            int detected = view.DetectedContactCount;
            long ptr = view.ContactPtr;
            bool have = ready && !rejected && count > 0 && ptr != 0L && view.ContactCapacity >= count;
            if (!have)
                return RebuildFromPublished(default, ready, rejected, detected);

            return RebuildFromPublished(
                new ReadOnlySpan<ContactManifold>((void*)ptr, count), ready, rejected, detected);
        }

        /// <summary>
        /// 纯数学重建核心：按标志位分类状态；可发布时把流形按原始顺序拼进每实体区段
        /// 并建槽表。拒绝/未就绪帧清空索引与槽表，不保留陈旧数据。
        /// </summary>
        public CollisionContactIndexStatus RebuildFromPublished(
            ReadOnlySpan<ContactManifold> manifolds,
            bool queryReady,
            bool publishRejected,
            int detectedContactCount)
        {
            m_Disposed = false;
            EnsureList(ref m_Entities);
            EnsureList(ref m_Counts);
            EnsureList(ref m_Offsets);
            EnsureList(ref m_Cursors);
            EnsureSlotCapacity(RoundPowerOfTwo(Math.Max(8, Bound(manifolds.Length) * 4)));
            ClearSlots(); // 每次重建前清空旧槽表（含未就绪/拒绝的提前返回路径）
            m_Entities.Clear();
            m_Counts.Clear();
            m_Offsets.Clear();
            m_Cursors.Clear();

            m_Status = Classify(queryReady, publishRejected, manifolds.Length, detectedContactCount);
            m_Version++;
            if (m_Status == CollisionContactIndexStatus.NotReady ||
                m_Status == CollisionContactIndexStatus.PublishRejected)
                return m_Status; // 槽表已清空，FindEntity 不会访问陈旧实体表

            Build(manifolds);
            return m_Status;
        }

        /// <summary>该实体的接触流形数（含 A/B 两侧）。未就绪/已释放/无接触时为 0。</summary>
        public int GetContactCount(Entity entity)
        {
            if (m_Disposed) return 0;
            int index = FindEntity(entity);
            return index >= 0 ? m_Counts[index] : 0;
        }

        /// <summary>两实体是否存在接触（对称；完整 Index+Version 相等才匹配）。</summary>
        public bool IsTouching(Entity a, Entity b)
        {
            if (m_Disposed) return false;
            int index = FindEntity(a);
            if (index < 0) return false;
            int offset = m_Offsets[index];
            int count = m_Counts[index];
            for (int i = 0; i < count; i++)
            {
                // NativeArray 索引器不能取 ref readonly：用局部值复制读取。
                ContactManifold manifold = m_Buckets[offset + i];
                if ((manifold.A == a && manifold.B == b) ||
                    (manifold.A == b && manifold.B == a)) return true;
            }
            return false;
        }

        /// <summary>
        /// 把该实体的全部接触流形按原始发布顺序追加到 <paramref name="output"/>
        /// （调用者所有；需要替换语义时先 <c>Clear()</c>）。零托管分配。
        /// </summary>
        public bool GetContacts(Entity entity, ref NativeList<ContactManifold> output)
        {
            if (m_Disposed) return false;
            int index = FindEntity(entity);
            if (index < 0) return false;
            int offset = m_Offsets[index];
            int count = m_Counts[index];
            for (int i = 0; i < count; i++)
                output.Add(m_Buckets[offset + i]);
            return true;
        }

        /// <summary>释放全部 native 容器并标记失效；之后查询安全返回空。可再次 Rebuild 复用。</summary>
        public void Dispose()
        {
            if (m_Disposed) return;
            if (m_Slots.IsCreated) m_Slots.Dispose();
            if (m_Buckets.IsCreated) m_Buckets.Dispose();
            if (m_Entities.IsCreated) m_Entities.Dispose();
            if (m_Counts.IsCreated) m_Counts.Dispose();
            if (m_Offsets.IsCreated) m_Offsets.Dispose();
            if (m_Cursors.IsCreated) m_Cursors.Dispose();
            m_Disposed = true;
            m_Status = default;
        }

        private static CollisionContactIndexStatus Classify(
            bool queryReady, bool publishRejected, int count, int detected)
        {
            // 审计要点：预算拒绝帧 QueryReady 与 PublishRejected 同时为 1，必须先判拒绝。
            if (publishRejected) return CollisionContactIndexStatus.PublishRejected;
            if (!queryReady) return CollisionContactIndexStatus.NotReady;
            if (count == 0)
                return detected > 0
                    ? CollisionContactIndexStatus.Incomplete
                    : CollisionContactIndexStatus.ValidEmpty;
            return detected > count
                ? CollisionContactIndexStatus.Incomplete
                : CollisionContactIndexStatus.Complete;
        }

        private void Build(ReadOnlySpan<ContactManifold> manifolds)
        {
            int length = manifolds.Length;
            for (int i = 0; i < length; i++)
            {
                ref readonly var manifold = ref manifolds[i];
                GetOrCreateEntity(manifold.A);
                GetOrCreateEntity(manifold.B);
            }

            int entities = m_Entities.Length;
            int total = 0;
            for (int i = 0; i < entities; i++)
            {
                m_Offsets.Add(total);
                total += m_Counts[i];
            }
            m_Offsets.Add(total);
            for (int i = 0; i < entities; i++)
                m_Cursors.Add(m_Offsets[i]);
            EnsureBucketCapacity(total);

            for (int i = 0; i < length; i++)
            {
                ref readonly var manifold = ref manifolds[i];
                Append(manifold.A, manifold);
                Append(manifold.B, manifold);
            }
        }

        private void Append(Entity entity, ContactManifold manifold)
        {
            int index = FindEntity(entity);
            if (index < 0) return;
            int cursor = m_Cursors[index];
            m_Buckets[cursor] = manifold;
            m_Cursors[index] = cursor + 1;
        }

        private void GetOrCreateEntity(Entity entity)
        {
            int slot = ProbeSlot(entity);
            int stored = m_Slots[slot];
            if (stored == 0)
            {
                int index = m_Entities.Length;
                m_Entities.Add(entity);
                m_Counts.Add(1);
                m_Slots[slot] = index + 1;
                return;
            }
            m_Counts[stored - 1]++;
        }

        private int FindEntity(Entity entity)
        {
            if (!m_Slots.IsCreated) return -1;
            int slot = ProbeSlot(entity);
            int stored = m_Slots[slot];
            if (stored == 0) return -1;
            int index = stored - 1;
            return m_Entities[index] == entity ? index : -1;
        }

        private int ProbeSlot(Entity entity)
        {
            int capacity = m_SlotCapacity;
            int mask = capacity - 1;
            // 全宽 Index+Version 组合键（不左移丢高位），64 位 Fibonacci 散列取高位。
            ulong key = ((ulong)(uint)entity.Index << 32) | (uint)entity.Version;
            ulong hash = key * 0x9E3779B97F4A7C15UL;
            int slot = (int)(hash >> (64 - Log2(capacity)));
            while (true)
            {
                int stored = m_Slots[slot];
                if (stored == 0) return slot;
                if (m_Entities[stored - 1] == entity) return slot;
                slot = (slot + 1) & mask;
            }
        }

        // 槽表只扩不缩：容量足够则清表复用，不足才重建；容量恒为 2 的幂（掩码不回绕）。
        private void EnsureSlotCapacity(int capacity)
        {
            if (m_Slots.IsCreated && m_SlotCapacity >= capacity) return;
            if (m_Slots.IsCreated) m_Slots.Dispose();
            m_Slots = new NativeArray<int>(capacity, Allocator.Persistent);
            m_SlotCapacity = capacity;
        }

        private void ClearSlots()
        {
            for (int i = 0; i < m_SlotCapacity; i++)
                m_Slots[i] = 0;
        }

        // 流形桶只扩不缩：容量足够则复用（游标覆写），不足才扩容。
        private void EnsureBucketCapacity(int capacity)
        {
            if (m_Buckets.IsCreated && m_BucketCapacity >= capacity) return;
            if (m_Buckets.IsCreated) m_Buckets.Dispose();
            m_Buckets = new NativeArray<ContactManifold>(Math.Max(1, capacity), Allocator.Persistent);
            m_BucketCapacity = capacity;
        }

        private static int Bound(int length) => length < (1 << 28) ? length : (1 << 28);

        private static int RoundPowerOfTwo(int value)
        {
            int power = 1;
            while (power < value && power < (1 << 30)) power <<= 1;
            return power;
        }

        private static int Log2(int value)
        {
            int log = 0;
            while ((1 << log) < value) log++;
            return log;
        }

        private static void EnsureList<T>(ref NativeList<T> list) where T : unmanaged
        {
            if (!list.IsCreated) list = new NativeList<T>(Allocator.Persistent);
        }
    }
}
