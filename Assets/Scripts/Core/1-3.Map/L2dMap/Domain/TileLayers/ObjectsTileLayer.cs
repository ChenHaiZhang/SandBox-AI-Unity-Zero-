using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// ObjectsTileLayer：tile 级对象层（按 chunk 存储）。
    /// 
    /// 当前阶段：
    /// - 用 List 存权威对象表。
    /// - 暂不建立 tile->object 的索引（等对象量上来再按需加）。
    /// </summary>
    public sealed class ObjectsTileLayer
    {
        public List<MapObjectTile> Objects { get; } = new List<MapObjectTile>();

        public void Clear() => Objects.Clear();

        public int FindIndexById(long objectId)
        {
            for (var i = 0; i < Objects.Count; i++)
            {
                if (Objects[i].ObjectId == objectId)
                    return i;
            }
            return -1;
        }

        public void Upsert(MapObjectTile obj)
        {
            var idx = FindIndexById(obj.ObjectId);
            if (idx >= 0)
                Objects[idx] = obj;
            else
                Objects.Add(obj);
        }

        public bool Remove(long objectId)
        {
            var idx = FindIndexById(objectId);
            if (idx < 0) return false;
            Objects.RemoveAt(idx);
            return true;
        }
    }
}
