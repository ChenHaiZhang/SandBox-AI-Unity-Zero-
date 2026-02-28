# Map 微服务（指令流）设计说明

> 目录：`Assets/Scripts/Core/1-3.Map`

这套实现把“地图相关业务”包装成一个**单例微服务**（`MapServer.Instance`），对外暴露统一的 **Submit(指令)** API。

- **输入形态**：指令流（`Instruction`）。调用方把参数封装到指令里，提交到服务。
- **并发模型**：
  - 任意线程可并发 `Submit()`（入队是并发安全的）。
  - 业务执行由宿主 `Pump()` 在**单线程**驱动（Unity 下是主线程）。
- **输出形态**：
  - 无返回：`Submit(IInstruction)` fire-and-forget。
  - 有返回：`Submit(IInstruction<TResult>) -> Task<TResult>`。

## 子模块入口

- **L2dMap（米制一致的二维块地图）**：`L2dMap/README.L2dMap.md`
  - 说明：逐类解释 `Assets/Scripts/Core/1-3.Map/L2dMap` 下的每个类型、成员与设计原因。
  - 配套设计文档：同目录下 `MapDesigner.md`（总体方案/文件格式/边界契约）。

---

## 设计总览（为什么这么设计）

### 1) 解决 Unity 的“主线程 API 约束” + 多线程请求并发
Unity 的绝大多数 API（比如 `Time.frameCount`、`GameObject` 等）只能在主线程调用。
但你的业务请求（网络、IO、AI、后台计算）往往来自线程池或其它线程。

因此采用经典的**MPSC -> SPSC** 模式：

- **MPSC (Multi-Producer Single-Consumer)**：多个线程同时生产（`Submit`），单个线程消费（`Pump`）。
- 消费线程由宿主决定：Unity 里注入到 `PlayerLoop`，确保执行发生在主线程。

### 2) Core 与 Unity 解耦：可复用、可测试、可演进
- `MapServerCore` 与 `MapServerServices` 完全不依赖 `UnityEngine`。
- Unity 相关的“如何每帧驱动执行”的细节收敛在 `UnityMapServerHost`。

好处：
- **可复用**：同一份核心可以跑在纯 .NET 服务器进程。
- **可测**：单元测试里手动 `Pump()`，可以可控地推进指令执行。
- **演进空间大**：在不改业务代码的情况下替换宿主（Timer/线程/Actor 系统）。

### 3) 指令（Instruction）承载“输入协议”，服务（Services）承载“业务逻辑”
- 指令：参数封装 + 调用入口（`Execute`）。
- 服务：真正读写状态、校验、查询、聚合逻辑。

这样做的原因：
- 指令往往数量多、非常轻量；业务逻辑集中到 Service 更利于维护与测试。
- Service 可以维持“单线程可变状态”而无需锁（见并发说明）。

---

## 线程与并发契约（非常重要）

### Submit / Pump 的契约
- ✅ `Submit(...)`：**可多线程并发调用**。
- ✅ `Pump(...)`：必须由**宿主指定的那条线程**调用。
  - Unity Host 下就是主线程（PlayerLoop 内）。
  - 不要多个线程并发 `Pump`。

### 关于业务状态（例如 `MapQueryService._maps`）
`MapQueryService` 使用普通 `Dictionary<int,string>`，它本身**不是线程安全的**。

但是在本设计中它仍然安全，原因是：
- `_maps` 只会在指令的 `Execute()` 中被访问。
- `Execute()` 只在 `MapServerCore.Pump()` 里被调用。
- `Pump()` 被约束为单线程调用。

因此：
- ✅ 只要遵守契约（单线程 Pump，不在 Service 内开线程改状态），就不会出现多个线程同时读写 `_maps` 的问题。
- ❌ 如果你绕开指令流，从多个线程直接调用 `MapQueryService.Upsert/TryGetName`，或者在 Service 内部开启 Task 改写 `_maps`，就会有并发读写风险。

---

## 文件与类型逐一说明

以下按文件列出每个类型/成员，并解释用途与设计原因。

---

# `MapServerCore.cs`

## `public sealed class MapServerCore`
**定位**：纯 C# 的“指令流微服务核心”，提供并发入队 + 单线程执行 + Task 结果回传。

### `public MapServerServices Services { get; }`
- **作用**：业务服务容器。所有业务状态与逻辑应放到 `Services` 里。
- **设计原因**：
  - 把“执行框架（队列/泵/任务回传）”与“业务逻辑”分离。
  - core 可复用、易测。

