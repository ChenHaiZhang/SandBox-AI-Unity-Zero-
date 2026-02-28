# L2dMap 地图模块详尽指南（V1）

> 路径：`Assets/Scripts/Core/1-3.Map/L2dMap`
>
> 本文目标：
> 1) 解释 **现在这一版已经可运行** 的 L2dMap 模块到底能干什么（功能清单）。
> 2) 按“目录/分层”把每一部分的主要职责讲清楚（你在什么地方改什么）。
> 3) 解释 **运行时数据流**（加载、显示、相机移动触发可见集更新、dirty 增量刷新）。
> 4) 给出 **扩展方式**：如何把 tile 层能力继续扩展（更多层、更多要素、更高性能、更大地图、更网络化）。
>
> 备注：
> - 本模块遵循“**服务侧全量常驻，表现侧按需显示**”的思想。
> - 代码里同时存在旧版/兼容层与新版（V1 Controller + layer dirty mask）。本文会明确指出。

---

## 0. 一句话概览（你现在拥有了什么）

你现在拥有一套 **“二维星球经纬度 → tile/chunk 网格 → 服务侧地图存储与更新 → 表现侧按相机可见集渲染与增量刷新”** 的最小闭环系统。

它具备以下关键能力：

- **星球经纬度映射**：
  - 支持等经纬度投影（Equirectangular）。
  - lon 对应 X 方向 wrap，lat 对应 Y 方向 clamp。
- **米制一致的网格推导**：
  - 不同星球半径不同，但在同 zoom 下 tile 的目标米制大小一致（以赤道方向为基准）。
  - 约束：`tileCountY = tileCountX / 2`，默认 `chunkSize = 32`。
- **服务侧（MapServerCore）常驻全量 Store**：
  - 所有写入都通过指令流串行执行（Pump 单线程），服务内部不加锁。
  - 允许多线程并发 Submit 指令。
- **表现侧按需显示**：
  - 计算“当前相机中心 → 可见 chunk 集合（半径 chunkRadius）”。
  - 只创建/刷新可见 chunk（不可见的 renderer 可回收进池）。
- **dirty 增量刷新（Step6）**：
  - 服务侧写入某个 chunk 的某些 layer 后打 dirty mask。
  - 表现侧只刷新 *可见* 且 *dirty* 的 chunk，并且可以做到“只刷新 dirty 的 layer”。
- **三层 tile 要素（已落地结构 + IO + 写入入口 + Demo 可视化）**：
  - TerrainHeightLayers（按高度切片的地形）
  - Weather（温度/类型/风向）
  - Objects（稀疏对象列表）

---

## 1. 目录分层与职责（把它当成一个“微服务 + 客户端”）

> 你可以把 `L2dMap` 看作一个“地图微服务”+“Unity 客户端”组合：
> - **Core/Service**：服务侧权威数据与业务规则（不需要 UnityEngine）。
> - **Unity**：客户端（渲染/交互）只通过指令读取快照，不直接摸 Store。

### 1.1 `Domain/`（纯 C#：数据模型 + 数学规则）

**主要职责**：描述“地图是什么”，不关心“怎么存盘”“怎么渲染”。

核心文件/结构（按常用度排序）：

- `L2dMapTypes.cs`
  - `TileCoord`：tile 网格坐标。
  - `LatLon` / `LatLonBounds`：经纬度与范围。
  - `ProjectionType`：投影类型（当前主要实现 Equirectangular）。

- `FixedMetersGridSpec.cs`
  - 负责根据：星球半径(m)、zoom、baseMeters 计算 tileCountX/Y 与 chunkSize。
  - 关键约束：`tileCountY = tileCountX / 2`。

- `GeoTileMapper.cs`
  - 负责在经纬度与 tile 网格之间互转：
    - `GeoToTile_Equirectangular(lat,lon)`
    - `GetTileCenter_Equirectangular`
    - `GetTileBounds_Equirectangular`
    - `WrapTileX`（经度循环）
    - `ClampTileY`（纬度截断）

- `TileSchema.cs` / `L2dMapDefinition.cs`
  - `L2dMapDefinition`：地图的不可变参数（半径、网格、投影、schema）。
  - `TileSchema`：解释 chunk 数据的 schema（目前最小+扩展已支持）。

- `L2dMapChunk.cs`
  - chunk 的最小内存单元。
  - 兼容旧 terrain：`byte[] TerrainType`。
  - 新增三层：
    - `TerrainHeightLayers`
    - `Weather (WeatherTileLayer)`
    - `Objects (ObjectsTileLayer)`

- `L2dMapStore.cs`
  - `Definition + Chunks(Dictionary<long,Chunk>)`
  - `Pack/Unpack`：把 `(chunkX,chunkY)` 打包成 `long key` 用于字典与队列。

#### 扩展建议（Domain）
- 想新增更多 tile 层：优先在 Domain 新增 Layer 类型，再在 Service/Persistence/Unity 三端逐步贯通。
- 想做更复杂投影：在 `GeoTileMapper` 中加入新投影，并把 `ProjectionType` 写入 Definition。

---

### 1.2 `Persistence/`（纯 C#：序列化/反序列化）

**主要职责**：把 `L2dMapStore` 变成文件（Json / 二进制 `.L2dMap`），以及从文件恢复。

你现在具备两条存储链路：

- `L2dMapJsonCodec.cs`
  - 输出/输入 JsonFull（可读、便于调试、但体积大）。
  - 已支持三层：Terrain + HeightLayers + Weather + Objects。

- `L2dMapBinaryCodec.cs`
  - 输出/输入 `.L2dMap`（chunked 二进制）。
  - 使用 TLV（tag-length-value）结构，方便扩展和兼容：
    - terrain (legacy)
    - tag=2 HeightLayers
    - tag=3 Weather
    - tag=4 Objects

- Loader/Saver 抽象
  - `IMapStoreLoader` / `IMapStoreSaver`
  - `FileMapStoreLoader`：按 Json 或 BinChunked 从磁盘加载。

#### 扩展建议（Persistence）
- 地图很大时：
  - 优先让 `.L2dMap` 走 chunk 流式读取（未来可在 `L2dMapChunkedFileStreaming` 落地）。
- 新增层时：
  - Json：增加字段（保持 optional，兼容旧文件）。
  - Bin：新增一个 TLV tag（不破坏旧 tag）。

---

### 1.3 `Service/`（服务侧：权威 Store + 指令入口 + dirty tracking）

**主要职责**：
- 持有全量 `L2dMapStore`（权威数据）。
- 提供“读取快照”的 API（Copy），保证 Unity 侧只读。
- 维护 dirty（chunk + layer mask）。

关键类：

- `L2dMapService`
  - `Store`：全量常驻。
  - `MarkChunkDirty` / `FlushDirtyChunksWithMask`：dirty 管理。
  - `CopyChunkTerrain/CopyChunkTerrainSlice/CopyChunkWeather/CopyChunkObjects`：提供只读快照。
  - `ExportJson/ImportJson`：全量导入导出。

- `L2dMapDirtyMask`
  - `Terrain / Height / Weather / Objects`
  - 服务侧写入时精准标记，渲染侧按需刷新。

- 指令层
  - `L2dMapInstructions`：读取类指令（GeoToTile、GetChunk*Copy 等）。
  - `L2dMapStreamingInstructions`：写入类指令（UpsertTerrain/UpsertHeightLayer/UpsertWeather/UpsertObject/RemoveObject）。
  - `FlushDirtyChunksWithMaskInstruction`：渲染侧拉取 dirty（带 mask）。

#### 线程模型（必须理解）
- 多线程可以并发 `Submit(...)`。
- 但指令真正执行在 `MapServerCore.Pump()` 的单线程阶段。
- 因此 Service/Store 内部不加锁是合理的。

---

### 1.4 `Streaming/`（纯 C#：可见集计算 + 刷新调度）

**主要职责**：
- 输入“中心 tile”，输出“可见 chunk 集合差异”。
- 合并 Added/Dirty，按预算出队刷新。

关键类：

- `ChunkVisibilityCalculator`
  - 输入：中心 tile。
  - 输出：Added/Removed chunkKeys。
  - `IsVisible(key)` 判断当前是否可见。

