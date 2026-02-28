﻿using System;
using System.Threading.Tasks;

namespace L2dMap
{
    /// <summary>
    /// 将已加载的 <see cref="L2dMapStore"/> 写入到服务侧（MapServer -> L2dMapService.Store）。
    /// 
    /// 设计目标：
    /// - 让“加载（Persistence）”与“写入服务（Service Host）”解耦。
    /// - 统一管理导入策略（一次性导入/分批导入/进度回调）。
    /// </summary>
    public sealed class MapStoreBootstrapper
    {
        /// <summary>
        /// 通过指令流替换服务侧 store。
        /// 
        /// 注意：MapServer 对于 MapServerCore.IInstruction（无返回值）版本的 Submit 是 void，
        /// 为了让调用方能够 await 并形成“导入完成”的屏障，这里使用一个带返回值的指令。
        /// </summary>
        public Task ReplaceStoreAsync(L2dMapStore loaded)
        {
            if (loaded == null) throw new ArgumentNullException(nameof(loaded));
            return MapServer.Instance.Submit(new ReplaceStoreFromLoaded(loaded));
        }

        /// <summary>
        /// 指令：用加载出的 store 替换服务侧 store。
        /// 返回 true 仅用于让 Submit 返回 Task，便于 await。
        /// </summary>
        private readonly struct ReplaceStoreFromLoaded : MapServerCore.IInstruction<bool>
        {
            private readonly L2dMapStore _loaded;

            public ReplaceStoreFromLoaded(L2dMapStore loaded) => _loaded = loaded;

            public bool Execute(MapServerCore server)
            {
                var svc = server.Services.L2dMap;
                var def = _loaded.Definition ?? throw new InvalidOperationException("Loaded store has no definition");

                svc.Store.SetDefinition(def);

                foreach (var kv in _loaded.Chunks)
                {
                    L2dMapStore.Unpack(kv.Key, out var cx, out var cy);
                    var src = kv.Value;
                    var dst = svc.Store.GetOrCreateChunk(cx, cy);

                    // 1) legacy terrain
                    Buffer.BlockCopy(src.TerrainType, 0, dst.TerrainType, 0, dst.TerrainType.Length);

                    // 2) height layers (Step4)
                    dst.TerrainHeightLayers.Clear();
                    var srcLayers = src.TerrainHeightLayers?.Layers;
                    if (srcLayers != null)
                    {
                        for (var i = 0; i < srcLayers.Count; i++)
                        {
                            var sl = srcLayers[i];
                            var dl = dst.TerrainHeightLayers.GetOrCreate(sl.HeightIndex);
                            Buffer.BlockCopy(sl.TerrainType, 0, dl.TerrainType, 0, dl.TerrainType.Length);
                        }
                    }

                    // 3) weather (Step6) 
                    if (src.Weather != null && dst.Weather != null)
                    {
                        Buffer.BlockCopy(src.Weather.TemperatureC_x10, 0, dst.Weather.TemperatureC_x10, 0, dst.Weather.TileCount * sizeof(short));
                        Buffer.BlockCopy(src.Weather.WeatherType, 0, dst.Weather.WeatherType, 0, dst.Weather.TileCount);
                        Buffer.BlockCopy(src.Weather.WindDir256, 0, dst.Weather.WindDir256, 0, dst.Weather.TileCount);
                    }

                    // 4) objects (Step6)
                    dst.Objects.Clear();
                    if (src.Objects?.Objects != null && src.Objects.Objects.Count > 0)
                        dst.Objects.Objects.AddRange(src.Objects.Objects);

                    // 注意：全量装载阶段不要把全图 chunk 都标记 dirty。
                    // 首屏刷新由表现层负责，之后的增量刷新由真实写入触发。
                }

                return true;
            }
        }
    }
}