### `public interface IInstruction`
- **签名**：`void Execute(MapServerCore server)`
- **作用**：无返回值指令。用于写入/更新/触发行为。
- **设计原因**：
  - 使用显式的 `Execute`，让指令像“消息”一样被泵执行。
  - 让调用方不必关心线程切换细节。

### `public interface IInstruction<TResult>`
- **签名**：`TResult Execute(MapServerCore server)`
- **作用**：有返回值的查询指令。
- **设计原因**：
  - 结合 `TaskCompletionSource<TResult>` 实现异步返回。

### 字段：`private readonly ConcurrentQueue<IInstruction> _inbox`
- **作用**：并发安全的请求队列（多线程 Submit 只做 enqueue）。
- **设计原因**：
  - `ConcurrentQueue` 是 MPSC 典型组件，降低锁争用。

### `public int MaxQueueSize { get; set; } = 0;`
- **作用**：可选的队列上限（背压）。`0` 表示不限制。
- **设计原因**：
  - 防止突发洪峰导致内存无限增长。
  - 在爆发场景下更快失败（fail-fast），便于定位与降级。

### `public void Submit(IInstruction instruction)`
- **作用**：提交无返回指令。
- **线程安全**：可并发。
- **设计原因**：
  - 对外提供最简单的 fire-and-forget。

### `public Task<TResult> Submit<TResult>(IInstruction<TResult> instruction, CancellationToken cancellationToken = default)`
- **作用**：提交有返回指令，并返回 `Task<TResult>`。
- **实现关键点**：
  - 用 `TaskCompletionSource<TResult>` 在 Pump 线程完成结果。
  - `TaskCreationOptions.RunContinuationsAsynchronously`：避免在 Pump 线程上内联执行 continuation，降低卡帧风险。
  - 支持 `CancellationToken`：入队后、执行前可取消。

### 内部类：`private sealed class TaskInstruction<TResult> : IInstruction`
- **作用**：把 `IInstruction<TResult>` 适配为 `IInstruction`，并将执行结果写回 `TaskCompletionSource`。
- **设计原因**：
  - 队列只需要存 `IInstruction` 一种类型，简化调度。
  - 通过适配层统一异常捕获与 task 完成。

### `public void Pump(int maxPerTick = 128)`
- **作用**：在宿主指定线程执行一批指令。
- **参数**：
  - `maxPerTick`：每次 Pump 最大处理条数，防止单帧处理过多导致卡顿。
- **设计原因**：
  - 把“什么时候执行”交给宿主（Unity 主循环 / 服务器 loop）。
  - 保持核心不依赖 Unity。
- **注意**：不要多线程并发 Pump。

---

# `MapServerServices.cs`

## `public sealed class MapServerServices`
**定位**：业务服务容器（一个 Core 对应一份 Services）。

### `public MapQueryService MapQuery { get; } = new MapQueryService();`
- **作用**：示例业务服务：地图查询与管理。
- **设计原因**：
  - 通过 Services 聚合多个业务子服务（未来可扩展为 `Pathfinding`、`EntityRegistry` 等）。

## `public sealed class MapQueryService`
**定位**：示例业务服务，维护地图 id->name 的状态。

### 字段：`private readonly Dictionary<int, string> _maps`
- **作用**：存储地图数据。
- **设计原因**：
  - 在“单线程 Pump”契约下，使用普通 `Dictionary` 更快、更少分配。
  - 避免过早用 `ConcurrentDictionary` 带来的额外开销与复杂语义。

### `public int Count => _maps.Count;`
- **作用**：当前地图数量。
- **并发注意**：只有在 Pump 线程/契约下读取才安全。

### `public void Upsert(int mapId, string name)`
- **作用**：写入或更新地图名称。
- **校验**：
  - `mapId` 必须 > 0。
  - `name` 不能为空或全空白。
- **设计原因**：
  - 通过参数校验让错误尽早暴露（fail-fast）。

### `public bool TryGetName(int mapId, out string name)`
- **作用**：按 id 查询地图名称。
- **校验**：`mapId` 必须 > 0。
- **返回**：存在返回 true 并输出 `name`。

---

# `MapInstructions.cs`

## `public static class MapInstructions`
**定位**：指令集合（纯 C# 示例）。

