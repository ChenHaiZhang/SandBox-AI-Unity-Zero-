using System;

namespace L2dMap
{
    /// <summary>
    /// L2dMapChunk：地图的最小 IO/缓存单元。
    /// 
    /// 旧版（仍保留，保证现有 Demo 可跑）：
    /// - TerrainType byte[]（长度=chunkSize*chunkSize）
    /// 
    /// 扩展（Step 1：Domain 落地，不改渲染/存档）：
    /// - TerrainHeightLayers：支持同一 (x,y) 多高度层（heightIndex）
    /// - Weather：tile 级天气（temperature/type/wind）
    /// - Objects：tile 级对象列表（稀疏）
    /// </summary>
    public sealed class L2dMapChunk
    {
        public int ChunkX { get; }
        public int ChunkY { get; }
        public int ChunkSize { get; }

        /// <summary>
        /// 旧版地形：一维数组，索引：y*chunkSize + x。
        /// 
        /// 注意：此字段必须保留，否则现有渲染管线（GetChunkTerrainCopy + LUT）会断。
        /// 后续会逐步迁移到“指定高度切片”的 Copy API。
        /// </summary>
        public byte[] TerrainType { get; }

        /// <summary>
        /// 新版地形：高度层集合（稀疏层列表 + 每层定长数组）。
        /// </summary>
        public TerrainHeightLayers TerrainHeightLayers { get; }

        /// <summary>
        /// tile 级天气层。
        /// </summary>
        public WeatherTileLayer Weather { get; }

        /// <summary>
        /// tile 级对象层。
        /// </summary>
        public ObjectsTileLayer Objects { get; }

        public L2dMapChunk(int chunkX, int chunkY, int chunkSize)
        {
            if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));

            ChunkX = chunkX;
            ChunkY = chunkY;
            ChunkSize = chunkSize;

            var tileCount = chunkSize * chunkSize;

            // 旧版
            TerrainType = new byte[tileCount];

            // 新版三层容器（此步仅落结构，默认都是 0/空）
            TerrainHeightLayers = new TerrainHeightLayers(tileCount);
            Weather = new WeatherTileLayer(tileCount);
            Objects = new ObjectsTileLayer();
        }

        public int ToIndex(int localX, int localY)
        {
            if ((uint)localX >= (uint)ChunkSize) throw new ArgumentOutOfRangeException(nameof(localX));
            if ((uint)localY >= (uint)ChunkSize) throw new ArgumentOutOfRangeException(nameof(localY));
            return localY * ChunkSize + localX;
        }

        public byte GetTerrain(int localX, int localY) => TerrainType[ToIndex(localX, localY)];
        public void SetTerrain(int localX, int localY, byte terrain) => TerrainType[ToIndex(localX, localY)] = terrain;
    }
}

