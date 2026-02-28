using System;

namespace L2dMap
{
    /// <summary>
    /// WeatherTileLayer：tile 级天气数据（按 chunk 存储）。
    /// 
    /// 字段编码建议：
    /// - TemperatureC_x10：short，单位 0.1°C（例如 253 => 25.3°C）。
    /// - WeatherType：byte（晴/雨/雪/雾等，后续可扩展枚举）。
    /// - WindDir256：byte（0..255 映射 0..360°）。
    /// 
    /// 设计原因：
    /// - 天气更新频繁但结构稳定，用定长数组能获得更好的内存局部性与复制性能。
    /// </summary>
    public sealed class WeatherTileLayer
    {
        public int TileCount { get; }

        public short[] TemperatureC_x10 { get; }
        public byte[] WeatherType { get; }
        public byte[] WindDir256 { get; }

        public WeatherTileLayer(int tileCount)
        {
            if (tileCount <= 0) throw new ArgumentOutOfRangeException(nameof(tileCount));

            TileCount = tileCount;
            TemperatureC_x10 = new short[tileCount];
            WeatherType = new byte[tileCount];
            WindDir256 = new byte[tileCount];
        }
    }
}
