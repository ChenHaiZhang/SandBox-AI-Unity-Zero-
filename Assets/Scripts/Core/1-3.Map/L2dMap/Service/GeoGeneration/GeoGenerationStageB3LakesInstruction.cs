using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenerationStageB3LakesInstruction：
    /// 
    /// 最小湖泊层（调试用）：
    /// - 复用 Stage A elevation
    /// - 若 hydrologyConfig.enableFillSinks=true，则使用 FillSinks 得到 elevFilled
    /// - fillDelta = elevFilled - elevRaw
    /// - fillDelta 超过阈值 -> lake mask
    /// 
    /// 输出写入 TerrainHeightLayers[lakeHeightIndex]：
    /// - 0：非湖
    /// - 200..255：湖（强度随 fillDelta 变化）
    /// 
    /// 说明：
    /// - 这是“快速得到湖泊分布”的近似方法。
    /// - 后续可以进一步做连通域过滤（去噪点）、湖面平整、与河道连通等增强。
    /// </summary>
    public readonly struct GeoGenerationStageB3LakesInstruction : MapServerCore.IInstruction
    {
        private readonly int _seed;
        private readonly GeoGenConfig _stageA;
        private readonly GeoGenHydrologyConfig _hydrology;
        private readonly GeoGenLakesConfig _lakes;

        public GeoGenerationStageB3LakesInstruction(int seed, GeoGenConfig stageAConfig, GeoGenHydrologyConfig hydrologyConfig, GeoGenLakesConfig lakesConfig)
        {
            _seed = seed;
            _stageA = stageAConfig ?? throw new ArgumentNullException(nameof(stageAConfig));
            _hydrology = hydrologyConfig ?? throw new ArgumentNullException(nameof(hydrologyConfig));
            _lakes = lakesConfig ?? throw new ArgumentNullException(nameof(lakesConfig));
        }

        public void Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

            var tileCountX = def.Grid.TileCountX;
            var tileCountY = def.Grid.TileCountY;
            var cs = def.Grid.ChunkSize;

            var sea = Clamp01(_hydrology.seaLevel01);

            // raw elevation
            var elevRaw = new float[tileCountX * tileCountY];
            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
                elevRaw[y * tileCountX + x] = EvaluateElevation01(x, y, tileCountX, tileCountY, _seed, _stageA);

            // filled elevation
            var elevFilled = _hydrology.enableFillSinks
                ? GeoHydrologyUtils.FillSinks01(elevRaw, tileCountX, tileCountY, sea, epsilon: _hydrology.fillSinksEpsilon)
                : elevRaw;

            var h = Math.Max(0, _lakes.writeLakeMaskHeightIndex);
            var thr = Math.Max(0f, _lakes.lakeFillDeltaThreshold01);

            // first pass: build lake byte mask on full map
            var lake = new byte[tileCountX * tileCountY];
            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
            {
                var i = y * tileCountX + x;

                if (!_lakes.includeOceanTiles && elevRaw[i] < sea)
                {
                    lake[i] = 0;
                    continue;
                }

                var delta = elevFilled[i] - elevRaw[i];
                if (delta < thr)
                {
                    lake[i] = 0;
                    continue;
                }

                // 200..255, based on normalized delta
                var t = (delta - thr) / Math.Max(1e-6f, (0.02f - thr));
                if (t < 0f) t = 0f;
                if (t > 1f) t = 1f;
                lake[i] = (byte)(200 + (int)(t * 55f));
            }

            // Stage B.4: connected component filter
            if (_lakes.enableConnectedComponentFilter)
            {
                var minArea = Math.Max(1, _lakes.minLakeAreaTiles);
                var visited = new byte[lake.Length];
                var q = new int[Math.Min(lake.Length, Math.Max(128, minArea * 4))]; // dynamic expansion below if needed

                // local function to ensure queue capacity
                static int[] EnsureCap(int[] arr, int need)
                {
                    if (arr.Length >= need) return arr;
                    var n = arr.Length;
                    while (n < need) n *= 2;
                    var a2 = new int[n];
                    Array.Copy(arr, a2, arr.Length);
                    return a2;
                }

                for (var i = 0; i < lake.Length; i++)
                {
                    if (lake[i] == 0) continue;
                    if (visited[i] == 1) continue;

                    // BFS collect component
                    var head = 0;
                    var tail = 0;
                    q = EnsureCap(q, 128);
                    q[tail++] = i;
                    visited[i] = 1;

                    // store nodes to potentially clear
                    var nodes = new int[128];
                    var nodesCount = 0;

                    while (head < tail)
                    {
                        var cur = q[head++];
                        if (nodesCount >= nodes.Length)
                        {
                            var n2 = new int[nodes.Length * 2];
                            Array.Copy(nodes, n2, nodes.Length);
                            nodes = n2;
                        }
                        nodes[nodesCount++] = cur;

                        var cy = cur / tileCountX;
                        var cx = cur - cy * tileCountX;

                        // neighbors (4 or 8). X wrap, Y clamp.
                        for (var dy = -1; dy <= 1; dy++)
                        {
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                if (!_lakes.connectivity8 && (dx != 0 && dy != 0)) continue;

                                var ny = cy + dy;
                                if (ny < 0 || ny >= tileCountY) continue;

                                var nx = cx + dx;
                                if (nx < 0) nx += tileCountX;
                                if (nx >= tileCountX) nx -= tileCountX;

                                var ni = ny * tileCountX + nx;
                                if (lake[ni] == 0) continue;
                                if (visited[ni] == 1) continue;

                                visited[ni] = 1;
                                if (tail >= q.Length) q = EnsureCap(q, tail + 1);
                                q[tail++] = ni;
                            }
                        }
                    }

                    // filter
                    if (nodesCount < minArea)
                    {
                        for (var k = 0; k < nodesCount; k++)
                            lake[nodes[k]] = 0;
                    }
                }
            }

            // write back to chunks
            var chunkCountX = (tileCountX + cs - 1) / cs;
            var chunkCountY = (tileCountY + cs - 1) / cs;

            for (var cy = 0; cy < chunkCountY; cy++)
            for (var cx = 0; cx < chunkCountX; cx++)
            {
                var chunk = svc.Store.GetOrCreateChunk(cx, cy);
                var layer = chunk.TerrainHeightLayers.GetOrCreate(h);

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

                        layer.TerrainType[dstIdx] = lake[ty * tileCountX + tx];
                    }
                }

                svc.MarkChunkDirty(cx, cy, L2dMapDirtyMask.Height);
            }
        }

        // ---- copy of StageA elevation evaluation (kept local for deterministic consistency) ----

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
    }
}
