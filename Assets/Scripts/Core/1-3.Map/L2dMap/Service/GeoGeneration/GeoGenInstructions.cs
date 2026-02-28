using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenInstructions：
    /// 
    /// 用指令流写入/读取 GeoGenServiceConfigStore。
    /// 这是让 B 阶段彻底收尾的关键：确保所有服务侧生成指令读取的是同一份配置。
    /// </summary>
    public static class GeoGenInstructions
    {
        /// <summary>
        /// 设置服务侧 GeoGen 配置（单例）。
        /// Unity 侧入口会在按 G 生成前调用一次。
        /// </summary>
        public readonly struct SetServiceConfig : MapServerCore.IInstruction
        {
            private readonly GeoGenServiceConfig _cfg;

            public SetServiceConfig(GeoGenServiceConfig cfg) => _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));

            public void Execute(MapServerCore server)
            {
                server.Services.GeoGenConfig.Set(_cfg);
            }
        }

        /// <summary>
        /// 读取服务侧 GeoGen 配置（调试用）。
        /// </summary>
        public readonly struct GetServiceConfig : MapServerCore.IInstruction<GeoGenServiceConfig>
        {
            public GeoGenServiceConfig Execute(MapServerCore server) => server.Services.GeoGenConfig.Get();
        }
    }
}