- 指令 = “可序列化的输入 + 执行入口”。
- 推荐让指令尽量是 `readonly struct`，减少 GC。

### `public readonly struct UpsertMap : MapServerCore.IInstruction`
- **用途**：写入/更新地图信息（无返回）。

#### 字段
- `_mapId`：地图 ID。
- `_name`：地图名称。

#### 构造函数 `UpsertMap(int mapId, string name)`
- **作用**：封装输入参数。

#### 方法 `public void Execute(MapServerCore server)`
- **作用**：把写入逻辑委托给 `server.Services.MapQuery.Upsert`。
- **设计原因**：
  - 指令只做路由与轻量校验；业务集中在 Service。

### `public readonly struct GetMapName : MapServerCore.IInstruction<string>`
- **用途**：按 mapId 查询 mapName（有返回）。

#### 字段 `_mapId`
- 保存查询参数。

#### 构造函数 `GetMapName(int mapId)`
- 封装输入参数。

#### 方法 `public string Execute(MapServerCore server)`
- **返回**：存在返回 name，不存在返回 `null`。
- **设计原因**：
  - 示例选择 `null` 表示不存在，避免抛异常；
  - 也可以改成抛异常或返回 Option/Result 类型（见后续改进）。

---

# `UnityMapServerHost.cs`

## `public static class UnityMapServerHost`
**定位**：Unity 适配层（Host）。负责把 `MapServerCore.Pump()` 注入 Unity `PlayerLoop`，使其每帧在主线程执行。

### 字段：`private static readonly Lazy<MapServerCore> LazyCore`
- **作用**：延迟创建核心实例。
- **设计原因**：
  - 避免静态初始化顺序问题。
  - 让 Core 在第一次使用时创建。

### `public static MapServerCore Core => LazyCore.Value;`
- **作用**：全局核心实例入口（Host 内部单例）。

### `public static MapServer Instance => MapServer.Instance;`
- **说明**：对外 facade 的入口，保持 API 统一。

### `public static bool IsOnUnityMainThread`
- **作用**：调试断言是否在 Unity 主线程。
- **设计原因**：
  - 便于排查错误调用（例如在非主线程执行 Unity API）。

### `Install()`（带 `[RuntimeInitializeOnLoadMethod]`）
- **作用**：在 `BeforeSceneLoad` 阶段安装 PlayerLoop 回调。
- **设计原因**：
  - 不需要手动创建 GameObject，也不需要用户主动启动服务。
  - “可用即存在”，提升易用性与一致性。

### `PumpSystem()`
- **作用**：每帧调用 `Core.Pump(maxPerTick: 256)`。
- **异常处理**：catch 并 `Debug.LogException`。
- **设计原因**：
  - Host 层负责 Unity 环境下的日志/容错策略。
  - Core 层保持纯净，不依赖日志系统。

### `TryInject(...)` / `InjectAtEnd(...)`
- **作用**：把 Pump 回调注入到指定 PlayerLoop 节点（优先 `Update`，失败则插到末尾）。
- **设计原因**：
  - 兼容不同 Unity 版本/PlayerLoop 结构。
  - 把 Pump 放在 Update 尾部，尽量减少对 Unity 内部顺序的影响。

---

## `public sealed class MapServer`
**定位**：Unity facade（外观层）。

- 对外保留 `MapServer.Instance.Submit(...)` 的单例微服务入口。
- 内部不关心 Pump，不关心线程切换，只负责把请求转发给 Core。

### 内部接口：`IMapInstruction` / `IMapInstruction<TResult>`
- **作用**：保留一套 facade 层指令接口。
- **设计原因**：
  - 兼容你可能已有的旧指令风格。
  - 同时也为“可以包含 Unity API 的指令”提供位置。

### `public static MapServer Instance`
- **实现**：`Lazy<MapServer>`
- **作用**：单例入口。
- **设计原因**：
  - 与 Core/Host 解耦；调用方只认这个 facade。

### `public int MaxQueueSize { get; set; }`
- **作用**：透传到 `UnityMapServerHost.Core.MaxQueueSize`。

### `public void Submit(IMapInstruction instruction)`
- **作用**：提交 facade 指令。
- **实现**：用 `Adapter` 适配为 `MapServerCore.IInstruction`。

### `public Task<TResult> Submit<TResult>(IMapInstruction<TResult> instruction, CancellationToken cancellationToken = default)`
- **作用**：提交 facade 查询指令并返回 Task。

