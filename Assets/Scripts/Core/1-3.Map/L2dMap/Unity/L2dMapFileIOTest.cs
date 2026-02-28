using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// L2dMapFileIOTest：
/// 
/// 目标：验证“生成全图数据 → Json 序列化保存 → 读取反序列化 → 一致性校验”
///                   “生成全图数据 → BinChunked 序列化保存 → 读取反序列化 → 一致性校验”
/// 
/// 说明：
/// - 这是一个 Runtime 的冒烟测试脚本（MonoBehaviour），不依赖 NUnit。
/// - 所有对 L2dMapStore 的写入都通过 MapServer 指令在 Pump 线程执行，符合当前无锁线程模型。
/// - 保存路径使用 Application.persistentDataPath，便于在编辑器与真机都可写。
/// 
/// 使用方式：
/// 1) 场景中新建空物体挂载该脚本
/// 2) Play
/// 3) Console 中查看 PASS/FAIL、输出文件路径
/// </summary>
public sealed class L2dMapFileIOTest : MonoBehaviour
{
    [Header("Planet")]
    [SerializeField] private double radiusMeters = 6_371_000;

    [Header("Grid")]
    [SerializeField] private int zoom = 8;
    [SerializeField] private double baseMeters = 10_000;
    [SerializeField] private bool enforcePow2 = true;

    [Header("Generation")]
    [Tooltip("是否生成全图（覆盖所有 chunk）。注意：tileCountX 越大，这一步越耗时。")]
    [SerializeField] private bool generateFullMap = true;

    [Tooltip("每帧最多生成多少个 chunk（生成全图时用于避免卡顿）。")]
    [SerializeField] private int generateBudgetChunksPerFrame = 8;

    [Header("Output")]
    [SerializeField] private string jsonFileName = "demo_full.L2dMap.json";

    [SerializeField] private string binFileName = "demo_full.L2dMap";

    [Tooltip("额外写出一个自定义后缀的二进制文件（.L2dMap），便于和设计文档一致。")]
    [SerializeField] private bool alsoWriteCustomSuffix = true;

    [SerializeField] private string customSuffixFileName = "demo_full.L2dMap";

    [Header("GeoGen Stage A (Optional)")]
    [Tooltip("为 true 时：使用 GeoGen Stage A 生成全图（写入 TerrainHeightLayers），而不是使用原来的 demo terrain 生成逻辑。")]
    [SerializeField] private bool useGeoGenStageA;

    [SerializeField] private int geoGenSeed = 12345;

    [SerializeField] private L2dMap.GeoGen.GeoGenConfig geoGenConfig = new L2dMap.GeoGen.GeoGenConfig();

