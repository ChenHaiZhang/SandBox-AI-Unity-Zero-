using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// L2dMapJsonCodec（JsonFull）：
    /// 
    /// 为了避免引入额外依赖，并兼容 Unity 运行时，这里使用一个“极简 JSON”策略：
    /// - 只支持最小 schema（terrainType）
    /// - 使用 JsonUtility 的包装类型（可序列化 class + 字段）
    /// 
    /// 限制：
    /// - JsonUtility 不支持 Dictionary，所以 chunks 用数组。
    /// - terrainType 用 base64 表示，减少 JSON 体积。
    /// 
    /// 如果后续需要更强 JSON（字典/多态/版本迁移）：建议切换到 System.Text.Json 或 Newtonsoft.Json。
    /// </summary>
    public static class L2dMapJsonCodec
    {
        [Serializable]
        private sealed class JsonRoot
        {
            public int fileFormatVersion = 1;
            public JsonDefinition definition;
            public JsonChunk[] chunks;
        }

        [Serializable]
        private sealed class JsonDefinition
        {
            public string mapId;
            public string name;
            public int contentVersion;
            public double planetRadiusMeters;

            public int zoom;
            public double targetMetersPerTileAtEquator;
            public bool enforcePow2;
            public int tileCountX;
            public int tileCountY;
            public int chunkSize;

            public ProjectionType projection;

            // 用于文件兼容/升级：让读取端明确知道 base layer 的数据类型。
            public TileSchema.BaseLayerType baseLayerType;
        }

        [Serializable]
        private sealed class JsonChunk
        {
            public int chunkX;
            public int chunkY;

            // legacy
            public string terrainBase64;

            // --- v1+ optional extended layers ---

            /// <summary>
            /// Terrain height layers: 稀疏层集合。
            /// 说明：为了不引入 Dictionary（JsonUtility 不支持），这里用数组表达。
            /// </summary>
            public JsonTerrainHeightLayer[] heightLayers;

            /// <summary>
            /// Weather layer: 固定长度数组（tileCount = chunkSize*chunkSize）。
            /// </summary>
            public JsonWeather weather;

            /// <summary>
            /// Objects layer: 稀疏对象列表。
            /// </summary>
            public JsonMapObjectTile[] objects;
        }

        [Serializable]
        private sealed class JsonTerrainHeightLayer
        {
            public int heightIndex;
            public string terrainBase64;
        }

        [Serializable]
        private sealed class JsonWeather
        {
            /// <summary>TemperatureC_x10: short[] 以 base64(int16 little-endian) 存储，减少体积。</summary>
            public string temperatureCx10Base64;
            public string weatherTypeBase64;
            public string windDir256Base64;
        }

        [Serializable]
        private sealed class JsonMapObjectTile
        {
            public long objectId;
            public int typeId;
            public int tileX;
            public int tileY;
            public int heightIndex;
            public ushort offsetX;
            public ushort offsetY;
        }

        public static string ExportJsonFull(L2dMapStore store)
        {
            if (store == null) throw new ArgumentNullException(nameof(store));
            var def = store.Definition ?? throw new InvalidOperationException("store has no definition");

            var root = new JsonRoot
            {
                definition = new JsonDefinition
                {
                    mapId = def.MapId,
                    name = def.Name,
                    contentVersion = def.ContentVersion,
                    planetRadiusMeters = def.PlanetRadiusMeters,

                    zoom = def.Grid.Zoom,
                    targetMetersPerTileAtEquator = def.Grid.TargetMetersPerTileAtEquator,
                    enforcePow2 = def.Grid.EnforcePow2,
                    tileCountX = def.Grid.TileCountX,
                    tileCountY = def.Grid.TileCountY,
                    chunkSize = def.Grid.ChunkSize,

                    projection = def.Projection,
                    baseLayerType = def.TileSchema.BaseLayer,
                },
            };

            var chunks = new List<JsonChunk>(store.Chunks.Count);
            foreach (var kv in store.Chunks)
            {
                L2dMapStore.Unpack(kv.Key, out var cx, out var cy);
                var chunk = kv.Value;

                var jc = new JsonChunk
                {
                    chunkX = cx,
                    chunkY = cy,
                    terrainBase64 = Convert.ToBase64String(chunk.TerrainType)
                };

                // Height layers
                var layers = chunk.TerrainHeightLayers?.Layers;
                if (layers != null && layers.Count > 0)
                {
                    var jsonLayers = new List<JsonTerrainHeightLayer>(layers.Count);
                    for (var i = 0; i < layers.Count; i++)
                    {
                        // 仍然保留“全 0 层也会被导出”的行为：JSON 是全量格式，便于调试与还原。
                        jsonLayers.Add(new JsonTerrainHeightLayer
                        {
                            heightIndex = layers[i].HeightIndex,
                            terrainBase64 = Convert.ToBase64String(layers[i].TerrainType)
                        });
                    }
                    jc.heightLayers = jsonLayers.ToArray();
                }

                // Weather
                if (chunk.Weather != null)
                {
                    jc.weather = new JsonWeather
                    {
                        temperatureCx10Base64 = Convert.ToBase64String(ToBytesInt16(chunk.Weather.TemperatureC_x10)),
                        weatherTypeBase64 = Convert.ToBase64String(chunk.Weather.WeatherType),
                        windDir256Base64 = Convert.ToBase64String(chunk.Weather.WindDir256),
                    };
                }

                // Objects
                var objs = chunk.Objects?.Objects;
                if (objs != null && objs.Count > 0)
                {
                    var jsonObjs = new JsonMapObjectTile[objs.Count];
                    for (var i = 0; i < objs.Count; i++)
                    {
                        var o = objs[i];
                        jsonObjs[i] = new JsonMapObjectTile
                        {
                            objectId = o.ObjectId,
                            typeId = o.TypeId,
                            tileX = o.TileX,
                            tileY = o.TileY,
                            heightIndex = o.HeightIndex,
                            offsetX = o.OffsetX,
                            offsetY = o.OffsetY,
                        };
                    }
                    jc.objects = jsonObjs;
                }

                chunks.Add(jc);
            }

            root.chunks = chunks.ToArray();

            return UnityEngine.JsonUtility.ToJson(root, prettyPrint: true);
        }

        public static L2dMapStore ImportJsonFull(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("json is null/empty", nameof(json));

            var root = UnityEngine.JsonUtility.FromJson<JsonRoot>(json);
            if (root == null) throw new InvalidOperationException("Invalid json");
            if (root.definition == null) throw new InvalidOperationException("Missing definition");

            var d = root.definition;

            // 当前阶段只落地了最小 schema：TerrainTypeByte。
            // 如果未来扩展 schema，在这里做版本迁移或分支处理。
            if (d.baseLayerType != TileSchema.BaseLayerType.TerrainTypeByte)
                throw new NotSupportedException($"Unsupported baseLayerType: {d.baseLayerType}");

            var grid = FixedMetersGridSpec.Create(
                radiusMeters: d.planetRadiusMeters,
                zoom: d.zoom,
                targetMetersPerTileAtEquator: d.targetMetersPerTileAtEquator,
                enforcePow2: d.enforcePow2,
                chunkSize: d.chunkSize);

            // 强制使用文件里的 tileCount（可复现）
            // 注意：这里简单做一致性校验；如果不一致，说明导出端与导入端 grid 推导策略不同（应修正策略或写迁移）。
            if (grid.TileCountX != d.tileCountX || grid.TileCountY != d.tileCountY)
                throw new InvalidOperationException($"Grid mismatch. Calculated=({grid.TileCountX},{grid.TileCountY}) File=({d.tileCountX},{d.tileCountY})");

            var def = new L2dMapDefinition(
                mapId: d.mapId,
                name: d.name,
                contentVersion: d.contentVersion,
                planetRadiusMeters: d.planetRadiusMeters,
                grid: grid,
                projection: d.projection,
                tileSchema: TileSchema.MinimalTerrainByte());

            var store = new L2dMapStore();
            store.SetDefinition(def);

            if (root.chunks != null)
            {
                var expectedTileCount = grid.ChunkSize * grid.ChunkSize;

                foreach (var jc in root.chunks)
                {
                    var chunk = store.GetOrCreateChunk(jc.chunkX, jc.chunkY);

                    // legacy terrain
                    var bytes = Convert.FromBase64String(jc.terrainBase64 ?? "");
                    if (bytes.Length != chunk.TerrainType.Length)
                        throw new InvalidOperationException("Chunk terrain length mismatch");
                    Buffer.BlockCopy(bytes, 0, chunk.TerrainType, 0, bytes.Length);

                    // height layers (optional)
                    chunk.TerrainHeightLayers.Clear();
                    if (jc.heightLayers != null)
                    {
                        foreach (var hl in jc.heightLayers)
                        {
                            var lb = Convert.FromBase64String(hl.terrainBase64 ?? "");
                            if (lb.Length != expectedTileCount)
                                throw new InvalidOperationException("Chunk height layer length mismatch");

                            var layer = chunk.TerrainHeightLayers.GetOrCreate(hl.heightIndex);
                            Buffer.BlockCopy(lb, 0, layer.TerrainType, 0, lb.Length);
                        }
                    }

                    // weather (optional)
                    // 兼容：旧 JSON 没有 weather，保持默认 0。
                    if (jc.weather != null)
                    {
                        var tb = Convert.FromBase64String(jc.weather.temperatureCx10Base64 ?? "");
                        var wt = Convert.FromBase64String(jc.weather.weatherTypeBase64 ?? "");
                        var wd = Convert.FromBase64String(jc.weather.windDir256Base64 ?? "");

                        // temperature bytes -> short[]
                        var temps = FromBytesInt16(tb);
                        if (temps.Length != expectedTileCount)
                            throw new InvalidOperationException("Chunk weather temperature length mismatch");
                        if (wt.Length != expectedTileCount)
                            throw new InvalidOperationException("Chunk weatherType length mismatch");
                        if (wd.Length != expectedTileCount)
                            throw new InvalidOperationException("Chunk windDir length mismatch");

                        Array.Copy(temps, chunk.Weather.TemperatureC_x10, expectedTileCount);
                        Buffer.BlockCopy(wt, 0, chunk.Weather.WeatherType, 0, expectedTileCount);
                        Buffer.BlockCopy(wd, 0, chunk.Weather.WindDir256, 0, expectedTileCount);
                    }

                    // objects (optional)
                    chunk.Objects.Clear();
                    if (jc.objects != null)
                    {
                        for (var i = 0; i < jc.objects.Length; i++)
                        {
                            var jo = jc.objects[i];
                            chunk.Objects.Objects.Add(new MapObjectTile
                            {
                                ObjectId = jo.objectId,
                                TypeId = jo.typeId,
                                TileX = jo.tileX,
                                TileY = jo.tileY,
                                HeightIndex = jo.heightIndex,
                                OffsetX = jo.offsetX,
                                OffsetY = jo.offsetY,
                            });
                        }
                    }
                }
            }

            return store;
        }

        private static byte[] ToBytesInt16(short[] values)
        {
            if (values == null || values.Length == 0) return Array.Empty<byte>();
            var bytes = new byte[values.Length * sizeof(short)];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static short[] FromBytesInt16(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return Array.Empty<short>();
            if ((bytes.Length % sizeof(short)) != 0)
                throw new InvalidOperationException("Invalid int16 base64 payload length");
            var values = new short[bytes.Length / sizeof(short)];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }
    }
}