- `MapRefreshScheduler`
  - 维护待刷新队列（FIFO）
  - 支持 `(key, mask)` 合并：同一 chunk 多次 dirty 会合并 mask，只入队一次。
  - `Dequeue(budget, output)`：按预算取出要刷新的 chunk。

#### 扩展建议（Streaming）
- 想更“聪明”的加载：把 FIFO 改成“距离中心优先”或“屏幕覆盖优先”。
- 想更大地图更稳：Added 的优先级一般要高于 Dirty（避免出现新区域空白）。

---

### 1.5 `Unity/`（表现侧：可跑 Demo + 渲染/交互/调试）

**主要职责**：
- 不直接访问 Store。
- 通过指令拉快照。
- 做可视化 Render 与输入。

关键脚本（按运行链路顺序）：

- `L2dMapFileLoadAndRenderControllerV1`
  - 从磁盘加载 `.L2dMap` 或 Json。
  - 把 store 写入服务侧。
  - 每帧：
    - 计算可见集
    - 拉取 dirty(mask)
    - 调度刷新（budget）

- `MapChunkPresenter`
  - 管理 chunkKey -> renderer 的映射。
  - 结合对象池减少 Instantiate/Destroy。
  - 暴露：
    - `RefreshAsync`（刷新地形贴图/切片）
    - `RefreshWeatherAsync`（刷新天气 tint）
    - `RefreshObjectsAsync`（刷新对象小方块）

- `L2dMapChunkRenderer`
  - 每个 chunk 一个 Quad + Texture2D。
  - 把 `byte[]` terrain 映射为颜色 LUT，写入 Texture2D。

- `MapWeatherPresenter`（最小可视化）
  - 用温度均值映射颜色 tint。

- `MapObjectsPresenter`（最小可视化）
  - 用 cube 表示对象（按 objectId 管理）。

- `L2dMapDirtyDebugControls`
  - 按键写入服务侧数据并触发 dirty：
    - M：terrain 扰动
    - L：写 height layers
    - K：写 weather
    - O：toggle object
    - P：dump 快照摘要

---

## 2. 当前模块的“功能清单”（你现在可以用它做什么）

### 2.1 生成/加载地图

- 可以通过 Demo 生成地图数据（terrain seeding 的演示方式）。
- 可以把全量地图保存为：
  - JsonFull（调试友好）
  - `.L2dMap` 二进制（加载快、体积小）

### 2.2 显示地图（按可见集）

- 相机移动会更新“可见 chunk 集合”。
- 只创建可见区域 chunk 的 renderer。
- 离开视野的 renderer 可以回收进对象池（避免反复 Instantiate/Destroy）。

### 2.3 动态更新（服务侧权威）

- 服务侧可以实时写入：
  - Terrain
  - HeightLayer
  - Weather
  - Objects
- 写入后只打 dirty，不会立即强制渲染刷新。
- 表现侧按帧拉取 dirty 并按预算刷新。

### 2.4 dirty mask 的意义（为什么要这么设计）

- 如果只用“chunk dirty”（不带 mask）：
  - 修改一个对象，也会重绘整张地形贴图。
  - 天气变化也会触发地形刷新。
  - 地图越大，浪费越严重。

- 使用“chunk + layer mask”：
  - Terrain/Height 改了才刷新贴图。
  - Weather 改了只更新 tint 或天气表现。
  - Objects 改了只更新对象实例。

---

## 3. 运行时数据流（从启动到每帧发生什么）

下面以 `L2dMapFileLoadAndRenderControllerV1` 为主线：

### 3.1 启动流程

1) Loader 读取文件
- `FileMapStoreLoader.LoadAsync(path)`

2) 写入服务侧
- `MapStoreBootstrapper.ReplaceStoreAsync(store)`

3) 等待 Definition 就绪（写后读屏障）
- `WaitForDefinitionReadyInstruction`

4) 创建可见集计算器
- `ChunkVisibilityCalculator(chunkSize, chunkRadius)`

5) 强制首帧可见集刷新
- `UpdateVisible(force:true)`
- Added 都入队

6) budget 刷新首屏
- Scheduler 出队 -> Presenter 刷新 -> ChunkRenderer 拉快照 -> 生成贴图

### 3.2 每帧循环

A) 相机中心 -> tile
- `CameraCenterTileResolver.TryGetCenterTile(...)`

B) tile -> visible diff
- `ChunkVisibilityCalculator.Update(centerTile)`
  - Added：入队刷新
  - Removed：释放 renderer（进入 pool）

C) 拉取服务侧 dirty
- `FlushDirtyChunksWithMaskInstruction`

D) 只把“可见的 dirty chunk”入队
- `MapRefreshScheduler.OnChunkDirty(key, mask)`

E) budget 刷新
- Dequeue(budget) 得到 (key,mask)
  - mask 包含 Terrain/Height：刷新贴图（切片）
  - mask 包含 Weather：刷新 tint
  - mask 包含 Objects：刷新对象小方块

---

## 4. 如何扩展使用（最重要：你以后要在哪改）

### 4.1 扩展新的 tile 层（比如“光照层”“道路层”“阵营控制层”）

推荐步骤（保持始终可跑）：

1) **Domain**：新增 layer 数据结构
- 选择：
  - 定长数组（tileCount = chunkSize*chunkSize）
  - 稀疏列表（List<...>）

2) **Service**：新增 Copy API
- `CopyChunkYourLayer(...)` 返回快照（数组/struct）

3) **Service**：新增写入指令 + dirty mask
- `UpsertChunkYourLayer...`
- `MarkChunkDirty(..., L2dMapDirtyMask.YourLayer)`

4) **Persistence**：Json/Bin 增加序列化
- Json：添加可选字段
- Bin：新增一个 TLV tag

5) **Unity**：
- Presenter 增加 `RefreshYourLayerAsync`
- Controller 在 PumpRefreshAsync 里根据 mask 调用

> 这样你可以把每一层都当成一个“独立子系统”逐步贯通。

### 4.2 扩展对象系统（Objects）

当前 Demo 是“每个对象一个 cube”。现实项目中通常这样扩展：

- 在 Domain 里把 `MapObjectTile` 扩展为：
  - prefabId / assetGuid
  - 朝向、缩放、状态（HP/成长阶段）

- 在 Unity 侧引入：
  - 对象池（对象实例复用）
  - PrefabFactory（typeId -> prefab）
  - 跨 chunk 的 object 管理（对象移动跨 chunk 时要搬家）

### 4.3 扩展天气系统（Weather）

当前 Demo 是“温度均值 tint”。现实项目可扩展为：

- tile 级 heatmap（Texture2D）
- weatherType -> 粒子系统（雨/雪/雾）
- windDir -> 风向线/旗帜/植被摆动

### 4.4 扩展到更大地图：流式 IO + cache 策略

现在的 demo：加载全量 store 到服务侧。

如果地图大到无法全量常驻：
- 服务侧也要做 chunk cache（LRU）
- Persistence 实现真正流式读取（按 chunk 请求）
- dirty 写回也要落盘（增量日志 / chunk patch）

---

## 5. 常见坑与排查指南

### 5.1 相机移动后 chunk 消失/不更新
检查：
- `L2dMapFileLoadAndRenderControllerV1` 中 `cameraTileUpdateThreshold` 是否过大（导致中心 tile 变化没被捕捉）。
- `CameraCenterTileResolver` 是否能正确把 raycast 命中 Z=0 平面。

### 5.2 初始经纬度不生效
你之前遇到过的根因是“相机回写覆盖 focusGeo”。
对应开关：
- `neverOverrideFocusGeoFromCamera` / `lockInitialGeoFrames`（在 TextureDemo 里）

### 5.3 为什么服务侧不加锁也能并发
因为并发发生在 Submit 阶段；真正写 Store 是 Pump 单线程执行。

---

## 6. 下一篇（如果你同意，我会继续补充）

本文是 V1 总览 + 使用指南。下一篇建议补充两块：

