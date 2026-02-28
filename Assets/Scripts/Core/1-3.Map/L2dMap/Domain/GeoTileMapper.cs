using System;

namespace L2dMap
{
    /// <summary>
    /// GeoTileMapper：
    /// 
    /// 提供 Equirectangular 投影下的：
    /// - Geo(lat,lon) -> TileCoord
    /// - TileCoord -> Center Geo
    /// - TileCoord -> Bounds Geo
    /// 
    /// 约束：
    /// - lon 做 wrap 到 [-180,180)
    /// - lat 做 clamp 到 [-90,90]
    /// - tileCountY = tileCountX/2，但这里不强制；由调用者传入。
    /// </summary>
    public static class GeoTileMapper
    {
        public static TileCoord GeoToTile_Equirectangular(double latDeg, double lonDeg, int tileCountX, int tileCountY)
        {
            if (tileCountX <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountX));
            if (tileCountY <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountY));

            var lon = NormalizeLon180(lonDeg);
            var lat = Clamp(latDeg, -90.0, 90.0);

            var xNorm = (lon + 180.0) / 360.0;
            var yNorm = (lat + 90.0) / 180.0;

            // 防止刚好落到 1.0 导致 tileCount 溢出到 tileCount 本身。
            xNorm = Wrap01(xNorm);
            yNorm = Clamp(yNorm, 0.0, BitLessThanOne);

            var tileX = (int)Math.Floor(xNorm * tileCountX);
            var tileY = (int)Math.Floor(yNorm * tileCountY);

            tileX = WrapTileX(tileX, tileCountX);
            tileY = ClampTileY(tileY, tileCountY);

            return new TileCoord(tileX, tileY);
        }

        public static LatLon GetTileCenter_Equirectangular(int tileX, int tileY, int tileCountX, int tileCountY)
        {
            if (tileCountX <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountX));
            if (tileCountY <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountY));

            tileX = WrapTileX(tileX, tileCountX);
            tileY = ClampTileY(tileY, tileCountY);

            var xNorm = (tileX + 0.5) / tileCountX;
            var yNorm = (tileY + 0.5) / tileCountY;

            var lon = xNorm * 360.0 - 180.0;
            var lat = yNorm * 180.0 - 90.0;

            return new LatLon(lat, lon);
        }

        public static LatLonBounds GetTileBounds_Equirectangular(int tileX, int tileY, int tileCountX, int tileCountY)
        {
            if (tileCountX <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountX));
            if (tileCountY <= 0) throw new ArgumentOutOfRangeException(nameof(tileCountY));

            tileX = WrapTileX(tileX, tileCountX);
            tileY = ClampTileY(tileY, tileCountY);

            var x0 = (double)tileX / tileCountX;
            var x1 = (double)(tileX + 1) / tileCountX;
            var y0 = (double)tileY / tileCountY;
            var y1 = (double)(tileY + 1) / tileCountY;

            var minLon = x0 * 360.0 - 180.0;
            var maxLon = x1 * 360.0 - 180.0;
            var minLat = y0 * 180.0 - 90.0;
            var maxLat = y1 * 180.0 - 90.0;

            // 注意：tileX 在 wrap 语义下，可能出现跨越 -180/+180 的情况。
            // 但本 bounds 以归一化后的 lon 表示（[-180,180]），不会跨越日期变更线。
            // 如果未来需要“跨日期变更线的 bounds”，建议返回两个 bounds。

            return new LatLonBounds(minLat, minLon, maxLat, maxLon);
        }

        public static int WrapTileX(int tileX, int tileCountX)
        {
            var m = tileX % tileCountX;
            if (m < 0) m += tileCountX;
            return m;
        }

        public static int ClampTileY(int tileY, int tileCountY)
        {
            if (tileY < 0) return 0;
            if (tileY >= tileCountY) return tileCountY - 1;
            return tileY;
        }

        private const double BitLessThanOne = 0.999999999999;

        private static double Wrap01(double x)
        {
            // wrap 到 [0,1)
            x = x - Math.Floor(x);
            // 兜底
            if (x >= 1.0) x = 0.0;
            if (x < 0.0) x = 0.0;
            return x;
        }

        private static double NormalizeLon180(double lon)
        {
            // 归一化到 [-180,180)
            lon = lon % 360.0;
            if (lon >= 180.0) lon -= 360.0;
            if (lon < -180.0) lon += 360.0;
            return lon;
        }

        private static double Clamp(double v, double min, double max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}

