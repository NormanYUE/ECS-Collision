using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
        private const int MaxManifolds = 1 << 28;

        private NativeArray<Entity> m_Entities;
        private NativeArray<int> m_Counts;
        private NativeArray<int> m_Offsets;
        private NativeArray<int> m_Cursors;
        private NativeArray<ContactManifold> m_Manifolds;
        private NativeArray<int> m_TempSlots;
        private NativeArray<int> m_Index;
        private NativeArray<int> m_Slots;
        private int m_EntityCount;
        private int m_SlotMask;   // 活动大小 - 1（pow2）
        private int m_Shift;     // 64 - Log2(活动大小)
        private CollisionContactIndexStatus m_Status;
        private int m_Version;
        private bool m_Disposed;

        /// <summary>最近一次重建的快照状态。Dispose 后恒为 <see cref="CollisionContactIndexStatus.NotReady"/>。</summary>
        public CollisionContactIndexStatus Status => m_Disposed ? CollisionContactIndexStatus.NotReady : m_Status;
        /// <summary>重建代数：每次 <see cref="Rebuild"/> 递增，供调用方检测旧代失效。</summary>
        public int Version => m_Version;

        /// <summary>从 world 当帧已发布流形重建。碰撞未启用/未初始化时安全地置为未就绪。</summary>
        public CollisionContactIndexStatus Rebuild(World world) =>
            world.TryGetCollisionWorld(out CollisionWorldView view) ? Rebuild(view) : RebuildFromPublished(default, false, false, 0);

        /// <summary>
        /// 从碰撞世界视图重建。视图须来自 <c>TryGetCollisionWorld</c>（保证已初始化）。
        /// 世界内存以 unsafe 指针同步读取，仅本次建表期间有效，绝不释放世界 ptr。
        /// </summary>
        public unsafe CollisionContactIndexStatus Rebuild(CollisionWorldView view)
        {
            bool ready = view.IsQueryReady, rejected = view.IsPublishRejected;
            int count = view.ContactCount, detected = view.DetectedContactCount;
            long ptr = view.ContactPtr;
            bool have = ready && !rejected && count > 0 && ptr != 0L && view.ContactCapacity >= count;
            if (!have) return RebuildFromPublished(default, ready, rejected, detected);
            return RebuildFromPublished(new ReadOnlySpan<ContactManifold>((void*)ptr, count), ready, rejected, detected);
        }

        /// <summary>
        /// 纯数学重建核心：按标志位分类状态；可发布时把流形原样存快照、AB 交错探测累计计数、
        /// 缓存槽位后第二遍按原序写 int 下标。拒绝/未就绪帧清空实体计数并提前返回，不保留陈旧数据。
        /// </summary>
        public unsafe CollisionContactIndexStatus RebuildFromPublished(
            ReadOnlySpan<ContactManifold> manifolds, bool queryReady, bool publishRejected, int detectedContactCount)
        {
            m_Disposed = false;
            int n = manifolds.Length;
            if (n > MaxManifolds) throw new ArgumentOutOfRangeException(nameof(manifolds), "流形数超上限");
            m_Status = Classify(queryReady, publishRejected, n, detectedContactCount);
            m_Version++;
            m_EntityCount = 0;
            if (n == 0 || m_Status == CollisionContactIndexStatus.NotReady || m_Status == CollisionContactIndexStatus.PublishRejected)
                return m_Status;

            int dataCap = Math.Max(8, n * 2 + 1);
            EnsureCap(ref m_Entities, dataCap);
            EnsureCap(ref m_Counts, dataCap);
            EnsureCap(ref m_Offsets, dataCap);
            EnsureCap(ref m_Cursors, dataCap);
            EnsureCap(ref m_Manifolds, Math.Max(1, n));
            EnsureCap(ref m_TempSlots, Math.Max(2, n * 2));
            EnsureCap(ref m_Index, Math.Max(2, n * 2));
            int activeSlots = RoundPowerOfTwo(Math.Max(8, n * 4));
            EnsureCap(ref m_Slots, activeSlots);
            m_SlotMask = activeSlots - 1;
            m_Shift = 64 - Log2(activeSlots);
            ClearSlots();
            Build(manifolds, n);
            return m_Status;
        }

        /// <summary>该实体的接触流形数（含 A/B 两侧）。未就绪/已释放/无接触时为 0。</summary>
        public int GetContactCount(Entity entity)
        {
            if (m_Disposed) return 0;
            int index = FindEntity(entity);
            return index >= 0 ? m_Counts[index] : 0;
        }

        /// <summary>两实体是否存在接触（对称；完整 Index+Version 相等才匹配）。a==b 时检查自接触。</summary>
        public unsafe bool IsTouching(Entity a, Entity b)
        {
            if (m_Disposed) return false;
            int index = FindEntity(a);
            if (index < 0) return false;
            int offset = m_Offsets[index];
            int count = m_Counts[index];
            ContactManifold* snapshot = (ContactManifold*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(m_Manifolds);
            int* indices = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(m_Index);
            for (int i = 0; i < count; i++)
            {
                ref readonly ContactManifold m = ref snapshot[indices[offset + i]];
                if ((m.A == a && m.B == b) || (m.A == b && m.B == a)) return true;
            }
            return false;
        }

        /// <summary>把该实体全部接触流形按原始发布顺序追加到 <paramref name="output"/>（调用者所有；零托管分配）。</summary>
        public bool GetContacts(Entity entity, ref NativeList<ContactManifold> output)
        {
            if (m_Disposed) return false;
            int index = FindEntity(entity);
            if (index < 0) return false;
            int offset = m_Offsets[index];
            int count = m_Counts[index];
            for (int i = 0; i < count; i++)
                output.Add(m_Manifolds[m_Index[offset + i]]);
            return true;
        }

        /// <summary>释放全部 native 容器并标记失效；之后查询安全返回空。可再次 Rebuild 复用，无悬空指针。</summary>
        public void Dispose()
        {
            if (m_Disposed) return;
            if (m_Slots.IsCreated) m_Slots.Dispose();
            if (m_Manifolds.IsCreated) m_Manifolds.Dispose();
            if (m_Index.IsCreated) m_Index.Dispose();
            if (m_TempSlots.IsCreated) m_TempSlots.Dispose();
            if (m_Cursors.IsCreated) m_Cursors.Dispose();
            if (m_Offsets.IsCreated) m_Offsets.Dispose();
            if (m_Counts.IsCreated) m_Counts.Dispose();
            if (m_Entities.IsCreated) m_Entities.Dispose();
            m_Disposed = true;
            m_Status = default;
        }

        private static CollisionContactIndexStatus Classify(bool queryReady, bool publishRejected, int count, int detected)
        {
            if (publishRejected) return CollisionContactIndexStatus.PublishRejected;
            if (!queryReady) return CollisionContactIndexStatus.NotReady;
            if (count == 0) return detected > 0 ? CollisionContactIndexStatus.Incomplete : CollisionContactIndexStatus.ValidEmpty;
            return detected > count ? CollisionContactIndexStatus.Incomplete : CollisionContactIndexStatus.Complete;
        }

        private unsafe void Build(ReadOnlySpan<ContactManifold> manifolds, int n)
        {
            int* slots = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Slots);
            int* counts = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Counts);
            Entity* entities = (Entity*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Entities);
            int* tempSlots = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_TempSlots);
            int* index = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Index);
            int mask = m_SlotMask;
            int shift = m_Shift;
            fixed (ContactManifold* src = manifolds)
            {
                ContactManifold* dst = (ContactManifold*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Manifolds);
                UnsafeUtility.MemCpy(dst, src, (long)sizeof(ContactManifold) * n);
            }
            for (int i = 0; i < n; i++)
            {
                ref readonly ContactManifold m = ref manifolds[i];
                int slotA = ProbeSlotPtr(m.A, slots, entities, mask, shift);
                AccumulatePtr(slotA, m.A, slots, counts, entities, ref m_EntityCount);
                int slotB = ProbeSlotPtr(m.B, slots, entities, mask, shift);
                AccumulatePtr(slotB, m.B, slots, counts, entities, ref m_EntityCount);
                tempSlots[i] = slotA;
                tempSlots[n + i] = slotB;
            }
            int* offsets = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Offsets);
            int* cursors = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Cursors);
            int total = 0;
            for (int i = 0; i < m_EntityCount; i++)
            {
                offsets[i] = total;
                total += counts[i];
            }
            offsets[m_EntityCount] = total;
            for (int i = 0; i < m_EntityCount; i++)
                cursors[i] = offsets[i];
            for (int i = 0; i < n; i++)
            {
                int entityA = slots[tempSlots[i]] - 1;
                int entityB = slots[tempSlots[n + i]] - 1;
                index[cursors[entityA]++] = i;
                index[cursors[entityB]++] = i;
            }
        }

        private static unsafe int ProbeSlotPtr(Entity entity, int* slots, Entity* entities, int mask, int shift)
        {
            ulong key = ((ulong)(uint)entity.Index << 32) | (uint)entity.Version;
            ulong hash = key * 0x9E3779B97F4A7C15UL;
            int slot = (int)(hash >> shift);
            while (true)
            {
                int stored = slots[slot];
                if (stored == 0) return slot;
                if (entities[stored - 1] == entity) return slot;
                slot = (slot + 1) & mask;
            }
        }

        private static unsafe void AccumulatePtr(int slot, Entity entity, int* slots, int* counts, Entity* entities, ref int entityCount)
        {
            int stored = slots[slot];
            if (stored == 0)
            {
                int index = entityCount;
                entities[index] = entity;
                counts[index] = 1;
                slots[slot] = index + 1;
                entityCount++;
                return;
            }
            counts[stored - 1]++;
        }

        private int FindEntity(Entity entity)
        {
            if (m_EntityCount == 0) return -1;
            if (!m_Slots.IsCreated) return -1;
            int slot = ProbeSlot(entity);
            int stored = m_Slots[slot];
            if (stored == 0) return -1;
            int index = stored - 1;
            return m_Entities[index] == entity ? index : -1;
        }

        private int ProbeSlot(Entity entity)
        {
            int mask = m_SlotMask;
            ulong key = ((ulong)(uint)entity.Index << 32) | (uint)entity.Version;
            ulong hash = key * 0x9E3779B97F4A7C15UL;
            int slot = (int)(hash >> m_Shift);
            while (true)
            {
                int stored = m_Slots[slot];
                if (stored == 0) return slot;
                if (m_Entities[stored - 1] == entity) return slot;
                slot = (slot + 1) & mask;
            }
        }

        private static void EnsureCap<T>(ref NativeArray<T> arr, int needed) where T : unmanaged
        {
            if (arr.IsCreated && arr.Length >= needed) return;
            int next = arr.IsCreated ? Math.Max(needed, arr.Length * 2) : Math.Max(needed, 8);
            if (arr.IsCreated) arr.Dispose();
            arr = new NativeArray<T>(next, Allocator.Persistent);
        }

        private unsafe void ClearSlots()
        {
            int* slots = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(m_Slots);
            UnsafeUtility.MemClear(slots, (long)(m_SlotMask + 1) * 4);
        }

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
    }
}
