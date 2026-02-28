  # L2dMapDesigner（基于当前代码的设计说明 + 可优化/可扩展方向）

> 目录：`Assets/Scripts/Core/1-3.Map/L2dMap`
>
> 本文基于**当前仓库已落地且可运行的实现**整理：
> - 服务侧：`MapServerCore` 指令流 + `L2dMapService` 全量常驻
> - 表现侧：按需可见 chunk 加载/刷新（含 dirty 增量刷新）
> - Demo 入口：`L2dMapTextureDemo`（生成/显示）与 `L2dMapFileLoadAndRenderControllerV1`（加载文件并流式显示）
>
> 目标读者：未来要继续扩展“更大地图、更快渲染、更成熟的存储/网络加载、服务侧实时更新”等能力的人。

---

## 1. 一句话总览

- **Domain（纯 C#）**：定义地图的数据结构与地理/瓦片映射规则。
- **Persistence（纯 C#）**：负责 `.L2dMap`/Json 的编解码与文件加载。
- **Service（服务侧，跑在 Pump 单线程）**：持有全量 `L2dMapStore`，并通过指令流提供读写能力 + dirty tracking。
- **Streaming（纯 C#）**：计算“相机中心 → 可见 chunk 集合差量”，并提供刷新调度。
- **Unity（表现层）**：把 chunk 数据渲染到屏幕上；输入来自指令流（快照读取）。

---

## 2. 核心不变式（必须遵守，否则会出并发 bug）

### 2.1 指令流线程模型

- 外部允许多线程并发调用：`MapServer.Instance.Submit(instruction)`。
- **真正的状态读写只发生在 `MapServerCore.Pump()` 单线程阶段**。
- 因此：
  - `L2dMapStore` / `L2dMapService` 内部不加锁是合理的。
  - 任何读写 Store 的行为都应通过指令在 Pump 内执行。

### 2.2 “服务侧全量常驻，表现侧按需显示”

- 启动加载时：把全量 store 导入服务侧（常驻）。
- 运行时更新：服务侧写入 chunk，**只标记 dirty**。
- 表现侧：只刷新 **可见且 dirty** 的 chunk；可见集外可以 Destroy 或 Pool（当前已实现 Pool）。

---

## 3. 文件夹结构与职责

> 下面按文件夹说明“你应该去哪里改什么”。

### 3.1 `Domain/`（纯 C#）

- `L2dMapTypes.cs`
  - 基础结构体/枚举：`TileCoord`、`LatLon`、`LatLonBounds`、`ProjectionType`。
  - 设计原因：基础类型“跨层共享”，但不依赖 Unity。

- `FixedMetersGridSpec.cs`
  - 目标：让**不同星球半径不同**时，仍能做到“同 zoom 下 tile 的米制单位一致”（以赤道经度方向为基准）。
  - 关键字段：`Zoom`、`TargetMetersPerTileAtEquator`、`TileCountX`、`TileCountY = TileCountX/2`、`ChunkSize(默认32)`。

- `GeoTileMapper.cs`
  - `GeoToTile_Equirectangular` / `GetTileBounds_Equirectangular` / `WrapTileX` / `ClampTileY`。
  - 设计原因：封装经纬度与 tile 的映射，避免散落在业务与表现层。

- `TileSchema.cs` / `L2dMapDefinition.cs`
  - `L2dMapDefinition`：描述地图“不可变规则”（投影、网格参数、半径、schema）。
  - `TileSchema`：描述 chunk 内数据解释方式（当前最小：terrain byte）。

- `L2dMapChunk.cs` / `L2dMapStore.cs`
  - `L2dMapChunk`：`chunkSize x chunkSize` 的 tile 集合（当前只含 `byte[] TerrainType`）。
  - `L2dMapStore`：`Definition + Dictionary<long,L2dMapChunk>`；chunk key 用 `Pack/Unpack`。

### 3.2 `Persistence/`（纯 C#）

- `L2dMapJsonCodec.cs`
  - `ExportJsonFull` / `ImportJsonFull`。
  - 用途：调试、人类可读、兼容性强；缺点：体积大、速度慢。

- `L2dMapBinaryCodec.cs`
  - 输出二进制 chunked 格式（`.L2dMap`）。
  - 设计意图：大地图落盘与快速加载更友好。

- `IMapStoreLoader.cs` / `IMapStoreSaver.cs`
  - 抽象“从哪里、用何种格式加载/保存”。

- `FileMapStoreLoader.cs`
  - 当前落地 Loader：按 Json 或 BinChunked 两种来源加载。

> 备注：当前仓库里 `L2dMapChunkedFileStreaming.cs` 是空白文件（仅占位）。如果后续要做“边读边显示/分页/异步流式 IO”，这里是合理的落点。

### 3.3 `Service/`（服务侧，指令流）

