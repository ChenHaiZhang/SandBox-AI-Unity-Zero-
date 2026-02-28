﻿# L2dMap 目录说明（类/方法/属性 & 设计原因）

> 目录：`Assets/Scripts/Core/1-3.Map/L2dMap`
>
> 本模块是基于 `MapDesigner.md` 的“定案版：米制一致”落地实现。
>
> 核心目标：
> - **不同星球半径不同，但同 zoom（级别语义）下 tile 的目标米制尺度一致**（以赤道经度方向为基准）。
> - `tileCountY = tileCountX / 2`
> - 默认 `chunkSize = 32`
> - 核心逻辑尽量保持纯 C#（Unity 仅在 Demo/表现层使用 `UnityEngine`）。

---

## 0. 线程模型（非常重要）

### 0.1 为什么内部不加锁？
`L2dMapStore`/`L2dMapService` 都是**不加锁**的。

设计原因：
- 本项目的运行时模型建立在 `MapServerCore` 的“指令流微服务”架构之上。
- 外部允许多线程并发 `Submit(...)`，**但真正执行指令发生在 `Pump()` 的单线程阶段**。
- 因此服务内部可以假设“单线程访问”，从而避免锁的复杂度和性能损耗。

硬约束（请遵守，否则会有并发 bug）：
- 不要在 `L2dMapService` 内部自行开线程/Task 去修改 `Store`。
- 所有对 `Store` 的读写都应通过 `MapServerCore.Pump` 驱动的指令执行。

---

## 1. 基础类型与枚举（`L2dMapTypes.cs`）

### 1.1 `ProjectionType`
- `Equirectangular`：默认投影（等经纬度）。
- `Mercator`：预留（当前阶段未实现转换）。

设计原因：
- 把投影作为 **Definition 的一部分**写入文件，保证“落盘可复现”，便于未来扩展。

### 1.2 `TileCoord`（readonly struct）
字段：
- `int TileX`
- `int TileY`

设计原因：
- `readonly struct`：低 GC、不可变，适合作为 `Submit(IInstruction<TResult>)` 的返回值。

### 1.3 `LatLon`（readonly struct）
字段：
- `double Lat`
- `double Lon`

设计原因：
- 明确单位：度（业务直觉更强）。

### 1.4 `LatLonBounds`
字段：
- `double MinLat, MinLon, MaxLat, MaxLon`

方法：
- `bool Contains(double lat, double lon)`

设计原因：
- 用于 geo→tile→bounds 校验、渲染/采样范围判断。

---

## 2. 网格推导（米制一致）（`FixedMetersGridSpec.cs`）

### 2.1 `FixedMetersGridSpec`（sealed class）
属性：
- `int Zoom`
- `double TargetMetersPerTileAtEquator`
- `bool EnforcePow2`
- `int TileCountX`
- `int TileCountY`（固定 `TileCountX/2`）
- `int ChunkSize`（默认 32）

关键方法：
- `static FixedMetersGridSpec Create(double radiusMeters, int zoom, double targetMetersPerTileAtEquator, bool enforcePow2, int chunkSize=32)`
- `static double TargetMetersFromZoom(double baseMeters, int zoom)`
- `static int NextPow2(int value)`

设计原因（简述）：
- 把推导结果落盘，避免不同端实现细节差异导致 tileCount 不一致。
- `EnforcePow2` 便于缓存、位运算与分块整齐，但会带来少量米制误差。

---

## 3. 经纬度 ↔ tile 映射（`GeoTileMapper.cs`）

### 3.1 `GeoTileMapper`（static class）
方法：
- `TileCoord GeoToTile_Equirectangular(double latDeg, double lonDeg, int tileCountX, int tileCountY)`
- `LatLon GetTileCenter_Equirectangular(int tileX, int tileY, int tileCountX, int tileCountY)`
- `LatLonBounds GetTileBounds_Equirectangular(int tileX, int tileY, int tileCountX, int tileCountY)`
- `int WrapTileX(int tileX, int tileCountX)`
- `int ClampTileY(int tileY, int tileCountY)`

设计原因：
- 纯数学、无状态，适合做静态工具。
- wrap/clamp 策略显式化：lon 归一化、tileX wrap、tileY clamp。

---

## 4. 地图定义与 Schema

### 4.1 `TileSchema`（`TileSchema.cs`）
- `enum BaseLayerType`：当前只有 `TerrainTypeByte`
- 工厂：`static TileSchema MinimalTerrainByte()`

设计原因：
- schema 决定 chunk 数据解释方式，是未来扩展（多层、覆盖层、稀疏属性等）的关键点。

### 4.2 `L2dMapDefinition`（`L2dMapDefinition.cs`）
属性：
- `MapId, Name, ContentVersion`
- `PlanetRadiusMeters`
- `FixedMetersGridSpec Grid`
- `ProjectionType Projection`
- `TileSchema TileSchema`

设计原因：
- Definition 是“不可变规则”，必须随数据落盘，保证跨端一致。

---

## 5. Chunk 与内存仓库

### 5.1 `L2dMapChunk`（`L2dMapChunk.cs`）
属性：
- `ChunkX, ChunkY`
- `ChunkSize`
- `byte[] TerrainType`（长度 `chunkSize*chunkSize`）

