# L2dMap 屏幕表现场景（Rendering/Presentation）设计方案

> 目录：`Assets/Scripts/Core/1-3.Map/L2dMap`
>
> 本文描述：**tile/chunk 生成后如何在屏幕上表现**（渲染/实例化/更新），以及如何与 `MapServerCore + L2dMapService` 的“指令流微服务”模型对接。
>
> 目标：既能快速落地 Demo（Texture2D），也能平滑升级到 Tilemap/Mesh/Instancing。

---

## 1. 术语与尺度

- **Tile**：地图离散化的最小逻辑单元（`TileCoord(tileX,tileY)`）。
- **Chunk**：地图 IO/缓存单位（`chunkSize x chunkSize` 个 tile 的集合）。
- **Visible Set**：当前相机视野下需要表现的一组 chunk。

当前约束：
- `tileCountY = tileCountX / 2`
- `chunkSize = 32`
- 同 `zoom` 下，赤道方向每 tile 的目标米制长度一致：`TargetMetersPerTileAtEquator`

---

## 2. 总体架构（Core / Presentation 分层）

1) **Core（已实现）**
- `L2dMapService + L2dMapStore + L2dMapChunk`
- 通过 `MapServerCore` 指令流实现并发输入 + 单线程 Pump 写入

2) **Presentation（Demo/可扩展）**
- 计算可见集（需要哪些 chunk）
- 提交指令拉取 chunk 快照 (`GetChunkTerrainCopy`)
- 把 byte[] 映射为渲染数据（纹理/网格/Tilemap）

---

## 3. 数据流（推荐执行顺序）

### 3.1 每帧流程（以当前 Texture2D Demo 为例）

1) **确定可见中心**
当前实现支持两种可见中心策略（见 `L2dMapTextureDemo.visibleCenterMode`）：
- `Camera`：以相机屏幕中心为可见中心（推荐：相机移动自动更新图块）
- `FocusGeo`：以业务焦点（经纬度）为中心（适合逻辑驱动/脚本驱动）

2) **中心 → TileCoord**
- `Camera` 模式：
  - 使用“**屏幕中心射线** 与 **地图平面(Z=0)** 的交点”作为地图中心点
  - 再以 `demoTileWorldSize` 将世界坐标换算为 tileX/tileY
- `FocusGeo` 模式：
  - 使用 `GeoTileMapper.GeoToTile_Equirectangular(focusLat, focusLon, ...)`

3) **TileCoord → Chunk 列表**
- `chunkX = tileX / chunkSize`
- `chunkY = tileY / chunkSize`
- 结合 `chunkRadius` 生成可见 chunk 队列

4) **拉取快照并渲染**
- `L2dMapChunkRenderer.RefreshAsync()` 提交 `GetChunkTerrainCopy(chunkX, chunkY)`
- 得到 `byte[] terrain` 后写入 `Texture2D`

### 3.2 为什么用 Chunk 作为渲染批次？
- chunk 是最小 IO/缓存单位，也是天然的渲染更新粒度。
- 一个 chunk 对应一张贴图/一个网格块，更新代价可控。

---

## 4. 演示地形与颜色（Demo 特性）

为了保证移动到任何地方都能看到效果，当前 `L2dMapTextureDemo` 增加了“按需地形生成”（Terrain Seeding）：
- 每次可见中心发生变化，会提交 `SeedTerrainAroundTileInstruction(centerTileX, centerTileY, seedRadiusChunks)`
- 在服务侧为可见范围（含 `seedMarginChunks` 预生成环）写入地形数据

颜色表现：
- 目前 terrain 使用 **byte 0..255**：
  - `0`：海洋
  - `1..255`：陆地/高度（连续值）
- `L2dMapChunkRenderer` 使用 256 色 LUT 映射颜色
- `SeedTerrainAroundTileInstruction` 通过纬度带 + 波纹 + 伪噪声生成更丰富的颜色变化

---

## 5. 最小可跑 Demo（现状与建议）

当前最小链路已打通：
1) 初始化 Definition
2) 生成/加载 chunk 数据（Demo 为按需生成）
3) 表现层拉取 chunk terrain 快照并显示

建议的升级方向：
- 纹理替换为 Tilemap：更适合 2D 正统玩法
- 纹理/高度替换为 Mesh/Instancing：更适合 2.5D/3D 与性能需求
