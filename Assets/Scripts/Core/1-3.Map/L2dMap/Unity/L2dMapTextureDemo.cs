using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// L2dMapTextureDemo：
/// 
/// “最小可跑 Demo”驱动脚本：
/// - 创建并提交 L2dMapDefinition（FixedMetersGridSpec）。
/// - 往地图里写入一个简单的地形图案（为了能看见效果）。
/// - 根据“焦点经纬度”计算中心 tile，并生成/刷新周围一定半径内的 chunk。
/// 
/// 使用方式：
/// 1) 新建场景 -> 创建空物体 -> 挂本脚本
/// 2) 运行 Play
/// 3) 你会看到一个由 chunk 纹理拼起来的彩色块地图
/// 
/// 注意：这是 Demo。真实项目里，你会把“写地形数据”替换为：
/// - 从 .L2dMap 文件分页加载
/// - 或运行时生成（噪声/地形算法）
/// </summary>
public sealed class L2dMapTextureDemo : MonoBehaviour
{
    [Header("Planet")]
    [SerializeField] private double radiusMeters = 6_371_000;

    [Header("Grid")]
    [SerializeField] private int zoom = 10;
    [SerializeField] private double baseMeters = 10_000;
    [SerializeField] private bool enforcePow2 = true;

    [Header("Focus (Geo)")]
    [SerializeField] private double focusLat = 39.906217;
    [SerializeField] private double focusLon = 116.3912757;

    [Header("Visible Range")]
    [Tooltip("以 chunk 为单位的可见半径。0 表示只显示中心 chunk。")]
    [SerializeField] private int chunkRadius = 1;

    [Tooltip("每帧最多刷新多少个 chunk（避免卡顿）。")]
    [SerializeField] private int refreshBudgetPerFrame = 2;

    [Header("World")]
    [SerializeField] private Transform root;

    [Header("Camera (Demo)")]
    [Tooltip("可选：指定用于观看地图的相机。为空则自动使用 Camera.main。")]
    [SerializeField] private Camera targetCamera;

    [Tooltip("俯视相机离地图平面的高度（仅透视相机使用）。")]
    [SerializeField] private float cameraHeight = 20f;

    [Tooltip("正交相机：视野边缘额外留白比例（例如 0.1 = 10%）。")]
    [SerializeField] private float orthoPadding = 0.1f;

    [Tooltip("是否在 Start/刷新可见块时自动把相机对准焦点 chunk（最小 Demo 建议开启）。")]
    [SerializeField] private bool autoFocusCamera = true;

    [Header("Camera Driven Streaming (Demo)")]
    [Tooltip("开启后：以相机当前看到的中心位置作为焦点，自动刷新可见 chunk。\n\n关闭时：仍使用 focusLat/focusLon 作为焦点，并且只有按空格才会重新排队。")]
    [SerializeField] private bool autoUpdateVisibleFromCamera = true;

    [Tooltip("相机中心 tile 变化多少（以 tile 为单位）才触发一次可见集更新。1=每跨过一个 tile 就更新；\n建议 4~16 可减少频繁重排队。")]
    [SerializeField] private int cameraTileUpdateThreshold = 8;

    [Tooltip("Demo 约定：每个 tile 在世界坐标里占多大（与 L2dMapChunkRenderer.tileWorldSize 保持一致）。")]
    [SerializeField] private float demoTileWorldSize = 0.2f;

    [Header("Startup")]
    [Tooltip("启动后锁定初始经纬度的帧数。在这段时间内，即使开启了 autoUpdateVisibleFromCamera，也不会用相机位置回写 focusLat/focusLon。\n\n用途：避免相机刚聚焦完成/还没稳定时，首帧就覆盖你在 Inspector 里填的初始经纬度。")]
    [SerializeField] private int lockInitialGeoFrames = 2;

    [Tooltip("为 true 时：focusLat/focusLon 只由 Inspector/外部逻辑设置，不会被相机驱动回写覆盖。\n\n用途：严格验证初始经纬度是否生效；或当你希望相机只是驱动可见集，但不改变逻辑焦点时使用。")]
    [SerializeField] private bool neverOverrideFocusGeoFromCamera;

    private readonly Dictionary<long, L2dMapChunkRenderer> _renderers = new Dictionary<long, L2dMapChunkRenderer>();
    private readonly Queue<(int cx, int cy)> _refreshQueue = new Queue<(int cx, int cy)>();

    private L2dMap.FixedMetersGridSpec _grid;

    private bool _definitionReady;
    private L2dMap.TileCoord _lastCameraTile;
    private bool _hasLastCameraTile;

