using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// L2dMapFileLoadAndRenderTest：
    /// 
    /// 需求版：
    /// - **服务侧全量加载**：启动时把地图文件的所有 chunk 内容导入到 MapServer 的 L2dMapStore。
    ///   这样后续你可以在服务侧实时更新地图对象/地形，而无需再触碰磁盘。
    /// - **屏幕侧动态显示**：渲染层只依据“中心位置 + chunkRadius”创建/刷新可见 chunk，
    ///   相机移动时自动更新可见集合（不会把全图都渲染出来）。
    /// 
    /// 性能说明：
    /// - 大文件的“全量加载”会花时间，但它只发生在启动阶段；这里用后台线程读文件+解析，
    ///   再通过指令流一次性写入 Store，尽量避免卡主线程。
    /// - 显示侧动态加载 chunk 的速度只与可见 chunk 数量相关。
    /// </summary>
    [System.Obsolete("已迁移到 L2dMapFileLoadAndRenderControllerV1：该脚本保留用于兼容旧场景引用。建议在场景中替换为新 Controller。")]
    public sealed class L2dMapFileLoadAndRenderTest : MonoBehaviour
    {
        public enum SourceType
        {
            Json,
            BinChunked
        }

        [Header("Input")]
        [SerializeField] private SourceType sourceType = SourceType.BinChunked;

        [Tooltip("从 Application.persistentDataPath 下读取的文件名。默认与 L2dMapFileIOTest 一致。")]
        [SerializeField] private string fileName = "demo_full.L2dMap";

        [Header("Visible")]
        [SerializeField] private int chunkRadius = 1;

        [Tooltip("相机中心 tile 变化多少（以 tile 为单位）才触发一次可见集更新。")]
        [SerializeField] private int cameraTileUpdateThreshold = 8;

        [Tooltip("每帧最多刷新多少个 chunk（避免卡顿）。")]
        [SerializeField] private int refreshBudgetPerFrame = 4;

        [Tooltip("若开启：当 chunk 不再可见时销毁其 Renderer（仅影响显示层，不影响服务侧 Store）。")]
        [SerializeField] private bool destroyRenderersOutsideVisible = true;

        [Tooltip("每帧最多向服务侧拉取多少条 dirty 记录（避免极端情况下单帧分配过大）。0=不限制。")]
        [SerializeField] private int dirtyPullLimit;

        [Header("World")]
        [SerializeField] private Transform root;

        [SerializeField] private Camera targetCamera;

        [Tooltip("必须与 L2dMapChunkRenderer.tileWorldSize 保持一致（Demo 约定）。")]
        [SerializeField] private float demoTileWorldSize = 0.2f;

        // 用于回收不可见 renderer 的临时列表
        // （已移除 _toRemove：可见集差量回收由 _removedVisible 负责）

        private readonly Dictionary<long, L2dMapChunkRenderer> _renderers = new Dictionary<long, L2dMapChunkRenderer>();
        private readonly Queue<(int cx, int cy)> _refreshQueue = new Queue<(int cx, int cy)>();

        // 可见集
        private readonly HashSet<long> _visibleNow = new HashSet<long>();

        // 去抖
        private TileCoord _lastCenterTile;
        private bool _hasLastCenterTile;

        // 首屏计时
        private int _expectedVisibleCount;
        private int _refreshedThisBatch;
        private System.Diagnostics.Stopwatch _sw;

        // 用于差量计算：上一帧可见集
        private readonly HashSet<long> _visiblePrev = new HashSet<long>();
        private readonly List<long> _addedVisible = new List<long>(64);
        private readonly List<long> _removedVisible = new List<long>(64);

        private async void Start()
        {
            try
            {
                if (root == null) root = transform;
                if (targetCamera == null) targetCamera = Camera.main;

                _sw = System.Diagnostics.Stopwatch.StartNew();

                var path = Path.Combine(Application.persistentDataPath, fileName);
                Debug.Log($"[L2dMapFileLoadAndRenderTest] Full-load service store from {sourceType}: {path}");

                // 1) 后台线程读取+解析整个地图文件（不触碰 Unity API）
                var store = await LoadStoreAsync(path, sourceType);

                // 2) 一次性写入服务侧 Store（通过指令流）
                MapServer.Instance.Submit(new ReplaceStoreFromLoaded(store));

                // 3) 写后读屏障：等待 definition 可见
                for (var i = 0; i < 240; i++)
                {
                    var ok = await MapServer.Instance.Submit(new WaitForDefinitionReady());
                    if (ok) break;
                    await Task.Yield();
                }

                // 初次刷新可见集（此时 store 全量加载完成），首屏需要全量刷新一次
                FocusCameraToOriginChunk();
                RebuildVisibleSet(force: true);
                EnqueueVisibleAllForFirstFrame();

                Debug.Log($"[L2dMapFileLoadAndRenderTest] Service store loaded. visibleRadius={chunkRadius}");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        private void Update()
        {
            RebuildVisibleSet(force: false);

            // 只刷新 dirty 且可见的 chunk
            _ = PullDirtyAndEnqueueVisibleAsync();

            _ = PumpRefreshBudgetedAsync();

            if (_expectedVisibleCount > 0 && _refreshedThisBatch >= _expectedVisibleCount)
            {
                _expectedVisibleCount = 0;
                _sw?.Stop();
                Debug.Log($"[L2dMapFileLoadAndRenderTest] FIRST SCREEN READY. Elapsed={_sw?.ElapsedMilliseconds} ms");
            }
        }

        private async Task<L2dMapStore> LoadStoreAsync(string path, SourceType type)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Map file not found", path);

            return await Task.Run(() =>
            {
                switch (type)
                {
                    case SourceType.Json:
                    {
                        var json = File.ReadAllText(path);
                        return L2dMapJsonCodec.ImportJsonFull(json);
                    }
                    case SourceType.BinChunked:
                    {
                        using var fs = File.OpenRead(path);
                        return L2dMapBinaryCodec.Read(fs);
                    }
                    default:
                        throw new ArgumentOutOfRangeException(nameof(type), type, null);
                }
            });
        }

        private void RebuildVisibleSet(bool force)
        {
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def == null) return;
            if (targetCamera == null) return;

            if (!TryGetCameraCenterTile(out var centerTile)) return;

            if (!force && _hasLastCenterTile)
            {
                var dx = Math.Abs(centerTile.TileX - _lastCenterTile.TileX);
                var dy = Math.Abs(centerTile.TileY - _lastCenterTile.TileY);
                var th = Mathf.Max(1, cameraTileUpdateThreshold);
                if (dx < th && dy < th) return;
            }

            _lastCenterTile = centerTile;
            _hasLastCenterTile = true;

            var cs = def.Grid.ChunkSize;
            var centerCx = centerTile.TileX / cs;
            var centerCy = centerTile.TileY / cs;

            // === rebuild visible set ===
            _visibleNow.Clear();
            for (int dy = -chunkRadius; dy <= chunkRadius; dy++)
            for (int dx = -chunkRadius; dx <= chunkRadius; dx++)
            {
                var cx = centerCx + dx;
                var cy = centerCy + dy;
                _visibleNow.Add(L2dMapStore.Pack(cx, cy));
            }

            // 首次/强制时重置首屏统计
            if (force)
            {
                _refreshedThisBatch = 0;
                _expectedVisibleCount = _visibleNow.Count;
            }

            // === diff prev/now ===
            _addedVisible.Clear();
            foreach (var key in _visibleNow)
                if (!_visiblePrev.Contains(key))
                    _addedVisible.Add(key);

            _removedVisible.Clear();
            foreach (var key in _visiblePrev)
                if (!_visibleNow.Contains(key))
                    _removedVisible.Add(key);

            // 新增可见：入队刷新（会创建 renderer）
            for (var i = 0; i < _addedVisible.Count; i++)
            {
                var key = _addedVisible[i];
                L2dMapStore.Unpack(key, out var cx, out var cy);
                _refreshQueue.Enqueue((cx, cy));
            }

            // 可选：回收不可见 renderer（仅影响显示层）
            if (destroyRenderersOutsideVisible && _removedVisible.Count > 0)
            {
                for (var i = 0; i < _removedVisible.Count; i++)
                {
                    var key = _removedVisible[i];
                    if (_renderers.TryGetValue(key, out var r) && r != null)
                        Destroy(r.gameObject);
                    _renderers.Remove(key);
                }
            }

            // prev <- now
            _visiblePrev.Clear();
            foreach (var key in _visibleNow)
                _visiblePrev.Add(key);

            // 注意：此处不再全量把可见块入队刷新。
            // - 新增可见块：已在上面入队
            // - 已存在的可见块：由 dirty 驱动刷新（见 PullDirtyAndEnqueueVisibleAsync）
        }

        private void EnqueueVisibleAllForFirstFrame()
        {
            // 首屏：在全量加载后需要把可见集都刷新一次，否则没有 dirty 的情况下屏幕可能保持空白。
            foreach (var key in _visibleNow)
            {
                L2dMapStore.Unpack(key, out var cx, out var cy);
                _refreshQueue.Enqueue((cx, cy));
            }
        }

        private bool _pullingDirty;

        private async Task PullDirtyAndEnqueueVisibleAsync()
        {
            // 防止 Update 内重复发起并发 pull
            if (_pullingDirty) return;
            _pullingDirty = true;

            try
            {
                // 显式指定 TResult，避免在某些工程配置下触发 Submit 重载解析异常
                var dirty = await MapServer.Instance.Submit(new FlushDirtyChunksInstruction());
                if (dirty == null || dirty.Length == 0) return;

                var limit = dirtyPullLimit;
                var n = (limit > 0 && dirty.Length > limit) ? limit : dirty.Length;

                for (var i = 0; i < n; i++)
                {
                    var key = dirty[i];
                    if (!_visibleNow.Contains(key))
                        continue;

                    L2dMapStore.Unpack(key, out var cx, out var cy);
                    _refreshQueue.Enqueue((cx, cy));
                }
            }
            finally
            {
                _pullingDirty = false;
            }
        }

        private async Task PumpRefreshBudgetedAsync()
        {
            if (_refreshQueue.Count == 0) return;

            var budget = Mathf.Max(1, refreshBudgetPerFrame);
            while (budget-- > 0 && _refreshQueue.Count > 0)
            {
                var (cx, cy) = _refreshQueue.Dequeue();
                await EnsureChunkRendererAndRefreshAsync(cx, cy);
                _refreshedThisBatch++;
            }
        }

        private async Task EnsureChunkRendererAndRefreshAsync(int cx, int cy)
        {
            var key = L2dMapStore.Pack(cx, cy);

            if (!_renderers.TryGetValue(key, out var r) || r == null)
            {
                var go = new GameObject($"Chunk_{cx}_{cy}");
                go.transform.SetParent(root, worldPositionStays: false);
                r = go.AddComponent<L2dMapChunkRenderer>();

                var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                var cs = def?.Grid.ChunkSize ?? 32;
                r.Init(cx, cy, cs);

                _renderers[key] = r;
            }

            await r.RefreshAsync();
        }

        private bool TryGetCameraCenterTile(out TileCoord tile)
        {
            tile = default;

            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def == null) return false;
            if (targetCamera == null) return false;

            var ray = targetCamera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
            var plane = new Plane(Vector3.forward, Vector3.zero);
            if (!plane.Raycast(ray, out var enter)) return false;

            var hit = ray.GetPoint(enter);
            var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);

            var tx = Mathf.FloorToInt(hit.x / tileSize);
            var ty = Mathf.FloorToInt(hit.y / tileSize);

            tx = GeoTileMapper.WrapTileX(tx, def.Grid.TileCountX);
            ty = GeoTileMapper.ClampTileY(ty, def.Grid.TileCountY);

            tile = new TileCoord(tx, ty);
            return true;
        }

        private void FocusCameraToOriginChunk()
        {
            if (targetCamera == null) return;
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def == null) return;

            var tile = new TileCoord(0, 0);
            var cs = def.Grid.ChunkSize;
            var centerCx = tile.TileX / cs;
            var centerCy = tile.TileY / cs;

            var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);
            var chunkWorldSize = cs * tileSize;

            var centerX = (centerCx + 0.5f) * chunkWorldSize;
            var centerY = (centerCy + 0.5f) * chunkWorldSize;
            var center = new Vector3(centerX, centerY, 0f);

            if (targetCamera.orthographic)
            {
                targetCamera.transform.position = center + new Vector3(0f, 0f, -10f);
                targetCamera.transform.rotation = Quaternion.LookRotation(Vector3.forward, Vector3.up);
            }
            else
            {
                targetCamera.transform.position = center + new Vector3(0f, 0f, -20f);
                targetCamera.transform.LookAt(center, Vector3.up);
            }
        }

        /// <summary>
        /// 指令：用加载出的 store 替换服务侧 store。
        /// </summary>
        private readonly struct ReplaceStoreFromLoaded : MapServerCore.IInstruction
        {
            private readonly L2dMapStore _loaded;

            public ReplaceStoreFromLoaded(L2dMapStore loaded) => _loaded = loaded;

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                var def = _loaded.Definition ?? throw new InvalidOperationException("Loaded store has no definition");

                svc.Store.SetDefinition(def);

                foreach (var kv in _loaded.Chunks)
                {
                    L2dMapStore.Unpack(kv.Key, out var cx, out var cy);
                    var dst = svc.Store.GetOrCreateChunk(cx, cy);
                    Buffer.BlockCopy(kv.Value.TerrainType, 0, dst.TerrainType, 0, dst.TerrainType.Length);

                    // 重要：全量装载阶段不要把全图 chunk 都标记 dirty。
                    // 否则 FlushDirtyChunks 会一次性返回海量记录，导致首帧/首秒严重卡顿。
                    // 首屏刷新由 EnqueueVisibleAllForFirstFrame() 负责；之后的增量刷新由真实写入（UpsertChunkTerrain 等）触发。
                }
            }
        }

        private readonly struct WaitForDefinitionReady : MapServerCore.IInstruction<bool>
        {
            public bool Execute(MapServerCore server) => server.Services.L2dMap.Store.Definition != null;
        }

        // 兼容：某些工程/IDE 索引在 Unity csproj 下对 global 类型解析有异常。
        // 这里用一个文件内的 forwarder，让本文件始终能找到 FlushDirtyChunks 指令类型。
        private readonly struct FlushDirtyChunksInstruction : MapServerCore.IInstruction<long[]>
        {
            public long[] Execute(MapServerCore server) => server.Services.L2dMap.FlushDirtyChunks();
        }
    }

    /*
    性能回答（结论先写在这里，方便你对照）：

    - 当前脚本的“Full-load”方式：
      - 地图文件越大，解析/内存拷贝时间越长，首屏就越慢（会影响显示速度）。
      - JSON 特别明显：反序列化 + base64 解码会占用大量 CPU/GC。

    - 要在大地图下仍然快：
      1) 优先用 BinChunked（你已经实现了 ChunkIndex）。
      2) 做分页/按需加载：只加载可见半径（chunkRadius+margin）内的 chunk。
      3) 背景线程 IO + 主线程/服务线程写入，配合预算刷新。

    下一步（推荐）：
    - 在 BinChunked 格式上补一个随机读取 API：ReadChunk(stream, cx, cy) 或 ReadChunkAt(offset,length)。
    - Presentation 每次缺 chunk 时只读那几个 chunk，而不是全量 Read()。
    */
}
