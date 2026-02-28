using System;

namespace L2dMap
{
    /// <summary>
    /// FixedMetersGridSpec：
    /// 
    /// 对应 MapDesigner.md 的“米制一致”定案方案。
    /// - 给定星球半径 R 与目标米制 tile 大小（以赤道经度方向为基准），推导 tileCountX。
    /// - 强制 tileCountY = tileCountX / 2。
    /// - chunkSize 默认 32（仍然作为字段携带，确保落盘可复现）。
    /// 
    /// 重要说明：
    /// - 这里的“米制一致”是指赤道基准意义上的一致；不同纬度处经线收缩是球面固有特性。
    /// - 我们把 tileCountX/tileCountY 写进 definition，避免不同端的 round/pow2 策略差异导致不一致。
    /// </summary>
    public sealed class FixedMetersGridSpec
    {
        public int Zoom { get; }
        public double TargetMetersPerTileAtEquator { get; }
        public bool EnforcePow2 { get; }

        public int TileCountX { get; }
        public int TileCountY { get; }

        public int ChunkSize { get; }

        private FixedMetersGridSpec(
            int zoom,
            double targetMetersPerTileAtEquator,
            bool enforcePow2,
            int tileCountX,
            int tileCountY,
            int chunkSize)
        {
            Zoom = zoom;
            TargetMetersPerTileAtEquator = targetMetersPerTileAtEquator;
            EnforcePow2 = enforcePow2;
            TileCountX = tileCountX;
            TileCountY = tileCountY;
            ChunkSize = chunkSize;
        }

        public static FixedMetersGridSpec Create(
            double radiusMeters,
            int zoom,
            double targetMetersPerTileAtEquator,
            bool enforcePow2,
            int chunkSize = 32)
        {
            if (radiusMeters <= 0) throw new ArgumentOutOfRangeException(nameof(radiusMeters));
            if (zoom < 0) throw new ArgumentOutOfRangeException(nameof(zoom));
            if (targetMetersPerTileAtEquator <= 0) throw new ArgumentOutOfRangeException(nameof(targetMetersPerTileAtEquator));
            if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));

            var circumference = 2.0 * Math.PI * radiusMeters;
            var raw = (int)Math.Round(circumference / targetMetersPerTileAtEquator, MidpointRounding.AwayFromZero);
            raw = Math.Max(raw, 1);

            var tileCountX = enforcePow2 ? NextPow2(raw) : raw;

            // 设计约束：tileCountY = tileCountX / 2
            // 这里使用整数除法。
            // 为了避免 tileCountY 变成 0，我们将 tileCountX 下限抬到 2。
            tileCountX = Math.Max(tileCountX, 2);
            if ((tileCountX & 1) == 1)
            {
                // 如果 enforcePow2=true，tileCountX 一定是 2 的幂，不会是奇数；这里主要兜底。
                tileCountX += 1;
            }

            var tileCountY = tileCountX / 2;
            tileCountY = Math.Max(tileCountY, 1);

            return new FixedMetersGridSpec(
                zoom: zoom,
                targetMetersPerTileAtEquator: targetMetersPerTileAtEquator,
                enforcePow2: enforcePow2,
                tileCountX: tileCountX,
                tileCountY: tileCountY,
                chunkSize: chunkSize);
        }

        /// <summary>
        /// zoom -> targetMeters 的默认规则：baseMeters / 2^zoom。
        /// </summary>
        public static double TargetMetersFromZoom(double baseMeters, int zoom)
        {
            if (baseMeters <= 0) throw new ArgumentOutOfRangeException(nameof(baseMeters));
            if (zoom < 0) throw new ArgumentOutOfRangeException(nameof(zoom));
            return baseMeters / Math.Pow(2.0, zoom);
        }

        public static int NextPow2(int value)
        {
            if (value <= 1) return 1;

            // 经典 bit hack：把最高位以下全部置 1，再 +1。
            // 这里用 uint 避免移位的符号问题。
            uint v = (uint)value;
            v--;
            v |= v >> 1;
            v |= v >> 2;
            v |= v >> 4;
            v |= v >> 8;
            v |= v >> 16;
            v++;

            // 若溢出，回退到 int.MaxValue 的最近 2^n（实际上会变成 0，这里做保护）。
            if (v == 0) return int.MaxValue;
            return (int)v;
        }
    }
}