方法：
- `int ToIndex(int localX, int localY)`
- `byte GetTerrain(int localX, int localY)`
- `void SetTerrain(int localX, int localY, byte terrain)`

### 5.2 `L2dMapStore`（`L2dMapStore.cs`）
字段/属性：
- `Definition`
- `Dictionary<long, L2dMapChunk> Chunks`

方法：
- `SetDefinition(...)`（会清空 chunks）
- `GetOrCreateChunk(...)` / `TryGetChunk(...)`
- `Pack/Unpack`

设计原因：
- `long pack` 作为 key：避免 Tuple 分配、哈希更稳定。

---

## 6. 业务服务（`L2dMapService.cs`）

### 6.1 `L2dMapService`
属性：
- `L2dMapStore Store`

方法：
- `UpsertDefinition(...)`
- `TileCoord GeoToTile(double lat, double lon)`
- `string ExportJson()` / `void ImportJson(string json)`
- `byte[] CopyChunkTerrain(int chunkX, int chunkY)`（供表现层读取快照）

设计原因：
- 指令只负责转发；状态读写集中在服务里。

---

## 7. 指令层（`L2dMapInstructions.cs`）

> 通过 `MapServer.Instance.Submit(...)` 并发输入，由 `Pump()` 单线程执行。

指令：
- `UpsertDefinition`
- `GeoToTile`
- `ExportJson` / `ImportJson`
- `GetChunkTerrainCopy`（表现层读取 chunk 快照）

---

## 8. 表现层 / 最小可跑 Demo

### 8.1 `L2dMapChunkRenderer`（`L2dMapChunkRenderer.cs`）
用途：
- 每个 chunk 一个 Quad + Texture2D
- 通过指令 `GetChunkTerrainCopy(chunkX, chunkY)` 拉取 `byte[]` 快照
- 使用 256 色 LUT（byte→Color32）把 terrain 映射到纹理

说明：
- LUT 当前规则：0=海洋，1/2 为示例地表，其余为渐变。
- 现在 Demo 的地形生成会写入 **0..255**，因此颜色会更丰富。

### 8.2 `L2dMapTextureDemo`（`L2dMapTextureDemo.cs`）

这是目前的“最小可跑 + 可流式”的演示脚本，包含三件事：

1) **地图定义初始化**
- 通过 `InitDefinitionAsync()` 推导 `FixedMetersGridSpec` 并提交 Definition。
- 使用一个查询指令 `WaitForDefinitionReady` 做“写后读屏障”，避免 Start 阶段读到空 Definition。

2) **可见集计算（Chunk Streaming）**
- `chunkRadius`：可见半径（以 chunk 为单位）
- `visibleCenterMode`：可见集中心
  - `Camera`：由相机驱动（推荐：相机移动就更新图块）
  - `FocusGeo`：由 `focusLat/focusLon` 驱动（便于脚本/逻辑控制焦点）

3) **按需地形生成（Terrain Seeding）**
- `seedTerrainAroundVisibleCenter=true` 时，会在可见中心附近按需生成一片地形。
- 生成指令：`SeedTerrainAroundTileInstruction(centerTileX, centerTileY, seedRadiusChunks)`
- `seedMarginChunks`：在可见半径外额外预生成若干圈，减少移动时的空白。

#### 8.2.1 初始经纬度 vs 相机回写
- `neverOverrideFocusGeoFromCamera=true`：**不允许相机回写** `focusLat/focusLon`
  - 用于确保 Inspector 设置的初始经纬度严格生效
  - 但在 `Camera` 模式下，显示仍由相机中心驱动，不会影响图块更新
- `lockInitialGeoFrames`：启动后多少帧内禁止回写（避免首帧覆盖初始值）

#### 8.2.2 相机中心 → tile 的计算方式
- 采用“**屏幕中心射线** 与 **地图平面(Z=0)** 求交点”，再换算 tile：
  - 兼容正交/透视相机
  - 兼容相机旋转/推拉

---

## 9. 编解码

### 9.1 `L2dMapJsonCodec`
- `ExportJsonFull(L2dMapStore store)`
- `ImportJsonFull(string json) -> L2dMapStore`

### 9.2 `L2dMapBinaryCodec`
- `WriteBinChunked(Stream, L2dMapStore)`
- `Read(Stream) -> L2dMapStore`

---

## 10. 相关设计文档

- `MapDesigner.md`：二维地图块设计（经纬度映射、文件格式、二进制载入/保存等）
- `MapRenderingDesigner.md`：屏幕表现层设计（chunk/tile、表现层分层、更新策略）

---

## 11. 文件序列化能力测试（全图生成 + 本地保存/读取校验）

为了验证“生成全图 → 序列化保存 → 读取反序列化 → 一致性校验”的能力，项目中提供了一个运行时冒烟测试脚本：

- `L2dMapFileIOTest`（`L2dMapFileIOTest.cs`）

