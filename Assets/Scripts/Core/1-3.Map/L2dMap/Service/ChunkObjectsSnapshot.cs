using System;

namespace L2dMap
{
    /// <summary>
    /// ChunkObjectsSnapshot：渲染侧/调用侧可安全持有的“对象层快照”。
    /// 
    /// 当前阶段使用数组（MapObjectTile[]）作为返回类型：
    /// - 简单直接
    /// - 便于序列化/调试
    /// - 后续如果对象量很大，可再改成增量 diff 或版本号。
    /// </summary>
    public readonly struct ChunkObjectsSnapshot
    {
        public readonly MapObjectTile[] Objects;

        public int Count => Objects?.Length ?? 0;

        public ChunkObjectsSnapshot(MapObjectTile[] objects)
        {
            Objects = objects ?? Array.Empty<MapObjectTile>();
        }
    }
}
