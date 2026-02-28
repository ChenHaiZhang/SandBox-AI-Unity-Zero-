﻿﻿// 注意：该文件由自动化修复流程更新。
// 目标：保证 L2dMapStreamingInstructions 在所有脚本编译单元中都可解析。
// 由于 Unity 脚本编译/IDE 索引可能对跨命名空间引用不稳定，
// 这里提供一个位于 L2dMap 命名空间内的稳定转发层。

using System;

namespace L2dMap
{
    /// <summary>
    /// L2dMapStreamingInstructions：
    /// 
    /// 服务侧指令集合：
    /// - UpsertChunkTerrain：写入 chunk 并标记 dirty
    /// - FlushDirtyChunks：取出并清空 dirty 列表（渲染侧据此刷新）
    /// </summary>
    public static class L2dMapStreamingInstructions
    {
        public readonly struct UpsertChunkTerrain : MapServerCore.IInstruction
        {
            private readonly int _chunkX;
            private readonly int _chunkY;
            private readonly byte[] _terrainBytes;

            public UpsertChunkTerrain(int chunkX, int chunkY, byte[] terrainBytes)
            {
                _chunkX = chunkX;
                _chunkY = chunkY;
                _terrainBytes = terrainBytes;
            }

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");
                var expected = def.Grid.ChunkSize * def.Grid.ChunkSize;

                if (_terrainBytes == null || _terrainBytes.Length != expected)
                    throw new ArgumentException($"Invalid terrainBytes length. Expected {expected}.", nameof(_terrainBytes));

                var chunk = svc.Store.GetOrCreateChunk(_chunkX, _chunkY);
                Buffer.BlockCopy(_terrainBytes, 0, chunk.TerrainType, 0, expected);
                svc.MarkChunkDirty(_chunkX, _chunkY);
            }
        }

        public readonly struct FlushDirtyChunks : MapServerCore.IInstruction<long[]>
        {
            public long[] Execute(MapServerCore server) => server.Services.L2dMap.FlushDirtyChunks();
        }

        /// <summary>
        /// 写入：更新指定 chunk 的某一 heightIndex 的 terrain 切片（byte[]），并标记 Terrain dirty。
        /// 
        /// 说明：
        /// - 新版渲染（Step4）默认使用 terrain slice（visibleHeightIndex）。
        /// - 因此我们需要一个写入入口把数据写进 TerrainHeightLayers。
        /// </summary>
        public readonly struct UpsertChunkTerrainHeightLayer : MapServerCore.IInstruction
        {
            private readonly int _chunkX;
            private readonly int _chunkY;
            private readonly int _heightIndex;
            private readonly byte[] _terrainBytes;

            public UpsertChunkTerrainHeightLayer(int chunkX, int chunkY, int heightIndex, byte[] terrainBytes)
            {
                _chunkX = chunkX;
                _chunkY = chunkY;
                _heightIndex = heightIndex;
                _terrainBytes = terrainBytes;
            }

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");
                var expected = def.Grid.ChunkSize * def.Grid.ChunkSize;

                if (_terrainBytes == null || _terrainBytes.Length != expected)
                    throw new ArgumentException($"Invalid terrainBytes length. Expected {expected}.", nameof(_terrainBytes));

                var chunk = svc.Store.GetOrCreateChunk(_chunkX, _chunkY);

                // 写入 slice 到指定高度层：不存在则创建。
                var layer = chunk.TerrainHeightLayers.GetOrCreate(_heightIndex);
                Buffer.BlockCopy(_terrainBytes, 0, layer.TerrainType, 0, expected);

                // 标记 dirty（layer mask 语义）
                svc.MarkChunkDirty(_chunkX, _chunkY, L2dMapDirtyMask.Height);
            }
        }

        /// <summary>
        /// 写入：更新指定 chunk 的天气层（tileCount=chunkSize*chunkSize）。
        /// </summary>
        public readonly struct UpsertChunkWeather : MapServerCore.IInstruction
        {
            private readonly int _chunkX;
            private readonly int _chunkY;
            private readonly short[] _temperatureCx10;
            private readonly byte[] _weatherType;
            private readonly byte[] _windDir256;

            public UpsertChunkWeather(int chunkX, int chunkY, short[] temperatureCx10, byte[] weatherType, byte[] windDir256)
            {
                _chunkX = chunkX;
                _chunkY = chunkY;
                _temperatureCx10 = temperatureCx10;
                _weatherType = weatherType;
                _windDir256 = windDir256;
            }

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");
                var expected = def.Grid.ChunkSize * def.Grid.ChunkSize;

                if (_temperatureCx10 == null || _temperatureCx10.Length != expected)
                    throw new ArgumentException($"Invalid temperatureCx10 length. Expected {expected}.", nameof(_temperatureCx10));
                if (_weatherType == null || _weatherType.Length != expected)
                    throw new ArgumentException($"Invalid weatherType length. Expected {expected}.", nameof(_weatherType));
                if (_windDir256 == null || _windDir256.Length != expected)
                    throw new ArgumentException($"Invalid windDir256 length. Expected {expected}.", nameof(_windDir256));

                var chunk = svc.Store.GetOrCreateChunk(_chunkX, _chunkY);
                Buffer.BlockCopy(_temperatureCx10, 0, chunk.Weather.TemperatureC_x10, 0, expected * sizeof(short));
                Buffer.BlockCopy(_weatherType, 0, chunk.Weather.WeatherType, 0, expected);
                Buffer.BlockCopy(_windDir256, 0, chunk.Weather.WindDir256, 0, expected);

                svc.MarkChunkDirty(_chunkX, _chunkY, L2dMapDirtyMask.Weather);
            }
        }

        /// <summary>
        /// 写入：Upsert 一个对象到指定 chunk。（若 objectId 已存在则更新，否则新增）
        /// </summary>
        public readonly struct UpsertChunkObject : MapServerCore.IInstruction
        {
            private readonly int _chunkX;
            private readonly int _chunkY;
            private readonly MapObjectTile _obj;

            public UpsertChunkObject(int chunkX, int chunkY, MapObjectTile obj)
            {
                _chunkX = chunkX;
                _chunkY = chunkY;
                _obj = obj;
            }

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                _ = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

                var chunk = svc.Store.GetOrCreateChunk(_chunkX, _chunkY);
                if (chunk.Objects == null)
                    throw new InvalidOperationException("Chunk objects layer is null");

                chunk.Objects.Upsert(_obj);
                svc.MarkChunkDirty(_chunkX, _chunkY, L2dMapDirtyMask.Objects);
            }
        }

        /// <summary>
        /// 写入：从指定 chunk 移除一个对象。
        /// </summary>
        public readonly struct RemoveChunkObject : MapServerCore.IInstruction
        {
            private readonly int _chunkX;
            private readonly int _chunkY;
            private readonly long _objectId;

            public RemoveChunkObject(int chunkX, int chunkY, long objectId)
            {
                _chunkX = chunkX;
                _chunkY = chunkY;
                _objectId = objectId;
            }

            public void Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                _ = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

                var chunk = svc.Store.GetOrCreateChunk(_chunkX, _chunkY);
                if (chunk.Objects == null)
                    throw new InvalidOperationException("Chunk objects layer is null");

                var removed = chunk.Objects.Remove(_objectId);
                if (removed)
                    svc.MarkChunkDirty(_chunkX, _chunkY, L2dMapDirtyMask.Objects);
            }
        }
    }
}
