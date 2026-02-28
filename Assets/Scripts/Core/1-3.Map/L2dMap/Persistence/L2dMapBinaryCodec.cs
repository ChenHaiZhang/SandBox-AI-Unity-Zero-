using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace L2dMap
{
    /// <summary>
    /// L2dMapBinaryCodec：
    /// 
    /// BinChunked 容器：
    /// - Header（固定长度）
    /// - Definition
    /// - ChunkIndex（chunkX,chunkY -> offset,length）
    /// - ChunkData（每块独立 data 段）
    /// 
    /// 本文件的关键设计点：
    /// - ChunkData 使用 TLV(tag-length-value) 结构，便于未来添加新 Layer/字段而不破坏旧文件。
    /// - 读取端遇到未知 tag 可跳过（前向兼容）。
    /// - 同时兼容旧版 chunk 数据（只有 terrainLength + terrainBytes），用于平滑迁移。
    /// 
    /// 注意：
    /// - little-endian（BinaryWriter/BinaryReader 默认）。
    /// - 先不做压缩/CRC/加密；后续可通过 Flags + Tag 扩展。
    /// </summary>
    public static class L2dMapBinaryCodec
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("L2DM");

        public enum PayloadType : byte
        {
            JsonFull = 0,
            BinFull = 1,
            BinChunked = 2,
        }

        /// <summary>
        /// ChunkData 的 tag。
        /// 
        /// 约定：
        /// - 0 预留。
        /// - 读端若不认识 tag：按 length 跳过。
        /// </summary>
        private enum ChunkTag : byte
        {
            TerrainV1 = 1, // 旧版：terrainLength(int) + terrainBytes

            // 新版：多层/多字段请用更明确的 tag。
            TerrainHeightLayersV1 = 2,
            WeatherV1 = 3,
            ObjectsV1 = 4,
        }

        public static void WriteBinChunked(Stream stream, L2dMapStore store)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (store == null) throw new ArgumentNullException(nameof(store));
            var def = store.Definition ?? throw new InvalidOperationException("store has no definition");

            using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

            // ---- Header (简化版) ----
            bw.Write(Magic);              // 4
            bw.Write((ushort)2);          // ContainerVersion (v2: definition extended with optional GeoGen meta)
            bw.Write((ushort)0);          // Flags (暂不使用)
            bw.Write((byte)PayloadType.BinChunked);
            bw.Write((long)0);            // PayloadLength 占位（可选）

            var payloadStart = stream.Position;

            // ---- Definition ----
            WriteDefinition(bw, def);

            // ---- Chunk index ----
            var chunks = store.Chunks;
            bw.Write(chunks.Count);

            var indexRecords = new List<(long key, long indexPos)>(chunks.Count);
            foreach (var kv in chunks)
            {
                L2dMapStore.Unpack(kv.Key, out var cx, out var cy);
                bw.Write(cx);
                bw.Write(cy);

                var indexPos = stream.Position;
                bw.Write((long)0); // offset
                bw.Write(0);       // length

                indexRecords.Add((kv.Key, indexPos));
            }

            // ---- Chunk data ----
            foreach (var rec in indexRecords)
            {
                var chunk = chunks[rec.key];
                var offset = stream.Position - payloadStart;

                // Terrain（兼容旧数据）
                WriteTagTerrainV1(bw, chunk.TerrainType);

                // New: three layers (optional; only write if has meaningful data)
                WriteTagTerrainHeightLayersV1IfAny(bw, chunk);
                WriteTagWeatherV1IfAny(bw, chunk);
                WriteTagObjectsV1IfAny(bw, chunk);

                var end = stream.Position;
                var length = (int)(end - (payloadStart + offset));

                // 回填 offset/length
                var cur = stream.Position;
                stream.Position = rec.indexPos;
                bw.Write(offset);
                bw.Write(length);
                stream.Position = cur;
            }

            // 回填 PayloadLength
            var payloadEnd = stream.Position;
            var payloadLen = payloadEnd - payloadStart;
            var afterHeaderPos = 4 + sizeof(ushort) + sizeof(ushort) + sizeof(byte);
            stream.Position = afterHeaderPos;
            bw.Write(payloadLen);
            stream.Position = payloadEnd;
        }

        public static L2dMapStore Read(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            var magic = br.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
                throw new InvalidOperationException("Invalid magic");

            var containerVersion = br.ReadUInt16();
            _ = containerVersion;
            _ = br.ReadUInt16(); // flags
            var payloadType = (PayloadType)br.ReadByte();
            var payloadLen = br.ReadInt64();
            _ = payloadLen;

            var payloadStart = stream.Position;

            if (payloadType != PayloadType.BinChunked)
                throw new NotSupportedException($"PayloadType {payloadType} not supported in this codec yet");

            var def = ReadDefinition(br, containerVersion, out var geoGenMetaJson);
            var store = new L2dMapStore();
            store.SetDefinition(def);

            // 可选：把 meta 暂挂到 store 的 tag（目前 store 没有 metadata 字段，这里先用静态挂钩由服务层处理）
            L2dMapBinaryMetaCache.LastLoadedGeoGenMetaJson = geoGenMetaJson;

            var chunkCount = br.ReadInt32();
            var indices = new (int cx, int cy, long offset, int length)[chunkCount];
            for (var i = 0; i < chunkCount; i++)
            {
                var cx = br.ReadInt32();
                var cy = br.ReadInt32();
                var offset = br.ReadInt64();
                var length = br.ReadInt32();
                indices[i] = (cx, cy, offset, length);
            }

            foreach (var idx in indices)
            {
                stream.Position = payloadStart + idx.offset;

                // 向后兼容：旧版 chunk data 的布局是 terrainLength + terrainBytes。
                // 新版是 TLV(tag+len+payload)。
                // 这里采用“探测策略”：
                // - 先读取 1 byte 作为 tagCandidate
                // - 如果它是已知 tag，则按 TLV 读完整 chunk
                // - 否则回退到旧版读取方式
                var startPos = stream.Position;
                var tagCandidate = br.ReadByte();
                stream.Position = startPos;

                if (IsKnownTag(tagCandidate))
                {
                    ReadChunkTlv(br, store, idx.cx, idx.cy, idx.length);
                }
                else
                {
                    // 旧版
                    _ = br.ReadInt32(); // terrain length
                    var bytes = br.ReadBytes(def.Grid.ChunkSize * def.Grid.ChunkSize);
                    var chunk = store.GetOrCreateChunk(idx.cx, idx.cy);
                    Buffer.BlockCopy(bytes, 0, chunk.TerrainType, 0, bytes.Length);
                }
            }

            return store;
        }

        // ----------------- TLV helpers -----------------

        private static bool IsKnownTag(byte tag)
            => tag == (byte)ChunkTag.TerrainV1
            || tag == (byte)ChunkTag.TerrainHeightLayersV1
            || tag == (byte)ChunkTag.WeatherV1
            || tag == (byte)ChunkTag.ObjectsV1;

        private static void WriteTagHeader(BinaryWriter bw, ChunkTag tag, int payloadLength)
        {
            bw.Write((byte)tag);
            bw.Write(payloadLength);
        }

        private static void WriteTagTerrainV1(BinaryWriter bw, byte[] terrainType)
        {
            if (terrainType == null) throw new ArgumentNullException(nameof(terrainType));

            // payload = terrainLength(int) + terrainBytes
            var payloadLen = sizeof(int) + terrainType.Length;
            WriteTagHeader(bw, ChunkTag.TerrainV1, payloadLen);

            bw.Write(terrainType.Length);
            bw.Write(terrainType);
        }

        private static void WriteTagTerrainHeightLayersV1IfAny(BinaryWriter bw, L2dMapChunk chunk)
        {
            if (bw == null) throw new ArgumentNullException(nameof(bw));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            var layers = chunk.TerrainHeightLayers?.Layers;
            if (layers == null || layers.Count == 0)
                return;

            // 过滤掉“全 0 的层”，避免无意义膨胀
            var nonEmpty = new List<TerrainHeightLayer>(layers.Count);
            for (var i = 0; i < layers.Count; i++)
            {
                var lt = layers[i];
                if (lt?.TerrainType == null || lt.TerrainType.Length == 0)
                    continue;

                if (!IsAllZero(lt.TerrainType))
                    nonEmpty.Add(lt);
            }

            if (nonEmpty.Count == 0)
                return;

            // payload = layerCount(int) + foreach(layer){ heightIndex(int) + dataLen(int) + bytes }
            var payloadLen = sizeof(int);
            for (var i = 0; i < nonEmpty.Count; i++)
                payloadLen += sizeof(int) + sizeof(int) + nonEmpty[i].TerrainType.Length;

            WriteTagHeader(bw, ChunkTag.TerrainHeightLayersV1, payloadLen);

            bw.Write(nonEmpty.Count);
            for (var i = 0; i < nonEmpty.Count; i++)
            {
                bw.Write(nonEmpty[i].HeightIndex);
                bw.Write(nonEmpty[i].TerrainType.Length);
                bw.Write(nonEmpty[i].TerrainType);
            }
        }

        private static void WriteTagWeatherV1IfAny(BinaryWriter bw, L2dMapChunk chunk)
        {
            if (bw == null) throw new ArgumentNullException(nameof(bw));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            var w = chunk.Weather;
            if (w == null) return;

            // 默认全 0时不写，避免膨胀
            if (IsAllZero(w.TemperatureC_x10) && IsAllZero(w.WeatherType) && IsAllZero(w.WindDir256))
                return;

            // payload = tileCount(int) + temperature(short[]) + weatherType(byte[]) + windDir(byte[])
            var tileCount = w.TileCount;
            var payloadLen = sizeof(int)
                             + sizeof(short) * tileCount
                             + sizeof(byte) * tileCount
                             + sizeof(byte) * tileCount;

            WriteTagHeader(bw, ChunkTag.WeatherV1, payloadLen);

            bw.Write(tileCount);
            for (var i = 0; i < tileCount; i++) bw.Write(w.TemperatureC_x10[i]);
            bw.Write(w.WeatherType);
            bw.Write(w.WindDir256);
        }

        private static void WriteTagObjectsV1IfAny(BinaryWriter bw, L2dMapChunk chunk)
        {
            if (bw == null) throw new ArgumentNullException(nameof(bw));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            var objs = chunk.Objects?.Objects;
            if (objs == null || objs.Count == 0)
                return;

            // payload = objectCount(int) + foreach(obj){ long + int + int + int + ushort + ushort + int }
            var payloadLen = sizeof(int) + objs.Count * (sizeof(long) + sizeof(int) * 4 + sizeof(ushort) * 2);

            WriteTagHeader(bw, ChunkTag.ObjectsV1, payloadLen);
            bw.Write(objs.Count);
            for (var i = 0; i < objs.Count; i++)
            {
                var o = objs[i];
                bw.Write(o.ObjectId);
                bw.Write(o.TypeId);
                bw.Write(o.TileX);
                bw.Write(o.TileY);
                bw.Write(o.HeightIndex);
                bw.Write(o.OffsetX);
                bw.Write(o.OffsetY);
            }
        }

        private static bool IsAllZero(byte[] bytes)
        {
            if (bytes == null) return true;
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] != 0) return false;
            return true;
        }

        private static bool IsAllZero(short[] values)
        {
            if (values == null) return true;
            for (var i = 0; i < values.Length; i++)
                if (values[i] != 0) return false;
            return true;
        }

        private static void ReadChunkTlv(BinaryReader br, L2dMapStore store, int chunkX, int chunkY, int chunkDataLength)
        {
            var def = store.Definition ?? throw new InvalidOperationException("No definition");
            var chunk = store.GetOrCreateChunk(chunkX, chunkY);

            var start = br.BaseStream.Position;
            var end = start + chunkDataLength;

            while (br.BaseStream.Position < end)
            {
                var tag = (ChunkTag)br.ReadByte();
                var payloadLen = br.ReadInt32();
                var payloadStart = br.BaseStream.Position;

                switch (tag)
                {
                    case ChunkTag.TerrainV1:
                    {
                        _ = br.ReadInt32(); // length
                        var bytes = br.ReadBytes(def.Grid.ChunkSize * def.Grid.ChunkSize);
                        Buffer.BlockCopy(bytes, 0, chunk.TerrainType, 0, bytes.Length);
                        break;
                    }

                    case ChunkTag.TerrainHeightLayersV1:
                    {
                        // payload = layerCount + foreach(heightIndex, dataLen, bytes)
                        var layerCount = br.ReadInt32();
                        chunk.TerrainHeightLayers.Clear();

                        for (var i = 0; i < layerCount; i++)
                        {
                            var heightIndex = br.ReadInt32();
                            var dataLen = br.ReadInt32();
                            if (dataLen != def.Grid.ChunkSize * def.Grid.ChunkSize)
                                throw new InvalidOperationException($"Invalid TerrainHeightLayer dataLen={dataLen} at chunk ({chunkX},{chunkY}).");

                            var bytes = br.ReadBytes(dataLen);
                            var layer = chunk.TerrainHeightLayers.GetOrCreate(heightIndex);
                            Buffer.BlockCopy(bytes, 0, layer.TerrainType, 0, bytes.Length);
                        }
                        break;
                    }

                    case ChunkTag.WeatherV1:
                    {
                        var tileCount = br.ReadInt32();
                        if (tileCount != def.Grid.ChunkSize * def.Grid.ChunkSize)
                            throw new InvalidOperationException($"Invalid Weather tileCount={tileCount} at chunk ({chunkX},{chunkY}).");

                        for (var i = 0; i < tileCount; i++)
                            chunk.Weather.TemperatureC_x10[i] = br.ReadInt16();

                        var wt = br.ReadBytes(tileCount);
                        Buffer.BlockCopy(wt, 0, chunk.Weather.WeatherType, 0, tileCount);

                        var wd = br.ReadBytes(tileCount);
                        Buffer.BlockCopy(wd, 0, chunk.Weather.WindDir256, 0, tileCount);
                        break;
                    }

                    case ChunkTag.ObjectsV1:
                    {
                        var objectCount = br.ReadInt32();
                        chunk.Objects.Clear();
                        for (var i = 0; i < objectCount; i++)
                        {
                            var o = new MapObjectTile
                            {
                                ObjectId = br.ReadInt64(),
                                TypeId = br.ReadInt32(),
                                TileX = br.ReadInt32(),
                                TileY = br.ReadInt32(),
                                HeightIndex = br.ReadInt32(),
                                OffsetX = br.ReadUInt16(),
                                OffsetY = br.ReadUInt16(),
                            };
                            chunk.Objects.Objects.Add(o);
                        }
                        break;
                    }

                    default:
                        // unknown tag: skip
                        br.BaseStream.Position = payloadStart + payloadLen;
                        break;
                }

                // 防御：强制跳到 payload 末尾
                br.BaseStream.Position = payloadStart + payloadLen;
            }

            // 防御：对齐到 end
            br.BaseStream.Position = end;
        }

        // ----------------- definition -----------------

        private static void WriteDefinition(BinaryWriter bw, L2dMapDefinition def)
        {
            // legacy v1 definition fields
            bw.Write(def.MapId);
            bw.Write(def.Name);
            bw.Write(def.ContentVersion);
            bw.Write(def.PlanetRadiusMeters);

            bw.Write(def.Grid.Zoom);
            bw.Write(def.Grid.TargetMetersPerTileAtEquator);
            bw.Write(def.Grid.EnforcePow2);
            bw.Write(def.Grid.TileCountX);
            bw.Write(def.Grid.TileCountY);
            bw.Write(def.Grid.ChunkSize);

            bw.Write((byte)def.Projection);
            bw.Write((byte)def.TileSchema.BaseLayer);

            // v2 extension: GeoGen meta json
            var meta = L2dMapBinaryMetaCache.CurrentGeoGenMetaJson as string;
            if (string.IsNullOrEmpty(meta))
            {
                bw.Write(0); // metaLength
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes((string)meta);
                bw.Write(bytes.Length);
                bw.Write(bytes);
            }
        }

        private static L2dMapDefinition ReadDefinition(BinaryReader br, ushort containerVersion, out string geoGenMetaJson)
        {
            var mapId = br.ReadString();
            var name = br.ReadString();
            var contentVersion = br.ReadInt32();
            var planetRadiusMeters = br.ReadDouble();

            var zoom = br.ReadInt32();
            var targetMeters = br.ReadDouble();
            var enforcePow2 = br.ReadBoolean();
            var tileCountX = br.ReadInt32();
            var tileCountY = br.ReadInt32();
            var chunkSize = br.ReadInt32();

            var projection = (ProjectionType)br.ReadByte();
            var baseLayer = (TileSchema.BaseLayerType)br.ReadByte();

            geoGenMetaJson = null;
            if (containerVersion >= 2)
            {
                var metaLen = br.ReadInt32();
                if (metaLen > 0)
                {
                    var bytes = br.ReadBytes(metaLen);
                    geoGenMetaJson = Encoding.UTF8.GetString(bytes);
                }
            }

            var grid = FixedMetersGridSpec.Create(planetRadiusMeters, zoom, targetMeters, enforcePow2, chunkSize);
            if (grid.TileCountX != tileCountX || grid.TileCountY != tileCountY)
                throw new InvalidOperationException("Grid mismatch in binary definition");

            var schema = baseLayer switch
            {
                TileSchema.BaseLayerType.TerrainTypeByte => TileSchema.MinimalTerrainByte(),
                TileSchema.BaseLayerType.TerrainTypeByte_HeightQ16 => TileSchema.TerrainByteHeightQ16(),
                _ => throw new NotSupportedException($"Unsupported base layer in file: {baseLayer}"),
            };

            return new L2dMapDefinition(mapId, name, contentVersion, planetRadiusMeters, grid, projection, schema);
        }
    }
}
