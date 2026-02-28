# L2dMap 文件夹分层整理（迁移说明）

目标：将 `Assets/Scripts/Core/1-3.Map/L2dMap` 内文件按职责拆分到更清晰的子目录，降低耦合、便于维护。

建议结构：

```
L2dMap/
  Domain/            # 纯 C# 数据结构/算法
  Persistence/       # JSON/BIN 编解码与文件索引/流式读取
  Service/           # L2dMapService + 指令（MapServerCore 指令）
  Streaming/         # 可见集计算/刷新调度（纯 C#）
  Unity/             # MonoBehaviour / Camera / Renderer 等 Unity 表现层
  Docs/              # markdown 设计/说明文档
  Legacy/            # 已废弃但为了兼容保留的脚本
```

说明：
- Unity 会用 `.meta` 跟踪资源。移动 `.cs` 时需要同时移动对应 `.meta`。
- 为了避免一次性大改导致场景引用丢失：
  - 旧入口脚本（如 `L2dMapFileLoadAndRenderTest.cs`）可放入 `Legacy/`，保留 Obsolete 标记。
  - 新入口脚本（如 `L2dMapFileLoadAndRenderControllerV1.cs`）放入 `Unity/`。

本文件仅做蓝图，实际移动后会根据编译错误做补充调整。

