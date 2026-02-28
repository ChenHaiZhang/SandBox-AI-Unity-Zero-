# L2dMap（二位块地图）详细设计方案（定案版：米制一致）

> 目标目录建议：`Assets/Scripts/Core/1-3.Map`
>
> 本方案已按你的选择“定案”：
> - **米制一致**：不同星球半径不同，但在同一级别（zoom）下，tile 的**目标米制大小一致**（以赤道经度方向为基准）。
> - **网格纵横比**：`tileCountY = tileCountX / 2`（更贴近经纬度范围 360×180）。
> - **Chunk 默认**：`chunkSize = 32`。
>
> 关键词：二维块地图、星球经纬度映射、可逆转换、JSON 导入导出、自定义后缀 `.L2dMap`、二进制本地持久化、可接入现有指令流微服务（`MapServerCore`）。

---

## 0. 设计目标（Contract）

### 0.1 输入与输出
- **输入**：
  - 地图元数据（星球半径、分块规则、tile 目标米制大小、投影、坐标约定）
  - 地图数据（chunk 内的 tile 层数据）
  - 经纬度坐标（lat/lon，度）
- **输出**：
  - chunk 坐标（chunkX,chunkY）与 tile 坐标（tileX,tileY）
  - lat/lon ↔ tile/chunk 的可逆映射（在定义精度与边界策略下）
  - `.L2dMap` 文件：支持 **JSON**（可读/可 diff）与 **二进制**（高性能/可随机读 chunk）

### 0.2 成功标准
- “同级别 zoom”在不同星球上，**tile 的目标米制尺度一致**（以赤道经度方向为基准，允许纬度与投影带来的合理差异）。
- 版本化：文件容器版本与地图内容版本分离。
- Core 逻辑纯 C#，不依赖 `UnityEngine`，可在单测/服务器复用。

---

## 1. 术语表

- **Tile（瓦片）**：最小格子单位，用 `(tileX,tileY)` 整数索引。
- **Chunk（块）**：一组 tile 的集合（默认 `32×32`），用 `(chunkX,chunkY)` 整数索引。
- **Local（块内坐标）**：tile 在 chunk 内部的位置 `(localX,localY)`。
- **Geo Space**：经纬度 `(lat,lon)`，单位度。
- **Projection**：lat/lon → (xNorm,yNorm) 的规则（本方案默认使用 Equirectangular，也支持 Mercator）。

---

## 2. 顶层设计结论（你最终要的形态）

### 2.1 zoom 的含义（在本方案中）
本方案中，`zoom` **不再等价于** `2^zoom` 的 slippy-map 瓦片数量。

- 我们把 zoom 定义为“**米制级别**”（lod/resolution level）。
- 每个 zoom 对应一个目标 tile 大小（米），例如：
  - zoom=0 → 10km/tile
  - zoom=1 → 5km/tile
  - zoom=2 → 2.5km/tile
  - …（规则由你定义：通常是每升一级缩小一半）

> 这让你可以跨星球统一“分辨率语义”，而不是统一“tile 数量”。

### 2.2 核心约束（必须写死，避免后期分歧）
- **tileCountX** 由半径与目标米制大小推导：
  - `C = 2πR`（赤道周长）
  - `tileCountX = round(C / targetMetersPerTileAtEquator)`
- **tileCountY** 固定：
  - `tileCountY = tileCountX / 2`
- **chunkSize** 默认：
  - `chunkSize = 32`

可选但推荐的工程化约束：
- `tileCountX` 建议对齐为 2 的幂（便于索引/缓存/分块一致性）：
  - `tileCountX = NextPow2(tileCountX)`
- 为避免除 2 后不是整数：如果 enforcePow2=true，则 tileCountX 一定是偶数。

---

## 3. 经纬度与网格的映射

### 3.1 经纬度约定
- lon ∈ [-180, 180)（+180 归并到 -180，做 wrap）
- lat ∈ [-90, 90]（超出做 clamp）

### 3.2 投影选择（默认推荐：Equirectangular）

本方案的核心需求是“米制一致的格网”，而不是与 web 地图瓦片生态兼容；因此默认推荐 **Equirectangular（等经纬度）**：

- xNorm = (lon + 180) / 360
- yNorm = (lat + 90) / 180

> 说明：
> - 它不会引入 Mercator 的极区限制（±85.051°）。
> - tileCountY=tileCountX/2 的比例与 360×180 的范围吻合；实现与理解最直接。

（可选）如果你仍希望支持 Mercator：保留 Mercator 编码/解码即可，但要接受极区 latClamp。

### 3.3 Geo → Tile
给定 `tileCountX`、`tileCountY`：

- tileX = floor(xNorm * tileCountX)
- tileY = floor(yNorm * tileCountY)

边界策略：
- xNorm 允许 wrap → tileX 也允许 wrap（见 3.5）
- yNorm 做 clamp 到 [0,1) → tileY 必须落在有效范围

### 3.4 Tile → Geo（中心点 / 边界）
**中心点**：
- xNorm = (tileX + 0.5) / tileCountX
- yNorm = (tileY + 0.5) / tileCountY

Equirectangular inverse：
- lon = xNorm*360 - 180
- lat = yNorm*180 - 90

建议同时提供：
- `GetTileCenterLatLon(tileX,tileY)`
- `GetTileBoundsLatLon(tileX,tileY)`（返回四条边界的 lat/lon）

