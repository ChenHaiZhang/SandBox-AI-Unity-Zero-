# L2dMap Tile 三层要素设计（Terrain Height Layers / Weather / Objects）

> 目的：在现有 L2dMap 架构（Store 常驻 + 指令流 Pump 单线程写入 + 渲染侧快照 Copy + dirty 增量刷新 + chunk 可见流式加载）基础上，扩展 **tile 级要素**：
> - **地形层**：同一 (x,y) 可存在多个高度层（heightIndex），且 **每个高度层只有一种地形类型**。
> - **天气层**：气温、天气类型、风向（可选风速）。
> - **对象层**：对象 id 与位置（例如植物对象）。

本文先定“成熟设计方案”，**不着急改代码**。同时同步解释关键约束、数据结构、序列化格式、dirty 策略与渲染策略，并给出迁移落地顺序。

---

## 0. 背景与现状（与现有代码对齐）

当前仓库里 L2dMap 的关键设计点：

- **服务侧（Service / Store）**
  - `L2dMapStore`：内存仓库，持有 `Definition + chunks`。
  - `L2dMapService`：业务服务，强调 **只能在 MapServerCore.Pump 单线程**访问与写入（通过 Instruction 流）。
  - Dirty：当前是 `HashSet<long> _dirtyChunks`，粒度是“chunk 变更”。

- **渲染侧（Unity）**
  - 不直接读 `L2dMapStore`，而是通过指令流拿 **只读快照 Copy**（例如 `CopyChunkTerrain` / `GetChunkTerrainCopy`）。
  - 通过可见 chunk 计算与刷新预算（budget）避免卡顿。

- **持久化（Persistence）**
  - `L2dMapJsonCodec`：极简 JsonFull（为了兼容 Unity JsonUtility），当前只存 terrainType。
  - `L2dMapBinaryCodec`：BinChunked。近期已升级为 **ChunkData TLV(tag-length-value)** 的可扩展结构，并保持对旧格式兼容。

本设计方案要求：**新增 tile 要素时不能破坏上述线程契约与解耦方式**。

---

## 1. 新需求（明确、可实现的定义）

### 1.1 Tile 地形层（按高度分层）

- 对每个 tile 坐标 `(tileX, tileY)`，地形不再是一层，而是一个“高度 -> 类型”的映射：

  ```text
  (tileX, tileY) → { (heightIndex → terrainType) }
  ```

- **每个 heightIndex 只允许一种 terrainType**。
- terrainType 的枚举示例：
  - Air（空气地形）
  - Dirt（土块地形）
  - Rock（石块地形）
  - Swamp（沼泽地形）
  - Sand（沙块地形）
  - Water（水块地形）

### 1.2 HeightIndex 与 tile 尺寸的单位约束

- **heightIndex 与 tile 的 x/y 尺寸保持同一单位**。
  - 即：1 个 heightIndex 的高度 = 1 个 tile 的边长单位。
  - 这是典型的“tile 体素”模型：

  ```text
  tile 矩形底面：1x1
  体素高度步进：1
  ```

- 结果：地图空间是“2D 网格 + 竖直离散层”，非常适合：
  - 体素/方块世界表现
  - 简单的建筑/堆叠
  - 路径/遮挡/可达性按层扩展

> 备注：如果未来需要“米制高度/真实地形”，可以做第二套映射（meters <-> heightIndex），但本版本以 **与 tile 单位一致** 为标准。

### 1.3 Tile 天气层

每个 tile 需要：
- 气温 temperature
- 天气类型 weatherType
- 风向 windDirection

可选扩展：风速、湿度、降雨强度等。

### 1.4 Tile 对象层

每个 tile 可包含 0..N 个对象：
- objectId（稳定 ID）
- position（至少 tileX/tileY/heightIndex；可选 tile 内偏移）
- typeId / prefabId（例如植物、矿石、建筑物）

---

## 2. 关键原则：Tile 要素 = Layer；Chunk 仍是最小 IO 单元

虽然需求是 tile 级，但工程应继续以 **chunk** 作为：
- 内存缓存单位
- 流式加载/卸载单位
- dirty 标记与刷新单位
- 序列化分页单位

因此设计采用：

- `Chunk` 持有多个 **Layer**（地形高度层 / 天气 / 对象）。
- 渲染侧按需只拉取“可见 chunk + 需要的 layer 快照”。

