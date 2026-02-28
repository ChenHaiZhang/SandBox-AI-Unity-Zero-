using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// L2dMapChunkRendererPool:
    /// 
    /// 用于复用 <see cref="L2dMapChunkRenderer"/> 的对象池接口。
    /// 
    /// 设计原因：
    /// - 当相机移动导致可见集频繁增删时，如果每次都 Instantiate/Destroy，会带来明显的 GC 与性能抖动。
    /// - Pool 让 Presenter 只关心「需要一个 renderer」而不是「如何创建/销毁」。
    /// - 后续如果你要换成 Prefab / Tilemap / MeshInstancing，只需要替换 pool 的创建策略。
    /// </summary>
    public interface IL2dMapChunkRendererPool
    {
        /// <summary>
        /// 获取一个 renderer。
        /// - 如果池中有可复用对象则复用。
        /// - 否则创建新对象。
        /// </summary>
        L2dMapChunkRenderer Acquire(Transform parent);

        /// <summary>
        /// 归还一个 renderer。
        /// Pool 实现可选择：
        /// - 放回池中并 SetActive(false)
        /// - 或者在池满时 Destroy
        /// </summary>
        void Release(L2dMapChunkRenderer renderer);

        /// <summary>
        /// 清空池，销毁所有空闲对象（通常用于退出场景/重载地图时）。
        /// </summary>
        void Clear();

        /// <summary>
        /// 可选：预热池，提前创建一些 renderer，避免首屏/瞬移时的抖动。
        /// </summary>
        void Prewarm(int count, Transform parent);

        int FreeCount { get; }
        int TotalCreated { get; }
    }
}
