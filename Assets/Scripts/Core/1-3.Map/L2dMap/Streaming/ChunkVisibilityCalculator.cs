using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// 纯 C# 的可见集计算器：给定中心 tile，计算 chunkRadius 范围内的可见 chunk 集合，并提供 Added/Removed 差量。
    ///
    /// 设计目标：
    /// - 将“相机/焦点移动 -> 哪些 chunk 应该显示”从 MonoBehaviour 中抽离。
    /// - 避免 renderer 管理与可见集算法耦合导致的 bug（例如：删除了旧块但未创建新块）。
    /// </summary>
    public sealed class ChunkVisibilityCalculator
    {
        private readonly int _chunkSize;
        private readonly int _chunkRadius;
        private readonly HashSet<long> _prev = new HashSet<long>();
        private readonly HashSet<long> _now = new HashSet<long>();

        public ChunkVisibilityCalculator(int chunkSize, int chunkRadius)
        {
            _chunkSize = Math.Max(1, chunkSize);
            _chunkRadius = Math.Max(0, chunkRadius);
        }

        public readonly struct Diff
        {
            public readonly long[] Added;
            public readonly long[] Removed;

            public Diff(long[] added, long[] removed)
            {
                Added = added;
                Removed = removed;
            }
        }

        public Diff Update(TileCoord centerTile)
        {
            _now.Clear();

            var centerCx = centerTile.TileX / _chunkSize;
            var centerCy = centerTile.TileY / _chunkSize;

            for (int dy = -_chunkRadius; dy <= _chunkRadius; dy++)
            for (int dx = -_chunkRadius; dx <= _chunkRadius; dx++)
            {
                var cx = centerCx + dx;
                var cy = centerCy + dy;
                _now.Add(L2dMapStore.Pack(cx, cy));
            }

            var added = new List<long>(Math.Max(16, _now.Count));
            foreach (var key in _now)
                if (!_prev.Contains(key))
                    added.Add(key);

            var removed = new List<long>(Math.Max(16, _prev.Count));
            foreach (var key in _prev)
                if (!_now.Contains(key))
                    removed.Add(key);

            _prev.Clear();
            foreach (var key in _now)
                _prev.Add(key);

            return new Diff(added.ToArray(), removed.ToArray());
        }

        public void GetCurrentVisibleKeys(List<long> dst)
        {
            if (dst == null) throw new ArgumentNullException(nameof(dst));
            dst.Clear();
            foreach (var key in _now)
                dst.Add(key);
        }

        public bool IsVisible(long key) => _now.Contains(key);
    }
}