1) **逐类逐方法 API 文档**（类似 doxygen 风格，把“每个类每个方法每个字段”都解释一遍）。
2) **扩展实战示例**：
   - 新增“资源层”（tile 上有矿）
   - 新增“道路层”（tile 上有道路类型）
   - 新增“建筑对象系统”（对象跨 chunk 移动 + 保存）

---

# 7. API 参考（逐类逐方法）

> 本章是“面向改代码的人”的索引式文档：
> - 每个类型：它的职责是什么、输入输出是什么、线程约束是什么。
> - 每个方法：什么时候调用、返回值含义、边界条件、扩展建议。
>
> 本章按你指定的顺序：**Domain → Service → Persistence → Streaming → Unity**。
> 
> 说明：为了避免一次性过长，本次先完整覆盖 **Domain + Service**；下一次继续补 **Persistence + Streaming + Unity**。

---

## 7.1 Domain（纯 C#：数据结构与数学规则）

### 7.1.1 `ProjectionType`（`Domain/L2dMapTypes.cs`）

- **用途**：声明地理坐标到 tile 的投影方式。
- **当前实现状态**：
  - `Equirectangular`：已实现（核心使用）。
  - `Mercator`：预留枚举值（目前服务会 `NotSupportedException`）。
- **扩展点**：将来增加新投影时：
  1) 在 `ProjectionType` 增加枚举值
  2) 在 `GeoTileMapper` 中实现对应 `GeoToTile_*` / `GetTileBounds_*`
  3) 在 `L2dMapService.GeoToTile` 中按 `Definition.Projection` 分发

---

### 7.1.2 `TileCoord`（`Domain/L2dMapTypes.cs`）

- **类型**：`readonly struct`，实现 `IEquatable<TileCoord>`。
- **字段**：
  - `int TileX`：水平 tile 坐标（经度方向）。
  - `int TileY`：垂直 tile 坐标（纬度方向）。
- **关键设计原因**：
  - `readonly struct`：低 GC、可作为指令返回值在多线程间传递。
  - `Equals/GetHashCode`：可放入 HashSet/Dictionary，也便于测试。
- **使用建议**：
  - 该坐标是**全局 tile 坐标**，不是 chunk 内局部坐标。
  - 需要局部坐标时：`localX = tileX % chunkSize`，`chunkX = tileX / chunkSize`。

---

### 7.1.3 `LatLon` / `LatLonBounds`（`Domain/L2dMapTypes.cs`）

#### `LatLon`
- **字段**：
  - `double Lat`：纬度（单位：度）。
  - `double Lon`：经度（单位：度）。
- **用途**：在“地图定义 / focus / 导航 / UI”里表达地理位置。

#### `LatLonBounds`
- **字段**：
  - `MinLat/MinLon/MaxLat/MaxLon`
- **方法**：
  - `Contains(lat, lon)`：判断点是否在 bounds 内。
- **注意**：当前 `Contains` 假设 bounds 没跨越日期变更线（-180/+180）。如果未来引入跨日期线的 bounds，需要扩展为“双 bounds”或使用 wrap-aware 判定。

---

### 7.1.4 `FixedMetersGridSpec`（`Domain/FixedMetersGridSpec.cs`）

**目的**：把“星球半径不同”和“zoom 概念”统一到“tile 米制大小一致（赤道方向）”的网格推导上。

#### 关键属性
- `int Zoom`：zoom 等级（语义层级，不等同于 tileCountX）。
- `double TargetMetersPerTileAtEquator`：赤道方向每个 tile 对应的目标米制长度（单位：米）。
- `bool EnforcePow2`：是否强制 `tileCountX` 为 2 的幂。
- `int TileCountX`：tile 横向数量。
- `int TileCountY`：tile 纵向数量，**固定为 `TileCountX/2`**。
- `int ChunkSize`：chunk 边长（单位：tile），默认 32。

#### `Create(radiusMeters, zoom, targetMetersPerTileAtEquator, enforcePow2, chunkSize=32)`
- **输入**：
  - `radiusMeters`：星球半径（米）。
  - `targetMetersPerTileAtEquator`：赤道方向每 tile 米制长度（米）。
- **输出**：完整 `FixedMetersGridSpec`（包含 tileCountX/Y）。
- **核心算法**：
  - `circumference = 2πR`
  - `raw = round(circumference / targetMetersPerTileAtEquator)`
  - `tileCountX = enforcePow2 ? NextPow2(raw) : raw`
  - 强制：tileCountX >= 2 且为偶数；tileCountY = tileCountX/2。
- **边界条件**：
  - 半径/targetMeters/chunkSize 必须 > 0。
- **扩展建议**：
  - 如果未来你想让 `tileCountY` 不固定为一半，需要把这一条约束变成 `GridSpec` 的策略配置。

#### `TargetMetersFromZoom(baseMeters, zoom)`
- **语义**：默认规则：`baseMeters / 2^zoom`（单位：米）。
- **你项目里的含义**：
  - `baseMeters` 是“zoom=0 时赤道方向每 tile 的基准米制长度”。
  - zoom 越大，tile 越小。

#### `NextPow2(value)`
- **用途**：把任意正整数向上取整到 2 的幂（用于缓存整齐、位运算、chunk 对齐等）。

---

### 7.1.5 `GeoTileMapper`（`Domain/GeoTileMapper.cs`）

#### `GeoToTile_Equirectangular(latDeg, lonDeg, tileCountX, tileCountY)`
- **输入**：纬度/经度（度），tileCountX/Y。
- **输出**：对应 `TileCoord`。
- **规则**：
  - lon 归一化（wrap）到 [-180,180)
  - lat clamp 到 [-90,90]
  - xNorm = (lon+180)/360，yNorm=(lat+90)/180
  - xNorm wrap 到 [0,1)，yNorm clamp 到 [0,1)
  - tileX=floor(xNorm*tileCountX)，tileY=floor(yNorm*tileCountY)
  - tileX wrap，tileY clamp。

#### `GetTileCenter_Equirectangular(tileX, tileY, tileCountX, tileCountY)`
- **输出**：tile 中心点经纬度（度）。
- **用途**：
  - 相机中心 tile → 回推 focusGeo；
  - UI 展示“当前所在经纬度”。

#### `GetTileBounds_Equirectangular(tileX, tileY, tileCountX, tileCountY)`
- **输出**：tile 的经纬度 bounds。
- **重要说明**：
  - 当前返回的 lon bounds 是归一化到 [-180,180] 的，一块 tile 在 wrap 边界附近可能“语义上跨日期线”，但这里不会返回跨线 bounds。

#### `WrapTileX` / `ClampTileY`
- `WrapTileX`：经度方向循环世界。
- `ClampTileY`：纬度方向钳制。

---

### 7.1.6 `TileSchema`（`Domain/TileSchema.cs`）

- **用途**：描述“chunk 的基础层数据怎么解释”。
- **当前 `BaseLayerType`**：
  - `TerrainTypeByte`：最小版（byte terrain）。
  - `TerrainTypeByte_HeightQ16`：预留（terrain + heightQ）。
- **方法**：
  - `MinimalTerrainByte()`：构造最小 schema。
  - `TerrainByteHeightQ16()`：构造预留 schema。
- **扩展建议**：
  - BaseLayer 应保持“最关键、最必需”的信息，以便旧渲染/旧工具仍可工作。
  - 扩展层（HeightLayers/Weather/Objects）推荐走二进制 TLV tag 来扩展，不要无限膨胀 BaseLayer。

---

### 7.1.7 `L2dMapDefinition`（`Domain/L2dMapDefinition.cs`）

- **用途**：地图的“不可变规则”。必须随数据落盘，保证跨端一致。
- **字段**：
  - `MapId/Name/ContentVersion`：标识与内容版本。
  - `PlanetRadiusMeters`：星球半径（米）。
  - `Grid`：`FixedMetersGridSpec`。
  - `Projection`：投影类型。
  - `TileSchema`：基础层 schema。
- **构造约束**：
  - mapId/name 非空
  - contentVersion >= 0
  - planetRadiusMeters > 0
  - grid/tileSchema 非空

---

### 7.1.8 `L2dMapChunk`（`Domain/L2dMapChunk.cs`）

