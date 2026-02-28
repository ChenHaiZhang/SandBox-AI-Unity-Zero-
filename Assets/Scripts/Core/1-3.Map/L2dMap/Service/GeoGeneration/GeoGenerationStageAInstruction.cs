using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GenerateStageAInstruction：
    /// 
    /// 通过 MapServerCore 的指令流在服务侧生成 Stage A（Elevation + SeaLevel 可视化），
    /// 并将结果写入每个 chunk 的 TerrainHeightLayers（默认 heightIndex=0）。
    /// 
    /// 重要：
    /// - 本指令在 MapServerCore.Pump 线程执行，因此可以安全写入 L2dMapService.Store（无锁模型）。
    /// - 当前实现是“全图生成”，用于验证 Stage A 与持久化/渲染链路。
    /// - 性能不是优先目标；后续可以做“按需生成/分块生成”。
    /// </summary>
    public readonly struct GeoGenerationStageAInstruction : MapServerCore.IInstruction
    {
        private readonly int _seed;
        private readonly GeoGenConfig _config;

        public GeoGenerationStageAInstruction(int seed, GeoGenConfig config)
        {
            _seed = seed;
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public void Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");

            var grid = def.Grid;
            var cs = grid.ChunkSize;

            // chunkCountX/Y：tileCount 可能不是 chunkSize 的整倍数；这里向上取整。
            // 注：现有 GridSpec 多为整除，但生成器不应假设这一点。
            var chunkCountX = (grid.TileCountX + cs - 1) / cs;
            var chunkCountY = (grid.TileCountY + cs - 1) / cs;

            // 统计用于人工验收（海陆比例、min/max）。
            var min01 = 1f;
            var max01 = 0f;
            long land = 0;
            long total = 0;

            var writeHeightIndex = Math.Max(0, _config.writeHeightIndex);
            var sea = Clamp01(_config.seaLevel01);

            for (var cy = 0; cy < chunkCountY; cy++)
            {
                for (var cx = 0; cx < chunkCountX; cx++)
                {
                    // 为每个 chunk 生成一个 terrain slice（byte 0..255）。
                    // byte 的语义：
                    // - 0: 海
                    // - 1..255: 陆地（按高程渐变）
                    var bytes = new byte[cs * cs];

                    for (var ly = 0; ly < cs; ly++)
                    {
                        var tileY = cy * cs + ly;
                        for (var lx = 0; lx < cs; lx++)
                        {
                            var tileX = cx * cs + lx;

                            // 超出边界的 tile，写 air/sea（保持确定性）。
                            if ((uint)tileX >= (uint)grid.TileCountX || (uint)tileY >= (uint)grid.TileCountY)
                            {
                                bytes[ly * cs + lx] = 0;
                                continue;
                            }

                            var e01 = EvaluateElevation01(tileX, tileY, grid.TileCountX, grid.TileCountY, _seed, _config);

                            if (e01 < min01) min01 = e01;
                            if (e01 > max01) max01 = e01;

                            total++;
                            var isLand = e01 >= sea;
                            if (isLand) land++;

                            bytes[ly * cs + lx] = EncodeElevationToByte(e01, sea);
                        }
                    }

                    // 写入 slice & 标 dirty(Height)
                    var chunk = svc.Store.GetOrCreateChunk(cx, cy);
                    var layer = chunk.TerrainHeightLayers.GetOrCreate(writeHeightIndex);
                    Buffer.BlockCopy(bytes, 0, layer.TerrainType, 0, bytes.Length);
                    svc.MarkChunkDirty(cx, cy, L2dMapDirtyMask.Height);
                }
            }

            // 输出统计：便于人工验收 / 调参。
            var landRatio = total > 0 ? (double)land / total : 0.0;
            // 这里不依赖 UnityEngine.Debug，让它在纯 C# 环境也能跑；日志由宿主决定。
            // 目前项目里 MapServerHost 会把异常冒泡到 Unity 控制台；统计信息可作为后续“返回值指令”再暴露。
            _ = landRatio;
            _ = min01;
            _ = max01;
        }

        private static byte EncodeElevationToByte(float e01, float sea)
        {
            e01 = Clamp01(e01);
            sea = Clamp01(sea);

            if (e01 < sea)
                return 0;

            // 将 [sea..1] 映射到 [1..255]
            var t = (e01 - sea) / Math.Max(1e-6f, 1f - sea);
            var b = 1 + (int)(t * 254f);
            if (b < 1) b = 1;
            if (b > 255) b = 255;
            return (byte)b;
        }

        /// <summary>
        /// EvaluateElevation01：
        /// 
        /// V1 的“像真的”策略（先求能跑 + 可验收）：
        /// - 用 3 个要素叠加：
        ///   1) 带状 ridge（模拟山脉骨架；不做完整板块，但先解决“噪声散点山”的观感问题）
        ///   2) 多尺度 value-noise FBM（增加细节）
        ///   3) 纬向 bias（让宏观有点结构）
        /// 
        /// 后续可替换为 Plate Tectonics Lite（见 GeoGenerationDesignerV1.md Stage A）。
        /// </summary>
        private static float EvaluateElevation01(int tileX, int tileY, int tileCountX, int tileCountY, int seed, GeoGenConfig cfg)
        {
            // 归一化坐标：x wrap, y clamp
            var u = (tileX + 0.5f) / tileCountX; // 0..1
            var v = (tileY + 0.5f) / tileCountY; // 0..1

            // 1) 带状 ridge：用 sin 叠加 domain warp + 绝对值，形成“带”。
            // 让山脉不会只是随机点。
            var warp = ValueNoise2D(u * 2.3f, v * 2.3f, seed ^ 0x51e3) * 0.5f;
            var ridgeAxis = (u + v * 0.35f + warp * 0.25f) * 6.0f;
            var ridge = 1.0f - MathF.Abs(MathF.Sin(ridgeAxis * MathF.PI)); // 0..1
            ridge = ridge * ridge; // sharpen
            ridge *= Math.Max(0f, cfg.mountainStrength);

            // 2) FBM 噪声（细节）
            var scale = Math.Max(0.0001f, cfg.noiseScale);
            var n = Fbm(u * scale, v * scale, seed ^ 0x1234, octaves: 5);
            n *= Math.Max(0f, cfg.noiseStrength);

            // 3) 纬向 bias：赤道略高、两极略低（只是让宏观更有“世界结构”）
            var lat = (v - 0.5f) * 2f; // -1..1
            var latBias = (1f - MathF.Abs(lat)); // 赤道 1，两极 0
            latBias *= cfg.latitudinalBias;

            // 海陆骨架：用一个低频噪声控制大陆分布（单独拿出来避免全靠 ridge）。
            var continent = ValueNoise2D(u * 0.85f, v * 0.85f, seed ^ 0x77aa);

            // 合成
            var e = 0.45f * continent + 0.35f * ridge + 0.20f * n + latBias;

            return Clamp01(e);
        }

        // -------------------- Small deterministic noise helpers (no Unity) --------------------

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
            return sum; // roughly 0..1
        }

        private static float ValueNoise2D(float x, float y, int seed)
        {
            // value noise: hash corners + bilinear interpolation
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

                // 取高位变成 0..1
                var u = (uint)h;
                return (u & 0x00FFFFFFu) / 16777215f;
            }
        }

        private static float SmoothStep(float t) => t * t * (3f - 2f * t);
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
