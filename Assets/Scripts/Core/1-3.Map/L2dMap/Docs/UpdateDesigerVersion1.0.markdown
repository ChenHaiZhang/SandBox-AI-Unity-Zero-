# UpdateDesigner Version 1.0（L2dMap 保存 / 加载 / 显示 / 动态更新 解耦方案）

> 基线代码：`Assets/Scripts/Core/1-3.Map/L2dMap/L2dMapFileLoadAndRenderTest.cs`
>
> 本文目标：在**保持现有 Demo 能跑**、并维持“服务侧全量常驻 + 表现侧按需可见”的前提下，给出一套更清晰、低耦合、可扩展的架构设计，将以下能力拆分为可独立演进的模块：
>
> - 地图保存（Serialize/Save）
> - 地图加载（Deserialize/Load）
> - 屏幕显示（Presentation/Rendering）
> - 动态更新（服务侧实时写入 → 屏幕侧增量刷新）

---

## 0. 现状问题（为什么要拆）

当前 `L2dMapFileLoadAndRenderTest` 一类脚本同时承担了多种职责：

- 读取文件（路径、读 IO、选择 Json/Bin 编解码）
- 解析成 `L2dMapStore`
- 通过指令流把 store 写入服务侧
- 计算可见集（camera → tile → chunk radius）
- 维护可见集差量（added/removed）
- 拉取 dirty 列表
- 创建/销毁 `L2dMapChunkRenderer` 并刷新纹理
- 控制预算刷新（budget per frame）

这会导致：

- **耦合过高**：任何一个需求（比如换存储格式、换渲染方式、换 streaming 策略）都会改同一个类。
- **复用困难**：以后要做网络加载、边下载边显示、或者改成 Tilemap/Mesh，会被现有 MonoBehaviour 逻辑绑死。
- **测试困难**：大量逻辑依赖 UnityEngine（Camera、GameObject、Plane.Raycast）导致无法纯 C# 单测。

拆分目标：
- 每个模块只负责一件事（单一职责）
- 使用稳定的接口契约连接（可替换、可测试、可 mock）
- 保留现有“指令流微服务”的线程模型（控制并发复杂度）

---

## 1. 核心约束与不变式（必须保持）

### 1.1 线程模型不变式
- 外部允许多线程并发 `MapServer.Instance.Submit(...)`
- 服务侧状态（`L2dMapService.Store`）的读取/写入必须在 `MapServerCore.Pump()` 的单线程上下文内发生
- 因此 `L2dMapService/L2dMapStore` **内部不加锁**是成立的（前提是遵守指令流约束）

### 1.2 服务侧全量常驻（你的业务诉求）
- 启动时从本地文件或其他来源加载**全量 store**并写入服务侧
- 后续服务侧会实时更新地图对象/地形（写 chunk → dirty）
- 屏幕侧仅按可见需求显示（动态创建/卸载）

### 1.3 表现层刷新规则
表现层需要两个“刷新触发源”：

1) **可见集变化触发**（camera move / focus change）：
- 新增可见 chunk：必须至少刷新一次（否则画面为空）

2) **dirty 触发**（service update）：
- 服务侧写入 chunk 后标 dirty
- 表现侧仅刷新「dirty 且可见」的 chunk

这两条路径最终应汇聚到同一个刷新队列/调度器中，由预算逻辑统一执行。

---

## 2. 分层架构（建议的模块边界）

> 这里按“可替换性/可测试性”划分边界：越靠内越纯 C#，越靠外越依赖 Unity。

### 2.1 Domain（纯 C#，不依赖 Unity）
职责：地图数据结构与规则。

- `L2dMapDefinition` / `FixedMetersGridSpec` / `GeoTileMapper` / `TileCoord`
- `L2dMapChunk` / `L2dMapStore`
- （可选）`ChunkKey`（`long` packKey 的封装）

不做：文件 IO、相机、GameObject、Texture。

### 2.2 Persistence（纯 C#，不依赖 Unity）
职责：编解码/文件格式。