- **用途**：地图最小 IO/缓存单元，一个 chunk 对应 `chunkSize*chunkSize` 个 tile。
- **坐标**：
  - `ChunkX/ChunkY`：chunk 坐标（不是 tile 坐标）。
- **数据层**：
  - `byte[] TerrainType`：旧版兼容地形。
  - `TerrainHeightLayers TerrainHeightLayers`：高度切片地形。
  - `WeatherTileLayer Weather`：tile 定长天气层。
  - `ObjectsTileLayer Objects`：稀疏对象层。

#### `ToIndex(localX, localY)`
- **用途**：把 chunk 内局部坐标转为 1D 索引。
- **边界检查**：对 localX/localY 做 uint 范围检查，越界抛异常。

#### `GetTerrain` / `SetTerrain`
- **用途**：旧版 terrain 数组访问。
- **注意**：
  - 新版渲染默认优先用 HeightSlice（`CopyChunkTerrainSlice`）。
  - 但旧版字段依然保留，以保证兼容。

---

### 7.1.9 `TerrainBlockType` / `TerrainHeightLayer` / `TerrainHeightLayers`（`Domain/TileLayers/*`）

#### `TerrainBlockType : byte`
- **用途**：体素式地形类型编号。
- **约定**：0 = `Air`（空）。
- **扩展建议**：
  - 如果地形类型很多（>255）：
    - 可以换成 `ushort`，但会增加存储与带宽；
    - 或者保留 byte 作为“类型索引”，具体配置在外部表（ScriptableObject/配置文件）。

#### `TerrainHeightLayer`
- **字段**：
  - `HeightIndex`：高度层索引（与 tile 尺寸同单位）。
  - `byte[] TerrainType`：该高度层的 tile 数组。

#### `TerrainHeightLayers`
- **用途**：chunk 内的稀疏高度层集合。
- **内部结构**：`List<TerrainHeightLayer>`（稀疏）。

- `TryGet(heightIndex, out layer)`：线性查找层（小层数足够）。
- `GetOrCreate(heightIndex)`：不存在就创建。
- `Clear()`：清空所有层。

> 扩展建议：如果高度层数量未来变得很大（例如几十/上百），可以用 `Dictionary<int, TerrainHeightLayer>` 或“排序列表+二分查找”替换线性查找。

---

### 7.1.10 `WeatherTileLayer`（`Domain/TileLayers/WeatherTileLayer.cs`）

- **用途**：chunk 内 tile 级天气层（定长数组）。
- **字段**：
  - `short[] TemperatureC_x10`：0.1°C（253 = 25.3°C）。
  - `byte[] WeatherType`
  - `byte[] WindDir256`：0..255 映射 0..360°。
- **构造**：按 tileCount 分配三条数组。

---

### 7.1.11 `MapObjectTile` / `ObjectsTileLayer`（`Domain/TileLayers/*`）

#### `MapObjectTile`（struct）
- **字段语义**：
  - `ObjectId`：稳定 ID。
  - `TypeId`：类型（用于 prefab 映射）。
  - `TileX/TileY/HeightIndex`：对象位置（全局 tile 坐标）。
  - `OffsetX/OffsetY`：tile 内偏移（0..65535 映射到 0..1 tile）。
- **扩展建议**：加入旋转/状态/metadata 时，优先保持“可序列化 + 不依赖 UnityEngine”。

#### `ObjectsTileLayer`
- **数据结构**：`List<MapObjectTile> Objects`。
- **方法**：
  - `FindIndexById(objectId)`：线性查找。
  - `Upsert(obj)`：存在则替换，否则 Add。
  - `Remove(objectId)`：存在则移除并返回 true。
- **扩展建议**：对象量大时增加索引：`Dictionary<long,int>` 或 tile->object 索引。

---

## 7.2 Service（服务侧：权威 Store、指令入口、dirty tracking）

> 总体规则：Service 内所有状态读写都应发生在 `MapServerCore.Pump()` 执行指令时。
> Unity/外部线程只能通过 `Submit(IInstruction)` 与服务交互。

### 7.2.1 `L2dMapDirtyMask`（`Service/L2dMapDirtyMask.cs`）

- **用途**：描述一个 chunk 哪些“层”变脏了。
- **枚举位**：
  - `Terrain`：旧 terrain 或基础地形发生变化
  - `Height`：height slice 数据发生变化
  - `Weather`：天气层变化
  - `Objects`：对象层变化
  - `All`：全部
- **关键意义**：
  - 支持渲染侧做到“只刷新 dirty 的层”，避免无意义重绘。

---

### 7.2.2 `ChunkWeatherSnapshot` / `ChunkObjectsSnapshot`（`Service/*.cs`）

- **用途**：向 Unity 侧暴露“快照”，而不是暴露 Store 内部数组引用。

#### `ChunkWeatherSnapshot`
- 字段：`short[] TemperatureCX10` / `byte[] WeatherType` / `byte[] WindDir256`
- `Length`：tile 数。

#### `ChunkObjectsSnapshot`
- 字段：`MapObjectTile[] Objects`
- `Count`：对象数。

> 扩展建议：未来对象量很大时，可以把快照升级为“版本号 + 增量 diff”，减少每次复制。

---

### 7.2.3 `L2dMapService`（`Service/L2dMapService.cs`）

#### 属性
- `L2dMapStore Store { get; }`：服务侧权威 store。

#### Dirty 相关
- `_dirty : Dictionary<long, L2dMapDirtyMask>`：key=chunkKey，value=mask。

##### `MarkChunkDirty(chunkX, chunkY)`（旧兼容）
- 等价于 `MarkChunkDirty(chunkX, chunkY, Terrain)`。

##### `MarkChunkDirty(chunkX, chunkY, mask)`
- 合并 mask：同一 chunk 多次写入会 OR 合并。
- **线程约束**：只能在 Pump 内调用（即指令 Execute 内）。

##### `MarkChunksDirty(keys)`
- 批量标记（旧兼容：默认 Terrain）。

##### `FlushDirtyChunks()`（旧接口）
- 返回 `long[] chunkKeys` 并清空 `_dirty`。
- 旧渲染侧不知道 mask，所以只拿 key。

##### `FlushDirtyChunksWithMask()`（新接口）
- 返回 `(key, mask)[]` 并清空 `_dirty`。
- **重要语义**：这是 “take-and-clear” 的消费模型，默认假设只有一个消费者（通常就是一个渲染 Controller）。

#### Definition/Geo

##### `UpsertDefinition(definition)`
- 写入 definition 并清空 dirty。
- 会清空 store 内 chunks（由 `Store.SetDefinition` 实现）。

##### `GeoToTile(lat, lon)`
- 按投影将经纬度转换为 tile。
- 目前只支持 `Equirectangular`，否则抛 `NotSupportedException`。

#### Import/Export

##### `ExportJson()`
- 直接调用 `L2dMapJsonCodec.ExportJsonFull(Store)`。

##### `ImportJson(json)`
- 通过 `L2dMapJsonCodec.ImportJsonFull` 得到一个临时 store。
- 把临时 store 的所有 chunk 内容复制到服务侧 store。
- 导入完成后把所有 chunk 标记为 `All` dirty（保证渲染侧可以刷新）。

#### Copy（给 Unity 表现侧）

##### `CopyChunkTerrain(chunkX, chunkY)`
- 返回旧 terrain 的拷贝（`byte[]`）。
- **注意**：目前实现会 `GetOrCreateChunk`，即：渲染请求一个不存在的 chunk，会在 store 中创建默认 chunk（全 0）。
  - 对 demo 很方便；
  - 对真实项目可能不是你想要的（你可能希望“没加载就返回缺省/错误”，避免无意暴涨内存）。

##### `CopyChunkTerrainSlice(chunkX, chunkY, visibleHeightIndex)`
- 如果存在该 heightIndex layer：返回它的拷贝。
- 否则返回“全 Air（0）”数组。

##### `CopyChunkWeather(chunkX, chunkY)`
- 返回 `ChunkWeatherSnapshot`（三份数组拷贝）。

##### `CopyChunkObjects(chunkX, chunkY)`
- 返回 `ChunkObjectsSnapshot`（对象数组拷贝）。