这样做的原因：
1. **性能**：不可能在运行时按 tile 读写文件或刷新渲染。
2. **解耦**：服务侧能全量持有并更新，渲染侧只关心可见与 dirty。
3. **可扩展**：新增 layer 不破坏已有数据与渲染逻辑。

---

## 3. 三层 Tile 数据模型（推荐落地形态）

### 3.1 TerrainHeightLayers（地形高度层）

#### 3.1.1 数据结构选择

由于“每个 tile 可能有多个高度层”，但**绝大多数高度层在一个 chunk 中不会出现**，推荐用：

- **高度层稀疏列表**：`List<HeightLayer>`
- 每个 `HeightLayer` 内都有一个 **定长 tile 数组**（长度 = chunkSize*chunkSize）

理由：
- 只为“出现的高度层”分配内存
- 每层是连续数组，CPU cache 友好，适合 memcpy / 序列化
- 读写某个 tile/某个高度层成本为 O(1)

#### 3.1.2 HeightLayer 的建议字段

- `int heightIndex`：该层的高度索引
- `byte[] terrainType`：该高度层对于 chunk 内每个 tile 的地形类型

其中 `terrainType` 长度：`chunkSize * chunkSize`，索引：`localIndex = localY * chunkSize + localX`。

#### 3.1.3 关于“空气/Air”的默认规则

建议约定：
- 若某个 heightIndex 层不存在 -> 视为 Air
- 若 heightIndex 层存在但某 tile 未设置 -> 视为 Air

这样可以：
- 保持稀疏性
- 避免强制初始化所有高度层

### 3.2 WeatherLayer（天气层，tile 定长）

天气数据通常更新频繁，但结构稳定，推荐定长数组：

- `short[] temperatureC_x10`（例如 253 表示 25.3℃）
- `byte[] weatherType`
- `byte[] windDir256`（0..255 映射 0..360°）

理由：
- 定长数组支持 O(1) 随机访问
- Copy 快照成本可控
- 易于后续改为压缩/分辨率降采样

> 如果未来天气粒度不需要每 tile 一份，可改为“每 2x2 tile 一个样本”，但本设计先满足需求。

### 3.3 ObjectsLayer（对象层，稀疏）

对象是稀疏的、增删改频繁的，推荐：

- `List<MapObject>` 作为权威存储

每个对象建议字段：
- `long objectId`
- `int tileX, tileY`
- `int heightIndex`
- 可选：tile 内偏移 `ushort offsetX, offsetY`
- `int typeId`

#### 3.3.1 是否需要“tile->对象索引”？

- 小规模对象：不需要，渲染侧拉完整列表即可。
- 对象非常多且需要“按 tile 查询/碰撞”：
  - 增加 `Dictionary<TileKey, List<int>>` 或 `List<int>[] tileToObjectIndices`
  - 并在服务侧写入时维护索引

本方案建议：**第一版先不做索引**，先跑通分层与序列化/dirty。

---

## 4. 可视地形的显示策略（你的要求：按“指定高度”显示）

你明确提出：
> 地形显示时用 **指定的 tile 的高度** 作为 tile 的可视地形

这意味着渲染侧不再默认取“最高/最低/非空气顶面”，而是：

- 给定一个 `visibleHeightIndex`（可来自：摄像机高度、UI 滑杆、玩家所在层、关卡设定等）
- 对每个 tile：
  - 查询该 tile 在 `visibleHeightIndex` 层的 `terrainType`
  - 用该 terrainType 作为该 tile 的可视类型

伪逻辑：

```text
visibleTerrainType(tileX,tileY) = terrainTypeAt(tileX,tileY, visibleHeightIndex)
如果该层不存在/为空 => Air
```

### 4.1 关键好处
- 逻辑简单：显示层就是一个切片
- 适合“分层建筑/地下/多层世界”的展示
- 可扩展：同一份数据支持多种视角（不同高度切片）

### 4.2 可以追加的增强（可选）
- 叠加显示：显示层 + 半透明显示上一层（用于上下文）
- 边缘高亮：当上层非空气而当前层为空时，标记遮挡

---

## 5. Dirty 策略：从“chunk dirty”升级到“layer dirty mask”

现有：`MarkChunkDirty(cx,cy)` + `FlushDirtyChunks()`。

