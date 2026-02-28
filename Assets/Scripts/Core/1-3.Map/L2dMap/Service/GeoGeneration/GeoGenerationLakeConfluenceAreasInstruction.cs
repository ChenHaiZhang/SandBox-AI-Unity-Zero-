using System;
using System.Collections.Generic;

namespace L2dMap.GeoGen
{
    // GeoGenerationLakeConfluenceAreasInstruction（Stage B.8 helper）：
    // 计算每个并河点（confluence，对应 outflow 层中的特定 byte 值）所属湖泊的面积（tile count）。
    // 结果用于 Hydrology 阶段的“湖泊出水注入”加权，让大湖对下游河网影响更大。
    public readonly struct GeoGenerationLakeConfluenceAreasInstruction : MapServerCore.IInstruction<Dictionary<int, int>>
    {
        private readonly int _seed;
        private readonly GeoGenConfig _stageA;
        private readonly GeoGenHydrologyConfig _hydrology;
        private readonly GeoGenLakesConfig _lakes;
        private readonly int _outflowHeightIndex;
        private readonly byte _confluenceValue;

        public GeoGenerationLakeConfluenceAreasInstruction(
            int seed,
            GeoGenConfig stageAConfig,
            GeoGenHydrologyConfig hydrologyConfig,
            GeoGenLakesConfig lakesConfig,
            int outflowHeightIndex,
            byte confluenceValue)
        {
            _seed = seed;
            _stageA = stageAConfig ?? throw new ArgumentNullException(nameof(stageAConfig));
            _hydrology = hydrologyConfig ?? throw new ArgumentNullException(nameof(hydrologyConfig));
            _lakes = lakesConfig ?? throw new ArgumentNullException(nameof(lakesConfig));
            _outflowHeightIndex = outflowHeightIndex;
            _confluenceValue = confluenceValue;
        }

        public Dictionary<int, int> Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

            var tileCountX = def.Grid.TileCountX;
            var tileCountY = def.Grid.TileCountY;
            var cs = def.Grid.ChunkSize;
            var sea = Clamp01(_hydrology.seaLevel01);

            // elevation
            var elevRaw = new float[tileCountX * tileCountY];
            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
                elevRaw[y * tileCountX + x] = EvaluateElevation01(x, y, tileCountX, tileCountY, _seed, _stageA);

            var elevFilled = _hydrology.enableFillSinks
                ? GeoHydrologyUtils.FillSinks01(elevRaw, tileCountX, tileCountY, sea, epsilon: _hydrology.fillSinksEpsilon)
                : elevRaw;

            // lake01 mask
            var lake01 = BuildLakeMask(tileCountX, tileCountY, sea, elevRaw, elevFilled, _lakes);
            if (_lakes.enableConnectedComponentFilter)
                FilterSmallComponents(lake01, tileCountX, tileCountY, _lakes);

            // component id + area
            var compId = new int[lake01.Length];
            Array.Fill(compId, -1);
            var compAreas = new List<int>(128);
            FloodFillComponents(lake01, tileCountX, tileCountY, _lakes, compId, compAreas);

            // read confluence points from outflow layer (3)
            var confluences = ReadMarksFromLayer(svc.Store, tileCountX, tileCountY, cs, _outflowHeightIndex, _confluenceValue);

            // map each confluence -> nearest lake component -> area
            var result = new Dictionary<int, int>(confluences.Count);
            foreach (var idx in confluences)
            {
                var id = FindNearestLakeComponent(idx, lake01, compId, tileCountX, tileCountY, maxRadius: 6);
                if (id < 0 || id >= compAreas.Count) continue;
                result[idx] = compAreas[id];
            }

            return result;
        }

        private static List<int> ReadMarksFromLayer(L2dMapStore store, int tileCountX, int tileCountY, int cs, int heightIndex, byte mark)
        {
            var ccx = (tileCountX + cs - 1) / cs;
            var ccy = (tileCountY + cs - 1) / cs;
            var list = new List<int>(128);

            for (var cy = 0; cy < ccy; cy++)
            for (var cx = 0; cx < ccx; cx++)
            {
                if (!store.TryGetChunk(cx, cy, out var chunk))
                    continue;

                if (!chunk.TerrainHeightLayers.TryGet(heightIndex, out var layer))
                    continue;

                var a = layer.TerrainType;
                for (var ly = 0; ly < cs; ly++)
                {
                    var ty = cy * cs + ly;
                    for (var lx = 0; lx < cs; lx++)
                    {
                        var tx = cx * cs + lx;
                        if ((uint)tx >= (uint)tileCountX || (uint)ty >= (uint)tileCountY)
                            continue;

                        if (a[ly * cs + lx] == mark)
                            list.Add(ty * tileCountX + tx);
                    }
                }
            }

            return list;
        }

        private static int FindNearestLakeComponent(int startIdx, byte[] lake01, int[] compId, int tileCountX, int tileCountY, int maxRadius)
        {
            var sy = startIdx / tileCountX;
            var sx = startIdx - sy * tileCountX;

            // expand square radius, X wrap, Y clamp
            for (var r = 0; r <= maxRadius; r++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    var y = sy + dy;
                    if (y < 0 || y >= tileCountY) continue;

                    for (var dx = -r; dx <= r; dx++)
                    {
                        var x = sx + dx;
                        if (x < 0) x += tileCountX;
                        if (x >= tileCountX) x -= tileCountX;

                        var idx = y * tileCountX + x;
                        if (lake01[idx] == 0) continue;

                        return compId[idx];
                    }
                }
            }

            return -1;
        }

        private static void FloodFillComponents(byte[] lake01, int tileCountX, int tileCountY, GeoGenLakesConfig lakes, int[] compId, List<int> compAreas)
        {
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

            var id = 0;
            for (var i = 0; i < lake01.Length; i++)
            {
                if (lake01[i] == 0) continue;
                if (compId[i] >= 0) continue;

                var head = 0;
                var tail = 0;
                q = EnsureCap(q, 128);
                q[tail++] = i;
                compId[i] = id;

                var area = 0;
                while (head < tail)
                {
                    var cur = q[head++];
                    area++;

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
                        if (compId[ni] >= 0) continue;

                        compId[ni] = id;
                        if (tail >= q.Length) q = EnsureCap(q, tail + 1);
                        q[tail++] = ni;
                    }
                }

                compAreas.Add(area);
                id++;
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
                lake[i] = delta >= thr ? (byte)1 : (byte)0;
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

        // ---- copy StageA elevation evaluation (compact) ----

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
