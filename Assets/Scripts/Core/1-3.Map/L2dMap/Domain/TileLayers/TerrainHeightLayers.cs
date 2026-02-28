using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// TerrainHeightLayers：一个 chunk 内的“高度层集合”。
    /// 
    /// 设计原因：
    /// - 支持 (x,y) 多高度层：用稀疏层集合表达，避免 3D 体素全量分配。
    /// - 提供 GetOrCreate/TryGet，减少 Service 侧逻辑复杂度。
    /// </summary>
    public sealed class TerrainHeightLayers
    {
        private readonly int _tileCount;
        private readonly List<TerrainHeightLayer> _layers = new List<TerrainHeightLayer>();

        public IReadOnlyList<TerrainHeightLayer> Layers => _layers;

        public TerrainHeightLayers(int tileCount)
        {
            if (tileCount <= 0) throw new ArgumentOutOfRangeException(nameof(tileCount));
            _tileCount = tileCount;
        }

        public bool TryGet(int heightIndex, out TerrainHeightLayer layer)
        {
            for (var i = 0; i < _layers.Count; i++)
            {
                if (_layers[i].HeightIndex == heightIndex)
                {
                    layer = _layers[i];
                    return true;
                }
            }

            layer = null;
            return false;
        }

        public TerrainHeightLayer GetOrCreate(int heightIndex)
        {
            if (TryGet(heightIndex, out var layer))
                return layer;

            layer = new TerrainHeightLayer(heightIndex, _tileCount);
            _layers.Add(layer);
            return layer;
        }

        public void Clear() => _layers.Clear();
    }
}