    private int _startupFrames;

    private enum VisibleCenterMode
    {
        /// <summary>
        /// 使用 focusLat/focusLon 作为可见集中心。
        /// </summary>
        FocusGeo,

        /// <summary>
        /// 使用相机屏幕中心射线落点对应的 tile 作为可见集中心。
        /// 注意：此模式只影响“显示哪些 chunk”，不一定会回写 focusLat/focusLon。
        /// </summary>
        Camera
    }

    [Header("Visible Center")]
    [Tooltip("决定可见 chunk 以谁为中心：\n- FocusGeo：由 focusLat/focusLon 驱动\n- Camera：由相机中心驱动\n\n建议：想要相机移动就更新图块 => 选 Camera。")]
    [SerializeField] private VisibleCenterMode visibleCenterMode = VisibleCenterMode.Camera;

    // 用于“相机移动 -> 更新可见集”的去抖。
    private L2dMap.TileCoord _lastVisibleCenterTile;
    private bool _hasLastVisibleCenterTile;

    [Header("Terrain Seeding (Demo)")]
    [Tooltip("为 true 时：在可见中心附近按需生成一片演示地形，确保移动到任何地方都有图案可见。")]
    [SerializeField] private bool seedTerrainAroundVisibleCenter = true;

    [Tooltip("在可见 chunk 半径之外，额外预生成多少圈 chunk（减少移动时的空白/等待）。")]
    [SerializeField] private int seedMarginChunks = 1;

