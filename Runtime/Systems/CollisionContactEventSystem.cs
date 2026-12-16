using Ember;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace Ember.Collision
{
    /// <summary>把 P2 的完整接触 membership 转为 frame-local pair 事件流。</summary>
    public sealed class CollisionContactEventSystem : SystemBase
    {
        protected override void DeclareAccess(AccessBuilder access) => access.Write<CollisionWorld>();

        protected override unsafe void OnTick(SystemContext ctx)
        {
            if (!ctx.World.TryGetCollisionWorld(out CollisionWorldView view)) return;

            // ---------- 保护性拒绝帧：整帧跳过事件归并 ----------
            // 宽相未发布候选 → DetectedContactCount / ContactEventCount 已被
            // ResetFrameCounters 清零，CurrentContactPairs 里没有本帧数据。
            // 若继续 Merge，会把上一帧的 CurrentContactPairs 当「本帧无接触」归并，
            // 制造整帧假 Exit 并推进 PreviousContactPairCount——历史基准被污染。
            // 跳过后 PreviousContactPairCount 原样保留，下一正常帧仍与最后发布帧比对。
            if (view.IsPublishRejected) return;

            int currentCount = view.DetectedContactCount;
            int previousCount = view.PreviousContactPairCount;
            view.EnsureContactEventCapacity(currentCount, previousCount);

            if (currentCount > 0)
            {
                JobHandle gather = new ContactPairGatherJob
                {
                    PairsPtr = view.CandidatePairPtr,
                    BodyEntitiesPtr = view.BodyEntityPtr,
                    ContactCountsPtr = view.ContactCountPtr,
                    ContactOffsetsPtr = view.ContactOffsetPtr,
                    OutputPtr = view.CurrentContactPairPtr,
                    BodyCount = view.BodyCount,
                    OutputCapacity = view.ContactPairCapacity,
                }.Schedule(view.CandidatePairCount, 64);

                // 链成一条依赖后只 Complete 一次：排序本来就要等收集完，
                // 原来两次独立的 .Complete() 等于中间多排空一次主线程。
                new ContactPairSortJob
                {
                    RecordsPtr = view.CurrentContactPairPtr,
                    ScratchPtr = view.ContactPairScratchPtr,
                    Count = currentCount,
                }.Schedule(gather).Complete();
            }

            var previous = (ContactPairRecord*)view.PreviousContactPairPtr;
            var current = (ContactPairRecord*)view.CurrentContactPairPtr;
            var events = (ContactEvent*)view.ContactEventPtr;
            int eventCount = ContactEventMath.Merge(
                previous, previousCount,
                current, currentCount,
                events, view.ContactEventCapacity);
            view.CommitContactEvents(currentCount, eventCount);
        }
    }
}
