using System;

namespace L2dMap
{
    /// <summary>
    /// 查询：获取并清空当前 dirty chunks（带 layer mask）。
    /// 
    /// 设计原因：
    /// - Step6 需要渲染侧做到“只刷新 dirty 且可见的 layer”。
    /// - 因此需要把 dirty 信息从“只有 key”升级为“key + mask”。
    /// 
    /// 备注：
    /// - 返回值是一个数组，每项包含 chunkKey（L2dMapStore.Pack）和 mask。
    /// - 由 MapServerCore.Pump 线程执行，保证读取/清空 dirty 的原子性。
    /// </summary>
    public readonly struct FlushDirtyChunksWithMaskInstruction : MapServerCore.IInstruction<(long key, L2dMapDirtyMask mask)[]>
    {
        public (long key, L2dMapDirtyMask mask)[] Execute(MapServerCore server)
            => server.Services.L2dMap.FlushDirtyChunksWithMask();
    }
}