- `L2dMapService.cs`
  - 持有：`public L2dMapStore Store {get;}`（全量常驻）。
  - dirty：`MarkChunkDirty` / `FlushDirtyChunks`。
  - 快照读取：`CopyChunkTerrain(chunkX,chunkY)`，避免把内部数组直接暴露给 Unity。

- `L2dMapInstructions.cs`
  - 对外指令：`UpsertDefinition`、`GeoToTile`、`ImportJson/ExportJson`、`GetChunkTerrainCopy`。

- `L2dMapStreamingInstructions.cs`
  - 与“动态更新/dirty”相关的指令（例如写入 chunk、批量 dirty）。

- `FlushDirtyChunksInstruction.cs`
  - 表现侧通过指令获取 dirty 列表（并清空）。

- `MapStoreBootstrapper.cs`
  - 负责把加载得到的 store 替换/写入服务侧。

- `WaitForDefinitionReadyInstruction.cs`
  - 用作启动屏障：保证 Definition 写入后，表现侧再读，避免首帧读到 null。

### 3.4 `Streaming/`（纯 C#）

- `ChunkVisibilityCalculator.cs`
  - 输入：中心 tile；输出：可见 chunk 的 Added/Removed。
  - 设计原因：可见集计算完全可以纯 C#，方便测试与迭代策略。

- `MapRefreshScheduler.cs`
  - 合并两条触发源：
    - 可见新增（Added）
    - 服务侧 dirty
  - 去重 + budget 出队：`Dequeue(budget, output)`。

### 3.5 `Unity/`（表现层）

- `L2dMapChunkRenderer.cs`
  - 最小渲染：每个 chunk 一个 Quad + Texture2D。
  - 从服务侧拉快照：`GetChunkTerrainCopy` → LUT 上色 → `Texture2D.Apply()`。

- `CameraCenterTileResolver.cs`
  - 从相机计算当前中心 tile（ControllerV1 使用）。

- `MapChunkPresenter.cs`
  - 管理 chunkKey → renderer 的映射，以及 Refresh。
  - 依赖 `IL2dMapChunkRendererPool`：
    - 不可见时 Release
    - 需要时 Acquire 并 Init

- `IL2dMapChunkRendererPool.cs` / `L2dMapChunkRendererPool.cs`
  - 对象池：避免频繁 Destroy/Instantiate 带来的卡顿与 GC。
  - 支持 `maxPoolSize`、`Prewarm`。

- `L2dMapFileLoadAndRenderControllerV1.cs`
  - V1 组合入口：
    - 加载文件（Persistence）
    - 写入服务（Bootstrapper）
    - 计算可见集（Visibility）
    - dirty 拉取（FlushDirty）
    - budget 刷新（Scheduler + Presenter）

- `L2dMapTextureDemo.cs`
  - Demo 入口：演示 Definition 初始化、相机驱动可见中心、围绕可见中心 SeedTerrain。

- `L2dMapDirtyDebugControls.cs`
  - 调试：按键触发对可见 chunk 的 mutate（验证 dirty→刷新链路）。

- `L2dMapFileIOTest.cs`
  - 测试：全图生成 → Json/Bin 保存 → 读回校验一致性。

---

## 4. 关键数据流（运行时）

### 4.1 启动时（以 `L2dMapFileLoadAndRenderControllerV1` 为例）

1) `IMapStoreLoader.LoadAsync(path)` → 得到 `L2dMapStore loaded`
2) `MapStoreBootstrapper.ReplaceStoreAsync(loaded)` → 写入服务侧
3) `WaitForDefinitionReadyInstruction` → 等待屏障
4) 初始化 `ChunkVisibilityCalculator`
5) 首次可见集：
   - `UpdateVisible(force:true)`
   - 把当前可见 chunk 全部 `OnVisibleAdded` 入队
6) budget 刷新：`MapChunkPresenter.RefreshAsync(cx,cy)` → `L2dMapChunkRenderer.RefreshAsync()`

### 4.2 每帧（持续）

A) 相机中心 → tile
- `CameraCenterTileResolver.TryGetCenterTile(...)`

B) tile → visible diff
- `ChunkVisibilityCalculator.Update(centerTile)` 得到 Added/Removed

C) dirty 拉取
- `FlushDirtyChunksInstruction`（取走并清空 dirty 集合）

D) 合流调度
- Added → `MapRefreshScheduler.OnVisibleAdded`
- Dirty&Visible → `MapRefreshScheduler.OnChunkDirty`

E) 出队刷新（budget）
- `MapRefreshScheduler.Dequeue` → `MapChunkPresenter.RefreshAsync` → 渲染层刷新纹理

---

## 5. 为什么需要对象池（Presenter/Pool 的设计原因）

### 5.1 问题
当相机移动导致可见集频繁变化：
- Removed → Destroy
- Added → new GameObject + AddComponent

