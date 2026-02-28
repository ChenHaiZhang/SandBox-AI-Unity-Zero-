namespace L2dMap
{
    /// <summary>
    /// TerrainBlockType：方块/体素式地形的类型编号。
    /// 
    /// 设计原因：
    /// - 你的需求是“同一 (x,y) 在不同 heightIndex 上可存在不同类型地形”。
    /// - 这里用 byte 编码，便于存储与序列化；渲染侧可用 LUT 映射到颜色/材质。
    /// - 约定 0 为 Air（空气），表示“这一层没有实体”。
    /// </summary>
    public enum TerrainBlockType : byte
    {
        Air = 0,
        Dirt = 1,
        Rock = 2,
        Swamp = 3,
        Sand = 4,
        Water = 5,
    }
}
