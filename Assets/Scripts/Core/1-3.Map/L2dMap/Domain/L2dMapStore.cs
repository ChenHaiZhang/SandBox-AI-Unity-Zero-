using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// L2dMapStore：
    /// 
    /// 内存中的地图数据仓库（definition + chunks）。
    /// 
    /// 线程模型：
    /// - 该类型不做锁。
    /// - 正确用法是把它放在 MapServerCore 的 Services 中，由 Pump 单线程访问。
    /// </summary>
    public sealed class L2dMapStore
    {
        private L2dMapDefinition _definition;
        private readonly Dictionary<long, L2dMapChunk> _chunks = new Dictionary<long, L2dMapChunk>();

        public L2dMapDefinition Definition => _definition;

        public void SetDefinition(L2dMapDefinition definition)
        {
            _definition = definition ?? throw new ArgumentNullException(nameof(definition));
            _chunks.Clear();
        }

        public L2dMapChunk GetOrCreateChunk(int chunkX, int chunkY)
        {
            EnsureDefinition();

            var key = Pack(chunkX, chunkY);
            if (_chunks.TryGetValue(key, out var chunk))
                return chunk;

            chunk = new L2dMapChunk(chunkX, chunkY, _definition.Grid.ChunkSize);
            _chunks[key] = chunk;
            return chunk;
        }

        public bool TryGetChunk(int chunkX, int chunkY, out L2dMapChunk chunk)
        {
            EnsureDefinition();
            return _chunks.TryGetValue(Pack(chunkX, chunkY), out chunk);
        }

        public IReadOnlyDictionary<long, L2dMapChunk> Chunks => _chunks;

        private void EnsureDefinition()
        {
            if (_definition == null)
                throw new InvalidOperationException("L2dMapStore has no definition. Call SetDefinition first.");
        }

        public static long Pack(int x, int y) => ((long)x << 32) ^ (uint)y;
        public static void Unpack(long key, out int x, out int y)
        {
            x = (int)(key >> 32);
            y = (int)key;
        }
    }
}

