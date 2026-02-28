using System;

namespace L2dMap
{
    /// <summary>
    /// WaitForDefinitionReadyOrThrowInstruction：
    /// 
    /// 严格的“写后读屏障”指令：
    /// - 若服务侧 Definition 已经就绪：返回 true
    /// - 否则：抛出异常（从而让调用方能 await 并按照自己的节奏重试/超时）
    /// 
    /// 设计原因：
    /// - 避免在 Unity 侧写 "for + Yield" 这种不确定的等待逻辑。
    /// - 把“是否就绪”这件事变成可 await 的同步点（只依赖 MapServerCore）。
    /// </summary>
    public readonly struct WaitForDefinitionReadyOrThrowInstruction : MapServerCore.IInstruction<bool>
    {
        public bool Execute(MapServerCore server)
        {
            if (server.Services.L2dMap.Store.Definition != null)
                return true;

            throw new InvalidOperationException("L2dMap definition not ready");
        }
    }
}
