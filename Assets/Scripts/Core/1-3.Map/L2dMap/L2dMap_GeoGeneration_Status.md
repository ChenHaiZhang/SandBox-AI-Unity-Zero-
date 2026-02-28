# L2dMap 地图生成（GeoGeneration）阶段性工作整理

> 本文用于整理当前项目中 **地图生成（GeoGeneration）** 已经落地的工作、目前可跑的闭环，以及尚未落地/可扩展的工作项。
>
> 时间点：2026-01-21

---

## 1. 我们现在的目标边界（已对齐）

### 1.1 你提出并已落实的关键约束

1. **地图生成在服务侧完成**（MapServerCore 指令流执行），核心生成逻辑不依赖 UnityEngine。
2. **Unity 侧仅负责触发/显示**：
   - 触发生成与保存（按键）
   - 从文件加载并渲染
   - 相机移动驱动可见 chunk 流式刷新
3. **全量地图数据在服务侧可常驻**：
   后续你希望在服务侧对地图对象/状态进行实时更新；屏幕侧只按中心位置动态加载 chunk。
4. **Dirty 标记机制**：
   服务侧修改 chunk → 标 dirty → 渲染侧只刷新 dirty 且可见 chunk。

---

## 2. 已完成：地图生成整体闭环（可跑）

当前已形成一个可跑通的最小闭环：

1. **UpsertDefinition**（提供地图规格：tileCount、chunkSize、zoom、投影等）
2. **Stage A 生成基础地形**（Elevation → TerrainHeightLayers）
3. **Stage B 生成水文调试层**（河网等）
4. **可选：湖泊 + 溢流/出水路径 + 并河点**
5. **保存为 `.L2dMap`（BinChunked）**
6. **从文件加载并显示**：
   - 根据相机中心 tile 动态决定可见 chunk
   - 拉 dirty 队列只刷新 dirty chunk

---

## 3. 已完成：Stage A（地形/陆海）

### 3.1 Stage A 做了什么

- 依据 `GeoGenConfig`（seed、噪声参数、山脉强度、纬向偏置、seaLevel 等）生成一个全图的 Elevation01（0~1）评价函数。
- 生成结果写入 **服务侧 Store** 中指定高度层（TerrainHeightLayers）。
- 生成结果可以通过渲染侧切换 `visibleHeightIndex` 来查看不同高度层。

### 3.2 Stage A 已具备的特性

- **确定性**：相同 seed + config → 生成结果稳定。
- **与 Unity 解耦**：生成逻辑在服务侧指令流内完成。

---

## 4. 已完成：Stage B（Hydrology 基础河网）

### 4.1 Stage B 产出

在 `GeoGenerationStageBHydrologyInstruction` 中完成：

- `FlowDirection`：每个 tile 指向 8 邻域最低点（无更低则 -1）。
- `FlowAccumulation`：基于反向邻接 inEdges + DFS memo 计算汇流面积（tile 计数）。
- `RiverMask`：将 accumulation >= threshold 的 tile 写入河网强度（byte）。

输出写入：
- `TerrainHeightLayers[writeRiverMaskHeightIndex]`

### 4.2 已处理的边界/稳定性

- 支持 `includeOceanTiles`（可选择海洋 tile 是否参与水文计算）。
- 提供 `enableFillSinks`（可选 FillSinks）减少“内流盆地/断流”现象。
- DFS 有 cycle guard 防御。

---

## 5. 已完成：Stage B.3 / B.4（湖泊识别）

### 5.1 已实现内容

- 使用 FillSinks 前后 elevation 差值识别“洼地积水”区域，得到 LakeMask。
- 提供连通域过滤（Connected Component Filter）：
  - `minLakeAreaTiles`：过滤小湖泊（噪声碎片）。
  - `connectivity8`：4/8 邻域连通性选择。

输出写入：
- `TerrainHeightLayers[writeLakeMaskHeightIndex]`

---

## 6. 已完成：Stage B.5 / B.6（湖泊出水/溢流路径/并河点）

### 6.1 已实现内容

- 基于湖泊边界与地形下降趋势，找到出水口（pour point）。
- 将出水路径（outflow path）在一个独立调试层中标记。
- 标记并河点（confluence）：出水路径与河网/汇流系统的汇合点。

输出写入：
- outflow debug layer（通常 `heightIndex=3`）
  - pour point value
  - outflow path value
  - confluence value

并提供 DebugCount 指令输出统计：pour/path/confluence 数量。

---

## 7. 已完成：Stage B.7 / B.8（湖泊出水注入河网强度）

### 7.1 目标

让“湖泊的出水”对下游河网强度产生影响：
- 大湖应当比小湖提供更大的“上游面积/权重”。

### 7.2 已实现方式

- 通过 `GeoGenerationLakeConfluenceAreasInstruction` 计算：
  - `confluence tile -> lake area tiles`
- 在 Hydrology 中将 `lakeAreaTiles * injectionWeightPerTile` 注入到 accumulation。

### 7.3 已完成的关键工程化收尾