- `L2dMapJsonCodec`
- `L2dMapBinaryCodec`
- Loader/Saver（见下节接口）

不做：服务 Pump、可见集、渲染。

### 2.3 Service Host（运行时服务侧）
职责：将 domain state 放入 MapServer 的服务中，并提供指令接口。

- `L2dMapService`（持有 Store + dirty 集合）
- `L2dMapInstructions`（GeoToTile/GetChunkTerrainCopy/Import/Export 等）
- （可选）`L2dMapStreamingInstructions`（UpsertChunkTerrain/FlushDirtyChunks）

不会做：文件读取、相机、渲染。

### 2.4 Streaming（纯 C#，不依赖 Unity）
职责：可见集合计算。

输入：中心 tile / chunk、chunkSize、radius
输出：`VisibleDiff { Added, Removed }`

不会做：创建 renderer、销毁、刷新。

### 2.5 Presentation / Unity（依赖 UnityEngine）
职责：把 chunk 数据做成屏幕可见对象。

- `L2dMapChunkRenderer`（Texture2D/Mesh/Tilemap 的具体实现）
- `ChunkPresenter` / `ChunkRendererPool`（管理创建/销毁/复用）
- `CameraCenterResolver`（camera → world → tile）

不会做：文件 IO、store 的内部逻辑。

---

## 3. 推荐的接口契约（解耦关键）

> 下面给的是“设计契约”，不要求你马上实现代码；但在工程演进时强烈建议以此为落地目标。

### 3.1 保存/加载：`IMapStoreLoader` / `IMapStoreSaver`

```csharp
public interface IMapStoreLoader
{
    Task<L2dMapStore> LoadAsync(string uriOrPath);
}

public interface IMapStoreSaver
{
    Task SaveAsync(string uriOrPath, L2dMapStore store);
}
```

实现建议：
- `JsonMapStoreLoader` → `L2dMapJsonCodec.ImportJsonFull`
- `BinChunkedMapStoreLoader` → `L2dMapBinaryCodec.Read`
- Saver 同理

设计原因：
- 屏蔽“数据来自哪里”（磁盘/网络/内存）
- 屏蔽“存储格式”（JSON/Bin/后续版本）
- 让加载/保存逻辑可以在 Editor/Server/CI 纯 C# 环境单测

### 3.2 服务侧导入：`IMapServiceBootstrapper`

```csharp
public interface IMapServiceBootstrapper
{
    Task ReplaceStoreAsync(L2dMapStore loaded);
}
```

实现建议：
- 内部提交指令 `ReplaceStoreFromLoaded(loaded)` 到 MapServer
- 指令执行时：SetDefinition + 遍历 chunks 写入

设计原因：
- 让“加载（Persistence）”与“写入服务（Service Host）”分离
- 未来如果要改成“分批导入/后台导入/进度条”，只改 bootstrapper

### 3.3 可见集差量：`IVisibleSetCalculator`

```csharp
public readonly struct VisibleDiff
{
    public readonly long[] Added;
    public readonly long[] Removed;
}

public interface IVisibleSetCalculator
{
    VisibleDiff Update(TileCoord centerTile);
}
```

实现建议：
- 内部持有 `prev` 集合
- 每次 Update 计算 now，diff 出 Added/Removed

设计原因：
- 将“相机移动导致的新范围应该显示哪些 chunk”剥离出来
- 避免 renderer 管理与可见集算法耦合导致 bug（例如你之前遇到的：删除了旧块但未创建新块）

### 3.4 刷新调度：`IChunkRefreshScheduler`

```csharp
public interface IChunkRefreshScheduler
{
    void OnVisibleAdded(long chunkKey);
    void OnVisibleRemoved(long chunkKey);
    void OnChunkDirty(long chunkKey);

    int DequeueRefresh(int budget, Span<long> output);
}
```

说明：
- 这个调度器负责把“新增可见”与“dirty”两条刷新触发合并，并去重
- 表现层每帧只做：`DequeueRefresh` → ensure renderer → refresh

