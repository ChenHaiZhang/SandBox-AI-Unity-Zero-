using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// Unity 表现层：负责 chunk renderer 的创建/销毁/刷新。
    ///
    /// V1.1(迁移 Step5)：
    /// - 通过 <see cref="IL2dMapChunkRendererPool"/> 复用 renderer。
    /// - Presenter 自身只维护“chunkKey -> renderer”的映射，不直接 Instantiate / Destroy。
    /// </summary>
    public sealed class MapChunkPresenter
    {
        private readonly Transform _root;
        private readonly IL2dMapChunkRendererPool _pool;
        private readonly Dictionary<long, L2dMapChunkRenderer> _renderers = new Dictionary<long, L2dMapChunkRenderer>();
        private readonly MapWeatherPresenter _weather = new MapWeatherPresenter();
        private readonly Dictionary<long, MapObjectsPresenter> _objects = new Dictionary<long, MapObjectsPresenter>();

        public MapChunkPresenter(Transform root, IL2dMapChunkRendererPool pool)
        {
            _root = root;
            _pool = pool;
        }

        public bool TryGet(long key, out L2dMapChunkRenderer r) => _renderers.TryGetValue(key, out r);

        /// <summary>
        /// 刷新指定 chunk。
        /// - 若还没有 renderer，则从 pool Acquire 并 Init。
        /// - 一帧内可被多次调用（调度器已做去重，但你也可以在外层做更严格约束）。
        /// </summary>
        public async Task RefreshAsync(int cx, int cy)
        {
            await RefreshAsync(cx, cy, visibleHeightIndex: 0);
        }

        /// <summary>
        /// 新版：刷新指定 chunk，并指定用于渲染的可视高度层索引。
        /// </summary>
        public async Task RefreshAsync(int cx, int cy, int visibleHeightIndex)
        {
            var key = L2dMapStore.Pack(cx, cy);
            if (!_renderers.TryGetValue(key, out var r) || r == null)
            {
                r = _pool != null ? _pool.Acquire(_root) : CreateFallback(_root);

                var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
                var cs = def?.Grid.ChunkSize ?? 32;
                r.Init(cx, cy, cs);
                r.gameObject.name = $"Chunk_{cx}_{cy}";

                // 关键：为每个 chunk 实例化一份 material，避免后续 weather tint 串到所有 chunk。
                var mr = r.GetComponent<MeshRenderer>();
                if (mr != null && mr.sharedMaterial != null)
                    mr.material = new Material(mr.sharedMaterial);

                _renderers[key] = r;
            }

            // Step4：优先走 slice 刷新（按指定 heightIndex）。
            await r.RefreshAsync(visibleHeightIndex, useSlice: true);
        }

        public async Task RefreshWeatherAsync(int cx, int cy)
        {
            var key = L2dMapStore.Pack(cx, cy);
            if (!_renderers.TryGetValue(key, out var r) || r == null)
                return;

            var weather = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkWeatherCopy(cx, cy));
            var tint = _weather.EvaluateChunkTint(weather);
            _weather.ApplyTint(r, tint);
        }

        public async Task RefreshObjectsAsync(int cx, int cy, float tileWorldSize)
        {
            var key = L2dMapStore.Pack(cx, cy);
            if (!_renderers.TryGetValue(key, out var r) || r == null)
                return;

            var snapshot = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkObjectsCopy(cx, cy));

            if (!_objects.TryGetValue(key, out var presenter) || presenter == null)
            {
                presenter = new MapObjectsPresenter();
                _objects[key] = presenter;
            }

            presenter.SyncChunkObjects(r.transform, tileWorldSize, snapshot);
        }

        /// <summary>
        /// 释放一个可见集外的 chunk renderer。
        ///
        /// 注意：
        /// - “服务侧 store”并不会因为不可见而清掉。
        /// - 这里只影响表现层对象。
        /// </summary>
        public void Release(long key)
        {
            if (_objects.TryGetValue(key, out var op))
            {
                op?.ClearAll();
                _objects.Remove(key);
            }

            if (_renderers.TryGetValue(key, out var r) && r != null)
                _pool?.Release(r);

            _renderers.Remove(key);
        }

        private static L2dMapChunkRenderer CreateFallback(Transform root)
        {
            var go = new GameObject("Chunk_Fallback");
            if (root != null)
                go.transform.SetParent(root, worldPositionStays: false);
            return go.AddComponent<L2dMapChunkRenderer>();
        }
    }
}