##### `TileToChunk(tileX, tileY, out chunkX, out chunkY)`
- 简单除法（tile → chunk）。

---

### 7.2.4 `L2dMapInstructions`（`Service/L2dMapInstructions.cs`）

> 这是“对外 API 的 façade”：Unity/外部线程调用 `MapServer.Instance.Submit(new XXXInstruction(...))`，由 Pump 执行。

- `UpsertDefinition : IInstruction`
  - 写入 definition。

- `GeoToTile : IInstruction<TileCoord>`
  - 查询经纬度对应 tile。

- `ExportJson : IInstruction<string>` / `ImportJson : IInstruction`
  - 全量导入导出。

- `GetChunkTerrainCopy : IInstruction<byte[]>`
  - 获取旧 terrain 快照。

- `GetChunkTerrainSliceCopy : IInstruction<byte[]>`
  - 获取指定 heightIndex 的 terrain slice 快照。

- `GetChunkWeatherCopy : IInstruction<ChunkWeatherSnapshot>`
  - 获取天气快照。

- `GetChunkObjectsCopy : IInstruction<ChunkObjectsSnapshot>`
  - 获取对象快照。

> 扩展规则：新增 service API 时，优先新增 service 方法，再新增对应 `IInstruction` 包装，不要把业务逻辑写进 instruction。

---

### 7.2.5 `L2dMapStreamingInstructions`（`Service/L2dMapStreamingInstructions.cs`）

> StreamingInstructions 的定位：把运行时“写入/更新”的入口集中起来，并在写入时正确打 dirty mask。

- `UpsertChunkTerrain`
  - 写入旧 terrain array（byte[]），并标记 `Terrain` dirty。

- `UpsertChunkTerrainHeightLayer`
  - 写入指定 heightIndex 的 slice，并标记 `Height` dirty。

- `UpsertChunkWeather`
  - 写入三条天气数组，并标记 `Weather` dirty。

- `UpsertChunkObject`
  - Upsert 一个对象到对象层，并标记 `Objects` dirty。

- `RemoveChunkObject`
  - 移除对象存在时标记 `Objects` dirty。

> 重要约束：这些指令都假设输入数组长度必须等于 `chunkSize*chunkSize`，不满足就抛异常（尽早失败，避免写坏 store）。

---

### 7.2.6 `FlushDirtyChunksWithMaskInstruction`（`Service/FlushDirtyChunksWithMaskInstruction.cs`）

- **用途**：渲染侧拉取 dirty（带 mask）。
- **返回**：`(chunkKey, mask)[]`。
- **语义**：take-and-clear。

---

### 7.2.7 `MapStoreBootstrapper`（`Service/MapStoreBootstrapper.cs`）

- **用途**：把“Persistence 加载出的 store”写入“服务侧 store”。
- **为什么需要它**：
  - 解耦加载与写入（加载在后台线程，写入必须由 Pump 执行）。

#### `ReplaceStoreAsync(loaded)`
- **输入**：加载得到的 `L2dMapStore`（通常在 Task.Run 中反序列化得到）。
- **输出**：一个 `Task`，await 后代表“写入服务侧已完成”。

#### 内部指令 `ReplaceStoreFromLoaded : IInstruction<bool>`
- 在 Pump 内执行：
  1) `svc.Store.SetDefinition(def)`
  2) 复制所有 chunk 的 legacy terrain
- **注意**：目前为了快，没有把 HeightLayers/Weather/Objects 一起复制（如果你要全层写入，这里是一个明确的扩展点）。

---

## 7.3 Persistence（纯 C#：序列化/反序列化与文件格式）

> Persistence 的“硬约束”是：
> - **不依赖 UnityEngine（除了 JsonCodec 内部使用 JsonUtility）**，便于在服务端、工具链、单元测试中复用。
> - 文件必须能够表达 **Definition（不可变规则）**，否则别的机器/版本无法正确解释 tile/chunk。
> - 二进制格式必须可扩展：我们用 TLV(tag-length-value) 达到“向前兼容”。

### 7.3.1 `IMapStoreLoader`（`Persistence/IMapStoreLoader.cs`）

- **职责**：抽象“从某个来源加载出 `L2dMapStore`”。
- **方法**：
  - `Task<L2dMapStore> LoadAsync(string uriOrPath)`
- **设计原因**：
  - 解耦“加载方式”（本地文件/网络/内存）与“后续如何写入服务/如何渲染”。
  - 便于做替换：比如未来你要实现 HTTP 拉取 `.L2dMap`。
- **扩展建议**：
  - 大地图：把“全量 store”改成“按 chunk 流式加载”的 loader（返回可能不是完整 store，而是可增量写入服务的流）。目前代码里有占位文件（见 7.3.6）。

---

### 7.3.2 `IMapStoreSaver`（`Persistence/IMapStoreSaver.cs`）

- **职责**：抽象“把 `L2dMapStore` 保存到目标”。
- **方法**：
  - `Task SaveAsync(string uriOrPath, L2dMapStore store)`
- **扩展建议**：
  - 未来可以做：
    - 保存到远端对象存储
    - 保存增量 patch（只写 dirty chunk）

---

### 7.3.3 `FileMapStoreLoader`（`Persistence/FileMapStoreLoader.cs`）

- **职责**：从本地磁盘加载地图文件，返回完整 `L2dMapStore`。
- **枚举**：`SourceType`
  - `Json`
  - `BinChunked`

#### `LoadAsync(uriOrPath)`
- **执行模型**：内部 `Task.Run`，避免阻塞 Unity 主线程。
- **分支**：
  - Json：读取全文字符串 → `L2dMapJsonCodec.ImportJsonFull(json)`
  - BinChunked：`File.OpenRead` → `L2dMapBinaryCodec.Read(fs)`
- **边界条件**：
  - 文件不存在会抛 `FileNotFoundException`。
- **实践建议**：
  - Unity 编辑器测试时，你常看到加载路径是 `Application.persistentDataPath`；因此“生成文件 → 加载显示”的 demo 能闭环。

---

### 7.3.4 `L2dMapJsonCodec`（`Persistence/L2dMapJsonCodec.cs`）

> JsonCodec 的定位：**人类可读 + 调试友好 + 兼容性强**。
> 
> 代价：体积较大、速度较慢。适合：
> - 调试
> - 工具链输出（比如关卡编辑器）
> - 小地图

#### 内部 JSON Schema（重要）

- Root：`JsonRoot`
  - `fileFormatVersion`：目前固定 1。
  - `definition`：`JsonDefinition`
  - `chunks`：`JsonChunk[]`

- Definition：`JsonDefinition`
  - 基础：`mapId/name/contentVersion/planetRadiusMeters`
  - 网格：`zoom/targetMetersPerTileAtEquator/enforcePow2/tileCountX/tileCountY/chunkSize`
  - `projection`
  - `baseLayerType`

- Chunk：`JsonChunk`
  - `chunkX/chunkY`
  - legacy：`terrainBase64`
  - optional layers：
    - `heightLayers: JsonTerrainHeightLayer[]`
    - `weather: JsonWeather`
    - `objects: JsonMapObjectTile[]`

> 关键点：JsonUtility 不支持 Dictionary，所以 chunks 用数组；byte/short 数组用 Base64 减少体积。

#### `ExportJsonFull(store)`
- **输入**：完整 `L2dMapStore`。
- **输出**：prettyPrint 的 JSON 字符串。
- **行为细节**：
  - 总是导出 legacy terrain。
  - heightLayers：会把存在的层全部导出（即使全 0）。
  - weather：如果存在 `chunk.Weather` 就导出（温度 short[] 会转换为 byte[] 再 base64）。
  - objects：只在 `Objects.Count>0` 时导出数组。

#### `ImportJsonFull(json)`
- **输出**：新建的 `L2dMapStore`。
- **关键校验**：
  - 目前仅支持 `baseLayerType == TerrainTypeByte`；否则 `NotSupportedException`。
  - 根据 definition 推导 grid，并强制校验文件内 tileCountX/Y 与推导值一致，否则抛异常（防止跨端推导策略不一致导致 tile mapping 错乱）。