升级建议：
- 仍以 chunk 为单位 Flush，但携带 `DirtyMask`：

```text
DirtyMask:
- Terrain = 1
- Weather = 2
- Objects = 4
```

服务侧写入时：
- 修改地形 -> 标记 Terrain bit
- 修改天气 -> 标记 Weather bit
- 修改对象 -> 标记 Objects bit

渲染侧刷新时：
- 只刷新 dirty 的层（例如对象变了就不重绘地形贴图/mesh）

> 注意：线程模型不变，dirty 标记只能在 Pump 单线程执行（通过 Instruction）。

---

## 6. 快照 Copy API：对渲染侧暴露“只读数据快照”而不是引用

延续现有 `CopyChunkTerrain` 思路，新增：

- `CopyChunkTerrainSlice(chunkX, chunkY, visibleHeightIndex)`
  - 返回该 chunk 在指定 heightIndex 下的 `byte[] terrainTypeSlice`
  - 这是最贴合你“按指定高度显示”的渲染输入

- `CopyChunkWeather(chunkX, chunkY)`
  - 返回天气数组（可打包成 struct 或多数组）

- `CopyChunkObjects(chunkX, chunkY)`
  - 返回对象列表的拷贝（或 DTO 数组）

设计原因：
- 避免渲染侧无意修改 Store 内存
- 保证多线程下数据一致性
- 便于未来换成更高性能的共享只读视图（NativeArray/Unsafe）

---

## 7. 持久化与格式：TLV 分段 = 可扩展、可兼容

当前 `L2dMapBinaryCodec` 已升级为：
- ChunkData 使用 TLV(tag-length-value)
- 遇到未知 tag 可跳过
- 同时兼容旧版 chunk data（只有 terrainLength+terrainBytes）

### 7.1 推荐的 TLV 负载（未来写入）

- `TerrainHeightLayersV1`：
  - `int layerCount`
  - 循环每层：
    - `int heightIndex`
    - `int dataLen`
    - `byte[dataLen] terrainType`（dataLen = chunkTileCount）

- `WeatherV1`：
  - `int tileCount`
  - `short[tileCount] temperatureC_x10`
  - `byte[tileCount] weatherType`
  - `byte[tileCount] windDir256`

- `ObjectsV1`：
  - `int objectCount`
  - 循环对象：
    - `long objectId`
    - `int tileX, tileY`
    - `int heightIndex`
    - `ushort offsetX, offsetY`（可选）
    - `int typeId`

### 7.2 JSON 格式策略

由于 Unity 的 `JsonUtility` 限制（不支持 Dictionary，多态弱），建议：
- JSON 继续作为“调试/导出可读”用途
- 真正大地图使用 BinChunked

如果未来 JSON 也要完全支持，要么：
- 引入 `System.Text.Json` 或 `Newtonsoft.Json`
- 或者用自定义 JSON writer

---

## 8. 落地迁移顺序（推荐一步一步实现，始终保持可跑）

> 目标：每一步都能跑 Demo、能保存/加载、能显示可见 chunk。

1. **Domain 扩展**：在 `L2dMapChunk` 接入 TerrainHeightLayers / Weather / Objects 的数据结构（先内存，不马上改渲染）。
2. **Service API**：提供写入方法 + layer dirty 标记（mask）。
3. **Instruction**：增加 Copy API（terrain slice / weather / objects）。
4. **渲染侧**：
   - 把 `ChunkRenderer` 的输入改为 `terrain slice`（指定 visibleHeightIndex）。
   - 加一个简单 UI/快捷键切换 visibleHeightIndex。
5. **Persistence**：在 BinChunked 的 TLV 中写入/读取三层数据。
6. **测试/性能**：
   - 大地图全量加载、局部可见刷新
   - 高频对象更新：只刷新 Objects dirty 的可见 chunk

---

## 9. 风险与边界条件（提前规避）

- **高度层爆炸**：如果 heightIndex 范围太大且层太多，会导致内存上升。解决：稀疏层 + 上限 + LOD。
- **对象频繁增删**：建议对象层独立 dirty，避免触发地形重绘。
- **天气频率高**：可考虑降低分辨率（每 2x2 tile 一个样本）或分帧刷新。
- **并发**：外部多线程可 Submit 指令并发提交，但 Store 仍只在 Pump 单线程写，避免锁与数据竞争。