设计原因：
- 解决“同一个 chunk 在一帧内可能既 added 又 dirty”的重复刷新
- 将刷新队列策略（FIFO/优先级/最近中心优先等）独立出来，方便迭代

### 3.5 表现层：`IChunkPresenter`

```csharp
public interface IChunkPresenter
{
    void EnsureCreated(int cx, int cy);
    void Destroy(int cx, int cy);
    Task RefreshAsync(int cx, int cy);
}
```

实现建议：
- 当前 Demo 对应：创建 GameObject + L2dMapChunkRenderer
- 未来替换：Tilemap/Mesh/Instancing

设计原因：
- 把“怎么画出来”与“什么时候需要刷新”分离

---

## 4. 数据流与时序（落地运行时流程）

### 4.1 启动时（一次性）

1) Persistence：`loader.LoadAsync(path)` 得到 `L2dMapStore loaded`
2) Service Host：`bootstrapper.ReplaceStoreAsync(loaded)`
3) Presentation：首帧建立可见集，并对所有可见 chunk 做一次 refresh（首屏填充）

### 4.2 每帧（持续）

A) 计算中心 tile
- `CameraCenterResolver`：viewport center raycast 到 z=0 平面 → (x,y) → tileX,tileY

B) 可见集差量
- `VisibleDiff diff = visibleSet.Update(centerTile)`
- foreach Added → scheduler.OnVisibleAdded(key)
- foreach Removed → scheduler.OnVisibleRemoved(key)

C) dirty 拉取（服务侧更新驱动）
- `dirtyKeys = server.FlushDirtyChunks()`（通过指令）
- foreach dirtyKey → scheduler.OnChunkDirty(key)

D) budget 刷新
- 每帧 `budget` 次：scheduler.DequeueRefresh → presenter.RefreshAsync

### 4.3 removed 的生命周期
- removed 只影响显示对象（renderer），不影响 service store
- 可选择：
  - Destroy（节省显存/对象数，但频繁创建开销大）
  - Pool（复用对象，减少 GC/Instantiate）

---

## 5. 关于“不耦合 UnityEngine”

### 5.1 必须与 UnityEngine 耦合吗？
不必须。

建议保持：
- Domain/Service/Persistence/Streaming：纯 C#，不引用 UnityEngine
- Unity 相关：只在 Presentation 层引用 UnityEngine

### 5.2 不耦合会不会困难/不好？
一般来说是更好：

- 可在 CI 做纯 C# 单测（编解码、可见集算法、dirty 调度）
- 可把 service 迁移到 headless/server（未来做联机/后台处理）
- Unity 只负责显示与输入，降低复杂度

唯一成本：
- 需要设计一层契约（接口），并把“相机中心计算”作为外部输入注入

---

## 6. 与你现有实现的对应关系（mapping）

| 现有类/方法 | 拆分后归属 | 说明 |
|---|---|---|
| `LoadStoreAsync()` | Persistence / Loader | 从 MonoBehaviour 抽离 |
| `ReplaceStoreFromLoaded` | Service Host / Bootstrapper | 保持指令执行不变 |
| `TryGetCameraCenterTile` | Presentation / CameraCenterResolver | Unity-only |
| `RebuildVisibleSet`（含 diff） | Streaming / VisibleSetCalculator | 纯 C# 可测试 |
| `_refreshQueue` + added/dirty 入队 | RefreshScheduler | 去重、优先级、budget |
| `EnsureChunkRendererAndRefreshAsync` | Presenter | 负责 ensure + refresh |

---

## 7. 迁移步骤（建议按风险从低到高）

> 目标：每一步都保持项目能跑。

### Step 1：抽 Loader（最低风险）
- 把 `LoadStoreAsync()` 移到 `L2dMap.Persistence`（或同目录新文件）
- MonoBehaviour 只调用 `loader.LoadAsync(path)`