- **兼容策略**：
  - 老文件缺少 weather/objects/heightLayers：保持默认值（全 0/空列表）。

#### 扩展方式（JsonCodec）
新增一层（例如 LightLayer）时：
1) 在 `JsonChunk` 增加可选字段（例如 `JsonLight light`）。
2) `ExportJsonFull`：写出该字段。
3) `ImportJsonFull`：字段为 null 时保持默认；不为 null 时读入并校验长度。
4) 保持 `fileFormatVersion` 可用于未来更大结构变更。

---

### 7.3.5 `L2dMapBinaryCodec`（`Persistence/L2dMapBinaryCodec.cs`）

> BinaryCodec 的定位：**体积小、加载快、可扩展（TLV）**。
>
> 该文件对你的“超大地图、快速加载、未来网络/分块”路线非常关键。

#### 容器结构（宏观）

- Header（固定长度）
  - Magic = "L2DM"
  - ContainerVersion (ushort)
  - Flags (ushort)（暂未使用）
  - PayloadType (byte)：当前用 `BinChunked`
  - PayloadLength (long)：占位/可选

- Payload
  1) Definition
  2) ChunkIndex：`(chunkX,chunkY)->(offset,length)`
  3) ChunkData：每个 chunk 一段数据

#### Definition 编解码
- `WriteDefinition(BinaryWriter bw, L2dMapDefinition def)`
- `ReadDefinition(BinaryReader br) -> L2dMapDefinition`
- **一致性校验**：读取时会 `FixedMetersGridSpec.Create(...)` 并校验 tileCountX/Y 与文件一致。
- **TileSchema 选择**：按 `baseLayer` 构造 `TileSchema`。

#### ChunkData 的 TLV 设计（最重要）

- 每个 tag：`byte tag + int payloadLen + payloadBytes...`
- 已定义 tag：
  - `TerrainV1 = 1`
  - `TerrainHeightLayersV1 = 2`
  - `WeatherV1 = 3`
  - `ObjectsV1 = 4`

##### `TerrainV1`（兼容旧数据）
- payload = `terrainLength(int) + terrainBytes(byte[])`
- 写入函数：`WriteTagTerrainV1`
- 读取函数：`ReadChunkTlv` 内 switch 分支

##### `TerrainHeightLayersV1`
- payload = `layerCount(int) + foreach(layer){ heightIndex(int) + dataLen(int) + bytes }`
- 写入：`WriteTagTerrainHeightLayersV1IfAny`
  - 会过滤掉“全 0 的层”，避免无意义膨胀。
- 读取：`ReadChunkTlv`
  - 读取前会先 `chunk.TerrainHeightLayers.Clear()`。

##### `WeatherV1`
- payload = `tileCount(int) + temperature(short[tileCount]) + weatherType(byte[tileCount]) + windDir(byte[tileCount])`
- 写入：`WriteTagWeatherV1IfAny`
  - 如果三条数组全 0 就不写（避免膨胀）。
- 读取：`ReadChunkTlv`
  - tileCount 必须等于 `chunkSize*chunkSize`，否则抛异常。

##### `ObjectsV1`
- payload = `objectCount(int) + foreach(obj){ ObjectId(long) + TypeId(int) + TileX(int) + TileY(int) + HeightIndex(int) + OffsetX(ushort) + OffsetY(ushort) }`
- 写入：`WriteTagObjectsV1IfAny`
- 读取：`ReadChunkTlv`
  - 读取前 `chunk.Objects.Clear()`。

#### 向后兼容（旧 chunk 格式）
- `Read(stream)` 在读 chunkData 时会先试探第一个 byte：
  - 如果是已知 tag：走 TLV 读取
  - 否则走旧版读取：`terrainLength + terrainBytes`

> 这意味着：你在迁移过程中仍可以读取旧文件。

#### 扩展方式（BinaryCodec）
新增一层（例如 LightLayer）时：
1) 在 `ChunkTag` 增加新 tag（例如 `LightV1=5`）。
2) 写入：新增 `WriteTagLightV1IfAny`。
3) 读取：在 `ReadChunkTlv` 的 switch 增加 `case ChunkTag.LightV1`。
4) **未知 tag 必须可跳过**：保持 default 分支按 payloadLen 跳过，保证前向兼容。

---

### 7.3.6 `L2dMapChunkedFileIndex` / `L2dMapChunkedFileStreaming`（占位与演进方向）

- 这两个文件属于“未来演进方向”：
  - 真正的按 chunk 流式读取
  - 支持只加载可见集附近 chunk
  - 服务侧持有缓存（LRU）并按需回收

当前阶段它们可能仍是占位文件或能力不完整，但**它们是最合理的扩展落点**。

---

## 7.4 Streaming（纯 C#：可见集计算与刷新调度）

> Streaming 的目标：把“渲染侧的 per-frame 逻辑”拆成纯 C# 可测试的模块。
> 
> 你现在的 streaming 由两块组成：
> - `ChunkVisibilityCalculator`：中心 tile → 可见 chunk set（产生 diff）。
> - `MapRefreshScheduler`：把 Added 与 Dirty 合并，按预算输出。

### 7.4.1 `ChunkVisibilityCalculator`（`Streaming/ChunkVisibilityCalculator.cs`）

- **用途**：给定中心 tile，计算以 chunkRadius 为半径的可见 chunk 集合，并输出 Added/Removed 差异。
- **内部状态**：
  - `_prev : HashSet<long>`：上一帧可见集
  - `_now : HashSet<long>`：当前帧可见集
- **构造参数**：
  - `chunkSize`：tile→chunk 的除数
  - `chunkRadius`：可见半径（以 chunk 为单位）

#### `Diff`（readonly struct）
- `Added : long[]`
- `Removed : long[]`

#### `Update(centerTile)`
- **输出**：`Diff(Added, Removed)`
- **算法**：
  1) 计算中心 chunk：`centerCx = tileX/chunkSize`、`centerCy = tileY/chunkSize`
  2) 枚举 `dx,dy in [-radius, radius]` 形成一个方形区域
  3) `_now` 与 `_prev` 做集合差
  4) `_prev = _now`
- **注意**：
  - 当前是方形可见集，并不是“视锥裁剪”。
  - 如果你要更精确，可改成 viewport 裁剪，但复杂度更高。

#### `GetCurrentVisibleKeys(List<long> dst)`
- 把 `_now` 拷贝到 dst。
- 用于“强制刷新当前可见集”（例如切换 visibleHeightIndex 时）。

#### `IsVisible(key)`
- O(1) 判断 key 是否在 `_now`。
- 常用于“拉取 dirty 时只入队可见的”。

---

### 7.4.2 `MapRefreshScheduler`（`Streaming/MapRefreshScheduler.cs`）

- **用途**：合并两条触发源：
  1) Visible Added（新进入视野）
  2) Service Dirty（服务数据发生变化）

- **关键能力**：
  - 去重：同一 chunk 多次触发只保留一份队列项。
  - mask 合并：同一 chunk 多次 dirty 会 OR 合并 mask。
  - 按预算出队：避免一帧刷新太多导致卡顿。

#### 内部结构
- `_inQueue : Dictionary<long, L2dMapDirtyMask>`
  - key 存在表示该 chunk 在队列中等待刷新
  - value 是当前累计的 dirty mask
- `_queue : Queue<long>`
  - FIFO 队列，保存待刷新的 chunkKey

#### `Enqueue(key, mask)`
- mask==None 时直接忽略。
- 如果 key 已存在：只合并 mask，不重复入队。
- 如果 key 不存在：写入 `_inQueue` 并 `_queue.Enqueue(key)`。

#### `OnVisibleAdded(key)`
- 语义：这个 chunk 首次可见，需要“全量刷新”
- 当前实现：`Enqueue(key, All)`

> 可扩展点：如果未来你把显示拆成多个 presenter（地形/对象/天气），Added 时也可以只 enqueue 需要的层。

#### `OnChunkDirty(key)` / `OnChunkDirty(key, mask)`
- 旧接口默认 `All`
- 新接口按 mask

