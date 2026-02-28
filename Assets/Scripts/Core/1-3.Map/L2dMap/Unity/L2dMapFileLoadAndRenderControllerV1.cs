using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// V1 迁移后的 Controller：
    /// - Loader（Persistence）
    /// - Bootstrapper（写入服务）
    /// - VisibleSetCalculator（纯 C#）
    /// - RefreshScheduler（纯 C#）
    /// - Presenter（Unity）
    /// 
    /// 目标：替代/对齐原 L2dMapFileLoadAndRenderTest 的行为，但职责划分更清晰。
    /// </summary>
    public sealed class L2dMapFileLoadAndRenderControllerV1 : MonoBehaviour
    {
        public enum SourceType
        {
            Json,
            BinChunked
        }

        [Header("Input")]
        [SerializeField] private SourceType sourceType = SourceType.BinChunked;

        [SerializeField] private string fileName = "demo_full.L2dMap";

        [Header("Visible")]
        [SerializeField] private int chunkRadius = 1;

        [SerializeField] private int cameraTileUpdateThreshold = 8;

        [Header("Budget")]
        [SerializeField] private int refreshBudgetPerFrame = 4;

        [SerializeField] private bool destroyRenderersOutsideVisible = true;

        [SerializeField] private int dirtyPullLimit;

        [Header("World")]
        [SerializeField] private Transform root;
        [SerializeField] private Camera targetCamera;

        [Tooltip("必须与 L2dMapChunkRenderer.tileWorldSize 保持一致（Demo 约定）。")]
        [SerializeField] private float demoTileWorldSize = 0.2f;

        [Header("Presentation Pool")]
        [Tooltip("可见集外的 chunk renderer 将被归还到对象池。这里控制对象池最多保留多少个空闲实例。")]
        [SerializeField] private int maxChunkRendererPoolSize = 256;

        [Tooltip("可选：预热对象池数量。0 表示不预热。")]
        [SerializeField] private int prewarmChunkRendererCount;

        [Header("Terrain Slice (Step4)")]
        [Tooltip("按指定高度层显示 tile 地形切片。默认 0（与旧版一致）。")]
        [SerializeField] private int visibleHeightIndex;

        [Tooltip("增加可视高度层的按键。")]
        [SerializeField] private KeyCode increaseVisibleHeightKey = KeyCode.RightBracket;

        [Tooltip("减少可视高度层的按键。")]
        [SerializeField] private KeyCode decreaseVisibleHeightKey = KeyCode.LeftBracket;

        [Header("Hot Reload")]
        [SerializeField] private KeyCode reloadKey = KeyCode.R;

        [Header("Reliability")]
        [Tooltip("Reload/首次加载后，等待服务侧 Definition 就绪的超时时间（秒）。")]
        [SerializeField] private float definitionReadyTimeoutSeconds = 2.0f;

        [Header("Debug / Full Load")]
        [Tooltip("按一次进入全图加载模式（把所有 chunk 都加入可见集并逐帧刷新）；再按一次恢复正常相机中心流式模式。")]
        [SerializeField] private KeyCode toggleFullLoadKey = KeyCode.F;

        [Tooltip("全图加载模式下，每帧允许刷新多少个 chunk（避免一次性卡死）。0 表示沿用 refreshBudgetPerFrame。")]
        [SerializeField] private int fullLoadRefreshBudgetPerFrame = 16;

        // components (composition)
        private IMapStoreLoader _loader;
        private MapStoreBootstrapper _bootstrapper;
        private ChunkVisibilityCalculator _visibility;
        private MapRefreshScheduler _scheduler;
        private IL2dMapChunkRendererPool _rendererPool;
        private MapChunkPresenter _presenter;

        // state
        private TileCoord _lastCenterTile;
        private bool _hasLastCenterTile;
        private readonly List<long> _visibleTmp = new List<long>(128);
        private int _expectedVisibleCount;
        private int _refreshedThisBatch;
        private System.Diagnostics.Stopwatch _sw;

        private bool _loading;
        private bool _pullingDirty;
        private bool _fullLoadMode;
        private readonly List<long> _fullLoadKeys = new List<long>(1024);

        private float _nextFullLoadProgressLogTime;

        private async void Start()
        {
            try
            {
                if (root == null) root = transform;
                if (targetCamera == null) targetCamera = Camera.main;

                _sw = System.Diagnostics.Stopwatch.StartNew();

                _loader = new FileMapStoreLoader(sourceType == SourceType.Json
                    ? FileMapStoreLoader.SourceType.Json
                    : FileMapStoreLoader.SourceType.BinChunked);

                _bootstrapper = new MapStoreBootstrapper();
                _scheduler = new MapRefreshScheduler();

                _rendererPool = new L2dMapChunkRendererPool(maxChunkRendererPoolSize);
                if (prewarmChunkRendererCount > 0)
                    _rendererPool.Prewarm(prewarmChunkRendererCount, root);

                _presenter = new MapChunkPresenter(root, _rendererPool);

                await LoadFromFileAsync();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        private void Update()
        {
            // Step4：允许切换可视高度层（最小验证入口）
            if (Input.GetKeyDown(increaseVisibleHeightKey))
            {
                visibleHeightIndex++;
                ForceRefreshVisible();
            }
            else if (Input.GetKeyDown(decreaseVisibleHeightKey))
            {
                visibleHeightIndex = Mathf.Max(0, visibleHeightIndex - 1);
                ForceRefreshVisible();
            }

            if (Input.GetKeyDown(reloadKey))
            {
                _ = ReloadAsync();
            }

            if (Input.GetKeyDown(toggleFullLoadKey))
                ToggleFullLoadMode();

            if (!_fullLoadMode)
                UpdateVisible(force: false);

            _ = PullDirtyAsync();
            _ = PumpRefreshAsync();

            if (_expectedVisibleCount > 0 && _refreshedThisBatch >= _expectedVisibleCount)
            {
                _expectedVisibleCount = 0;
                _sw?.Stop();
                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] FIRST SCREEN READY. Elapsed={_sw?.ElapsedMilliseconds} ms");
            }

            if (_fullLoadMode && Time.unscaledTime >= _nextFullLoadProgressLogTime && _expectedVisibleCount > 0)
            {
                _nextFullLoadProgressLogTime = Time.unscaledTime + 0.5f;
                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Full-load progress: {_refreshedThisBatch}/{_expectedVisibleCount} refreshed. budgetPerFrame={(fullLoadRefreshBudgetPerFrame > 0 ? fullLoadRefreshBudgetPerFrame : refreshBudgetPerFrame)}");
            }
        }

        private void ForceRefreshVisible()
        {
            if (_visibility == null) return;
            _visibility.GetCurrentVisibleKeys(_visibleTmp);
            for (var i = 0; i < _visibleTmp.Count; i++)
                _scheduler.OnChunkDirty(_visibleTmp[i]);

            Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] visibleHeightIndex={visibleHeightIndex} -> enqueue refresh for visible chunks.");
        }

        private void UpdateVisible(bool force)
        {
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def == null) return;
            if (targetCamera == null) return;
            if (_visibility == null) return;

            if (!CameraCenterTileResolver.TryGetCenterTile(targetCamera, demoTileWorldSize, def.Grid.TileCountX, def.Grid.TileCountY,
                    out var centerTile))
                return;

            if (!force && _hasLastCenterTile)
            {
                var dx = Math.Abs(centerTile.TileX - _lastCenterTile.TileX);
                var dy = Math.Abs(centerTile.TileY - _lastCenterTile.TileY);
                var th = Mathf.Max(1, cameraTileUpdateThreshold);
                if (dx < th && dy < th) return;
            }

            _lastCenterTile = centerTile;
            _hasLastCenterTile = true;

            var diff = _visibility.Update(centerTile);

            // removed -> release renderers (optional)
            if (destroyRenderersOutsideVisible && diff.Removed != null)
            {
                for (var i = 0; i < diff.Removed.Length; i++)
                {
                    var key = diff.Removed[i];
                    _scheduler.OnVisibleRemoved(key);
                    _presenter.Release(key);
                }
            }
            else if (diff.Removed != null)
            {
                for (var i = 0; i < diff.Removed.Length; i++)
                    _scheduler.OnVisibleRemoved(diff.Removed[i]);
            }

            // added -> must refresh at least once
            if (diff.Added != null)
            {
                for (var i = 0; i < diff.Added.Length; i++)
                    _scheduler.OnVisibleAdded(diff.Added[i]);
            }
        }

        private async Task PullDirtyAsync()
        {
            if (_pullingDirty) return;
            _pullingDirty = true;

            try
            {
                var dirty = await MapServer.Instance.Submit(new FlushDirtyChunksWithMaskInstruction());
                if (dirty == null || dirty.Length == 0) return;

                var limit = dirtyPullLimit;
                var n = (limit > 0 && dirty.Length > limit) ? limit : dirty.Length;

                for (var i = 0; i < n; i++)
                {
                    var (key, mask) = dirty[i];

                    // 全图模式：所有 chunk 都认为可见（避免被 _visibility 拦截导致 dirty 刷新丢失）
                    if (!_fullLoadMode)
                    {
                        if (_visibility == null || !_visibility.IsVisible(key))
                            continue;
                    }

                    _scheduler.OnChunkDirty(key, mask);
                }
            }
            finally
            {
                _pullingDirty = false;
            }
        }

        private void ToggleFullLoadMode()
        {
            _fullLoadMode = !_fullLoadMode;

            if (_fullLoadMode)
            {
                _nextFullLoadProgressLogTime = 0f;
                ForceAllChunksVisibleAndRefresh();
                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Full-load mode ON. budgetPerFrame={(fullLoadRefreshBudgetPerFrame > 0 ? fullLoadRefreshBudgetPerFrame : refreshBudgetPerFrame)}. Press {toggleFullLoadKey} again to restore streaming mode.");
            }
            else
            {
                // 退出全图模式：严格释放全图模式期间创建/持有的 renderer，并停止后续刷新
                if (destroyRenderersOutsideVisible)
                {
                    for (var i = 0; i < _fullLoadKeys.Count; i++)
                        _presenter.Release(_fullLoadKeys[i]);
                }

                for (var i = 0; i < _fullLoadKeys.Count; i++)
                    _scheduler.OnVisibleRemoved(_fullLoadKeys[i]);

                _fullLoadKeys.Clear();

                // 恢复：重新计算当前相机中心的可见集，并刷新
                _hasLastCenterTile = false;
                UpdateVisible(force: true);
                ForceRefreshVisible();
                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Full-load mode OFF (streaming mode restored). Press {toggleFullLoadKey} to full-load again.");
            }
        }

        private void ForceAllChunksVisibleAndRefresh()
        {
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def == null)
            {
                Debug.LogWarning("[L2dMapFileLoadAndRenderControllerV1] No definition; cannot full-load.");
                return;
            }

            var cs = def.Grid.ChunkSize;
            var chunkCountX = (def.Grid.TileCountX + cs - 1) / cs;
            var chunkCountY = (def.Grid.TileCountY + cs - 1) / cs;

            _fullLoadKeys.Clear();
            _fullLoadKeys.Capacity = Math.Max(_fullLoadKeys.Capacity, chunkCountX * chunkCountY);

            for (var cy = 0; cy < chunkCountY; cy++)
            for (var cx = 0; cx < chunkCountX; cx++)
                _fullLoadKeys.Add(L2dMapStore.Pack(cx, cy));

            // 全图模式下的“可见性判断”：最简单可靠的做法是不做过滤（PullDirty 已处理）。
            // 但 ForceRefreshVisible/其它逻辑读 _visibility 时需要非 null。
            _visibility = _visibility ?? new ChunkVisibilityCalculator(cs, chunkRadius);

            _expectedVisibleCount = _fullLoadKeys.Count;
            _refreshedThisBatch = 0;

            for (var i = 0; i < _fullLoadKeys.Count; i++)
                _scheduler.OnVisibleAdded(_fullLoadKeys[i]);

            Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Full visible set prepared: chunks={_fullLoadKeys.Count} (grid {chunkCountX}x{chunkCountY}).");
        }

        private async Task PumpRefreshAsync()
        {
            var budget = _fullLoadMode
                ? Mathf.Max(1, fullLoadRefreshBudgetPerFrame > 0 ? fullLoadRefreshBudgetPerFrame : refreshBudgetPerFrame)
                : Mathf.Max(1, refreshBudgetPerFrame);
            var tmp = new (long key, L2dMapDirtyMask mask)[budget];
            var n = _scheduler.Dequeue(budget, tmp);
            if (n <= 0) return;

            for (var i = 0; i < n; i++)
            {
                var (key, mask) = tmp[i];
                L2dMapStore.Unpack(key, out var cx, out var cy);

                // 1) Terrain/Height -> 刷新贴图
                if ((mask & (L2dMapDirtyMask.Terrain | L2dMapDirtyMask.Height)) != 0)
                {
                    await _presenter.RefreshAsync(cx, cy, visibleHeightIndex);
                    _refreshedThisBatch++;
                }

                // 2) Weather -> 更新 chunk tint
                if ((mask & L2dMapDirtyMask.Weather) != 0)
                {
                    await _presenter.RefreshWeatherAsync(cx, cy);
                }

                // 3) Objects -> 更新对象小方块
                if ((mask & L2dMapDirtyMask.Objects) != 0)
                {
                    await _presenter.RefreshObjectsAsync(cx, cy, demoTileWorldSize);
                }
            }

            if (_fullLoadMode && _expectedVisibleCount > 0 && _refreshedThisBatch >= _expectedVisibleCount)
            {
                // 一次性完成提示（避免刷屏，只在跨过阈值时打印）
                _expectedVisibleCount = 0;
                Debug.Log("[L2dMapFileLoadAndRenderControllerV1] Full-load finished: all chunks refreshed.");
            }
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

        private void OnDestroy()
        {
            // 场景退出/脚本销毁时，回收池中空闲对象，避免编辑器中残留无主 GameObject
            _rendererPool?.Clear();
        }

        /// <summary>
        /// 供外部（例如 GeoGenStageAFileBuilder）调用：重新从文件加载并替换服务侧 Store。
        /// </summary>
        public Task ReloadAsync() => LoadFromFileAsync(resetCamera: false);

        private async Task LoadFromFileAsync(bool resetCamera = true)
        {
            if (_loading) return;
            _loading = true;

            try
            {
                var path = Path.Combine(Application.persistentDataPath, fileName);
                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Load store from {sourceType}: {path}");

                if (!File.Exists(path))
                {
                    Debug.LogWarning($"[L2dMapFileLoadAndRenderControllerV1] File not found: {path}. " +
                                     "If you're using GeoGen Stage A workflow, run GeoGenStageAFileBuilder (press G) to generate it first.");
                    return;
                }

                // 1) load store (background)
                var store = await _loader.LoadAsync(path);

                // 2) replace store in service
                await _bootstrapper.ReplaceStoreAsync(store);

                // 2.1) apply GeoGen meta from binary (if any)
                await MapServer.Instance.Submit(new L2dMap.GeoGen.ApplyGeoGenMetaFromLastLoadedBinaryInstruction());

                // 3) wait definition ready (strict)
                await WaitDefinitionReadyStrictAsync(definitionReadyTimeoutSeconds);

                // 4) re-init visibility calculator now that definition exists
                var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                var cs = def?.Grid.ChunkSize ?? 32;
                _visibility = new ChunkVisibilityCalculator(cs, chunkRadius);

                if (resetCamera)
                    FocusCameraToOriginChunk();

                // 5) force visible calculation and refresh visible
                _hasLastCenterTile = false;
                UpdateVisible(force: true);
                ForceRefreshVisible();

                _visibility.GetCurrentVisibleKeys(_visibleTmp);
                _expectedVisibleCount = _visibleTmp.Count;
                _refreshedThisBatch = 0;
                foreach (var key in _visibleTmp)
                    _scheduler.OnVisibleAdded(key);

                Debug.Log($"[L2dMapFileLoadAndRenderControllerV1] Store loaded. visibleRadius={chunkRadius}. Press {reloadKey} to reload.");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
            finally
            {
                _loading = false;
            }
        }

        private async Task WaitDefinitionReadyStrictAsync(float timeoutSeconds)
        {
            var start = Time.realtimeSinceStartup;
            var delayMs = 10;

            while (true)
            {
                try
                {
                    await MapServer.Instance.Submit(new WaitForDefinitionReadyOrThrowInstruction());
                    return;
                }
                catch (InvalidOperationException)
                {
                    // not ready -> retry
                }

                if (Time.realtimeSinceStartup - start > Mathf.Max(0.1f, timeoutSeconds))
                    throw new TimeoutException($"[L2dMapFileLoadAndRenderControllerV1] Definition not ready within {timeoutSeconds:F2}s. " +
                                               "Check that UnityMapServerHost is installed and Pump is running.");

                await Task.Delay(delayMs);
                delayMs = Mathf.Min(delayMs * 2, 200);
            }
        }
    }
}
