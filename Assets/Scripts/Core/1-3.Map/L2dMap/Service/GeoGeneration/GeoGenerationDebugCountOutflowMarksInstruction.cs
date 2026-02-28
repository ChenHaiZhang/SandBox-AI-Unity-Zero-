using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenerationDebugCountOutflowMarksInstruction：
    /// 
    /// 轻量自检指令：统计某个 heightIndex 的标记数量。
    /// - 用来快速验证 B.5/B.6 是否写入了预期数量的出水线/溢流口/并入点。
    /// 
    /// 注意：仅调试用途，不参与正式生成流程。
    /// </summary>
    public readonly struct GeoGenerationDebugCountOutflowMarksInstruction : MapServerCore.IInstruction<(int pour, int path, int confluence)>
    {
        private readonly int _heightIndex;
        private readonly byte _pour;
        private readonly byte _path;
        private readonly byte _confluence;

        public GeoGenerationDebugCountOutflowMarksInstruction(int heightIndex, byte pourValue, byte pathValue, byte confluenceValue)
        {
            _heightIndex = heightIndex;
            _pour = pourValue;
            _path = pathValue;
            _confluence = confluenceValue;
        }

        public (int pour, int path, int confluence) Execute(MapServerCore server)
        {
            var svc = server.Services.L2dMap;
            var def = svc.Store.Definition ?? throw new InvalidOperationException("No definition");
            var cs = def.Grid.ChunkSize;
            var tileCountX = def.Grid.TileCountX;
            var tileCountY = def.Grid.TileCountY;

            var ccx = (tileCountX + cs - 1) / cs;
            var ccy = (tileCountY + cs - 1) / cs;

            var pour = 0;
            var path = 0;
            var conf = 0;

            for (var cy = 0; cy < ccy; cy++)
            for (var cx = 0; cx < ccx; cx++)
            {
                if (!svc.Store.TryGetChunk(cx, cy, out var chunk))
                    continue;

                if (!chunk.TerrainHeightLayers.TryGet(_heightIndex, out var layer))
                    continue;

                var a = layer.TerrainType;
                for (var i = 0; i < a.Length; i++)
                {
                    var b = a[i];
                    if (b == 0) continue;
                    if (b == _pour) pour++;
                    else if (b == _confluence) conf++;
                    else if (b == _path) path++;
                }
            }

            return (pour, path, conf);
        }
    }
}