    private async void Start()
    {
        try
        {
            if (root == null) root = transform;
            if (targetCamera == null) targetCamera = Camera.main;

            await InitDefinitionAsync();

            // 初始：严格使用 Inspector 的 focusLat/focusLon
            EnqueueVisibleChunksFromFocusGeo();

            // 初始：围绕 focus 生成一片地形（替代原来的“只在地图中心生成”）
            if (seedTerrainAroundVisibleCenter)
            {
                var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                if (def != null)
                {
                    var focusTile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, def.Grid.TileCountX, def.Grid.TileCountY);
                    SeedTerrainAroundTile(focusTile);
                }
            }

            if (autoFocusCamera)
                FocusCameraToVisibleCenter();

            // 相机就位后：如果你选择用相机做中心，则立刻用相机中心跑一次可见集刷新。
            if (autoUpdateVisibleFromCamera && visibleCenterMode == VisibleCenterMode.Camera)
                UpdateVisibleFromCamera(force: true);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private void Update()
    {
        _startupFrames++;

        if (autoUpdateVisibleFromCamera)
        {
            // 用 switch 明确覆盖两个枚举分支，避免静态分析误判“FocusGeo 未使用”。
            switch (visibleCenterMode)
            {
                case VisibleCenterMode.Camera:
                    UpdateVisibleFromCamera(force: false);
                    break;

                case VisibleCenterMode.FocusGeo:
                    // FocusGeo 模式：焦点可能由外部逻辑修改，因此这里也允许自动刷新。
                    // 为了简单：每帧不做去抖（你也可以后续加“focus变更阈值”）。
                    EnqueueVisibleChunksFromFocusGeo();

                    if (seedTerrainAroundVisibleCenter)
                    {
                        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                        if (def != null)
                        {
                            var focusTile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, def.Grid.TileCountX, def.Grid.TileCountY);
                            SeedTerrainAroundTile(focusTile);
                        }
                    }

                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(visibleCenterMode), visibleCenterMode, null);
            }
        }
        else
        {
            // 手动模式：按空格刷新/聚焦
            if (Input.GetKeyDown(KeyCode.Space))
            {
                EnqueueVisibleChunksFromFocusGeo();
                if (seedTerrainAroundVisibleCenter)
                {
                    var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                    if (def != null)
                    {
                        var focusTile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, def.Grid.TileCountX, def.Grid.TileCountY);
                        SeedTerrainAroundTile(focusTile);
                    }
                }

                if (autoFocusCamera) FocusCameraToVisibleCenter();
            }
        }

        _ = PumpRefreshBudgetedAsync();
    }

    /// <summary>
    /// 把“屏幕中心”投影到地图平面(Z=0)，并换算成 tile。
    /// 这是 Camera 模式下更新可见 chunk 的关键。
    /// </summary>
    private bool TryGetCameraCenterTile(out L2dMap.TileCoord tile)
    {
        tile = default;

        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null) return false;
        if (targetCamera == null) return false;

        var ray = targetCamera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
        var plane = new Plane(Vector3.forward, Vector3.zero); // map plane: Z=0
        if (!plane.Raycast(ray, out var enter)) return false;

        var hit = ray.GetPoint(enter);
        var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);

        var tx = Mathf.FloorToInt(hit.x / tileSize);
        var ty = Mathf.FloorToInt(hit.y / tileSize);

        tx = L2dMap.GeoTileMapper.WrapTileX(tx, def.Grid.TileCountX);
        ty = L2dMap.GeoTileMapper.ClampTileY(ty, def.Grid.TileCountY);

        tile = new L2dMap.TileCoord(tx, ty);
        return true;
    }

    // ---- 可见集中心：FocusGeo ----

    private void EnqueueVisibleChunksFromFocusGeo()
    {
        _refreshQueue.Clear();

        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null) return;

        var focusTile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, def.Grid.TileCountX, def.Grid.TileCountY);
        EnqueueVisibleChunksFromCenterTile(focusTile);
    }

    // ---- 可见集中心：Tile ----

    private void EnqueueVisibleChunksFromCenterTile(L2dMap.TileCoord centerTile)
    {
        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null) return;

        var cs = def.Grid.ChunkSize;
        var centerCx = centerTile.TileX / cs;
        var centerCy = centerTile.TileY / cs;

        for (int dy = -chunkRadius; dy <= chunkRadius; dy++)
        for (int dx = -chunkRadius; dx <= chunkRadius; dx++)
        {
            _refreshQueue.Enqueue((centerCx + dx, centerCy + dy));
        }
    }

    private async Task InitDefinitionAsync()
    {
        var targetMeters = L2dMap.FixedMetersGridSpec.TargetMetersFromZoom(baseMeters, zoom);
        _grid = L2dMap.FixedMetersGridSpec.Create(radiusMeters, zoom, targetMeters, enforcePow2);

        var def = new L2dMap.L2dMapDefinition(
            mapId: "demo",
            name: "demo",
            contentVersion: 1,
            planetRadiusMeters: radiusMeters,
            grid: _grid,
            projection: L2dMap.ProjectionType.Equirectangular,
            tileSchema: L2dMap.TileSchema.MinimalTerrainByte());

        // 关键修复：UpsertDefinition 是写指令，用 void Submit 不会等待 Pump。
        // 如果下一行立刻读 Store.Definition，有概率读到 null -> 相机不聚焦、可见队列不更新。
        // 这里用一个“返回 Task 的查询指令”来保证写入已执行。
        MapServer.Instance.Submit(new L2dMapInstructions.UpsertDefinition(def));

        // 等待 definition ready（最多等若干帧，避免无限等待）
        for (var i = 0; i < 60; i++)
        {
            var ready = await MapServer.Instance.Submit(new WaitForDefinitionReady());
            if (ready)
            {
                _definitionReady = true;
                return;
            }

            await Task.Yield();
        }

        // 兜底：即使超时也别 throw，Demo 还能继续跑；但打个日志方便定位。
        Debug.LogWarning("[L2dMapTextureDemo] Definition not ready after waiting 60 frames. Camera focus/streaming may not work.");
        _definitionReady = UnityMapServerHost.Core.Services.L2dMap.Store.Definition != null;
    }

    private async Task PumpRefreshBudgetedAsync()
    {
        if (_refreshQueue.Count == 0) return;

        var budget = Mathf.Max(1, refreshBudgetPerFrame);
        while (budget-- > 0 && _refreshQueue.Count > 0)
        {
            var (cx, cy) = _refreshQueue.Dequeue();
            await EnsureChunkRendererAndRefreshAsync(cx, cy);
        }
    }

    private async Task EnsureChunkRendererAndRefreshAsync(int cx, int cy)
    {
        var key = L2dMap.L2dMapStore.Pack(cx, cy);

        if (!_renderers.TryGetValue(key, out var r) || r == null)
        {
            var go = new GameObject($"Chunk_{cx}_{cy}");
            go.transform.SetParent(root, worldPositionStays: false);
            r = go.AddComponent<L2dMapChunkRenderer>();
            r.Init(cx, cy, _grid.ChunkSize);
            _renderers[key] = r;
        }

        await r.RefreshAsync();
    }

    private void UpdateVisibleFromCamera(bool force)
    {
        if (!_definitionReady) return;
        if (targetCamera == null) return;
        if (!TryGetCameraCenterTile(out var camTile)) return;

        if (!force && _hasLastVisibleCenterTile)
        {
            var dx = Math.Abs(camTile.TileX - _lastVisibleCenterTile.TileX);
            var dy = Math.Abs(camTile.TileY - _lastVisibleCenterTile.TileY);
            var th = Mathf.Max(1, cameraTileUpdateThreshold);
            if (dx < th && dy < th) return;
        }

        _lastVisibleCenterTile = camTile;
        _hasLastVisibleCenterTile = true;

        // 可见集：永远根据相机中心 tile 刷新
        _refreshQueue.Clear();
        EnqueueVisibleChunksFromCenterTile(camTile);

        // 可选：围绕相机中心按需生成一片
        if (seedTerrainAroundVisibleCenter)
            SeedTerrainAroundTile(camTile);

        // 是否回写 focusLat/focusLon 仅影响“逻辑焦点”，不影响显示。
        var allowWriteBackGeo =
            !neverOverrideFocusGeoFromCamera &&
            _startupFrames > Mathf.Max(0, lockInitialGeoFrames);

        if (allowWriteBackGeo)
        {
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def != null)
            {
                var centerGeo = L2dMap.GeoTileMapper.GetTileCenter_Equirectangular(camTile.TileX, camTile.TileY, def.Grid.TileCountX, def.Grid.TileCountY);
                focusLat = centerGeo.Lat;
                focusLon = centerGeo.Lon;
            }
        }
    }

    private void SeedTerrainAroundTile(L2dMap.TileCoord centerTile)
    {
        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null) return;

        var seedRadius = Mathf.Max(0, chunkRadius + seedMarginChunks);
        MapServer.Instance.Submit(new SeedTerrainAroundTileInstruction(centerTile.TileX, centerTile.TileY, seedRadius));
    }

    /// <summary>
    /// Demo：围绕某个 tile 为中心，生成一定 chunk 半径范围内的演示地形。
    /// 
    /// 设计说明：
    /// - 原先 SeedTerrainInstruction 固定在地图中心写一小块，导致你把相机移到别处时看起来“没有更新”（其实是数据没生成）。
    /// - 这里改成按需生成：只要可见中心发生变化，就在那一圈 chunk 周围写入地形 bytes。
    /// - 仍然遵守 MapServerCore 的线程契约：所有 Store 写入都在 Pump 执行。
    /// </summary>
    private readonly struct SeedTerrainAroundTileInstruction : MapServerCore.IInstruction
    {
        private readonly int _centerTileX;
        private readonly int _centerTileY;
        private readonly int _chunkRadius;

        public SeedTerrainAroundTileInstruction(int centerTileX, int centerTileY, int chunkRadius)
        {
            _centerTileX = centerTileX;
            _centerTileY = centerTileY;
            _chunkRadius = chunkRadius;
        }

        public void Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

            var tileCountX = def.Grid.TileCountX;
            var tileCountY = def.Grid.TileCountY;
            var cs = def.Grid.ChunkSize;

            // center tile -> center chunk
            var centerCx = _centerTileX / cs;
            var centerCy = _centerTileY / cs;

            for (int cy = centerCy - _chunkRadius; cy <= centerCy + _chunkRadius; cy++)
            for (int cx = centerCx - _chunkRadius; cx <= centerCx + _chunkRadius; cx++)
            {
                var chunk = svc.Store.GetOrCreateChunk(cx, cy);

                for (int ly = 0; ly < cs; ly++)
                for (int lx = 0; lx < cs; lx++)
                {
                    var tx = cx * cs + lx;
                    var ty = cy * cs + ly;

                    var wtx = L2dMap.GeoTileMapper.WrapTileX(tx, tileCountX);
                    var wty = L2dMap.GeoTileMapper.ClampTileY(ty, tileCountY);

                    var geo = L2dMap.GeoTileMapper.GetTileCenter_Equirectangular(wtx, wty, tileCountX, tileCountY);

                    // 生成一个 0..255 的“高度/地貌”值，让颜色更丰富。
                    // 设计目标：
                    // - 0：海洋（保持一致）
                    // - 1..200：陆地（越大越“高/干”）
                    // - 200..255：高山/雪线（更亮）
                    // 
                    // 组成：
                    // - latBand：纬度带（决定整体气候/海陆趋势）
                    // - wave：经纬度波纹（形成大尺度大陆/山脉走向）
                    // - noise：基于 tile 坐标的快速伪噪声（打散单一条纹）

                    var lat01 = (geo.Lat + 90.0) / 180.0;          // 0..1
                    var lon01 = (geo.Lon + 180.0) / 360.0;         // 0..1

                    var latBand = 1.0 - Math.Abs(geo.Lat) / 90.0;  // 赤道=1 极地=0

                    // 大尺度波纹
                    var wave =
                        0.55 * Math.Sin(geo.Lon * Math.PI / 22.0) +
                        0.45 * Math.Cos(geo.Lat * Math.PI / 19.0) +
                        0.25 * Math.Sin((geo.Lon + geo.Lat) * Math.PI / 35.0);

                    var noise = Hash01(wtx, wty);

                    // 增加“纬向色带/条纹”贡献：
                    // - bands: 形成明显的纬度分层（让颜色更丰富、分区更清晰）
                    // - fineStripe: 小尺度条纹，避免只剩大块波纹
                    var bands = 0.5 + 0.5 * Math.Sin(lat01 * Math.PI * 2.0 * 6.0); // 6 条纬向带
                    var fineStripe = 0.5 + 0.5 * Math.Sin((lat01 * 32.0 + lon01 * 8.0 + noise * 3.0) * Math.PI * 2.0);

                    var baseLand =
                        0.30 * latBand +
                        0.35 * (wave * 0.5 + 0.5) +
                        0.20 * noise +
                        0.10 * bands +
                        0.05 * fineStripe;

                    var seaLevel = 0.50 - 0.20 * latBand;

                    byte terrain;
                    if (baseLand < seaLevel)
                    {
                        terrain = 0;
                    }
                    else
                    {
                        var h = (baseLand - seaLevel) / (1.0 - seaLevel);

                        var ridge = 0.5 + 0.5 * Math.Sin((lon01 * 8.0 + noise * 2.0) * Math.PI * 2.0);
                        h = Clamp01(h * 0.70 + ridge * 0.20 + fineStripe * 0.10);

                        var v = 1 + (int)Math.Round(h * 254.0);

                        var polarBoost = (1.0 - latBand) * 0.35;
                        v = (int)Math.Round(v + polarBoost * 55.0);

                        terrain = (byte)ClampInt(v, 1, 255);
                    }

                    chunk.SetTerrain(lx, ly, terrain);
                }
            }
        }

        private static double Hash01(int x, int y)
        {
            // 32-bit hash -> 0..1
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)x) * 16777619u;
                h = (h ^ (uint)y) * 16777619u;
                // 混洗
                h ^= h >> 13;
                h *= 1274126177u;
                h ^= h >> 16;

                // 取低 24 位做归一化（足够用）
                return (h & 0x00FFFFFFu) / 16777215.0;
            }
        }

        private static double Clamp01(double v)
        {
            if (v < 0) return 0;
            if (v > 1) return 1;
            return v;
        }

        private static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    /// <summary>
    /// 查询：Definition 是否已经在服务侧可见。
    /// 这是一个“返回值指令”，Submit 后可 await，从而形成“写后读屏障”。
    /// </summary>
    private readonly struct WaitForDefinitionReady : MapServerCore.IInstruction<bool>
    {
        public bool Execute(MapServerCore server) => server.Services.L2dMap.Store.Definition != null;
    }

    private void FocusCameraToVisibleCenter()
    {
        if (targetCamera == null) return;
        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null) return;

        var focusTile = L2dMap.GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, def.Grid.TileCountX, def.Grid.TileCountY);
        var cs = def.Grid.ChunkSize;
        var centerCx = focusTile.TileX / cs;
        var centerCy = focusTile.TileY / cs;

        // 纠正/简化 Debug 输出（之前把 lon 打成 lat、centerY 打成 centerX）
        // Debug.Log($"[L2dMapTextureDemo] focusLat={focusLat}, focusLon={focusLon}, centerChunk=({centerCx},{centerCy})");

        var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);
        var chunkWorldSize = cs * tileSize;

        var centerX = (centerCx + 0.5f) * chunkWorldSize;
        var centerY = (centerCy + 0.5f) * chunkWorldSize;
        var center = new Vector3(centerX, centerY, 0f);

        var halfVisibleWorld = (chunkRadius + 0.5f) * chunkWorldSize;

        if (targetCamera.orthographic)
        {
            var sizeY = halfVisibleWorld;
            var aspect = Mathf.Max(0.0001f, targetCamera.aspect);
            var sizeX = halfVisibleWorld / aspect;
            var needed = Mathf.Max(sizeY, sizeX);
            needed *= 1f + Mathf.Max(0f, orthoPadding);

            targetCamera.orthographicSize = needed;

            var camPos = center + new Vector3(0f, 0f, -10f);
            targetCamera.transform.position = camPos;
            targetCamera.transform.rotation = Quaternion.LookRotation(Vector3.forward, Vector3.up);
        }
        else
        {
            var camPos = center + new Vector3(0f, 0f, -Mathf.Max(1f, cameraHeight));
            targetCamera.transform.position = camPos;
            targetCamera.transform.LookAt(center, Vector3.up);
        }
    }
}
