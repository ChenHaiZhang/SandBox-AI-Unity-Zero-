/// <summary>
/// 指令集（纯 C# 示例）：
/// 
/// 指令 = “可序列化的输入 + 执行入口”。
/// 外部通过 MapServerCore.Submit(...) 把指令塞进指令流。
/// 
/// 推荐写法：
/// - 指令用 readonly struct，减少 GC。
/// - 指令只做参数校验与服务调用，不要在指令里塞复杂业务（业务放 Services）。
/// </summary>
public static class MapInstructions
{
    /// <summary>
    /// 命令：写入/更新地图信息（无返回值）。
    /// </summary>
    public readonly struct UpsertMap : MapServerCore.IInstruction
    {
        private readonly int _mapId;
        private readonly string _name;

        public UpsertMap(int mapId, string name)
        {
            _mapId = mapId;
            _name = name;
        }

        public void Execute(MapServerCore server)
        {
            // 业务逻辑集中在服务里
            server.Services.MapQuery.Upsert(_mapId, _name);
        }
    }

    /// <summary>
    /// 查询：根据 mapId 读取名称（有返回）。
    /// </summary>
    public readonly struct GetMapName : MapServerCore.IInstruction<string>
    {
        private readonly int _mapId;

        public GetMapName(int mapId)
        {
            _mapId = mapId;
        }

        public string Execute(MapServerCore server)
        {
            if (server.Services.MapQuery.TryGetName(_mapId, out var name))
                return name;

            return null; // 查不到返回 null（也可以改成抛异常/返回 Option）
        }
    }
}
