using System;

namespace L2dMap
{
    /// <summary>
    /// L2dMapDefinition：地图的“不可变规则”。
    /// 
    /// 设计要点：
    /// - 必须落盘保存：tileCountX/tileCountY/chunkSize/projection。
    ///   因为它们决定了 geo↔tile 的离散化方式与 chunk 的寻址方式。
    /// </summary>
    public sealed class L2dMapDefinition
    {
        public string MapId { get; }
        public string Name { get; }
        public int ContentVersion { get; }

        public double PlanetRadiusMeters { get; }

        public FixedMetersGridSpec Grid { get; }
        public ProjectionType Projection { get; }
        public TileSchema TileSchema { get; }

        public L2dMapDefinition(
            string mapId,
            string name,
            int contentVersion,
            double planetRadiusMeters,
            FixedMetersGridSpec grid,
            ProjectionType projection,
            TileSchema tileSchema)
        {
            if (string.IsNullOrWhiteSpace(mapId)) throw new ArgumentException("mapId is null/empty", nameof(mapId));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is null/empty", nameof(name));
            if (contentVersion < 0) throw new ArgumentOutOfRangeException(nameof(contentVersion));
            if (planetRadiusMeters <= 0) throw new ArgumentOutOfRangeException(nameof(planetRadiusMeters));

            MapId = mapId;
            Name = name;
            ContentVersion = contentVersion;
            PlanetRadiusMeters = planetRadiusMeters;
            Grid = grid ?? throw new ArgumentNullException(nameof(grid));
            Projection = projection;
            TileSchema = tileSchema ?? throw new ArgumentNullException(nameof(tileSchema));
        }
    }
}