---

## 10. 结论（本版本的“最关键落地口径”）

- heightIndex 与 tile 的 x/y 尺寸单位一致（体素层）。
- 地形显示采用“指定高度切片 visibleHeightIndex”，而不是自动取顶面。
- 三层要素按 Layer 组织，chunk 为 IO 单元。
- BinChunked 使用 TLV 分段，保证扩展与兼容。
- 服务侧 dirty 从 chunk 单粒度升级为 layer mask，渲染只刷新 dirty+可见。

---

## 附：术语表

- **Tile**：二维网格单元（tileX,tileY）。
- **HeightIndex**：离散高度层索引，与 tile 尺寸同单位（1 步 = 1 tile 高度）。
- **Chunk**：由 chunkSize*chunkSize 个 tile 组成的块，是 IO/缓存/刷新单位。
- **Layer**：某一类要素数据，例如地形高度层、天气、对象。
- **TLV**：Tag-Length-Value，可扩展的二进制数据段编码方式。

---

## 11. 实施计划（按步骤落实，始终可跑 + 关键步骤人工验证）

> 本章节把“第 8 节迁移顺序”进一步细化为可执行的实施清单。
> 原则：**每一步提交后都能进 Play、能看到可见 chunk，且能通过现有测试入口/调试脚本人工验收。**
>
> 术语：
> - “保持可跑”：进入 Unity Play 不报错；地图 chunk 仍能渲染。
> - “人工验证”：你在 Editor 里通过按键/Inspector/日志判断功能可行。

### Step 1：Domain 扩展（三层数据结构先落内存，不改渲染）

**目标**：让 `L2dMapChunk` 能承载地形高度层/天气/对象三层数据，但仍保留旧字段与旧渲染路径（保证现有 Demo 不动也能跑）。

**改动范围（预计）**：
- `L2dMap/Domain/L2dMapChunk.cs`
- `L2dMap/Domain/L2dMapTypes.cs`（若需要新增 DTO/struct）

**实现要点**：
- TerrainHeightLayers：`List<HeightLayer>`（`heightIndex` + `byte[] terrainType`）
- WeatherLayer：三条定长数组（长度=chunkTileCount）
- ObjectsLayer：`List<MapObject>`（objectId + tileX/tileY + heightIndex + 可选 offset/typeId）
- **必须保留并继续初始化**：现有 `TerrainType(byte[])`，否则当前渲染会断。

**人工验证（你来验收）**：
1. 直接 Play 现有场景/现有 Demo。
2. 预期：画面效果与改动前完全一致（因为渲染仍使用 `TerrainType`）。

**失败排查**：
- 若编译错误：通常是命名空间不一致或缺少 using。
- 若运行时报 Null：检查 `L2dMapChunk` 构造函数是否仍初始化 `TerrainType`。

---

### Step 2：Service dirty 升级为 Layer DirtyMask（兼容旧 FlushDirtyChunks）

**目标**：服务侧支持“按层 dirty”，但旧的 `FlushDirtyChunks()` 仍能工作，保证现有 Controller/Renderer 可跑。

**改动范围（预计）**：
- `L2dMap/Service/L2dMapService.cs`
- `L2dMap/Service/L2dMapStreamingInstructions.cs`（若需要同步调用新方法）

**实现要点**：
- 新增 `DirtyMask`（Terrain/Weather/Objects 三位）。
- Service 内部用 `Dictionary<long, DirtyMask>` 聚合，而不是只有 `HashSet<long>`。
- 保留旧接口：`FlushDirtyChunks()` 返回“mask!=0 的 chunkKey 数组”。

**人工验证（你来验收）**：
1. Play 后用现有调试入口（例如 `L2dMapDirtyDebugControls` 的按键变更地形）。
2. 预期：chunk 仍会刷新，行为与旧版一致。

**失败排查**：
- 若 Flush 总为空：检查你是否把旧的 `_dirtyChunks` 逻辑替换后导致旧接口看不到 dirty。
- 若每帧重复刷新：检查 Flush 是否“取走并清空”。

---

### Step 3：新增 Copy API + 指令（terrain slice / weather / objects）

**目标**：让渲染侧未来能按需拉取“指定高度切片”的 terrain，以及天气/对象快照。

