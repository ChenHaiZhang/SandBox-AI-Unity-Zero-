using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenServiceConfigStore：
    /// 
    /// MapServerCore.Services 内保存的一份配置仓库（单例实例由服务创建）。
    /// - 该类型不加锁，依赖 Pump 单线程访问。
    /// </summary>
    public sealed class GeoGenServiceConfigStore
    {
        public GeoGenServiceConfig Current { get; private set; } = new GeoGenServiceConfig();

        public void Set(GeoGenServiceConfig cfg) => Current = cfg ?? throw new ArgumentNullException(nameof(cfg));

        public GeoGenServiceConfig Get() => Current;
    }
}