会产生：
- 频繁 Instantiate/Destroy 的性能抖动
- GC 压力、编辑器下层级对象频繁变化

### 5.2 当前落地方案
- `MapChunkPresenter` 不再负责 Destroy，而是 `Release(key)` 把 renderer 归还给 Pool。
- Pool 在下一次 Added 时 `Acquire(parent)` 复用，并通过 `Init(cx,cy,chunkSize)` 重新绑定 chunk。

### 5.3 后续可升级
- Pool 支持 Prefab factory（统一材质、Mesh、组件构建成本更低）。
- Pool 分桶：当未来出现多 zoom、多渲染方案时，可按“配置”分不同池。

---

## 6. 已知限制（当前实现的边界）

- 渲染方式是 Demo：Texture2D + Quad（适合验证链路，不适合极大地图/高 zoom）。
- service 的 `FlushDirtyChunks` 是“取走并清空”：
  - 多个消费者会互相抢 dirty；当前假设只有一个表现侧 Controller。
- `CopyChunkTerrain` 会分配新 byte[]（chunkSize=32 时很轻），但频繁刷新仍会有分配。

---

## 7. 可优化方向（性能/工程化）

### 7.1 减少分配（GC）
- **Chunk 快照复用**：把 `CopyChunkTerrain` 改为写入调用方提供的 buffer（例如 `byte[] dst` 或 `Span<byte>`），避免每次 new。
- **渲染像素数组复用**：`L2dMapChunkRenderer.ApplyTerrain` 里每次 new `Color32[]`；可缓存数组或使用 `NativeArray<Color32>`。

### 7.2 刷新调度升级
- 当前 Scheduler 是 FIFO；可扩展为：
  - **中心优先**：按照 chunk 到中心的距离排序/分层队列
  - **屏幕覆盖优先**：结合相机 viewport 估算可见面积/重要性
  - **合并刷新**：同一帧内对同一 chunk 多次 dirty 只刷新一次（现在已做到去重）

### 7.3 可见集算法升级
- 当前可见集是“中心 chunk + radius 的方形/菱形”。可升级为：
  - 基于相机视锥（更精确）
  - 支持 wrap 的世界（经度循环）与极区特殊处理

### 7.4 渲染升级路线
- **Tilemap（2D）**：适合正统 2D 格子玩法；并且可以做碰撞/寻路更自然。
- **Mesh/Instancing（2.5D/3D）**：适合大地图，把 tile 变成顶点/实例；可结合 GPU Instancing。
- **多层渲染**：把 `TileSchema` 扩展为多 layer（地形/覆盖/对象/光照），Renderer 按 layer 合成。

### 7.5 存储与加载升级
- **真正的流式加载**：实现 `L2dMapChunkedFileStreaming.cs`：
  - 按 chunk 块读取
  - 结合可见集“加载优先级”
  - 支持后台 IO + 主线程合并入服务
- **版本化**：在二进制 header 里添加 formatVersion、压缩标志、校验。
- **压缩**：针对 terrain byte 可以做简单 RLE/LZ4（先做 chunk 粒度压缩）。

### 7.6 服务侧更新模型升级
- dirty 目前是 HashSet：
  - 可升级为“队列 + 去重”或“版本号”。
- 如果未来要多个渲染端/订阅者：
  - 可把 dirty 做成“事件流/订阅”，避免 Flush 抢占。

---

## 8. 可扩展方向（功能）

- **多星球 / 多地图并存**：
  - `L2dMapService` 支持多个 store（MapId → Store），指令带 MapId。
- **多 zoom / LOD**：
  - 同一份业务对象在不同 zoom 显示不同粒度。
  - zoom 切换策略：预加载 + 平滑过渡。
- **地图对象系统**：
  - 把“对象/实体”作为独立 layer（不与 terrain byte 混在一个数组）。
  - dirty 按对象/按 chunk 传播。
- **网络同步**：
  - Loader/Saver 变成 Uri loader（http/assetbundle），Bootstrapper 支持增量导入。

---

## 9. 推荐的下一步（按落地优先级）

1) 把 `L2dMapChunkedFileStreaming.cs` 落地为真实 streaming loader（只加载可见 chunk 相关文件段）。
2) 减少 `CopyChunkTerrain` 与 `ApplyTerrain` 的分配（把运行时 GC 降到更低）。
3) 给 `MapRefreshScheduler` 增加“中心优先”策略（明显提升移动体验）。
4) 把 `L2dMapChunkRenderer` 替换为 Tilemap 或 MeshInstancing（取决于玩法与性能目标）。

---

## 10. 相关文档

- `Docs/UpdateDesigerVersion1.0.markdown`：解耦方案与迁移步骤（架构层面）。
- `Docs/MapRenderingDesigner.md`：渲染侧术语/流程与升级路线（表现层角度）。
- `Docs/README.L2dMap.md`：当前目录的类/方法/属性说明（更细的 API 级说明）。

