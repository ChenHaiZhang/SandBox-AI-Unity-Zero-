using System;
using System.IO;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenerationStageAToBinFileInstruction：
    /// 
    /// 纯服务侧（MapServerCore 指令）流程：
    /// 1) UpsertDefinition（由调用方在此指令前完成）
    /// 2) 生成 Stage A（Elevation -> TerrainHeightLayers）
    /// 3) 直接把当前服务侧 Store 以 BinChunked 写到磁盘文件
    /// 
    /// 设计目的：
    /// - 对齐“生成与 Unity 无关”的要求：核心生成逻辑不依赖 UnityEngine。
    /// - 但文件路径由 Unity 客户端提供（比如 persistentDataPath 下的文件名），本指令只做纯 IO。
    /// - 最终由 `L2dMapFileLoadAndRenderControllerV1` 再从文件加载并显示。
    /// 
    /// 注意：
    /// - 这是一个“同步执行 IO”的指令，会在 Pump 线程执行。
    /// - Stage A 你强调效率不优先，因此先接受；后续可以改成后台线程写入或分片写入。
    /// </summary>
    public readonly struct GeoGenerationStageAToBinFileInstruction : MapServerCore.IInstruction<string>
    {
        private readonly int _seed;
        private readonly GeoGenConfig _config;
        private readonly string _outputPath;

        public GeoGenerationStageAToBinFileInstruction(int seed, GeoGenConfig config, string outputPath)
        {
            _seed = seed;
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _outputPath = outputPath ?? throw new ArgumentNullException(nameof(outputPath));
        }

        public string Execute(MapServerCore server)
        {
            // 1) 生成 Stage A
            new GeoGenerationStageAInstruction(_seed, _config).Execute(server);

            // 2) 写 BinChunked
            // 注意：GeoGen meta 的 JSON 字符串由 Unity 入口在写文件前写入 L2dMapBinaryMetaCache.CurrentGeoGenMetaJson。
            // 服务侧指令不依赖 UnityEngine。
            var store = server.Services.L2dMap.Store;
            var dir = Path.GetDirectoryName(_outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            using (var fs = File.Create(_outputPath))
            {
                L2dMapBinaryCodec.WriteBinChunked(fs, store);
                fs.Flush(flushToDisk: true);
            }

            // cleanup (避免影响后续写文件)
            L2dMapBinaryMetaCache.CurrentGeoGenMetaJson = null;

            return _outputPath;
        }
    }
}