#### `OnVisibleRemoved(key)`
- 只做 `_inQueue.Remove(key)`，不做 O(n) 的队列删除。
- **设计原因**：队列删除很贵；改为出队时自然丢弃。

#### `Dequeue(budget, (key,mask)[] output)`
- **输出**：最多 budget 项。
- **注意**：
  - 如果 key 已经被 `OnVisibleRemoved` 删除，出队时会跳过。

#### 后续可优化方向
- 优先级队列：让离中心更近的 chunk 先刷新。
- 双队列：Added 优先于 Dirty，避免出现“新区域空白”。
- 帧内合并：对同一 chunk 的多次 dirty 合并已实现，但可以加“版本号”让渲染侧跳过过期刷新。

---

## 7.5 Unity（表现层：渲染、交互、调试入口）

> Unity 层的总体原则：
> - **绝不直接访问 `L2dMapStore` 的内部数组**。
> - 所有读写都通过 `MapServer.Instance.Submit(...)` 的指令流来完成，保证服务侧仍可遵循 Pump 单线程契约。
> - Unity 层的职责是：
>   1) 决定哪些 chunk 可见（Streaming）
>   2) 向服务取“只读快照”
>   3) 把快照变成屏幕上的表现（Texture2D/Mesh/Tilemap/Prefab 等）

### 7.5.1 `L2dMapFileLoadAndRenderControllerV1`（`Unity/L2dMapFileLoadAndRenderControllerV1.cs`）

**定位**：推荐的“V1 组合入口”。它把 Loader/Bootstrapper/Visibility/Scheduler/Presenter 串起来，形成最小运行闭环。

#### Inspector 字段（按职责分组）

##### Input
- `sourceType`：加载源类型（Json 或 BinChunked）。
- `fileName`：目标文件名（通常位于 `Application.persistentDataPath`）。

##### Visible
- `chunkRadius`：可见半径（以 chunk 为单位）。
- `cameraTileUpdateThreshold`：相机中心 tile 变化超过多少才更新可见集（去抖）。
  - **太大**：相机移动后可见集不更新。
  - **太小**：会频繁 Added/Removed，增加刷新压力。

##### Budget
- `refreshBudgetPerFrame`：每帧最多刷新多少个 chunk。
- `destroyRenderersOutsideVisible`：Removed 的 chunk 是否立刻释放 renderer（释放到 pool）。
- `dirtyPullLimit`：每帧最多消费多少个 dirty 项（0 表示不限制）。

##### World
- `root`：chunk renderer 挂载的父节点。
- `targetCamera`：用于计算相机中心 tile 的 Camera。
- `demoTileWorldSize`：tile 在世界坐标中的大小（仅 Demo 比例尺）。
  - **约束**：必须与 `L2dMapChunkRenderer.tileWorldSize` 一致，否则相机→tile 换算与渲染比例会错位。

##### Presentation Pool
- `maxChunkRendererPoolSize`：pool 最大保留空闲 renderer 数。
- `prewarmChunkRendererCount`：预热数量（减少首屏 Instantiate 抖动）。

##### Terrain Slice
- `visibleHeightIndex`：当前渲染选用的 heightIndex 切片。
- `increaseVisibleHeightKey` / `decreaseVisibleHeightKey`：切片切换快捷键（用于验证 Step4）。

#### 生命周期方法

##### `Start()`（async void）
- **做什么**：
  1) 选择 loader（Json/Bin）
  2) 创建 scheduler、pool、presenter
  3) 读取文件（后台线程）
  4) 使用 bootstrapper 写入服务侧
  5) 等待 definition ready（写后读屏障）
  6) 初始化 visibility 计算器
  7) 调整相机对准 origin chunk（`FocusCameraToOriginChunk`）
  8) 强制执行一次可见集计算并把可见 chunk 全部入队刷新（OnVisibleAdded）

- **关键点**：
  - `WaitForDefinitionReadyInstruction` 的存在是为了避免“刚写入 definition 立刻读取还是 null”的竞态。

##### `Update()`
每帧做四件事：
1) 处理切片切换键（`visibleHeightIndex++/--`，并 `ForceRefreshVisible()`）
2) `UpdateVisible(force:false)`：相机中心驱动可见集 diff（Added/Removed 入队）
3) `PullDirtyAsync()`：拉取 dirty（带 mask），只把“可见的 dirty”入队
4) `PumpRefreshAsync()`：按 budget 出队刷新，分别刷新 Terrain/Weather/Objects

##### `ForceRefreshVisible()`
- **用途**：当 `visibleHeightIndex` 改变时，你不需要等服务变 dirty，而是立即让当前可见 chunk 重新渲染切片。
- **实现**：把当前可见 keys 全部 `OnChunkDirty(key)` 入队（旧接口默认 All）。
- **可优化**：这里其实可以只 enqueue `Terrain|Height` mask（避免触发 objects/weather 的刷新）。

##### `UpdateVisible(force)`
- **输入**：相机中心 tile（由 `CameraCenterTileResolver` 提供）。
- **输出**：Added/Removed diff：
  - Removed：`OnVisibleRemoved`，并可选 `presenter.Release(key)` 回收到 pool
  - Added：`OnVisibleAdded` 入队刷新

##### `PullDirtyAsync()`
- **调用指令**：`FlushDirtyChunksWithMaskInstruction`
- **策略**：只把可见的 dirty 入队（`_visibility.IsVisible(key)`）。
- **注意**：Flush 是 take-and-clear；如果你未来有多个消费者，需要改成“订阅/版本号”模型。

##### `PumpRefreshAsync()`
- **核心逻辑**：
  - `_scheduler.Dequeue(budget, tmp)` 得到 (key,mask)
  - mask 包含 Terrain/Height：`_presenter.RefreshAsync(cx,cy,visibleHeightIndex)`
  - mask 包含 Weather：`_presenter.RefreshWeatherAsync(cx,cy)`
  - mask 包含 Objects：`_presenter.RefreshObjectsAsync(cx,cy,demoTileWorldSize)`

##### `FocusCameraToOriginChunk()`
- 把相机移动到 chunk(0,0) 的中心，确保首屏能看到地图。

##### `OnDestroy()`
- `pool.Clear()`：清理空闲对象，避免编辑器里残留。

---

### 7.5.2 `MapChunkPresenter`（`Unity/MapChunkPresenter.cs`）

**定位**：Unity 表现层的“chunk renderer 管理器”。

#### 字段
- `_root`：父节点
- `_pool`：renderer pool（可选）
- `_renderers : Dictionary<long,L2dMapChunkRenderer>`：chunkKey → renderer 映射
- `_weather : MapWeatherPresenter`：天气可视化（tint）
- `_objects : Dictionary<long,MapObjectsPresenter>`：每个 chunkKey 一份 objects presenter（最小 demo）

#### `RefreshAsync(cx, cy, visibleHeightIndex)`
- **语义**：确保 renderer 存在，并刷新 terrain（切片）。
- **关键细节**：首次创建 renderer 时，会实例化一份独立 material：
  - `mr.material = new Material(mr.sharedMaterial)`
  - **原因**：后续 weather tint 只影响该 chunk，不会串色到全部 chunk。

#### `RefreshWeatherAsync(cx, cy)`
- 通过指令 `GetChunkWeatherCopy` 得到快照
- `MapWeatherPresenter.EvaluateChunkTint` 计算 tint
- `ApplyTint(renderer, tint)` 应用颜色

#### `RefreshObjectsAsync(cx, cy, tileWorldSize)`
- 通过指令 `GetChunkObjectsCopy` 得到对象快照
- 为该 chunk 获取/创建 `MapObjectsPresenter`
- `SyncChunkObjects(renderer.transform, tileWorldSize, snapshot)`

#### `Release(key)`
- 释放 objects presenter（并销毁创建的 cube）
- 把 renderer 归还给 pool（或 fallback Destroy）

> 扩展建议：真实项目中 objects 应该有一个“全局对象渲染管理器”，而不是按 chunk 新建 presenter；Demo 这样做是为了最小可跑。

---

### 7.5.3 `L2dMapChunkRenderer`（`Unity/L2dMapChunkRenderer.cs`）

