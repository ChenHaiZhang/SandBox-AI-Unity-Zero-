namespace L2dMap.GeoGen
{
    /// <summary>
    /// ApplyGeoGenMetaFromLastLoadedBinaryInstruction：
    /// 
    /// 在通过 L2dMapBinaryCodec.Read() 读入 store 后，将 BinChunked v2 definition 扩展区里的
    /// GeoGen meta JSON 解析并写回服务侧 GeoGenServiceConfigStore。
    /// 
    /// 说明：
    /// - BinaryCodec 会把 meta 暂存在 L2dMapBinaryMetaCache.LastLoadedGeoGenMetaJson。
    /// - 本指令在 Pump 线程中执行，从而更新服务侧单例配置。
    /// </summary>
    public readonly struct ApplyGeoGenMetaFromLastLoadedBinaryInstruction : MapServerCore.IInstruction<bool>
    {
        public bool Execute(MapServerCore server)
        {
            var json = L2dMapBinaryMetaCache.LastLoadedGeoGenMetaJson;
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                var cfg = UnityEngine.JsonUtility.FromJson<GeoGenServiceConfig>(json);
                if (cfg == null)
                    return false;

                server.Services.GeoGenConfig.Set(cfg);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
