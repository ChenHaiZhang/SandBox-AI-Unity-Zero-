using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// L2dMapService：
    /// 
    /// 放在 MapServerCore.Services 中的“业务服务”。
    /// - 持有 L2dMapStore（definition + chunks）。
    /// - 只应在 MapServerCore.Pump 线程访问（指令流单线程执行）。
    /// </summary>
    public sealed class L2dMapService
    {
        public L2dMapStore Store { get; } = new L2dMapStore();

        // ---- Dirty tracking ----

        /// <summary>
        /// key = L2dMapStore.Pack(chunkX,chunkY)
        /// value = changed layers within this chunk.
        /// </summary>
        private readonly Dictionary<long, L2dMapDirtyMask> _dirty = new Dictionary<long, L2dMapDirtyMask>();

        /// <summary>
        /// 兼容旧版：把 chunk 标记为需要刷新。
        /// 默认认为是 Terrain 发生变化（与旧版“terrain-only”一致）。
        /// </summary>
        public void MarkChunkDirty(int chunkX, int chunkY) => MarkChunkDirty(chunkX, chunkY, L2dMapDirtyMask.Terrain);

        /// <summary>
        /// 新版：标记某个 chunk 的某些 layer 为 dirty。
        /// 
        /// 线程约束：只能在 Pump 线程调用（即在指令 Execute 内）。
        /// </summary>
        public void MarkChunkDirty(int chunkX, int chunkY, L2dMapDirtyMask mask)
        {
            var key = L2dMapStore.Pack(chunkX, chunkY);
            if (_dirty.TryGetValue(key, out var existing))
                _dirty[key] = existing | mask;
            else
                _dirty[key] = mask;
        }

        /// <summary>
        /// 批量标记 dirty（兼容旧版：认为都是 Terrain 变更）。
        /// </summary>
        public void MarkChunksDirty(IEnumerable<long> keys)
        {
            if (keys == null) return;
            foreach (var k in keys)
            {
                if (_dirty.TryGetValue(k, out var existing))
                    _dirty[k] = existing | L2dMapDirtyMask.Terrain;
                else
                    _dirty[k] = L2dMapDirtyMask.Terrain;
            }
        }

        /// <summary>
        /// 兼容旧版：获取并清空 dirty chunk keys。
        /// 
        /// 说明：
        /// - 旧渲染侧只认识 chunkKey，不认识 mask。
        /// - 这里把 mask!=None 的 chunk 全部返回 key，以保证旧逻辑继续工作。
        /// </summary>
        public long[] FlushDirtyChunks()
        {
            if (_dirty.Count == 0) return Array.Empty<long>();

            var arr = new long[_dirty.Count];
            var i = 0;
            foreach (var kv in _dirty)
                arr[i++] = kv.Key;

            _dirty.Clear();
            return arr;
        }

        /// <summary>
        /// 新版：获取并清空 dirty chunk keys + 对应的 dirty mask。
        /// 
        /// 用途：
        /// - 让渲染/流式加载侧可以做到“只刷新 dirty 且可见的 layer”。
        /// </summary>
        public (long key, L2dMapDirtyMask mask)[] FlushDirtyChunksWithMask()
        {
            if (_dirty.Count == 0) return Array.Empty<(long, L2dMapDirtyMask)>();

            var arr = new (long key, L2dMapDirtyMask mask)[_dirty.Count];
            var i = 0;
            foreach (var kv in _dirty)
                arr[i++] = (kv.Key, kv.Value);

            _dirty.Clear();
            return arr;
        }

        public void UpsertDefinition(L2dMapDefinition definition)
        {
            Store.SetDefinition(definition);
            _dirty.Clear();
        }

        public TileCoord GeoToTile(double lat, double lon)
        {
            var def = Store.Definition ?? throw new InvalidOperationException("No definition");
            if (def.Projection != ProjectionType.Equirectangular)
                throw new NotSupportedException("Only Equirectangular is implemented in current phase");

            return GeoTileMapper.GeoToTile_Equirectangular(lat, lon, def.Grid.TileCountX, def.Grid.TileCountY);
        }

        public string ExportJson() => L2dMapJsonCodec.ExportJsonFull(Store);
        public void ImportJson(string json)
        {
            var store = L2dMapJsonCodec.ImportJsonFull(json);
            Store.SetDefinition(store.Definition);
            _dirty.Clear();

            foreach (var kv in store.Chunks)
            {
                L2dMapStore.Unpack(kv.Key, out var cx, out var cy);
                var src = kv.Value;
                var dst = Store.GetOrCreateChunk(cx, cy);

                // legacy terrain
                Buffer.BlockCopy(src.TerrainType, 0, dst.TerrainType, 0, dst.TerrainType.Length);

                // height layers
                dst.TerrainHeightLayers.Clear();
                var srcLayers = src.TerrainHeightLayers?.Layers;
                if (srcLayers != null)
                {
                    for (var i = 0; i < srcLayers.Count; i++)
                    {
                        var sl = srcLayers[i];
                        var dl = dst.TerrainHeightLayers.GetOrCreate(sl.HeightIndex);
                        Buffer.BlockCopy(sl.TerrainType, 0, dl.TerrainType, 0, dl.TerrainType.Length);
                    }
                }

                // weather
                if (src.Weather != null && dst.Weather != null)
                {
                    Buffer.BlockCopy(src.Weather.TemperatureC_x10, 0, dst.Weather.TemperatureC_x10, 0, dst.Weather.TileCount * sizeof(short));
                    Buffer.BlockCopy(src.Weather.WeatherType, 0, dst.Weather.WeatherType, 0, dst.Weather.TileCount);
                    Buffer.BlockCopy(src.Weather.WindDir256, 0, dst.Weather.WindDir256, 0, dst.Weather.TileCount);
                }

                // objects
                dst.Objects.Clear();
                if (src.Objects?.Objects != null && src.Objects.Objects.Count > 0)
                {
                    dst.Objects.Objects.AddRange(src.Objects.Objects);
                }

                // 导入会改变数据 => 标记 dirty
                _dirty[kv.Key] = L2dMapDirtyMask.Terrain | L2dMapDirtyMask.Height | L2dMapDirtyMask.Weather | L2dMapDirtyMask.Objects;
            }
        }

        /// <summary>
        /// 为表现层提供的“只读快照”API：拷贝指定 chunk 的 TerrainType 数组。
        /// 
        /// 设计原因：
        /// - 若直接把 <see cref="L2dMapChunk.TerrainType"/> 暴露给 Unity 渲染侧，外部代码可能在任意时刻修改数组，
        ///   从而破坏 Store 的一致性（以及未来的脏标记/落盘一致性）。
        /// - 返回拷贝能把数据读与写隔离开，Presentation 侧可以安全地在同一帧内用于生成 Texture2D/网格。
        /// 
        /// 性能说明：
        /// - 这是一个与 chunk 大小成正比的内存拷贝（chunkSize=32 时为 1024 bytes），非常轻量。
        /// - 若未来 chunk 更大或数据更复杂，可改为：共享只读视图 + 版本号/脏标记，或改用 NativeArray/Unsafe。
        /// </summary>
        public byte[] CopyChunkTerrain(int chunkX, int chunkY)
        {
            var def = Store.Definition ?? throw new InvalidOperationException("No definition");
            var chunk = Store.GetOrCreateChunk(chunkX, chunkY);

            var copy = new byte[def.Grid.ChunkSize * def.Grid.ChunkSize];
            Buffer.BlockCopy(chunk.TerrainType, 0, copy, 0, copy.Length);
            return copy;
        }

        /// <summary>
        /// Copy API（新版）：返回指定 heightIndex 的“地形切片”，用于按高度显示。
        /// 
        /// 规则：
        /// - 若该高度层不存在：返回全 Air（全 0）。
        /// - 若高度层存在：返回该层 terrainType 数组的拷贝。
        /// 
        /// 注意：
        /// - 这是 Step 3 的读接口，写入/生成该层数据会在后续步骤引入。
        /// </summary>
        public byte[] CopyChunkTerrainSlice(int chunkX, int chunkY, int visibleHeightIndex)
        {
            var def = Store.Definition ?? throw new InvalidOperationException("No definition");
            var chunk = Store.GetOrCreateChunk(chunkX, chunkY);

            var tileCount = def.Grid.ChunkSize * def.Grid.ChunkSize;

            // 优先从新结构 TerrainHeightLayers 读取。
            if (chunk.TerrainHeightLayers != null && chunk.TerrainHeightLayers.TryGet(visibleHeightIndex, out var layer) && layer?.TerrainType != null)
            {
                var copy = new byte[tileCount];
                Buffer.BlockCopy(layer.TerrainType, 0, copy, 0, copy.Length);
                return copy;
            }

            // 层不存在 -> Air（0）
            return new byte[tileCount];
        }

        /// <summary>
        /// Copy API（新版）：拷贝 tile 级天气层数据。
        /// </summary>
        public ChunkWeatherSnapshot CopyChunkWeather(int chunkX, int chunkY)
        {
            var def = Store.Definition ?? throw new InvalidOperationException("No definition");
            var chunk = Store.GetOrCreateChunk(chunkX, chunkY);

            var tileCount = def.Grid.ChunkSize * def.Grid.ChunkSize;

            if (chunk.Weather == null)
                return new ChunkWeatherSnapshot(new short[tileCount], new byte[tileCount], new byte[tileCount]);

            var t = new short[tileCount];
            var wt = new byte[tileCount];
            var wd = new byte[tileCount];

            Buffer.BlockCopy(chunk.Weather.TemperatureC_x10, 0, t, 0, tileCount * sizeof(short));
            Buffer.BlockCopy(chunk.Weather.WeatherType, 0, wt, 0, tileCount);
            Buffer.BlockCopy(chunk.Weather.WindDir256, 0, wd, 0, tileCount);

            return new ChunkWeatherSnapshot(t, wt, wd);
        }

        /// <summary>
        /// Copy API（新版）：拷贝 tile 级对象层列表。
        /// </summary>
        public ChunkObjectsSnapshot CopyChunkObjects(int chunkX, int chunkY)
        {
            var _ = Store.Definition ?? throw new InvalidOperationException("No definition");
            var chunk = Store.GetOrCreateChunk(chunkX, chunkY);

            if (chunk.Objects == null || chunk.Objects.Objects == null || chunk.Objects.Objects.Count == 0)
                return new ChunkObjectsSnapshot(Array.Empty<MapObjectTile>());

            var arr = chunk.Objects.Objects.ToArray();
            return new ChunkObjectsSnapshot(arr);
        }

        /// <summary>
        /// 把 tile 坐标转换为 chunk 坐标。
        /// </summary>
        public void TileToChunk(int tileX, int tileY, out int chunkX, out int chunkY)
        {
            var def = Store.Definition ?? throw new InvalidOperationException("No definition");
            var cs = def.Grid.ChunkSize;
            chunkX = tileX / cs;
            chunkY = tileY / cs;
        }
    }
}