### 便捷重载：
- `public void Submit(MapServerCore.IInstruction instruction)`
- `public Task<TResult> Submit<TResult>(MapServerCore.IInstruction<TResult> instruction, CancellationToken cancellationToken = default)`

**设计原因**：
- 支持“第二种方式”：业务指令完全放在纯 C# 层（`MapInstructions`），不必实现 facade 接口。
- 让业务代码更容易脱离 Unity，测试更简单。

### 适配器：`Adapter` / `Adapter<TResult>`
- **作用**：把 facade 的 `IMapInstruction` 包装成 Core 指令接口。
- **设计原因**：
  - 让队列与执行框架只认 Core 指令接口，减少泛型/分支。

### 示例指令：`public readonly struct GetFrameCount : IMapInstruction<int>`
- **Execute**：`Time.frameCount`
- **说明**：这是一个“Unity 相关指令”的演示。
- **设计原因**：
  - 证明只要执行发生在 PlayerLoop 主线程，指令就可以安全调用 Unity API。

---

# `MapServerSmokeTest.cs`

## `public sealed class MapServerSmokeTest : MonoBehaviour`
**定位**：可视化/运行时冒烟测试脚本。挂到场景中运行，验证并发 Submit、业务指令、取消、背压等行为。

> 注意：这是运行时测试（PlayMode），不是纯单元测试。

### Inspector 字段
- `concurrentRequests`：每轮并发请求数量。
- `rounds`：执行轮数。
- `testCancellation`/`cancellationRequests`：是否测试取消及请求数量。
- `testQueueOverflow`/`overflowMaxQueueSize`：是否测试队列背压溢出。

### `private async void Start()`
- **作用**：按配置依次运行四类测试。
- **设计原因**：
  - 在 Unity 环境里最快验证主线程 Pump + 并发 Submit 行为。

### `TestBuiltinInstruction_ConcurrentGetFrameCount()`
- **验证点**：
  - 多线程并发提交 `GetFrameCount` 指令。
  - `Task.WhenAll` 等待结果。

### `TestCoreBusinessInstructions_MapQuery()`
- **验证点**：
  - 使用纯 C# 的 `MapInstructions.UpsertMap/GetMapName`。
  - 覆盖“第二种方式”：业务逻辑在 core/services，Unity 只是宿主。

### `TestCancellation_SubmitTask()`
- **验证点**：
  - 入队后执行前，取消 token 让一部分请求被取消。
  - 另一部分请求可正常返回。

### `TestBackpressure_QueueOverflow()`
- **验证点**：
  - 临时设置 `MaxQueueSize` 很小，瞬间并发提交大量请求。
  - 预期出现部分 `InvalidOperationException`。

---

## 可选的更好实现方式（建议项）

以下不是“必须”，但在规模变大后通常会更好。

1) **返回值语义更清晰**
- 当前 `GetMapName` 用 `null` 表示不存在。
- 可改为：
  - `bool TryGet...` 风格结果对象；或
  - 自定义 `Result<T>`（含错误码/消息）。

2) **更强的背压策略**
- 当前背压是“超过上限直接抛异常”。
- 也可以改为：
  - `TrySubmit` 返回 false（无异常）；
  - 或使用 `Channel<T>` 并支持 async 等待入队（会改变调用语义）。

3) **可观测性**
- 增加：队列长度、处理耗时、执行失败计数、慢指令报警等。
- Host 层可以按 Unity/Server 环境分别接入日志系统。

4) **纯单元测试**
- 为 `MapServerCore + MapServerServices` 写 EditMode/NUnit 测试：
  - 不依赖 Unity 场景；
  - 手动 Pump 驱动执行，断言结果。

---

## 常见问题（FAQ）

### Q: 我需要主动创建服务吗？
A: 不需要。
- Unity 中 `UnityMapServerHost.Install()` 会在启动时自动注入 PlayerLoop。
- `MapServerCore` / `MapServer` 都是 Lazy 单例，首次使用自动创建。

### Q: 多个线程同时修改和读取 `MapQueryService._maps` 会有问题吗？
A: 如果你严格按设计使用（只通过 Submit 提交指令，并且只有 PlayerLoop 主线程 Pump 执行），则不会。
- `_maps` 的读写都发生在 Pump 线程。
- 问题只会出现在你绕开队列从多线程直接调用 Service 或在 Service 内部另开线程改写状态。
