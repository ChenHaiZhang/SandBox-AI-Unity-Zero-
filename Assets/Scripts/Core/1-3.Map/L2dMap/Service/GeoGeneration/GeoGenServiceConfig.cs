using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenServiceConfig：
    /// 
    /// 服务侧（非 Unity）保存的“当前地理生成配置”。
    /// 
    /// 为什么需要：
    /// - B 阶段已经出现跨多条指令共享配置的需求：
    ///   - LakesConfig 用于生成湖泊层（B.3/B.4）
    ///   - 同一份 LakesConfig 也必须用于 B.8 计算湖泊面积并注入河网
    /// - 如果各指令各自 new config，会导致参数不一致，注入与可视结果会偏离，难以调参验收。
    /// 
    /// 该配置目前由 Unity 入口（GeoGenStageAFileBuilder）在生成前写入。
    /// 未来你也可以把它序列化进 L2dMapDefinition，以便文件驱动回放。
    /// </summary>
    [Serializable]
    public sealed class GeoGenServiceConfig
    {
        public GeoGenConfig stageA = new GeoGenConfig();
        public GeoGenHydrologyConfig hydrology = new GeoGenHydrologyConfig();
        public GeoGenLakesConfig lakes = new GeoGenLakesConfig();
        public GeoGenLakeOutletConfig lakeOutflow = new GeoGenLakeOutletConfig();
    }
}
