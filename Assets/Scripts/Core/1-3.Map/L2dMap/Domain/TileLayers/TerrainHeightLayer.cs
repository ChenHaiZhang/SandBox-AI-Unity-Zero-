using System;

namespace L2dMap
{
    /// <summary>
    /// TerrainHeightLayer：chunk 内一个“固定高度层”的地形数据。
    /// 
    /// 数据语义：
    /// - heightIndex：高度层索引（与 tile 的 x/y 尺寸同单位，1 步 = 1 tile 高度）。
    /// - terrainType：在该高度层上，每个 tile 的 TerrainBlockType。
    /// 
    /// 设计原因：
    /// - 用“稀疏层列表 + 每层定长数组”表达 2.5D 地形：
    ///   只为出现的高度层分配数组，且数组连续，适合 Copy / 序列化 / SIMD。
    /// </summary>
    public sealed class TerrainHeightLayer
    {
        public int HeightIndex { get; }
        public byte[] TerrainType { get; }

        public TerrainHeightLayer(int heightIndex, int tileCount)
        {
            if (tileCount <= 0) throw new ArgumentOutOfRangeException(nameof(tileCount));
            HeightIndex = heightIndex;
            TerrainType = new byte[tileCount];
        }
    }
}
