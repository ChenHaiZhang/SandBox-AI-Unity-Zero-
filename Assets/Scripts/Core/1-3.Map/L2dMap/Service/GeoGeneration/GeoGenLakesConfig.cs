using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenLakesConfig（Stage B.3 / V1）：
    /// 
    /// 从 FillSinks 的“被抬高区域”推导湖泊调试层。
    /// 
    /// 设计：
    /// - FillSinks 会把局部盆地抬高，使其能够溢流。
    /// - 被抬高的区域（fillDelta > 0）可以视为“本来会蓄水的洼地”。
    /// - 我们用一个阈值把这些点标成 lake mask。
    /// </summary>
    [Serializable]
    public sealed class GeoGenLakesConfig
    {
        /// <summary>
        /// 湖泊输出写入 TerrainHeightLayers 的哪个 heightIndex。
        /// 建议 2。
        /// </summary>
        public int writeLakeMaskHeightIndex = 2;

        /// <summary>
        /// lake 阈值：fillDelta01 >= threshold 才算湖泊。
        /// 
        /// 较小：湖更多（噪点也可能更多）
        /// 较大：湖更少（更“严苛”）
        /// </summary>
        public float lakeFillDeltaThreshold01 = 0.0025f;

        /// <summary>
        /// 海洋区域是否也允许成为湖（通常不允许）。
        /// </summary>
        public bool includeOceanTiles;

        /// <summary>
        /// 是否启用连通域过滤。
        /// - true：去掉小面积“噪点湖”。
        /// - false：保留原始 mask（更敏感，但噪点更多）。
        /// </summary>
        public bool enableConnectedComponentFilter = true;

        /// <summary>
        /// 最小湖泊面积（tile count）。小于该面积的连通域会被清除。
        /// 
        /// 经验：
        /// - zoom 较小、分辨率较低时可以设小一点（例如 8~32）。
        /// - zoom 较大时可以设大一点（例如 64~256）。
        /// </summary>
        public int minLakeAreaTiles = 32;

        /// <summary>
        /// 连通判定：
        /// - true：8 邻域（更宽松）
        /// - false：4 邻域（更严格，可能把细长湖切断）
        /// </summary>
        public bool connectivity8 = true;
    }
}
