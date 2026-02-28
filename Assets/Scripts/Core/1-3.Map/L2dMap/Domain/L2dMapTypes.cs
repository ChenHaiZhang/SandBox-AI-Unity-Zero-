using System;

namespace L2dMap
{
    public enum ProjectionType : byte
    {
        Equirectangular = 0,
        Mercator = 1,
    }

    public readonly struct TileCoord : IEquatable<TileCoord>
    {
        public readonly int TileX;
        public readonly int TileY;

        public TileCoord(int tileX, int tileY)
        {
            TileX = tileX;
            TileY = tileY;
        }

        public bool Equals(TileCoord other) => TileX == other.TileX && TileY == other.TileY;
        public override bool Equals(object obj) => obj is TileCoord other && Equals(other);
        public override int GetHashCode() => unchecked((TileX * 397) ^ TileY);
        public override string ToString() => $"({TileX},{TileY})";
    }

    public readonly struct LatLon : IEquatable<LatLon>
    {
        public readonly double Lat;
        public readonly double Lon;

        public LatLon(double lat, double lon)
        {
            Lat = lat;
            Lon = lon;
        }

        public bool Equals(LatLon other) => Lat.Equals(other.Lat) && Lon.Equals(other.Lon);
        public override bool Equals(object obj) => obj is LatLon other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Lat, Lon);
        public override string ToString() => $"({Lat},{Lon})";
    }

    public readonly struct LatLonBounds
    {
        public readonly double MinLat;
        public readonly double MinLon;
        public readonly double MaxLat;
        public readonly double MaxLon;

        public LatLonBounds(double minLat, double minLon, double maxLat, double maxLon)
        {
            MinLat = minLat;
            MinLon = minLon;
            MaxLat = maxLat;
            MaxLon = maxLon;
        }

        public bool Contains(double lat, double lon)
        {
            // 注意：这里假设 bounds 不跨越日期变更线。
            // 由于我们的 tile 坐标由 Equirectangular 映射生成，bounds 的 lon 在 [-180,180] 内，不会跨越。
            return lat >= MinLat && lat <= MaxLat && lon >= MinLon && lon <= MaxLon;
        }

        public override string ToString() => $"Lat[{MinLat},{MaxLat}] Lon[{MinLon},{MaxLon}]";
    }
}

