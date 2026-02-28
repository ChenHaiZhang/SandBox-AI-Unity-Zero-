namespace L2dMap
{
    /// <summary>
    /// TileSchema：描述 tile 的数据布局。
    /// 
    /// 当前阶段采用“基础层(BaseLayer)”声明文件中最核心的 tile 数据布局。
    /// 后续若扩展更多 tile 级要素（道路/湿度/覆盖物），建议以 Layer + Tag(TLV) 的方式在 BinChunked 中追加，
    /// 并同时保留 BaseLayer 用于最关键的必选数据。
    /// </summary>
    public sealed class TileSchema
    {
        public enum BaseLayerType : byte
        {
            /// <summary>
            /// 最小版本：只有 TerrainType(byte)。
            /// </summary>
            TerrainTypeByte = 0,

            /// <summary>
            /// 扩展：TerrainType(byte) + HeightQ(ushort)。
            /// </summary>
            TerrainTypeByte_HeightQ16 = 1,
        }

        public BaseLayerType BaseLayer { get; }

        private TileSchema(BaseLayerType baseLayer)
        {
            BaseLayer = baseLayer;
        }

        public static TileSchema MinimalTerrainByte() => new TileSchema(BaseLayerType.TerrainTypeByte);

        public static TileSchema TerrainByteHeightQ16() => new TileSchema(BaseLayerType.TerrainTypeByte_HeightQ16);
    }
}
