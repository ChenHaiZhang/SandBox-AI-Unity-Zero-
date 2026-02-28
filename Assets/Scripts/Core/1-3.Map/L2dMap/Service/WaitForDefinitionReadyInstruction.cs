namespace L2dMap
{
    /// <summary>
    /// 查询：Definition 是否已可见（写后读屏障）。
    /// </summary>
    public readonly struct WaitForDefinitionReadyInstruction : MapServerCore.IInstruction<bool>
    {
        public bool Execute(MapServerCore server) => server.Services.L2dMap.Store.Definition != null;
    }
}

