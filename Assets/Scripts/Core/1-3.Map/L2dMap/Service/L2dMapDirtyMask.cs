using System;

namespace L2dMap
{
    /// <summary>
    /// L2dMapDirtyMask：用于描述一个 chunk 的哪一类数据发生了变化。
    /// 
    /// 设计原因：
    /// - 现在我们开始引入 tile 级三层要素（TerrainHeightLayers / Weather / Objects）。
    /// - 若仍沿用“只要 chunk 变化就整块重刷”，会导致：
    ///   - 仅对象变化却重绘地形贴图
    ///   - 仅天气变化却重建对象
    /// - 因此把 dirty 粒度从 chunk 升级为“chunk + layer mask”。
    /// 
    /// 线程约束：
    /// - 仍然只允许在 MapServerCore.Pump 执行的指令中写入/标记。
    /// </summary>
    [Flags]
    public enum L2dMapDirtyMask : byte
    {
        None = 0,
        Terrain = 1 << 0,
        Height = 1 << 1,
        Weather = 1 << 2,
        Objects = 1 << 3,

        All = Terrain | Height | Weather | Objects,
    }
}