它会做下面这些事情：
1) 生成并提交 `L2dMapDefinition`
2) （可选）生成**全图** chunk 数据（覆盖所有 chunk）
3) 导出 JsonFull 并写入本地文件
4) 读取 Json 文件并反序列化，再计算稳定 hash，与内存 store 对比
5) 导出 BinChunked（`.L2dMap` 二进制）写入本地文件
6) 读取 BinChunked 文件并反序列化，再计算稳定 hash，与内存 store 对比

### 11.1 使用方式
1) 场景中新建空物体，挂载 `L2dMapFileIOTest`
2) Play
3) Console 输出 PASS/FAIL，并打印输出路径

输出路径：
- `Application.persistentDataPath` 下
  - `demo_full.L2dMap.json`
  - `demo_full.L2dMap`

### 11.2 性能注意
- “全图生成”会遍历 `chunkCountX * chunkCountY` 个 chunk。
- `zoom` 越大，tileCountX/Y 越大，生成和序列化都会明显变慢。
- 脚本提供 `generateBudgetChunksPerFrame` 以分帧生成，避免编辑器卡死。

---

## 12. 从本地 Map 文件加载并显示到屏幕（首屏耗时测试）

为验证“**读取本地 map → 写入服务 Store → 生成/刷新可见 chunk → 显示到屏幕**”这条链路，提供了测试脚本：

- `L2dMapFileLoadAndRenderTest`（`L2dMapFileLoadAndRenderTest.cs`）

它会：
1) 从 `Application.persistentDataPath` 读取 Json 或 BinChunked 文件
2) 反序列化为 `L2dMapStore`
3) 通过指令流把数据写入服务侧 `L2dMapService.Store`
4) 创建/刷新相机附近 `chunkRadius` 范围内的 `L2dMapChunkRenderer`
5) 打印“FIRST SCREEN READY”耗时（从开始加载到首屏 chunk 都刷新完成）

### 12.1 大地图文件会影响显示速度吗？
会。

- **当前测试脚本采用 Full-load（全量加载）**：
  - 文件越大，读取 + 反序列化 + 内存拷贝越慢，首屏时间必然变长。
  - JSON 更明显：大量 base64 解码与对象分配会增加 CPU/GC。

- **想要大地图仍然首屏快**，需要改成“按需加载 chunk”：
  1) 优先使用 `BinChunked`（已经有 ChunkIndex/offset/length 的概念）
  2) 补一个随机读取 API：`ReadChunk(stream, cx, cy)` 或 `ReadChunkAt(offset,length)`
  3) Presentation 只加载 `chunkRadius(+margin)` 范围内缺失的 chunk
  4) IO 放后台线程做，结果通过指令流写入 Store（保持无锁契约）

> 结论：
> - Full-load 方案：大文件一定会拖慢首屏。
> - Chunked + 按需随机读取：首屏速度主要取决于“可见 chunk 数量”，与全图大小几乎解耦。

### 12.2 增量刷新（DirtyChunks）：服务侧更新地图 → 屏幕只刷新可见且变更的块

为支持“服务侧实时更新地图对象/地形，但屏幕不做全量重刷”，当前实现加入了 **DirtyChunks** 机制，并补全了“相机移动可见集变化”的刷新触发：

- 服务侧（`L2dMapService`） :
  - 写入某个 chunk 后调用 `MarkChunkDirty(chunkX,chunkY)`
  - 表现层通过 `FlushDirtyChunks()` 获取并清空 dirty 列表

- 指令（`L2dMapStreamingInstructions`） :
  - `UpsertChunkTerrain`：写入 chunk terrain 后自动 `MarkChunkDirty`
  - `FlushDirtyChunks`：查询并清空 dirty keys（`long` packKey）

- 表现层（`L2dMapFileLoadAndRenderTest`） :
  - **可见集差量刷新（解决相机移动后“消失不生成”）**：
    - 每次中心 tile 改变，重新计算 `visibleNow`
    - 维护 `visiblePrev`，计算 `addedVisible / removedVisible`
    - 对 `addedVisible`：入队刷新（会创建 `L2dMapChunkRenderer` 并拉取该 chunk 快照）
    - 对 `removedVisible`：按需销毁 renderer（`destroyRenderersOutsideVisible=true`）
  - **Dirty 驱动刷新（服务侧写入更新）**：
    - 每帧提交 `FlushDirtyChunks()`（当前脚本里用一个本地的 `FlushDirtyChunksInstruction` 直接调用 service，避免某些 Unity/IDE 索引下符号解析不稳定）
    - 只把 **dirty 且在 _visibleNow 可见集合**中的 chunk 入刷新队列
    - 每帧按 `refreshBudgetPerFrame` 分帧刷新

注意：
- 首屏阶段需要“全刷一次”让屏幕有初始画面（脚本用 `EnqueueVisibleAllForFirstFrame()` 处理）。
- 首屏之后：
  - **相机移动**：靠 `addedVisible` 触发新可见 chunk 的创建/刷新
  - **服务侧更新**：靠 DirtyChunks 触发可见块增量刷新

  - （一致性总结）可见集变化与服务侧写入两条路径都会把目标 chunk 入队到 `_refreshQueue`，最终由 `PumpRefreshBudgetedAsync()` 统一创建/刷新显示对象。

---
