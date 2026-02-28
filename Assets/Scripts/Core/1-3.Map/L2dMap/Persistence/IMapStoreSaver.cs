using System.Threading.Tasks;

namespace L2dMap
{
    /// <summary>
    /// 将 <see cref="L2dMapStore"/> 保存到某个目标（本地文件/网络/内存）。
    /// 
    /// 设计目标：
    /// - 与 Unity/渲染/服务侧逻辑解耦。
    /// </summary>
    public interface IMapStoreSaver
    {
        Task SaveAsync(string uriOrPath, L2dMapStore store);
    }
}

