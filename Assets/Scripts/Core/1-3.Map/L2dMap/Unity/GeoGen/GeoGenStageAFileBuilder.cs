using System;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoGenStageAFileBuilder（Unity 侧入口，仅负责“触发服务侧生成并写文件”）：
    /// 
    /// 你要求“地图文件生成在服务侧，与 Unity 无关”，这里的边界是：
    /// - Stage A 生成与写入 Store 的逻辑：在服务侧指令中完成（不依赖 UnityEngine）。
    /// - Unity 侧只做三件事：
    ///   1) 准备 Definition（地图规格）
    ///   2) 决定文件路径（persistentDataPath）
    ///   3) Submit 指令并等待完成
    /// 
    /// 使用方式：
    /// 1) 在场景中挂载本脚本（可与 L2dMapFileLoadAndRenderControllerV1 同场景）
    /// 2) Play 后按 G 生成文件；生成完成后 ControllerV1 会从同名文件加载显示
    /// 
    /// 说明：
    /// - 默认输出文件名与 ControllerV1 一致：demo_full.L2dMap
    /// - 生成完成后会主动打印输出路径，方便你人工验证文件是否产生。
    /// </summary>
    public sealed class GeoGenStageAFileBuilder : MonoBehaviour
    {
        [Header("Output")]
        [SerializeField] private string outputFileName = "demo_full.L2dMap";

        [Header("Definition")]
        [SerializeField] private string mapId = "demo_full";
        [SerializeField] private string mapName = "demo_full";
        [SerializeField] private int contentVersion = 1;

        [SerializeField] private double planetRadiusMeters = 6_371_000;

        [SerializeField] private int zoom = 8;

        [Tooltip("与设计一致：baseMeters 是 zoom=0 的赤道 tile 物理长度（米）。")]
        [SerializeField] private double baseMeters = 10_000;

        [SerializeField] private bool enforcePow2 = true;

        [Header("GeoGen Stage A")]
        [SerializeField] private int seed = 12345;

        [SerializeField] private GeoGenConfig config = new GeoGenConfig();

        [Header("Controls")]
        [SerializeField] private KeyCode generateKey = KeyCode.G;

        [Tooltip("生成期间禁止重复触发。")]
        [SerializeField] private bool lockWhileGenerating = true;

        [Header("Optional: Auto Reload")]
        [Tooltip("可选：生成完成后自动通知该 Controller 重新从文件加载（无需重启 Play）。")]
        [SerializeField] private L2dMapFileLoadAndRenderControllerV1 targetController;

        [Header("Reliability")]
        [Tooltip("等待服务侧 Definition 就绪的超时时间（秒）。若 Pump 没在跑或指令积压，这里会超时并报错。")]
        [SerializeField] private float definitionReadyTimeoutSeconds = 2.0f;

        [Header("Stage B (Hydrology) - Optional")]
        [Tooltip("为 true 时：生成河网调试层（写入 TerrainHeightLayers 的另一个 heightIndex），并写入同一个 .L2dMap 文件。")]
        [SerializeField] private bool generateHydrologyStageB = true;

        [SerializeField] private GeoGenHydrologyConfig hydrologyConfig = new GeoGenHydrologyConfig();

        [Header("Stage B.3 (Lakes) - Optional")]
        [SerializeField] private bool generateLakesStageB3 = true;

        [SerializeField] private GeoGenLakesConfig lakesConfig = new GeoGenLakesConfig();

        [Header("Stage B.5 (Lake Outflow) - Optional")]
        [SerializeField] private bool generateLakeOutflowStageB5 = true;

        [SerializeField] private GeoGenLakeOutletConfig lakeOutflowConfig = new GeoGenLakeOutletConfig();

        private bool _running;

        private void Update()
        {
            if (Input.GetKeyDown(generateKey))
            {
                if (_running && lockWhileGenerating)
                {
                    Debug.Log("[GeoGenStageAFileBuilder] Generation already running.");
                    return;
                }

                _ = GenerateAsync();
            }
        }

        private async Task GenerateAsync()
        {
            _running = true;
            try
            {
                // 1) Upsert definition（服务侧）
                var targetMeters = FixedMetersGridSpec.TargetMetersFromZoom(baseMeters, zoom);
                var grid = FixedMetersGridSpec.Create(planetRadiusMeters, zoom, targetMeters, enforcePow2);

                var def = new L2dMapDefinition(
                    mapId: mapId,
                    name: mapName,
                    contentVersion: contentVersion,
                    planetRadiusMeters: planetRadiusMeters,
                    grid: grid,
                    projection: ProjectionType.Equirectangular,
                    tileSchema: TileSchema.MinimalTerrainByte());

                MapServer.Instance.Submit(new L2dMapInstructions.UpsertDefinition(def));

                await WaitDefinitionReadyStrictAsync(definitionReadyTimeoutSeconds);

                // ★ B 阶段收尾关键：把生成配置写入服务侧单例（SSOT）
                MapServer.Instance.Submit(new GeoGenInstructions.SetServiceConfig(new GeoGenServiceConfig
                {
                    stageA = config,
                    hydrology = hydrologyConfig,
                    lakes = lakesConfig,
                    lakeOutflow = lakeOutflowConfig,
                }));

                // 2) 输出路径（Unity only）
                var path = Path.Combine(Application.persistentDataPath, outputFileName);

                // Stage A：生成 + 写文件
                L2dMapBinaryMetaCache.CurrentGeoGenMetaJson = JsonUtility.ToJson(new GeoGenServiceConfig
                {
                    stageA = config,
                    hydrology = hydrologyConfig,
                    lakes = lakesConfig,
                    lakeOutflow = lakeOutflowConfig,
                });
                var writtenPath = await MapServer.Instance.Submit(new GeoGenerationStageAToBinFileInstruction(seed, config, path));

                // Stage B（可选）：在服务侧对“当前 store”继续写入水文层，然后再写一次文件覆盖。
                if (generateHydrologyStageB)
                {
                    // SeaLevel 对齐 StageA
                    hydrologyConfig.seaLevel01 = config.seaLevel01;

                    // 1) 先跑一次 Hydrology 生成基础河网
                    MapServer.Instance.Submit(new GeoGenerationStageBHydrologyInstruction(seed, config, hydrologyConfig));

                    // 2) 湖泊（可选）
                    if (generateLakesStageB3)
                    {
                        MapServer.Instance.Submit(new GeoGenerationStageB3LakesInstruction(seed, config, hydrologyConfig, lakesConfig));

                        // 3) 溢流口/出水线（可选）
                        if (generateLakeOutflowStageB5)
                        {
                            MapServer.Instance.Submit(new GeoGenerationStageB5LakeOutletsInstruction(seed, config, hydrologyConfig, lakesConfig, lakeOutflowConfig));
                            Debug.Log($"[GeoGenStageAFileBuilder] Stage B.5 lake outflow generated. outflowHeightIndex={lakeOutflowConfig.writeOutflowHeightIndex}");

                            // B.7: 重新跑 Hydrology，把并河点注入 accumulation，让河网强度受湖泊影响
                            MapServer.Instance.Submit(new GeoGenerationStageBHydrologyInstruction(seed, config, hydrologyConfig));

                            // debug count
                            var (pour, pathMarks, conf) = await MapServer.Instance.Submit(
                                new GeoGenerationDebugCountOutflowMarksInstruction(lakeOutflowConfig.writeOutflowHeightIndex, lakeOutflowConfig.pourPointValue, lakeOutflowConfig.outflowPathValue, lakeOutflowConfig.confluenceValue));
                            Debug.Log($"[GeoGenStageAFileBuilder] Outflow marks: pour={pour}, path={pathMarks}, confluence={conf}");

                            if (hydrologyConfig.injectLakeOutflowToAccumulation)
                            {
                                Debug.Log($"[GeoGenStageAFileBuilder] B.8 injection enabled: weightPerLakeTile={hydrologyConfig.lakeOutflowInjectionWeight}, outflowLayer={hydrologyConfig.lakeOutflowDebugHeightIndex}, confluenceValue={hydrologyConfig.lakeConfluenceValue}");
                            }
                        }

                        Debug.Log($"[GeoGenStageAFileBuilder] Stage B.3 lakes generated. lakeHeightIndex={lakesConfig.writeLakeMaskHeightIndex}");
                    }

                    // 再次写文件（严格 await），把新层也落盘
                    L2dMapBinaryMetaCache.CurrentGeoGenMetaJson = JsonUtility.ToJson(new GeoGenServiceConfig
                    {
                        stageA = config,
                        hydrology = hydrologyConfig,
                        lakes = lakesConfig,
                        lakeOutflow = lakeOutflowConfig,
                    });
                    writtenPath = await MapServer.Instance.Submit(new GeoGenerationStageAToBinFileInstruction(seed, config, path));

                    Debug.Log($"[GeoGenStageAFileBuilder] Stage B hydrology generated and saved. riverHeightIndex={hydrologyConfig.writeRiverMaskHeightIndex}");
                }

                Debug.Log($"[GeoGenStageAFileBuilder] Map file ready: {writtenPath}");

                // 4) 自动触发 Controller Reload（可选）
                if (targetController != null)
                {
                    await targetController.ReloadAsync();
                    Debug.Log("[GeoGenStageAFileBuilder] Controller reloaded.");
                }
                else
                {
                    Debug.Log("[GeoGenStageAFileBuilder] targetController is null. You can press R in ControllerV1 to reload.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
            finally
            {
                _running = false;
            }
        }

        private async Task WaitDefinitionReadyStrictAsync(float timeoutSeconds)
        {
            var start = Time.realtimeSinceStartup;
            var delayMs = 10;

            while (true)
            {
                try
                {
                    // 若 definition 已就绪，这里会立即返回 true；否则抛异常进入重试。
                    await MapServer.Instance.Submit(new WaitForDefinitionReadyOrThrowInstruction());
                    return;
                }
                catch (Exception)
                {
                    // ignore and retry until timeout
                }

                if (Time.realtimeSinceStartup - start > Mathf.Max(0.1f, timeoutSeconds))
                    throw new TimeoutException($"[GeoGenStageAFileBuilder] Definition not ready within {timeoutSeconds:F2}s. " +
                                               "Check that UnityMapServerHost is installed and Pump is running.");

                await Task.Delay(delayMs);
                delayMs = Mathf.Min(delayMs * 2, 200);
            }
        }
    }
}
