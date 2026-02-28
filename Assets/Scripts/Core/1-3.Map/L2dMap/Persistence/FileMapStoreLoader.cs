using System;
using System.IO;
using System.Threading.Tasks;

namespace L2dMap
{
    /// <summary>
    /// 从磁盘文件加载 <see cref="L2dMapStore"/> 的默认实现。
    /// 
    /// 说明：
    /// - 该类不依赖 UnityEngine。
    /// - IO/反序列化建议运行在后台线程（内部用 Task.Run）。
    /// </summary>
    public sealed class FileMapStoreLoader : IMapStoreLoader
    {
        public enum SourceType
        {
            Json,
            BinChunked
        }

        private readonly SourceType _type;

        public FileMapStoreLoader(SourceType type) => _type = type;

        public Task<L2dMapStore> LoadAsync(string uriOrPath)
        {
            if (string.IsNullOrWhiteSpace(uriOrPath)) throw new ArgumentException("path is null/empty", nameof(uriOrPath));

            return Task.Run(() =>
            {
                if (!File.Exists(uriOrPath))
                    throw new FileNotFoundException("Map file not found", uriOrPath);

                switch (_type)
                {
                    case SourceType.Json:
                    {
                        var json = File.ReadAllText(uriOrPath);
                        return L2dMapJsonCodec.ImportJsonFull(json);
                    }
                    case SourceType.BinChunked:
                    {
                        using var fs = File.OpenRead(uriOrPath);
                        return L2dMapBinaryCodec.Read(fs);
                    }
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            });
        }
    }
}

