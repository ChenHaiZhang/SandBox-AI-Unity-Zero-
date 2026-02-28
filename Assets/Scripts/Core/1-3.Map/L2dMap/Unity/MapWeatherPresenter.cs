using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// MapWeatherPresenter（最小可视化 Demo）：
    /// 
    /// 目标：把 tile 级 Weather 数据用“chunk 级 tint”快速表现出来，方便你验证：
    /// - 服务侧写入 weather -> dirty(Weather)
    /// - 渲染侧收到 dirty -> 仅更新天气表现（不重绘地形贴图）
    /// 
    /// 说明：
    /// - 为了保持 Demo 简单，这里不做 tile 级纹理，而是使用 chunk 内温度均值来控制颜色。
    /// - 后续你可以替换为：
    ///   - 基于 tile 的 heatmap 纹理
    ///   - 或根据 weatherType/windDir 渲染 icon/粒子/风向线
    /// </summary>
    public sealed class MapWeatherPresenter
    {
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        /// <summary>
        /// 将天气快照映射为一个颜色（chunk 级）。
        /// 规则：
        /// - 平均温度越高越偏红
        /// - 越低越偏蓝
        /// </summary>
        public Color32 EvaluateChunkTint(in ChunkWeatherSnapshot weather)
        {
            // 兼容空/默认
            if (weather.TemperatureCX10 == null || weather.TemperatureCX10.Length == 0)
                return new Color32(255, 255, 255, 255);

            long sum = 0;
            for (var i = 0; i < weather.TemperatureCX10.Length; i++)
                sum += weather.TemperatureCX10[i];

            var avgCx10 = (float)sum / weather.TemperatureCX10.Length; // 摄氏度 * 10
            var avgC = avgCx10 / 10f;

            // -20C..50C 映射到 0..1
            var t = Mathf.InverseLerp(-20f, 50f, avgC);

            // 蓝 -> 红
            var cold = new Color(0.3f, 0.6f, 1.0f, 1f);
            var hot = new Color(1.0f, 0.4f, 0.3f, 1f);
            var c = Color.Lerp(cold, hot, t);

            return c;
        }

        /// <summary>
        /// 把 tint 应用到 chunk renderer 上。
        /// 注意：L2dMapChunkRenderer 使用 sharedMaterial；为了不串色，确保 renderer.material 是实例。
        /// </summary>
        public void ApplyTint(L2dMapChunkRenderer renderer, Color32 tint)
        {
            if (renderer == null) return;

            var mr = renderer.GetComponent<MeshRenderer>();
            if (mr == null) return;

            // 使用 material（实例）而不是 sharedMaterial，避免影响其他 chunk。
            var mat = mr.material;
            if (mat == null) return;

            if (mat.HasProperty(ColorId))
                mat.SetColor(ColorId, tint);
        }
    }
}
