using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenerationStageB5LakeOutletsInstruction（Stage B.5 / V1）：
    /// 
    /// 目标：
    /// - 让“湖泊不是孤立水坑”，至少在调试层上能看到它的溢流口与出水路径。
    /// 
    /// 输入：
    /// - 与 Stage A 相同的 elevationRaw/elevationFilled（若开启 FillSinks）
    /// - 由 Stage B.3/B.4 生成的 lake mask（我们在本指令内复算一次以保证确定性）
    /// 
    /// 输出：
    /// - TerrainHeightLayers[outflowHeightIndex]
    ///   - 0：无
    ///   - pourPointValue：溢流口
    ///   - outflowPathValue：出水路径
    /// 
    /// 说明：
    /// - 这是“最小可跑”的出水路径：从溢流口按 8 邻域最陡下降追踪。
    /// - 后续可进一步与河网 layer 结合（追踪到河道即停止、或直接把流量注入汇流累积）。
    /// </summary>
    public readonly struct GeoGenerationStageB5LakeOutletsInstruction : MapServerCore.IInstruction
    {
        private readonly int _seed;
        private readonly GeoGenConfig _stageA;
        private readonly GeoGenHydrologyConfig _hydrology;
        private readonly GeoGenLakesConfig _lakes;
        private readonly GeoGenLakeOutletConfig _outlets;

        public GeoGenerationStageB5LakeOutletsInstruction(int seed, GeoGenConfig stageAConfig, GeoGenHydrologyConfig hydrologyConfig, GeoGenLakesConfig lakesConfig, GeoGenLakeOutletConfig outletConfig)
        {
            _seed = seed;
            _stageA = stageAConfig ?? throw new ArgumentNullException(nameof(stageAConfig));
            _hydrology = hydrologyConfig ?? throw new ArgumentNullException(nameof(hydrologyConfig));
            _lakes = lakesConfig ?? throw new ArgumentNullException(nameof(lakesConfig));
            _outlets = outletConfig ?? throw new ArgumentNullException(nameof(outletConfig));
        }

        public void Execute(MapServerCore server)
        {
            if (!_outlets.generateOutflow)
                return;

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

            var lake = BuildLakeMask(tileCountX, tileCountY, sea, elevRaw, elevFilled, _lakes);
            if (_lakes.enableConnectedComponentFilter)
                FilterSmallComponents(lake, tileCountX, tileCountY, _lakes);

            // 读河网层（用于 B.6 stopWhenHitRiver）
            byte[] river;
            {
                var hRiver = Math.Max(0, _outlets.riverHeightIndex);
                river = new byte[tileCountX * tileCountY];
                var ccx = (tileCountX + cs - 1) / cs;
                var ccy = (tileCountY + cs - 1) / cs;
                for (var cy = 0; cy < ccy; cy++)
                for (var cx = 0; cx < ccx; cx++)
                {
                    var chunk = svc.Store.GetOrCreateChunk(cx, cy);

                    // 重要：读取层时不要 GetOrCreate，否则会在没有河网数据的情况下“凭空创建空层”，污染 store。
                    if (!chunk.TerrainHeightLayers.TryGet(hRiver, out var layer))
                        continue;

                    for (var ly = 0; ly < cs; ly++)
                    {
                        var ty = cy * cs + ly;
                        for (var lx = 0; lx < cs; lx++)
                        {
                            var tx = cx * cs + lx;
                            if ((uint)tx >= (uint)tileCountX || (uint)ty >= (uint)tileCountY)
                                continue;
                            river[ty * tileCountX + tx] = layer.TerrainType[ly * cs + lx];
                        }
                    }
                }
            }

            var outflow = new byte[tileCountX * tileCountY];

            var visited = new byte[lake.Length];
            var q = new int[256];

            static int[] EnsureCap(int[] arr, int need)
            {
                if (arr.Length >= need) return arr;
                var n = arr.Length;
                while (n < need) n *= 2;
                var a2 = new int[n];
                Array.Copy(arr, a2, arr.Length);
                return a2;
            }

            for (var start = 0; start < lake.Length; start++)
            {
                if (lake[start] == 0) continue;
                if (visited[start] == 1) continue;

                var head = 0;
                var tail = 0;
                q = EnsureCap(q, 128);
                q[tail++] = start;
                visited[start] = 1;

                // pour point: pick lowest outside neighbor (ni) and remember boundary inside cell (cur)
                var bestInside = -1;
                var bestOutside = -1;
                var bestOutsideE = float.PositiveInfinity;

                while (head < tail)
                {
                    var cur = q[head++];
                    var cy = cur / tileCountX;
                    var cx = cur - cy * tileCountX;

                    for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        var ny = cy + dy;
                        if (ny < 0 || ny >= tileCountY) continue;
                        var nx = cx + dx;
                        if (nx < 0) nx += tileCountX;
                        if (nx >= tileCountX) nx -= tileCountX;

                        var ni = ny * tileCountX + nx;

                        if (lake[ni] != 0)
                        {
                            if (visited[ni] == 0)
                            {
                                visited[ni] = 1;
                                if (tail >= q.Length) q = EnsureCap(q, tail + 1);
                                q[tail++] = ni;
                            }
                        }
                        else
                        {
                            var e = elevFilled[ni];
                            if (e < bestOutsideE)
                            {
                                bestOutsideE = e;
                                bestOutside = ni;
                                bestInside = cur;
                            }
                        }
                    }
                }

                if (bestOutside < 0) continue;

                // mark pour point: inside boundary cell (red) and outside drop cell (also red)
                if (bestInside >= 0) outflow[bestInside] = _outlets.pourPointValue;
                outflow[bestOutside] = _outlets.pourPointValue;

                // trace from outside cell
                TraceDownhill(outflow, bestOutside, tileCountX, tileCountY, elevFilled, sea, river, _outlets);
            }

            // write to chunks
            var h = Math.Max(0, _outlets.writeOutflowHeightIndex);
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
                        var dst = ly * cs + lx;

                        if ((uint)tx >= (uint)tileCountX || (uint)ty >= (uint)tileCountY)
                        {
                            layer.TerrainType[dst] = 0;
                            continue;
                        }

                        layer.TerrainType[dst] = outflow[ty * tileCountX + tx];
                    }
                }

                svc.MarkChunkDirty(cx, cy, L2dMapDirtyMask.Height);
            }
        }

        private static void TraceDownhill(byte[] outflow, int start, int tileCountX, int tileCountY, float[] elevFilled, float sea, byte[] river, GeoGenLakeOutletConfig cfg)
        {
            var maxSteps = Math.Max(16, cfg.maxTraceSteps);
            var cur = start;

            for (var step = 0; step < maxSteps; step++)
            {
                var curE = elevFilled[cur];
                if (cfg.stopAtSea && curE < sea)
                    return;

                // B.6: stop when hit river
                if (cfg.stopWhenHitRiver && river != null && river[cur] != 0)
                {
                    if (outflow[cur] == 0)
                        outflow[cur] = cfg.confluenceValue;
                    return;
                }

                var cy = cur / tileCountX;
                var cx = cur - cy * tileCountX;

                var best = -1;
                var bestE = curE;

                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var ny = cy + dy;
                    if (ny < 0 || ny >= tileCountY) continue;
                    var nx = cx + dx;
                    if (nx < 0) nx += tileCountX;
                    if (nx >= tileCountX) nx -= tileCountX;

                    var ni = ny * tileCountX + nx;
                    var e = elevFilled[ni];
                    if (e < bestE)
                    {
                        bestE = e;
                        best = ni;
                    }
                }

                if (best < 0)
                    return;

                // 标记“即将走到的点”（更直观），且不覆盖溢流口/并河点
                if (outflow[best] == 0)
                    outflow[best] = cfg.outflowPathValue;

                cur = best;
            }
        }

        private static byte[] BuildLakeMask(int tileCountX, int tileCountY, float sea, float[] elevRaw, float[] elevFilled, GeoGenLakesConfig lakes)
        {
            var thr = Math.Max(0f, lakes.lakeFillDeltaThreshold01);
            var lake = new byte[tileCountX * tileCountY];

            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
            {
                var i = y * tileCountX + x;

                if (!lakes.includeOceanTiles && elevRaw[i] < sea)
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

                lake[i] = 1;
            }

            return lake;
        }

        private static void FilterSmallComponents(byte[] lake01, int tileCountX, int tileCountY, GeoGenLakesConfig lakes)
        {
            var minArea = Math.Max(1, lakes.minLakeAreaTiles);
            var visited = new byte[lake01.Length];
            var q = new int[Math.Min(lake01.Length, Math.Max(128, minArea * 4))];

            static int[] EnsureCap(int[] arr, int need)
            {
                if (arr.Length >= need) return arr;
                var n = arr.Length;
                while (n < need) n *= 2;
                var a2 = new int[n];
                Array.Copy(arr, a2, arr.Length);
                return a2;
            }

            for (var i = 0; i < lake01.Length; i++)
            {
                if (lake01[i] == 0) continue;
                if (visited[i] == 1) continue;

                var head = 0;
                var tail = 0;
                q = EnsureCap(q, 128);
                q[tail++] = i;
                visited[i] = 1;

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

                    for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        if (!lakes.connectivity8 && (dx != 0 && dy != 0)) continue;

                        var ny = cy + dy;
                        if (ny < 0 || ny >= tileCountY) continue;
                        var nx = cx + dx;
                        if (nx < 0) nx += tileCountX;
                        if (nx >= tileCountX) nx -= tileCountX;

                        var ni = ny * tileCountX + nx;
                        if (lake01[ni] == 0) continue;
                        if (visited[ni] == 1) continue;

                        visited[ni] = 1;
                        if (tail >= q.Length) q = EnsureCap(q, tail + 1);
                        q[tail++] = ni;
                    }
                }

                if (nodesCount < minArea)
                {
                    for (var k = 0; k < nodesCount; k++)
                        lake01[nodes[k]] = 0;
                }
            }
        }

        // ---- copy of StageA elevation evaluation ----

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