#### (1) 配置单一真源（SSOT）

- 服务侧新增 `GeoGenServiceConfigStore`，避免 B.8 计算湖面积时误用默认 config。
- Unity 入口在生成前将 StageA/Hydrology/Lakes/Outflow 配置写入服务侧 store。

#### (2) 配置随文件走（Map file is self-described）

- BinChunked container version 升级到 v2。
- 在 Definition 末尾追加 GeoGen meta JSON。
- 读文件后通过 `ApplyGeoGenMetaFromLastLoadedBinaryInstruction` 将 meta 回填到服务侧配置仓库。

> 注意：当前 meta 用 `L2dMapBinaryMetaCache` 做“跨 codec 边界传递”（V1 折中方案）。

---

## 8. 已完成：存储与加载（文件）

### 8.1 BinChunked（二进制）

- `L2dMapBinaryCodec`：
  - Header + Definition + ChunkIndex + ChunkData(TLV)
  - TLV 支持前向兼容：未知 tag 可跳过。

### 8.2 TLV 已支持的 chunk payload

- TerrainV1
- TerrainHeightLayersV1
- WeatherV1
- ObjectsV1

---

## 9. 已完成：屏幕侧显示与流式刷新（Unity）

### 9.1 可见集刷新

- 相机中心 tile → 计算可见 chunk 集合（ChunkVisibilityCalculator）
- dirty 拉取（FlushDirtyChunksWithMaskInstruction）→ 只刷新 dirty 且可见者
- 刷新调度器 MapRefreshScheduler：去重 + FIFO + budget dequeue

### 9.2 切片显示

- `visibleHeightIndex` 可切换查看不同高度层（河网/湖泊/outflow debug 等）。

### 9.3 全图加载模式（Debug）

- Controller 提供快捷键（默认 `F`）:
  - 一键把全图所有 chunk 入队刷新
  - 再按一次恢复流式模式
- 提供进度日志：每 0.5 秒输出已刷新/总数

---

## 10. 目前仍未完成 / 下一步建议（按优先级）

### 10.1 水文真实性提升（Hydrology 真实化）

当前属于“可视化可调试”优先的最小实现，尚未完整真实化：

- ✅ 已有 FillSinks（可选）
- ❌ 未实现完整的 **D8/D∞** 等更合理的流向与分流模型
- ❌ 未实现更真实的 **河道宽度** 与 **侵蚀/沉积** 模拟
- ❌ 未实现海洋汇入、河口三角洲等

### 10.2 生物群系/地形分类（Biome）

你希望“地大物博、丰富地块、真实分布、可扰动生成”，目前还未落地：

- ❌ 气候带建模（纬度 + elevation + 距海 + 洋流）
- ❌ 温度/湿度场生成
- ❌ biome 分类（森林/草原/荒漠/冻土/雨林等）

### 10.3 你提出的新 Tile 级三层（地形/天气/对象）需求

目前系统已具备 layer 与序列化基础，但“真实内容生成”没落地：

- 地形层（多 heightIndex 的地形类别）
- 天气层（气温/类型/风向）
- 对象层（植物等对象）

下一步建议：
- 先做“服务侧生成 + 写入 chunk + dirty”闭环
- 再做“渲染侧只刷新 dirty 且可见 chunk”闭环

### 10.4 性能与工程化

当地图极大时，当前实现还需要进一步工程化：

- ❌ 分区/分页加载（服务侧虽然可全量持有，但渲染侧应该严格分页）
- ❌ 更强的 LOD/多 zoom 数据组织
- ❌ 增量保存（只保存变化 chunk 而非全量重写）
- ❌ 压缩、CRC 校验、版本迁移工具

---

## 11. 你现在可以怎么验收（建议步骤）

1. 运行场景，按 `G` 生成并保存 `.L2dMap`
2. 通过 `visibleHeightIndex` 切换查看：
   - 河网层（writeRiverMaskHeightIndex）
   - 湖泊层（writeLakeMaskHeightIndex）
   - outflow debug 层（writeOutflowHeightIndex）
3. 按 `F` 观察全图加载进度输出
4. 再按 `F` 恢复流式模式，移动相机确认 chunk 正常热更新

---

## 12. 备注：为什么现在的设计是合理的

- 生成逻辑与 Unity 解耦：可以未来迁移到真正的服务器进程。
- 指令流 + 单线程 Pump：避免服务内部加锁，天然一致性。
- TLV 二进制容器：可扩展且前向兼容。
- SSOT 配置：解决跨指令共享参数导致的“看起来生成了但注入不一致”的调参噩梦。

---

## 13. 可扩展方向（建议路线）

### 路线 A：先把真实世界地理生成做强

- 引入：板块/大陆架/山脉主脊线模型
- 引入：气候系统（温度/湿度/风场/洋流）
- 输出：biome map

### 路线 B：先把引擎/工程化做强

- 多 zoom 多分辨率数据组织
- chunk streaming 更严格的 IO/缓存
- 服务侧增量更新与局部保存

---
