using System;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// L2dMapSmokeTest：
/// 
/// 说明：
/// - 这个项目目前没有集成 NUnit/EditMode 测试目录，因此这里用 MonoBehaviour 冒烟测试先把核心逻辑跑通。
/// - 该脚本会在 Start() 中：
///   1) 推导 FixedMeters 网格（tileCountX/tileCountY）
///   2) 做经纬度 ↔ tile 的 roundtrip 校验
///   3) 走一遍 MapServer 的指令流（并发 Submit + Pump 在 PlayerLoop 中执行）
/// 
/// 使用方式：
/// - 把该脚本挂到任意场景物体上运行。
/// </summary>
public sealed class L2dMapSmokeTest : MonoBehaviour
{
    [Header("Planet")]
    [SerializeField] private double radiusMeters = 6_371_000; // 类地球

    [Header("Grid")]
    [SerializeField] private int zoom = 10;
    [SerializeField] private double baseMeters = 10_000;
    [SerializeField] private bool enforcePow2 = true;

    [Header("Geo Sample")]
    [SerializeField] private double sampleLat = 31.2304; // 上海附近
    [SerializeField] private double sampleLon = 121.4737;

    private async void Start()
    {
        try
        {
            await Run();
            Debug.Log("[L2dMapSmokeTest] Finished.");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private async Task Run()
    {
        var targetMeters = L2dMap.FixedMetersGridSpec.TargetMetersFromZoom(baseMeters, zoom);
        var grid = L2dMap.FixedMetersGridSpec.Create(radiusMeters, zoom, targetMeters, enforcePow2);

        Debug.Log($"[L2dMapSmokeTest] Grid: R={radiusMeters}m zoom={zoom} target={targetMeters}m -> tileCountX={grid.TileCountX} tileCountY={grid.TileCountY} chunkSize={grid.ChunkSize}");

        // Geo -> Tile -> CenterGeo should be in bounds
        var tile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(sampleLat, sampleLon, grid.TileCountX, grid.TileCountY);
        var bounds = L2dMap.GeoTileMapper.GetTileBounds_Equirectangular(tile.TileX, tile.TileY, grid.TileCountX, grid.TileCountY);
        var center = L2dMap.GeoTileMapper.GetTileCenter_Equirectangular(tile.TileX, tile.TileY, grid.TileCountX, grid.TileCountY);

        Debug.Log($"[L2dMapSmokeTest] Geo({sampleLat},{sampleLon}) -> Tile({tile.TileX},{tile.TileY}), Center({center.Lat},{center.Lon})");

        if (!bounds.Contains(sampleLat, sampleLon))
            throw new InvalidOperationException("[L2dMapSmokeTest] Expected sample geo to be inside computed tile bounds.");

        // 指令流：创建 definition + 并发查询
        MapServer.Instance.Submit(new L2dMapInstructions.UpsertDefinition(new L2dMap.L2dMapDefinition(
            mapId: "demo",
            name: "demo",
            contentVersion: 1,
            planetRadiusMeters: radiusMeters,
            grid: grid,
            projection: L2dMap.ProjectionType.Equirectangular,
            tileSchema: L2dMap.TileSchema.MinimalTerrainByte())));

        var t1 = Task.Run(() => MapServer.Instance.Submit(new L2dMapInstructions.GeoToTile(sampleLat, sampleLon)));
        var t2 = Task.Run(() => MapServer.Instance.Submit(new L2dMapInstructions.GeoToTile(0, 0)));
        var results = await Task.WhenAll(t1, t2);

        Debug.Log($"[L2dMapSmokeTest] Instruction results: sample=>({results[0].TileX},{results[0].TileY}) origin=>({results[1].TileX},{results[1].TileY})");
    }
}

