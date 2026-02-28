using System.Threading.Tasks;

namespace L2dMap
{
    /// <summary>
    /// 从某个来源（本地文件/网络/内存）加载出完整的 <see cref="L2dMapStore"/>。
    ///
    /// 设计目标：
    /// - 将“怎么读数据/用什么格式”与“怎么写入服务/怎么显示”解耦。
    /// - 让加载逻辑可在纯 C# 环境测试（不依赖 UnityEngine）。
    /// </summary>
    public interface IMapStoreLoader
    {
        Task<L2dMapStore> LoadAsync(string uriOrPath);
    }
}
