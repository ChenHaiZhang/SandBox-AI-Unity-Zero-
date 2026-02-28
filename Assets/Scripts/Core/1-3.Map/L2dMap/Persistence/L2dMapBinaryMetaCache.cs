namespace L2dMap
{
    /// <summary>
    /// L2dMapBinaryMetaCache：
    /// 
    /// 由于 L2dMapStore 当前不包含元数据字段，但 BinChunked v2 里我们需要携带 GeoGen 配置，
    /// 这里用一个非常小的静态缓存来在“写文件/读文件”的边界传递 meta。
    /// 
    /// 约束与说明：
    /// - 这是 V1 的工程化折中：尽量少改动 domain/store 的序列化结构。
    /// - 它只用于同一进程内：
    ///   - 写文件时：由 Unity 入口在提交写文件指令前设置 CurrentGeoGenMetaJson
    ///   - 读文件时：由 BinaryCodec 解析到 LastLoadedGeoGenMetaJson，随后服务侧把它同步进 GeoGenServiceConfigStore
    /// - 如果未来你希望文件具备完全自描述能力，建议把 Metadata 放进 L2dMapDefinition 或新增 L2dMapFileHeader 结构。
    /// </summary>
    public static class L2dMapBinaryMetaCache
    {
        /// <summary>
        /// 写文件前由调用方设置。
        /// </summary>
        public static string CurrentGeoGenMetaJson;

        /// <summary>
        /// 读文件时由 BinaryCodec 填充。
        /// </summary>
        public static string LastLoadedGeoGenMetaJson;

        public static void Clear()
        {
            CurrentGeoGenMetaJson = null;
            LastLoadedGeoGenMetaJson = null;
        }
    }
}