    private async void Start()
    {
        try
        {
            await RunAsync();
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private async Task RunAsync()
    {
        var swTotal = System.Diagnostics.Stopwatch.StartNew();

        // 1) Init definition
        var targetMeters = L2dMap.FixedMetersGridSpec.TargetMetersFromZoom(baseMeters, zoom);
        var grid = L2dMap.FixedMetersGridSpec.Create(radiusMeters, zoom, targetMeters, enforcePow2);

        Debug.Log($"[L2dMapFileIOTest] Grid: zoom={grid.Zoom} tileCountX={grid.TileCountX} tileCountY={grid.TileCountY} chunkSize={grid.ChunkSize}");

        var def = new L2dMap.L2dMapDefinition(
            mapId: "demo_full",
            name: "demo_full",
            contentVersion: 1,
            planetRadiusMeters: radiusMeters,
            grid: grid,
            projection: L2dMap.ProjectionType.Equirectangular,
            tileSchema: L2dMap.TileSchema.MinimalTerrainByte());

        MapServer.Instance.Submit(new L2dMapInstructions.UpsertDefinition(def));

        // 等待 definition 可用（写后读屏障）
        var swWait = System.Diagnostics.Stopwatch.StartNew();
        var readyOk = false;
        for (var i = 0; i < 120; i++)
        {
            var ready = await MapServer.Instance.Submit(new WaitForDefinitionReady());
            if (ready)
            {
                readyOk = true;
                break;
            }
            await Task.Yield();
        }
        swWait.Stop();
        if (!readyOk)
            throw new InvalidOperationException("[L2dMapFileIOTest] Definition not ready after waiting.");

        // 2) Generate contents
        if (generateFullMap)
        {
            if (useGeoGenStageA)
            {
                var swGen = System.Diagnostics.Stopwatch.StartNew();

                // Stage A：服务侧全图生成（写 Height layer -> dirty）
                MapServer.Instance.Submit(new L2dMap.GeoGen.GeoGenerationStageAInstruction(geoGenSeed, geoGenConfig));

                // 等待至少一帧，让 MapServerHost 有机会 Pump 执行指令。
                // 说明：
                // - 这里采用 Yield 的方式保持“运行时冒烟测试”的稳定性。
                // - 若你希望更严格，可以在 StageA 指令升级为 IInstruction<TResult> 返回统计，然后 await Submit<TResult>。
                await Task.Yield();

                swGen.Stop();
                Debug.Log($"[L2dMapFileIOTest] GeoGen Stage A generation issued. seed={geoGenSeed}, time={swGen.ElapsedMilliseconds} ms");
            }
            else
            {
                var swGen = System.Diagnostics.Stopwatch.StartNew();
                await GenerateAllChunksBudgetedAsync(grid);
                swGen.Stop();
                Debug.Log($"[L2dMapFileIOTest] Full map generation time: {swGen.ElapsedMilliseconds} ms");
            }
        }

        // 3) Export JSON to disk
        var swJson = System.Diagnostics.Stopwatch.StartNew();
        var json = await MapServer.Instance.Submit(new L2dMapInstructions.ExportJson());
        var jsonPath = Path.Combine(Application.persistentDataPath, jsonFileName);
        File.WriteAllText(jsonPath, json, Encoding.UTF8);
        swJson.Stop();

        // 4) Read JSON back and compute hash
        var swJsonRead = System.Diagnostics.Stopwatch.StartNew();
        var json2 = File.ReadAllText(jsonPath, Encoding.UTF8);
        var jsonHash = await MapServer.Instance.Submit(new ComputeStoreHashFromJson(json2));
        swJsonRead.Stop();

        // 5) Export BIN to disk (BinChunked)
        var swBin = System.Diagnostics.Stopwatch.StartNew();
        var binPath = Path.Combine(Application.persistentDataPath, binFileName);
        MapServer.Instance.Submit(new WriteBinChunkedToFile(binPath));

        string customPath = null;
        if (alsoWriteCustomSuffix)
        {
            customPath = Path.Combine(Application.persistentDataPath, customSuffixFileName);
            if (!string.Equals(customPath, binPath, StringComparison.OrdinalIgnoreCase))
                MapServer.Instance.Submit(new WriteBinChunkedToFile(customPath));
        }

        swBin.Stop();

        // 6) Read BIN back and compute hash
        var swBinRead = System.Diagnostics.Stopwatch.StartNew();
        var binHash = await MapServer.Instance.Submit(new ComputeStoreHashFromBinFile(binPath));
        swBinRead.Stop();

        // 7) Compute current in-memory hash and compare
        var memHash = await MapServer.Instance.Submit(new ComputeCurrentStoreHash());

        var jsonSize = new FileInfo(jsonPath).Length;
        var binSize = new FileInfo(binPath).Length;

        Debug.Log($"[L2dMapFileIOTest] Output: json={jsonPath} ({jsonSize} bytes) exportTime={swJson.ElapsedMilliseconds} ms readTime={swJsonRead.ElapsedMilliseconds} ms");
        Debug.Log($"[L2dMapFileIOTest] Output: bin ={binPath} ({binSize} bytes) exportTime={swBin.ElapsedMilliseconds} ms readTime={swBinRead.ElapsedMilliseconds} ms");
        if (customPath != null)
            Debug.Log($"[L2dMapFileIOTest] Output: bin(custom)={customPath}");

        Debug.Log($"[L2dMapFileIOTest] Hash: mem ={memHash}");
        Debug.Log($"[L2dMapFileIOTest] Hash: json={jsonHash}");
        Debug.Log($"[L2dMapFileIOTest] Hash: bin ={binHash}");

        if (memHash != jsonHash)
            throw new InvalidOperationException("[L2dMapFileIOTest] JSON roundtrip hash mismatch.");

        if (memHash != binHash)
            throw new InvalidOperationException("[L2dMapFileIOTest] BIN roundtrip hash mismatch.");

        swTotal.Stop();
        Debug.Log($"[L2dMapFileIOTest] PASS: JSON/BIN roundtrip verified. Total={swTotal.ElapsedMilliseconds} ms (waitDef={swWait.ElapsedMilliseconds} ms)");
    }

    private async Task GenerateAllChunksBudgetedAsync(L2dMap.FixedMetersGridSpec grid)
    {
        var cs = grid.ChunkSize;

        // 全图覆盖：tileCount 不是 chunkSize 的整数倍时，边缘也需要一个 chunk。
        var chunkCountX = (grid.TileCountX + cs - 1) / cs;
        var chunkCountY = (grid.TileCountY + cs - 1) / cs;

        Debug.Log($"[L2dMapFileIOTest] Generating full map: chunkCountX={chunkCountX}, chunkCountY={chunkCountY}, total={chunkCountX * chunkCountY}");

        var budget = Mathf.Max(1, generateBudgetChunksPerFrame);
        var generated = 0;

        for (var cy = 0; cy < chunkCountY; cy++)
        for (var cx = 0; cx < chunkCountX; cx++)
        {
            MapServer.Instance.Submit(new FillChunkDeterministic(cx, cy));
            generated++;

            if (generated % budget == 0)
                await Task.Yield();
        }

        // 等待 Pump 消化队列：用可观察条件而不是固定 Yield 次数。
        for (var i = 0; i < 300; i++)
        {
            var count = await MapServer.Instance.Submit(new GetChunkCount());
            if (count >= chunkCountX * chunkCountY)
                break;
            await Task.Yield();
        }

        var finalCount = await MapServer.Instance.Submit(new GetChunkCount());
        Debug.Log($"[L2dMapFileIOTest] Generated chunks in store: {finalCount}");
    }

    /// <summary>查询：Definition 是否已可见。</summary>
    private readonly struct WaitForDefinitionReady : MapServerCore.IInstruction<bool>
    {
        public bool Execute(MapServerCore server) => server.Services.L2dMap.Store.Definition != null;
    }

    /// <summary>查询：当前 store 里 chunk 数。</summary>
    private readonly struct GetChunkCount : MapServerCore.IInstruction<int>
    {
        public int Execute(MapServerCore server) => server.Services.L2dMap.Store.Chunks.Count;
    }

    /// <summary>
    /// 生成：为指定 chunk 填充确定性的 byte 值（0..255）。
    /// 
    /// 设计原因：
    /// - 用确定性函数生成数据，便于做序列化一致性校验。
    /// - 生成成本可控且不依赖 Unity API。
    /// </summary>
    private readonly struct FillChunkDeterministic : MapServerCore.IInstruction
    {
        private readonly int _cx;
        private readonly int _cy;

        public FillChunkDeterministic(int cx, int cy)
        {
            _cx = cx;
            _cy = cy;
        }

        public void Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");
            var cs = def.Grid.ChunkSize;

            var chunk = svc.Store.GetOrCreateChunk(_cx, _cy);

            // 旧版 terrain
            for (var ly = 0; ly < cs; ly++)
            for (var lx = 0; lx < cs; lx++)
            {
                var v = HashByte(_cx, _cy, lx, ly);
                chunk.SetTerrain(lx, ly, v);
            }

            // 新版：写入一个/两个 height layer（确保二进制 TLV 会写入）
            // 约定：heightIndex=0 与旧 terrain 一致；heightIndex=1 做一个偏移变化。
            var tileCount = cs * cs;
            var layer0 = chunk.TerrainHeightLayers.GetOrCreate(0);
            var layer1 = chunk.TerrainHeightLayers.GetOrCreate(1);
            for (var i = 0; i < tileCount; i++)
            {
                var baseV = chunk.TerrainType[i];
                layer0.TerrainType[i] = baseV;
                layer1.TerrainType[i] = (byte)(baseV ^ 0x5A);
            }

            // 新版：天气（写少量非零）
            // temperature：用 chunk 坐标制造轻微变化
            var tempBase = (short)(200 + ((_cx + _cy) % 30));
            for (var i = 0; i < tileCount; i++)
                chunk.Weather.TemperatureC_x10[i] = tempBase;

            // weatherType / windDir：只在少数点设为非零，避免每个 chunk 都极大差异（但足够触发写入）
            if (tileCount > 0)
            {
                chunk.Weather.WeatherType[0] = (byte)((_cx + _cy) % 5 + 1);
                chunk.Weather.WindDir256[0] = (byte)(((_cx * 17) ^ (_cy * 31)) & 0xFF);
            }

            // 新版：对象（每个 chunk 放 1 个对象）
            chunk.Objects.Upsert(new L2dMap.MapObjectTile
            {
                ObjectId = ((long)_cx << 32) ^ (uint)_cy,
                TypeId = 1,
                TileX = _cx * cs,
                TileY = _cy * cs,
                HeightIndex = 0,
                OffsetX = 0,
                OffsetY = 0,
            });
        }

        private static byte HashByte(int cx, int cy, int lx, int ly)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)cx) * 16777619u;
                h = (h ^ (uint)cy) * 16777619u;
                h = (h ^ (uint)lx) * 16777619u;
                h = (h ^ (uint)ly) * 16777619u;
                h ^= h >> 13;
                h *= 1274126177u;
                h ^= h >> 16;
                return (byte)(h & 0xFF);
            }
        }
    }

    /// <summary>
    /// 计算：当前内存 store 的稳定 hash（Definition + 所有 chunk 内容）。
    /// </summary>
    private readonly struct ComputeCurrentStoreHash : MapServerCore.IInstruction<string>
    {
        public string Execute(MapServerCore server)
        {
            var store = server.Services.L2dMap.Store;
            return ComputeStableHash(store);
        }
    }

    /// <summary>
    /// 计算：从 JsonFull 反序列化后的 store hash。
    /// </summary>
    private readonly struct ComputeStoreHashFromJson : MapServerCore.IInstruction<string>
    {
        private readonly string _json;

        public ComputeStoreHashFromJson(string json) => _json = json;

        public string Execute(MapServerCore server)
        {
            var store = L2dMap.L2dMapJsonCodec.ImportJsonFull(_json);
            return ComputeStableHash(store);
        }
    }

    /// <summary>
    /// 写入：将当前 store 以 BinChunked 写入到文件。
    /// </summary>
    private readonly struct WriteBinChunkedToFile : MapServerCore.IInstruction
    {
        private readonly string _path;

        public WriteBinChunkedToFile(string path) => _path = path;

        public void Execute(MapServerCore server)
        {
            var store = server.Services.L2dMap.Store;
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? string.Empty);
            using var fs = File.Create(_path);
            L2dMap.L2dMapBinaryCodec.WriteBinChunked(fs, store);
        }
    }

    /// <summary>
    /// 计算：从 BinChunked 文件读取出的 store hash。
    /// </summary>
    private readonly struct ComputeStoreHashFromBinFile : MapServerCore.IInstruction<string>
    {
        private readonly string _path;

        public ComputeStoreHashFromBinFile(string path) => _path = path;

        public string Execute(MapServerCore server)
        {
            using var fs = File.OpenRead(_path);
            var store = L2dMap.L2dMapBinaryCodec.Read(fs);
            return ComputeStableHash(store);
        }
    }

    // ----------------- hash helpers -----------------

    private static string ComputeStableHash(L2dMap.L2dMapStore store)
    {
        var def = store.Definition ?? throw new InvalidOperationException("store has no definition");

        using var sha = SHA256.Create();

        void FeedText(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        void FeedBytes(byte[] bytes)
        {
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        // Definition
        FeedText(def.MapId);
        FeedText(def.Name);
        FeedText(def.ContentVersion.ToString());
        FeedText(def.PlanetRadiusMeters.ToString("R"));
        FeedText(def.Grid.Zoom.ToString());
        FeedText(def.Grid.TargetMetersPerTileAtEquator.ToString("R"));
        FeedText(def.Grid.EnforcePow2 ? "1" : "0");
        FeedText(def.Grid.TileCountX.ToString());
        FeedText(def.Grid.TileCountY.ToString());
        FeedText(def.Grid.ChunkSize.ToString());
        FeedText(((int)def.Projection).ToString());
        FeedText(((int)def.TileSchema.BaseLayer).ToString());

        // Chunks: sort by key to keep stable
        var keys = new long[store.Chunks.Count];
        var i = 0;
        foreach (var kv in store.Chunks)
            keys[i++] = kv.Key;
        Array.Sort(keys);

        foreach (var key in keys)
        {
            L2dMap.L2dMapStore.Unpack(key, out var cx, out var cy);
            FeedText(cx.ToString());
            FeedText(cy.ToString());

            var chunk = store.Chunks[key];

            // legacy terrain
            FeedBytes(chunk.TerrainType);

            // terrain height layers
            var layers = chunk.TerrainHeightLayers?.Layers;
            if (layers != null)
            {
                FeedText(layers.Count.ToString());
                for (var li = 0; li < layers.Count; li++)
                {
                    FeedText(layers[li].HeightIndex.ToString());
                    FeedBytes(layers[li].TerrainType);
                }
            }
            else
            {
                FeedText("0");
            }

            // weather
            FeedText(chunk.Weather.TileCount.ToString());
            for (var iTemp = 0; iTemp < chunk.Weather.TileCount; iTemp++)
            {
                // short -> text to keep stable across endianness/byte feed differences
                FeedText(chunk.Weather.TemperatureC_x10[iTemp].ToString());
            }
            FeedBytes(chunk.Weather.WeatherType);
            FeedBytes(chunk.Weather.WindDir256);

            // objects
            var objList = chunk.Objects?.Objects;
            if (objList == null)
            {
                FeedText("0");
            }
            else
            {
                var objCount = objList.Count;
                FeedText(objCount.ToString());
                for (var oi = 0; oi < objCount; oi++)
                {
                    var o = objList[oi];
                    FeedText(o.ObjectId.ToString());
                    FeedText(o.TypeId.ToString());
                    FeedText(o.TileX.ToString());
                    FeedText(o.TileY.ToString());
                    FeedText(o.HeightIndex.ToString());
                    FeedText(o.OffsetX.ToString());
                    FeedText(o.OffsetY.ToString());
                }
            }
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToBase64String(sha.Hash);
    }
}

