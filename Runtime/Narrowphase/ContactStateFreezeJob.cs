using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace Ember.Collision
{
    /// <summary>
    /// 保护性拒绝帧的 CollisionState 边沿冻结：每 Chunk 独占写回，
    /// 只把历史位对齐到当前位（<see cref="CollisionState.FreezeEdges"/>）。
    ///
    /// 宽相超预算拒绝发布时窄相整帧跳过，CollisionState 无人推进；
    /// 若不冻结，上一帧遗留的 Enter/Exit 边沿会在每个拒绝帧被重复读到。
    /// 冻结后接触状态保持（HadContact = HasContact），边沿全部消除，
    /// 下一正常帧的 SetFrameContact 以冻结后的双位为基准，语义不变。
    /// 与 <see cref="ContactStateWriteJob"/> 同构（按 Chunk 独占列，无共享写入竞争）。
    /// </summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal unsafe struct ContactStateFreezeJob : IJobParallelFor
    {
        [NativeDisableUnsafePtrRestriction] public long ChunkInfosPtr;

        public unsafe void Execute(int chunkIndex)
        {
            var ChunkInfos = (ChunkInfo*)ChunkInfosPtr;
            ChunkInfo info = ChunkInfos[chunkIndex];
            if (info.Count <= 0 || info.StatePtr == 0) return;

            var states = (CollisionState*)info.StatePtr;
            for (int row = 0; row < info.Count; row++)
            {
                CollisionState state = states[row];
                state.FreezeEdges();
                states[row] = state;
            }
        }
    }
}
