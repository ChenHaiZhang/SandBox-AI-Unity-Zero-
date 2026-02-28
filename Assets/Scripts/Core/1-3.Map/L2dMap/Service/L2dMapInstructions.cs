﻿/// <summary>
/// L2dMapInstructions：
/// 
/// L2dMap 的指令集合（通过 MapServerCore 指令流访问）。
/// 
/// 设计约束：
/// - 指令只做“参数封装 + 调用服务方法”，不要把复杂业务塞进指令里。
/// - 真正的状态读写发生在 MapServerCore.Pump 的单线程执行阶段。
/// </summary>
public static class L2dMapInstructions
{
    /// <summary>
    /// 写入/替换地图 definition。
    /// </summary>
    public readonly struct UpsertDefinition : MapServerCore.IInstruction
    {
        private readonly L2dMap.L2dMapDefinition _definition;

        public UpsertDefinition(L2dMap.L2dMapDefinition definition) => _definition = definition;

        public void Execute(MapServerCore server) => server.Services.L2dMap.UpsertDefinition(_definition);
    }

    /// <summary>
    /// 查询：经纬度 -> tile.
    /// </summary>
    public readonly struct GeoToTile : MapServerCore.IInstruction<L2dMap.TileCoord>
    {
        private readonly double _lat;
        private readonly double _lon;

        public GeoToTile(double lat, double lon)
        {
            _lat = lat;
            _lon = lon;
        }

        public L2dMap.TileCoord Execute(MapServerCore server) => server.Services.L2dMap.GeoToTile(_lat, _lon);
    }

    /// <summary>
    /// 导出 JsonFull。
    /// </summary>
    public readonly struct ExportJson : MapServerCore.IInstruction<string>
    {
        public string Execute(MapServerCore server) => server.Services.L2dMap.ExportJson();
    }

    /// <summary>
    /// 导入 JsonFull。
    /// </summary>
    public readonly struct ImportJson : MapServerCore.IInstruction
    {
        private readonly string _json;

        public ImportJson(string json) => _json = json;

        public void Execute(MapServerCore server) => server.Services.L2dMap.ImportJson(_json);
    }

    /// <summary>
    /// 查询：拷贝指定 chunk 的 terrain 数据（只读快照）。
    /// 
    /// 用途：表现层（Unity 渲染侧）在任意线程提交请求，
    /// 由 MapServerCore.Pump 在主线程/服务线程里读取 Store，然后把 byte[] 作为结果返回。
    /// </summary>
    public readonly struct GetChunkTerrainCopy : MapServerCore.IInstruction<byte[]>
    {
        private readonly int _chunkX;
        private readonly int _chunkY;

        public GetChunkTerrainCopy(int chunkX, int chunkY)
        {
            _chunkX = chunkX;
            _chunkY = chunkY;
        }

        public byte[] Execute(MapServerCore server) => server.Services.L2dMap.CopyChunkTerrain(_chunkX, _chunkY);
    }

    /// <summary>
    /// 查询：拷贝指定 chunk 在指定 heightIndex 下的地形切片（只读快照）。
    /// 用于“按指定高度显示 tile 可视地形”。
    /// </summary>
    public readonly struct GetChunkTerrainSliceCopy : MapServerCore.IInstruction<byte[]>
    {
        private readonly int _chunkX;
        private readonly int _chunkY;
        private readonly int _visibleHeightIndex;

        public GetChunkTerrainSliceCopy(int chunkX, int chunkY, int visibleHeightIndex)
        {
            _chunkX = chunkX;
            _chunkY = chunkY;
            _visibleHeightIndex = visibleHeightIndex;
        }

        public byte[] Execute(MapServerCore server) => server.Services.L2dMap.CopyChunkTerrainSlice(_chunkX, _chunkY, _visibleHeightIndex);
    }

    /// <summary>
    /// 查询：拷贝指定 chunk 的天气层快照。
    /// </summary>
    public readonly struct GetChunkWeatherCopy : MapServerCore.IInstruction<L2dMap.ChunkWeatherSnapshot>
    {
        private readonly int _chunkX;
        private readonly int _chunkY;

        public GetChunkWeatherCopy(int chunkX, int chunkY)
        {
            _chunkX = chunkX;
            _chunkY = chunkY;
        }

        public L2dMap.ChunkWeatherSnapshot Execute(MapServerCore server) => server.Services.L2dMap.CopyChunkWeather(_chunkX, _chunkY);
    }

    /// <summary>
    /// 查询：拷贝指定 chunk 的对象层快照。
    /// </summary>
    public readonly struct GetChunkObjectsCopy : MapServerCore.IInstruction<L2dMap.ChunkObjectsSnapshot>
    {
        private readonly int _chunkX;
        private readonly int _chunkY;

        public GetChunkObjectsCopy(int chunkX, int chunkY)
        {
            _chunkX = chunkX;
            _chunkY = chunkY;
        }

        public L2dMap.ChunkObjectsSnapshot Execute(MapServerCore server) => server.Services.L2dMap.CopyChunkObjects(_chunkX, _chunkY);
    }
}
