using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenPresetId：
    /// 
    /// 生成风格预设的枚举（V1 仅先提供 EarthLike）。
    /// 
    /// 设计原因：
    /// - 你希望“一份扰动参数就能生成整张地图”，实践上通常是：seed + preset。
    /// - preset 用来控制宏观风格（海陆比、山脉强度、地形粗糙度），seed 用来决定具体实例。
    /// - 这样既可复现，又能以较小的参数面覆盖“地大物博”的差异。
    /// </summary>
    public enum GeoGenPresetId : byte
    {
        EarthLike = 0,
    }

    /// <summary>
    /// GeoGenConfig（V1 / Stage A）：
    /// 
    /// Stage A 只生成 Elevation + SeaLevel，并把可视化结果写入现有的 TerrainHeightLayers(HeightIndex=0)。
    /// 
    /// 设计原因：
    /// - 先复用现有存储层与渲染层（TerrainHeightLayers 已支持序列化、dirty mask、可切换 visibleHeightIndex）。
    /// - 避免一开始就引入新的 ElevationLayer（二进制 tag / Json schema 等），降低落地风险。
    /// - 后续进入 Stage B/C/D 时，再把 "Elevation" 从“视觉编码”升级为独立 layer（若需要更高精度）。
    /// </summary>
    [Serializable]
    public sealed class GeoGenConfig
    {
        public GeoGenPresetId preset = GeoGenPresetId.EarthLike;

        public float seaLevel01 = 0.52f;

        public float mountainStrength = 1.0f;

        public float noiseStrength = 0.35f;

        public float noiseScale = 3.0f;

        public float latitudinalBias = 0.08f;

        // 默认 0 不写也行，但为了 Inspector 可读性保留；若你的检查规则认为冗余，可删掉初始化。
        public int writeHeightIndex;
    }
}