**定位**：最小渲染实现：1 chunk = 1 Quad + 1 Texture2D。

#### Inspector 字段
- `chunkX/chunkY`：chunk 坐标
- `tileWorldSize`：tile 的世界尺寸（Demo 比例尺）
- `material`：材质（可为空，脚本会创建一个 Unlit/Texture 等）
- `visibleHeightIndex`：默认切片高度（非必须，真正使用由外部 Refresh 传入）

#### `Init(cx, cy, chunkSize)`
- 设置 chunk 坐标与 chunkSize
- `EnsureSetup()`
- `ApplyTransform()`：把 chunk 放置到正确世界位置

#### `EnsureSetup()`
- 确保 MeshFilter/MeshRenderer 存在，并为 MeshFilter 设置一个 unit quad
- 确保 material 存在
- 确保 `_tex` 存在且大小等于 chunkSize

#### `ApplyTransform()`
- 将对象缩放到 `chunkSize * tileWorldSize`
- 将对象位置设置为 chunk 网格中的中心点

#### `RefreshAsync(heightIndex, useSlice)`
- `useSlice=true`：调用 `GetChunkTerrainSliceCopy(chunkX,chunkY,heightIndex)`
- `useSlice=false`：调用 `GetChunkTerrainCopy(chunkX,chunkY)`（旧兼容）

#### `ApplyTerrain(byte[] terrain)`
- 把 byte[] 映射到 `Color32[] pixels`（LUT）
- `Texture2D.SetPixels32` + `Apply`

> 性能提示：这里每次都会 new `Color32[]`，如果你要更高性能可改成缓存数组或 `NativeArray`。

---

### 7.5.4 `CameraCenterTileResolver`（`Unity/CameraCenterTileResolver.cs`）

**定位**：把 Unity Camera 的屏幕中心点映射为 tile 坐标。

#### `TryGetCenterTile(camera, demoTileWorldSize, tileCountX, tileCountY, out TileCoord tile)`
- 通过 `camera.ViewportPointToRay(0.5,0.5)` 得到中心射线
- 与 Z=0 平面相交得到 hit 点
- `hit.x / demoTileWorldSize` 和 `hit.y / demoTileWorldSize` 转为 tileX/tileY
- x wrap，y clamp

**常见坑**：
- 相机没有朝向 Z=0 平面，raycast 不命中 → 无法更新可见集。
- demoTileWorldSize 不一致 → 中心 tile 计算错位。

---

### 7.5.5 `IL2dMapChunkRendererPool` / `L2dMapChunkRendererPool`（`Unity/*Pool.cs`）

**定位**：避免可见集变化时频繁 Instantiate/Destroy chunk renderer。

#### `IL2dMapChunkRendererPool`
- `Acquire(parent)`：取一个 renderer（复用或创建）
- `Release(renderer)`：归还（放入池或 Destroy）
- `Clear()`：清空池
- `Prewarm(count,parent)`：预热
- `FreeCount/TotalCreated`：统计信息

#### `L2dMapChunkRendererPool`
- 实现策略：
  - `_free : Stack<L2dMapChunkRenderer>`（LIFO，局部性好）
  - `_maxPoolSize` 控制上限
  - `_factory` 允许自定义创建（Prefab/自定义组件组合）

- `Acquire`：弹出可用实例；如果被 Destroy 则继续弹；没有就新建
- `Release`：
  - 池容量为 0：直接 Destroy
  - 池满：Destroy
  - 否则：SetActive(false) 且脱离 parent，并 push 回栈

---

### 7.5.6 `MapWeatherPresenter`（`Unity/MapWeatherPresenter.cs`）

**定位**：Weather 的最小可视化表现。

#### `EvaluateChunkTint(in ChunkWeatherSnapshot weather) -> Color32`
- 计算 chunk 内温度平均值（TemperatureCX10）
- 把 -20..50°C 映射到 0..1
- 冷→蓝，热→红

#### `ApplyTint(renderer, tint)`
- 取 `MeshRenderer.material`（实例）
- 设置 `_Color`

> 可扩展：换成 tile 级 heatmap 纹理、粒子效果、风向线等。

---

### 7.5.7 `MapObjectsPresenter`（`Unity/MapObjectsPresenter.cs`）

**定位**：Objects 的最小可视化表现（每个对象一个 Cube）。

#### `SyncChunkObjects(chunkRoot, tileWorldSize, in ChunkObjectsSnapshot snapshot)`
- 对快照中的每个对象：
  - 若不存在则创建 Cube（CreatePrimitive）并挂到 chunkRoot
  - 设置 localPosition、localScale，并按 TypeId 着色
- 删除快照里不存在但本地还存在的对象

#### `ClearAll()`
- 销毁该 chunk 创建过的所有对象 GameObject

> 注意：当前实现用的是 MapObjectTile 的全局 TileX/TileY 直接换算 localPosition，这在“chunkRoot 本身已经平移到 chunk 网格位置”时可能导致坐标叠加。
> Demo 能跑，但真实项目建议明确：
> - 要么 objects snapshot 使用 chunk 局部坐标
> - 要么 presenter 在渲染时减去 chunkOriginTileX/Y

---

### 7.5.8 `L2dMapDirtyDebugControls`（`Unity/L2dMapDirtyDebugControls.cs`）

**定位**：验证“服务侧写入 → dirty → 渲染侧只刷新 dirty 且可见 chunk”的调试入口。

#### 关键字段
- `targetCamera`：用于确定当前中心 chunk
- `demoTileWorldSize`：必须与 controller/renderer 一致
- `mutateKey(M)`：terrain 变色
- `writeDemoHeightLayersKey(L)`：写两层 slice
- `writeDemoWeatherKey(K)`：写天气
- `toggleDemoObjectKey(O)`：加/删对象
- `dumpSnapshotKey(P)`：打印快照摘要

#### 关键方法
- `TryGetCameraCenterChunk(...)`
  - raycast 命中 Z=0 平面
  - world -> tile -> chunk

- `MutateChunkAsync`：GetChunkTerrainCopy → 修改 byte[] → UpsertChunkTerrain
- `WriteDemoHeightLayersAsync`：构造两层 byte[] → UpsertChunkTerrainHeightLayer
- `WriteDemoWeatherAsync`：构造 temp/wt/wd → UpsertChunkWeather
- `ToggleDemoObjectAsync`：GetChunkObjectsCopy → Upsert/Remove

---

### 7.5.9 `L2dMapFileIOTest`（`Unity/L2dMapFileIOTest.cs`）

**定位**：运行时冒烟测试：验证“全图生成 → Json/Bin 序列化落盘 → 读回 → hash 一致”。

#### 关键点
- 生成全图时使用 budget（`generateBudgetChunksPerFrame`）避免卡顿。
- hash 计算把 Definition + 所有 chunk 内容纳入（用于一致性校验）。
- 同时写出 `.L2dMap.json` 与 `.L2dMap`（自定义后缀）。

> 这对你后续做“地图内容扩展（加新层）”非常有价值：每次扩展都可以跑一遍 IOTest 来验证读写闭环。

---

### 7.5.10 `L2dMapTextureDemo`（`Unity/L2dMapTextureDemo.cs`）

**定位**：最早期/更偏演示的 demo：创建 definition、按可见中心生成地形、并以简单方式刷新 chunk。

- 它包含了很多“调参与解释”，例如：
  - `neverOverrideFocusGeoFromCamera`、`lockInitialGeoFrames`（解决初始经纬度被相机回写覆盖的问题）
  - `seedTerrainAroundVisibleCenter`（围绕相机/焦点生成一片地形，避免相机移走后看到空白）

> 推荐：
> - 想跑“加载文件 → streaming 显示 → dirty 刷新”用 `ControllerV1`
> - 想做“生成规则/相机驱动/调参验证”看 `TextureDemo`

---

### 7.5.11 `L2dMapSmokeTest`（`Unity/L2dMapSmokeTest.cs`）

**定位**：快速验证链路是否能跑通（定义/写入/读取/渲染）。

> 若你希望，我可以把 SmokeTest 的输出标准化成更清晰的 PASS/FAIL，并与 FileIOTest 的 hash 方法复用。
