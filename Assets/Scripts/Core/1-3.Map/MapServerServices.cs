﻿using System;
using System.Collections.Generic;

/// <summary>
/// MapServerServices（纯 C#）：
/// 
/// 这是“微服务业务逻辑”的推荐承载方式：
/// - 核心的 MapServerCore 只负责：并发入队 / 单线程执行（Pump）/ 结果回传（Task）。
/// - 业务逻辑放在 Services 里，以“每个 Core 实例一份单例服务”形式存在。
/// 
/// 为什么这么设计：
/// 1) 解耦：Services 不依赖 UnityEngine，可复用到服务器/单元测试。
/// 2) 可测：测试里 new MapServerCore()，然后 Pump 驱动即可测 service 行为。
/// 3) 清晰：指令（Instruction）只做参数封装 + 调用服务方法，业务集中在服务里。
/// </summary>
public sealed class MapServerServices
{
    /// <summary>
    /// 示例：地图查询/管理服务（可替换成你自己的真实业务）。
    /// </summary>
    public MapQueryService MapQuery { get; } = new MapQueryService();

    /// <summary>
    /// L2dMap 业务服务（米制一致的二维块地图）。
    /// 
    /// 约束：
    /// - 该服务的状态只应在 MapServerCore.Pump 的执行线程访问。
    /// - 外部并发访问请统一通过指令流 Submit。
    /// </summary>
    public L2dMap.L2dMapService L2dMap { get; } = new L2dMap.L2dMapService();

    /// <summary>
    /// GeoGen 配置仓库（服务侧单例）。
    /// - 用于在多条生成指令之间共享参数（尤其是 B.8 湖面积注入）。
    /// </summary>
    public L2dMap.GeoGen.GeoGenServiceConfigStore GeoGenConfig { get; } = new L2dMap.GeoGen.GeoGenServiceConfigStore();
}

/// <summary>
/// MapQueryService（示例业务服务）：
/// 
/// 这里演示一个非常典型的“微服务查询”：
/// - 外部很多线程并发 Submit 指令
/// - 指令最终在单线程 Pump 内访问/修改本服务的状态
/// 
/// 重要约束：
/// - 这个服务内部不需要加锁，因为它只会被 Pump 的那条线程访问。
/// - 如果你在服务内部开 Task/线程去写状态，就会破坏该约束（请避免）。
/// </summary>
public sealed class MapQueryService
{
    // 示例：用一个字典模拟地图数据（例如：id -> 名称）
    private readonly Dictionary<int, string> _maps = new Dictionary<int, string>();

    public int Count => _maps.Count;

    public void Upsert(int mapId, string name)
    {
        if (mapId <= 0) throw new ArgumentOutOfRangeException(nameof(mapId));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is null/empty", nameof(name));
        _maps[mapId] = name;
    }

    public bool TryGetName(int mapId, out string name)
    {
        if (mapId <= 0) throw new ArgumentOutOfRangeException(nameof(mapId));
        return _maps.TryGetValue(mapId, out name);
    }
}