### Step 2：抽 Bootstrapper（风险低）
- 把 `ReplaceStoreFromLoaded` 指令变成可复用的“服务导入器”
- 可以保留指令结构，只移动到单独文件

### Step 3：抽 VisibleSetCalculator（中风险）
- 把 `RebuildVisibleSet` 里的 set/diff 逻辑搬到纯 C# 类
- MonoBehaviour 仅消费 diff：Added 入队；Removed destroy/pool

### Step 4：抽 RefreshScheduler（中风险）
- 增加“去重+两路触发合流”调度器
- MonoBehaviour 每帧：flush dirty → notify scheduler → budget dequeue refresh

### Step 5：抽 Presenter/Pool（中风险）
- 把 renderer 的创建/销毁/Refresh 统一放到 Presenter
- 未来可无痛替换渲染实现

---

## 8. 细节补充（容易踩坑的点）

### 8.1 首屏必须 refresh 一次
- 因为全量加载阶段（ReplaceStoreFromLoaded）故意不标 dirty
- 所以首屏需要 `EnqueueVisibleAllForFirstFrame` 或 scheduler 里把初始可见 All 视为 Added

### 8.2 相机移动导致“消失但不生成”的根因
- Destroy removed 没问题
- 缺的是 Added 触发 refresh（创建 renderer）
- 因此：Added 必须进 refresh 队列（你现在已修复）

### 8.3 FlushDirty 的调用位置
- Flush 是“获取并清空”，意味着：
  - 多个消费者会互相抢数据
  - 建议由唯一的 Presentation Controller 负责 flush（或由服务侧提供订阅机制）

### 8.4 大地图性能
- 你当前选择“服务侧全量常驻”，则瓶颈转向：
  - 内存占用（chunk 数量 * chunkSize^2）
  - refresh 频率（dirty 多）
  - 创建/销毁对象频率（可用 pool 优化）

---

## 9. 推荐的下一步（V1.1/V2.0 方向）

- **Renderer Pool**：减少 GC/Instantiate
- **Refresh 优先级**：离中心更近优先刷新；或者按屏幕覆盖优先
- **Chunk LOD/多 zoom**：未来 zoom 变化时的渐进加载/显示
- **事件订阅替代 flush**：dirty 用事件流（队列）而不是每帧 flush 拉取

---

## 10. 结论

通过“Domain / Persistence / Service Host / Streaming / Presentation”这种分层，并用 Loader/Bootstrapper/VisibleSetCalculator/Scheduler/Presenter 等接口把边界固化，你可以在不改变当前运行逻辑的前提下，获得：

- 保存/加载与显示完全解耦
- 动态更新（dirty）与可见集（camera move）解耦
- 未来替换渲染方式（Texture2D → Tilemap → Mesh）几乎不影响其他层
- 大部分逻辑可迁移到纯 C# 单测，提高稳定性

---

## 11. V1 落地进度（已按步骤迁移的内容）

当前仓库已新增/落地以下拆分组件（对应本文 Step 1~4 的最小实现）：

- Loader（Persistence）：`FileMapStoreLoader` + `IMapStoreLoader`
- Bootstrapper（写入服务）：`MapStoreBootstrapper`
- VisibleSetCalculator：`ChunkVisibilityCalculator`
- Dirty 指令：`FlushDirtyChunksInstruction`（替代对某些符号解析不稳定的依赖）
- Definition 屏障：`WaitForDefinitionReadyInstruction`
- RefreshScheduler：`MapRefreshScheduler`
- Presenter：`MapChunkPresenter`
- 组合脚本（新的入口）：`L2dMapFileLoadAndRenderControllerV1`

说明：
- 旧脚本 `L2dMapFileLoadAndRenderTest` 仍保留，但已标注 Obsolete，建议场景中逐步替换。

下一步建议（V1.1）：
- 将 `MapChunkPresenter` 改为对象池形式（避免频繁 Destroy/Instantiate）。
- 将 refresh 队列改为可配置优先级（中心优先、屏幕覆盖优先）。
