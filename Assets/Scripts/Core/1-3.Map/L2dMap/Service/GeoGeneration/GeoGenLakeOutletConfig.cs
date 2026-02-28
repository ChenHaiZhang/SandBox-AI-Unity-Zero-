using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenLakeOutletConfig（Stage B.5 / V1）：
    /// 
    /// 为湖泊找到溢流口（pour point）并生成一条“出水路径”到下游（或海洋）。
    /// 输出用于调试：
    /// - outflow path layer：一条从湖泊边界最低处开始的下坡路径
    /// </summary>
    [Serializable]
    public sealed class GeoGenLakeOutletConfig
    {
        /// <summary>
        /// 输出写入 TerrainHeightLayers 的哪个 heightIndex。
        /// 建议 3。
        /// </summary>
        public int writeOutflowHeightIndex = 3;

        /// <summary>
        /// 对每个“保留的湖泊连通域”生成出水路径。
        /// </summary>
        public bool generateOutflow = true;

        /// <summary>
        /// 最大追踪步数（防止意外环导致死循环）。
        /// </summary>
        public int maxTraceSteps = 4096;

        /// <summary>
        /// 当找到海平面以下（或边界）则停止。
        /// </summary>
        public bool stopAtSea = true;

        /// <summary>
        /// 出水线与出水口的强度编码（byte）。
        /// </summary>
        public byte outflowPathValue = 140;
        public byte pourPointValue = 220;

        /// <summary>
        /// B.6：河网 heightIndex（用于“追踪到河道后停止”）。
        /// 默认 1（与 Hydrology 配置一致）。
        /// </summary>
        public int riverHeightIndex = 1;

        /// <summary>
        /// 是否在出水线追踪过程中遇到河道层非 0 像素就停止（并标记并入点）。
        /// </summary>
        public bool stopWhenHitRiver = true;

        /// <summary>
        /// 并入河道的标记值（debug）。
        /// </summary>
        public byte confluenceValue = 210;
    }
}
