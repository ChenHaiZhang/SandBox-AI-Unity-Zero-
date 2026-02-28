using System;

namespace L2dMap
{
    /// <summary>
    /// ChunkWeatherSnapshot：渲染侧/调用侧可安全持有的“天气快照”。
    /// 
    /// 设计原因：
    /// - Service/Store 内部的数组不应直接暴露给 Unity 侧，避免被外部修改。
    /// - 通过快照把读写隔离开，符合当前 Pump 单线程写入模型。
    /// </summary>
    public readonly struct ChunkWeatherSnapshot
    {
        public readonly short[] TemperatureCX10;
        public readonly byte[] WeatherType;
        public readonly byte[] WindDir256;

        public int Length => TemperatureCX10?.Length ?? 0;

        public ChunkWeatherSnapshot(short[] temperatureCX10, byte[] weatherType, byte[] windDir256)
        {
            TemperatureCX10 = temperatureCX10 ?? Array.Empty<short>();
            WeatherType = weatherType ?? Array.Empty<byte>();
            WindDir256 = windDir256 ?? Array.Empty<byte>();
        }
    }
}
