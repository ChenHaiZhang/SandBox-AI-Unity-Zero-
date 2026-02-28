using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenHydrologyConfig（Stage B / V1）：
    /// 
    /// 用于从 Stage A 的 Elevation（归一化 0..1）派生“河网/水文”调试层。
    /// 
    /// 注意：
    /// - 这是最小可跑版本：先只输出 RiverMask，并做简单的下坡流向与汇流累积。
    /// - 真实世界级别的湖泊/填洼/侵蚀会在后续 Stage B.2/B.3 继续增强。
    /// </summary>
    [Serializable]
    public sealed class GeoGenHydrologyConfig
    {
        /// <summary>
        /// 把河道输出写到 TerrainHeightLayers 的哪个 heightIndex。
        /// - 建议用 1（与 Stage A 的 0 分离）。
        /// </summary>
        public int writeRiverMaskHeightIndex = 1;

        /// <summary>
        /// 河道阈值（汇流累积的阈值）。越小 -> 河更密；越大 -> 河更稀。
        /// 
        /// 单位：tile（近似）
        /// 说明：
        /// - 我们的累积值代表上游“汇入的 tile 数量”。
        /// - 在分辨率较低（zoom 较小、tileCount 较少）时，应适当降低阈值。
        /// </summary>
        public int riverAccumulationThreshold = 90;

        /// <summary>
        /// 海平面，须与 Stage A 的 seaLevel01 对齐。
        /// - 我们仅在陆地上计算河道，流到海洋 tile 时终止。
        /// </summary>
        public float seaLevel01 = 0.52f;

        /// <summary>
        /// 是否把海洋区域也绘制（用于 debug）。
        /// - true：海洋 tile 也会被写入 riverMask layer（默认全 0）。
        /// - false：海洋 tile 直接写 0。
        /// </summary>
        public bool includeOceanTiles;

        // ---- Fill Sinks ----
        public bool enableFillSinks = true;

        /// <summary>
        /// 填洼 epsilon：用于轻微抬高被填洼的 tile，避免完全平坦导致的环。
        /// </summary>
        public float fillSinksEpsilon = 1e-5f;

        // ---- Lake Outflow Injection (Stage B.7) ----

        /// <summary>
        /// 是否把“湖泊出水”注入到河网的汇流累积中。
        /// - true：河道强度会受湖泊出水影响（更像真实水系）。
        /// - false：河网仅由地形决定，湖泊出水仅用于调试层。
        /// </summary>
        public bool injectLakeOutflowToAccumulation = true;

        /// <summary>
        /// 注入权重（每个湖泊 tile 的权重）。
        /// 
        /// 说明：
        /// - B.8 起我们按“湖泊面积（tile 数）”给并河点注入：
        ///   injection = lakeAreaTiles * lakeOutflowInjectionWeight。
        /// - 因此该值可以理解为：每 1 个湖泊 tile 对应多少额外的上游面积。
        /// </summary>
        public int lakeOutflowInjectionWeight = 800;

        /// <summary>
        /// 从哪个 heightIndex 读取并河点（Stage B.5/B.6 outflow layer）。
        /// 默认 3。
        /// </summary>
        public int lakeOutflowDebugHeightIndex = 3;

        /// <summary>
        /// 并河点的 byte 值（默认 210，与 GeoGenLakeOutletConfig.confluenceValue 对齐）。
        /// </summary>
        public byte lakeConfluenceValue = 210;
    }
}
