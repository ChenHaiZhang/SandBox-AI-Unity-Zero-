using System;
using System.Collections.Generic;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenerationStageBHydrologyInstruction（Stage B / V1 最小版）：
    /// 
    /// 从 Stage A 的 Elevation 函数（同一套 deterministic EvaluateElevation01）推导水文调试层：
    /// - FlowDirection（每 tile 指向 8 邻域中最低的那个）
    /// - FlowAccumulation（上游汇入 tile 计数）
    /// - RiverMask：accum >= threshold 的 tile 标成河道
    /// 
    /// 输出：写入 TerrainHeightLayers[writeRiverMaskHeightIndex]
    /// - 0：非河道（背景黑/深色）
    /// - 255：河道（作为高对比调试）
    /// 
    /// 设计取舍：
    /// - 先不做 FillSinks（填洼）与湖泊；因此可能出现少量“内流盆地/河道中断”。
    /// - 先保证可跑 + 可视化 + 可调阈值；后续逐步真实化。
    /// </summary>
    public readonly struct GeoGenerationStageBHydrologyInstruction : MapServerCore.IInstruction
    {
        private readonly int _seed;
        private readonly GeoGenConfig _stageA;
        private readonly GeoGenHydrologyConfig _cfg;

        public GeoGenerationStageBHydrologyInstruction(int seed, GeoGenConfig stageAConfig, GeoGenHydrologyConfig hydrologyConfig)
        {
            _seed = seed;
            _stageA = stageAConfig ?? throw new ArgumentNullException(nameof(stageAConfig));
            _cfg = hydrologyConfig ?? throw new ArgumentNullException(nameof(hydrologyConfig));
        }

        public void Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

            var tileCountX = def.Grid.TileCountX;
            var tileCountY = def.Grid.TileCountY;
            var cs = def.Grid.ChunkSize;

            // 1) 生成 elevation（全图 float）
            var elevRaw = new float[tileCountX * tileCountY];
            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
                elevRaw[y * tileCountX + x] = EvaluateElevation01(x, y, tileCountX, tileCountY, _seed, _stageA);

            var sea = Clamp01(_cfg.seaLevel01);

            // 1.1) FillSinks（可选）：降低断流
            var elev = _cfg.enableFillSinks
                ? GeoHydrologyUtils.FillSinks01(elevRaw, tileCountX, tileCountY, sea, epsilon: _cfg.fillSinksEpsilon)
                : elevRaw;

            // 2) Flow direction：每个 tile 指向 8 邻域中最低的那个（若无更低者 -> -1）
            // 我们将 direction 编码为 index offset（0..7）或 -1。
            var dir = new sbyte[tileCountX * tileCountY];
            Array.Fill(dir, (sbyte)-1);

            for (var y = 0; y < tileCountY; y++)
            {
                for (var x = 0; x < tileCountX; x++)
                {
                    var idx = y * tileCountX + x;

                    if (!_cfg.includeOceanTiles && elev[idx] < sea)
                    {
                        dir[idx] = -1;
                        continue;
                    }

                    var bestE = elev[idx];
                    var bestDir = (sbyte)-1;

                    // 8 neighbors
                    for (sbyte d = 0; d < 8; d++)
                    {
                        var (nx, ny) = NeighborOf(x, y, d, tileCountX, tileCountY);
                        if (nx < 0) continue;

                        var nIdx = ny * tileCountX + nx;
                        var ne = elev[nIdx];
                        if (ne < bestE)
                        {
                            bestE = ne;
                            bestDir = d;
                        }
                    }

                    dir[idx] = bestDir;
                }
            }

            // 3) 反向邻接（inEdges）：为每个 tile 收集“流向它的上游 tile 列表”
            var inEdges = new List<int>[tileCountX * tileCountY];
            for (var i = 0; i < inEdges.Length; i++)
                inEdges[i] = new List<int>(2);

            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
            {
                var idx = y * tileCountX + x;
                var d = dir[idx];
                if (d < 0) continue;

                var (nx, ny) = NeighborOf(x, y, d, tileCountX, tileCountY);
                if (nx < 0) continue;

                var nIdx = ny * tileCountX + nx;
                inEdges[nIdx].Add(idx);
            }

            // 4) 汇流累积：DFS + memo（带 cycle guard）
            var acc = new int[tileCountX * tileCountY];
            Array.Fill(acc, -1);
            var visiting = new byte[tileCountX * tileCountY];

            int DfsAcc(int idx)
            {
                if (acc[idx] >= 0) return acc[idx];
                if (visiting[idx] == 1)
                {
                    // cycle（理论上通过严格下降不会有，但浮点相等/平地可能导致环；这里保底）
                    acc[idx] = 1;
                    return 1;
                }

                visiting[idx] = 1;
                var sum = 1;
                var ups = inEdges[idx];
                for (var i = 0; i < ups.Count; i++)
                    sum += DfsAcc(ups[i]);
                visiting[idx] = 2;

                acc[idx] = sum;
                return sum;
            }

            for (var i = 0; i < acc.Length; i++)
                _ = DfsAcc(i);

            // B.7/B.8: inject lake outflow into accumulation (using outflow debug layer)
            if (_cfg.injectLakeOutflowToAccumulation)
            {
                var hIdx = Math.Max(0, _cfg.lakeOutflowDebugHeightIndex);
                var mark = _cfg.lakeConfluenceValue;

                var weightPerTile = Math.Max(1, _cfg.lakeOutflowInjectionWeight);

                // ★ B 阶段收尾：从服务侧单一真源读取 lakesConfig，保证与湖泊层生成一致
                var lakesCfg = server.Services.GeoGenConfig.Get().lakes ?? new GeoGenLakesConfig();

                var map = new GeoGenerationLakeConfluenceAreasInstruction(_seed, _stageA, _cfg, lakesCfg, hIdx, mark)
                    .Execute(server);

                foreach (var kv in map)
                {
                    var idx = kv.Key;
                    if ((uint)idx >= (uint)acc.Length) continue;

                    if (!_cfg.includeOceanTiles && elev[idx] < sea)
                        continue;

                    var area = Math.Max(1, kv.Value);
                    long add = (long)area * weightPerTile;
                    long sum = (long)acc[idx] + add;
                    if (sum > int.MaxValue) sum = int.MaxValue;
                    acc[idx] = (int)sum;
                }
            }

            // 5) 写回 RiverMask 到 height layer
            var outH = Math.Max(0, _cfg.writeRiverMaskHeightIndex);
            var threshold = Math.Max(1, _cfg.riverAccumulationThreshold);

            // 逐 chunk 写入，复用 chunk 的 byte[] 存储
            var chunkCountX = (tileCountX + cs - 1) / cs;
            var chunkCountY = (tileCountY + cs - 1) / cs;
            for (var cy = 0; cy < chunkCountY; cy++)
            for (var cx = 0; cx < chunkCountX; cx++)
            {
                var chunk = svc.Store.GetOrCreateChunk(cx, cy);
                var layer = chunk.TerrainHeightLayers.GetOrCreate(outH);

                for (var ly = 0; ly < cs; ly++)
                {
                    var ty = cy * cs + ly;
                    for (var lx = 0; lx < cs; lx++)
                    {
                        var tx = cx * cs + lx;
                        var dstIdx = ly * cs + lx;

                        if ((uint)tx >= (uint)tileCountX || (uint)ty >= (uint)tileCountY)
                        {
                            layer.TerrainType[dstIdx] = 0;
                            continue;
                        }

                        var i = ty * tileCountX + tx;
                        if (!_cfg.includeOceanTiles && elev[i] < sea)
                        {
                            layer.TerrainType[dstIdx] = 0;
                            continue;
                        }

                        // 写入河道强度（0 / 255 / 中间值）
                        layer.TerrainType[dstIdx] = EncodeRiverStrengthByte(acc[i], threshold);
                    }
                }

                svc.MarkChunkDirty(cx, cy, L2dMapDirtyMask.Height);
            }
        }

        // ---------- helpers: neighbor + shared StageA elevation evaluation (copy) ----------

        private static (int x, int y) NeighborOf(int x, int y, sbyte dir, int tileCountX, int tileCountY)
        {
            // 0..7: E, W, N, S, NE, NW, SE, SW
            int nx;
            int ny;
            switch (dir)
            {
                case 0: nx = x + 1; ny = y; break;
                case 1: nx = x - 1; ny = y; break;
                case 2: nx = x; ny = y + 1; break;
                case 3: nx = x; ny = y - 1; break;
                case 4: nx = x + 1; ny = y + 1; break;
                case 5: nx = x - 1; ny = y + 1; break;
                case 6: nx = x + 1; ny = y - 1; break;
                case 7: nx = x - 1; ny = y - 1; break;
                default: return (-1, -1);
            }

            // X wrap, Y clamp
            if (nx < 0) nx += tileCountX;
            if (nx >= tileCountX) nx -= tileCountX;
            if (ny < 0 || ny >= tileCountY) return (-1, -1);

            return (nx, ny);
        }

        private static float EvaluateElevation01(int tileX, int tileY, int tileCountX, int tileCountY, int seed, GeoGenConfig cfg)
        {
            var u = (tileX + 0.5f) / tileCountX;
            var v = (tileY + 0.5f) / tileCountY;

            var warp = ValueNoise2D(u * 2.3f, v * 2.3f, seed ^ 0x51e3) * 0.5f;
            var ridgeAxis = (u + v * 0.35f + warp * 0.25f) * 6.0f;
            var ridge = 1.0f - MathF.Abs(MathF.Sin(ridgeAxis * MathF.PI));
            ridge = ridge * ridge;
            ridge *= Math.Max(0f, cfg.mountainStrength);

            var scale = Math.Max(0.0001f, cfg.noiseScale);
            var n = Fbm(u * scale, v * scale, seed ^ 0x1234, octaves: 5);
            n *= Math.Max(0f, cfg.noiseStrength);

            var lat = (v - 0.5f) * 2f;
            var latBias = (1f - MathF.Abs(lat));
            latBias *= cfg.latitudinalBias;

            var continent = ValueNoise2D(u * 0.85f, v * 0.85f, seed ^ 0x77aa);

            var e = 0.45f * continent + 0.35f * ridge + 0.20f * n + latBias;
            return Clamp01(e);
        }

        private static float Fbm(float x, float y, int seed, int octaves)
        {
            var sum = 0f;
            var amp = 0.5f;
            var freq = 1f;
            for (var i = 0; i < octaves; i++)
            {
                sum += ValueNoise2D(x * freq, y * freq, seed + i * 1013) * amp;
                freq *= 2f;
                amp *= 0.5f;
            }
            return sum;
        }

        private static float ValueNoise2D(float x, float y, int seed)
        {
            var ix = (int)MathF.Floor(x);
            var iy = (int)MathF.Floor(y);
            var fx = x - ix;
            var fy = y - iy;

            var a = Hash01(ix, iy, seed);
            var b = Hash01(ix + 1, iy, seed);
            var c = Hash01(ix, iy + 1, seed);
            var d = Hash01(ix + 1, iy + 1, seed);

            fx = SmoothStep(fx);
            fy = SmoothStep(fy);

            var ab = Lerp(a, b, fx);
            var cd = Lerp(c, d, fx);
            return Lerp(ab, cd, fy);
        }

        private static float Hash01(int x, int y, int seed)
        {
            unchecked
            {
                var h = seed;
                h ^= x * 374761393;
                h = (h << 13) | (int)((uint)h >> 19);
                h ^= y * 668265263;
                h *= 1274126177;

                var u = (uint)h;
                return (u & 0x00FFFFFFu) / 16777215f;
            }
        }

        private static float SmoothStep(float t) => t * t * (3f - 2f * t);
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

        private static byte EncodeRiverStrengthByte(int accumulation, int threshold)
        {
            if (accumulation < threshold) return 0;

            // 让强度随 log 增长，避免主干河“一条线”的对比过弱。
            var t = MathF.Log(accumulation) - MathF.Log(threshold);
            t = t / 3.5f; // 粗略归一化（可后续参数化）
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;

            // 映射到 [80..255]，确保支流也可见
            var v = 80 + (int)(t * 175f);
            if (v < 80) v = 80;
            if (v > 255) v = 255;
            return (byte)v;
        }
    }
}
