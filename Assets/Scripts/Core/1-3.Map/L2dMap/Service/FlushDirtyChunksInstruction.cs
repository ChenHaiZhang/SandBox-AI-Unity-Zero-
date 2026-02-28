namespace L2dMap
{
    /// <summary>
    /// 查询：获取并清空当前 dirty chunks。
    ///
    /// 说明：
    /// - 用本地指令而不是引用 L2dMapStreamingInstructions，可规避某些 Unity/IDE 索引下的符号解析不稳定。
    /// - 返回 key 为 <see cref="L2dMapStore.Pack"/> 的结果。
    /// </summary>
    public readonly struct FlushDirtyChunksInstruction : MapServerCore.IInstruction<long[]>
    {
        public long[] Execute(MapServerCore server) => server.Services.L2dMap.FlushDirtyChunks();
    }
}