### 3.5 经度回绕（wrap）与极点（clamp）
- wrap：
  - tileX = ((tileX % tileCountX) + tileCountX) % tileCountX
- clamp：
  - tileY 强制 clamp 到 [0, tileCountY-1]

---

## 4. Chunk 设计（默认 chunkSize=32）

### 4.1 tile → chunk
- chunkX = tileX / chunkSize
- chunkY = tileY / chunkSize
- localX = tileX % chunkSize
- localY = tileY % chunkSize

### 4.2 为什么 chunkSize=32（设计原因）
- 32×32=1024 个 tile：
  - 数据局部性好（更少 cache miss）
  - 单块读写粒度适中（不至于太碎，也不至于太大）
- 与二进制序列化/压缩友好：一个 chunk 数据段大小可控。

---

## 5. 米制一致如何保证（关键解释，避免误解）

### 5.1 “米制一致”的基准定义
本方案保证的是：在赤道（lat≈0）经度方向上，tile 对应的弧长接近 `targetMetersPerTileAtEquator`。

原因：球面上“米制大小”天然与纬度有关（经线收缩），任何投影/格网都无法让所有纬度都完全一致。

### 5.2 推导公式（赤道基准）
- 赤道周长 `C = 2πR`
- 目标：每 tile 覆盖 `targetMetersPerTileAtEquator`
- 所以：
  - `tileCountX ≈ C / targetMetersPerTileAtEquator`

### 5.3 zoom → targetMeters 的推荐规则
建议把 zoom 映射为“目标米制大小”，例如：
- `targetMeters(zoom) = baseMeters / 2^zoom`

例：baseMeters = 10_000m
- zoom=0 → 10km
- zoom=1 → 5km
- zoom=2 → 2.5km

> 这套规则让 zoom 的含义跨星球一致：zoom 越大越精细。

---

## 6. 数据模型（建议定稿）

### 6.1 L2dMapDefinition（不可变规则）
必须包含（用于“可复现”）：
- mapId / name
- contentVersion（地图内容版本）
- planet.radiusMeters
- grid（FixedMeters 模式）：
  - zoom
  - targetMetersPerTileAtEquator
  - enforcePow2
  - tileCountX（最终落地值）
  - tileCountY（= tileCountX/2，最终落地值）
- chunkSize（默认为 32，但仍建议写入文件以便读取端完全一致）
- projection（默认 Equirectangular）
- tileSchema（tile 数据布局）

> 设计原因：
> - **必须把 tileCountX/tileCountY 写进文件**，否则只存 radius+targetMeters 会因为 round/pow2 策略差异导致跨端不一致。

### 6.2 L2dMapChunk（IO/缓存的最小单元）
- chunkX, chunkY
- layers：按 TileSchema 定义
- 可选压缩：每 chunk 作为独立压缩块（方便随机访问）。

### 6.3 TileSchema（最小可用版本建议）
建议先落地一个最小可用 schema：
- BaseLayer：`byte terrainType`（0=默认）
- 可选 HeightLayer：`short height`

后续再加 overlay/attributes。

---

## 7. `.L2dMap` 文件格式（容器 + payload）

### 7.1 容器头（Header）
- Magic: `L2DM` (4 bytes)
- ContainerVersion: UInt16
- Flags: UInt16（压缩/加密/payloadType 等）
- PayloadType: UInt8（0=JsonFull, 1=BinFull, 2=BinChunked）
- PayloadLength: Int64
- HeaderCrc32: UInt32（可选）

### 7.2 JSON payload（JsonFull）
用于编辑器/调试：
- definition
- chunks（可全量，也可局部）

### 7.3 二进制 payload（推荐最终形态：BinChunked）
- Definition
- ChunkIndex：chunkX,chunkY → offset,length
- ChunkData 段（每 chunk 独立压缩/可随机读取）

---

## 8. 与现有 Map 指令流微服务的接入（保持你当前架构风格）

推荐：在 `MapServerServices` 增加 `L2dMapService`，所有读写通过指令流提交。

原因：
- Submit 支持并发输入
- Pump 单线程执行，service 内部可用普通 Dictionary/数组，无需锁
- core 逻辑纯 C#，可单测/可迁移

---

## 9. 测试策略（针对本定案方案）

### 9.1 数学/边界测试（纯 C#）
- wrap：lon=180 与 lon=-180 的 tileX 等价
- clamp：lat=±90 落在 tileY 边界
- roundtrip：geo → tile → tileCenterGeo，应落在 tileBounds 内

### 9.2 网格推导测试（不同半径同 zoom）
- 给定 zoom→targetMeters：
  - R1,R2 不同 → tileCountX 不同
  - 但 `(2πR)/tileCountX` 接近 targetMeters（允许 pow2 对齐引入误差）

### 9.3 编解码测试
- JsonFull：Export → Import 等价
- BinChunked：随机读 chunk，数据一致

---

## 10. 下一步落地实现顺序
1) 定义 `FixedMetersGridSpec` 的计算细则（round/enforcePow2）并写单测
2) 实现 Equirectangular 投影与 geo↔tile 双向转换并写边界测试
3) 实现 chunk 内存模型（chunkSize=32）
4) 实现 JSON codec（先全量）
5) 实现二进制 BinChunked（定义+索引+chunk 段）
6) 接入 `MapServerCore` 指令流：Load/Save/Query/UpsertChunk