**改动范围（预计）**：
- `L2dMap/Service/L2dMapService.cs`
- `L2dMap/Service/L2dMapInstructions.cs`

**新增接口建议**：
- `CopyChunkTerrainSlice(chunkX, chunkY, visibleHeightIndex) -> byte[]`
- `CopyChunkWeather(chunkX, chunkY) -> (short[] temp, byte[] type, byte[] windDir)` 或 DTO
- `CopyChunkObjects(chunkX, chunkY) -> MapObjectDto[]`

**人工验证（你来验收）**：
- 用一个临时 Debug MonoBehaviour（或扩展现有 debug controls）Submit 指令并在 Console 打印：
  - terrain slice 的长度是否为 `chunkSize*chunkSize`
  - weather/objects 是否能返回（允许默认值/空列表）

**失败排查**：
- 长度不对：检查 chunkSize 是否来自 `Definition.Grid.ChunkSize`。
- 多线程异常：确保所有读取都走 `MapServer.Instance.Submit(...)`，不要直接摸 Store。

---

### Step 4：渲染改为“指定高度 visibleHeightIndex 的切片显示”

**目标**：
- 默认 `visibleHeightIndex = 0` 与旧版效果一致。
- 切换 `visibleHeightIndex` 时可看到不同层切片。

**改动范围（预计）**：
- `L2dMap/Unity/L2dMapChunkRenderer.cs`（`RefreshAsync` 调用新指令 `GetChunkTerrainSliceCopy`）
- 控制器脚本（维护 `visibleHeightIndex`；按键/Inspector 调整后触发刷新）

**人工验证（你来验收）**：
1. Play，先看 `visibleHeightIndex=0`：应与旧版一致。
2. 切换层（例如按键 +/− 或 Inspector 修改）：
   - 若该层无数据，显示 Air（通常会是某个固定颜色）。
   - 若该层有数据，纹理应变化。

**失败排查**：
- 切层没变化：确认渲染侧不再调用旧 `GetChunkTerrainCopy`。
- 全部变“空气”：检查服务侧是否写入过 height layer 数据，或 slice 默认逻辑是否总返回 0。

---

### Step 5：持久化落地（TLV Tag 写入/读取三层数据）

**目标**：
- 旧 `.L2dMap` 文件仍可读取。
- 新文件写入包含三层数据。
- 重新加载后切换 visibleHeightIndex 仍能看到保存前的切片。

**改动范围（预计）**：
- `L2dMap/Persistence/L2dMapBinaryCodec.cs`（实现 tag=2/3/4 的实际写入/读取）
- （可选）`L2dMap/Unity/L2dMapFileIOTest.cs`：作为回归测试入口

**推荐 Tag 落地顺序**：
1. TerrainHeightLayersV1
2. WeatherV1
3. ObjectsV1

**人工验证（你来验收）**：
- 生成包含多层数据的地图并保存为 `.L2dMap`。
- 重新运行并加载同文件，切换 visibleHeightIndex。
- 预期：各层切片与保存前一致。

**失败排查**：
- 读加载后数据错位：优先检查 TLV 的 payloadLen 跳转是否正确（Position 对齐）。
- 只有旧 Terrain 生效：检查写入端是否真的写 tag=2/3/4，读取端是否落回 Domain。

---

### Step 6：Streaming/调试补齐（只刷新脏层 + 写入入口）

**目标**：
- 服务侧对天气/对象频繁更新时，渲染侧不会重绘地形。
- 可通过按键触发：修改天气、增删对象、修改某高度层地形，验证 dirty mask 生效。

**改动范围（预计）**：
- `L2dMap/Service/*Instructions.cs`：新增 UpsertWeather/UpsertObject/UpsertHeightLayer 等写入指令
- `L2dMap/Streaming/*` 或 Unity controller：消费 `FlushDirtyChunksWithMask`
- Unity：增加简单的 debug 控件与可视化（对象用 gizmo/小方块、天气用 tint 等）

**人工验证（你来验收）**：
1. Play 里按键改天气：只看到天气效果变化，地形纹理不重刷。
2. Play 里按键增删对象：对象出现/消失，地形不闪。

**失败排查**：
- 仍全量刷新：检查 dirty mask 在 flush->scheduler->renderer 链路上是否丢失。
- 对象重复：确保 objectId 唯一与 upsert 逻辑一致。
