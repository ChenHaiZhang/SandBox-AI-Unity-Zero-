using System.Collections.Generic;
using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// MapObjectsPresenter（最小可视化 Demo）：
    /// 
    /// 目标：把 tile 级 Objects 数据用简单的 GameObject（小方块）表现出来，方便验证：
    /// - 服务侧写入 objects -> dirty(Objects)
    /// - 渲染侧收到 dirty -> 只更新对象显示
    /// 
    /// 设计：
    /// - 每个对象（MapObjectTile.ObjectId）对应一个 cube（PrimitiveType.Cube）
    /// - cube 会挂在 chunk 根节点（chunk renderer 的 transform）下
    /// - 位置：tileWorldSize * (tileX,tileY) + offset
    /// 
    /// 限制（Demo 取舍）：
    /// - 不做 LOD、不做 object pooling、不跨 chunk 索引
    /// - 只处理“当前 chunk 内的 objects 列表”
    /// </summary>
    public sealed class MapObjectsPresenter
    {
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private readonly Dictionary<long, GameObject> _byId = new Dictionary<long, GameObject>();

        public void ClearAll()
        {
            foreach (var kv in _byId)
            {
                if (kv.Value != null)
                    Object.Destroy(kv.Value);
            }
            _byId.Clear();
        }

        public void SyncChunkObjects(Transform chunkRoot, float tileWorldSize, in ChunkObjectsSnapshot snapshot)
        {
            if (chunkRoot == null) return;

            // 1) 标记当前帧应该存在的对象
            var keep = new HashSet<long>();

            var objs = snapshot.Objects;
            if (objs != null)
            {
                for (var i = 0; i < objs.Length; i++)
                {
                    var o = objs[i];
                    keep.Add(o.ObjectId);

                    if (!_byId.TryGetValue(o.ObjectId, out var go) || go == null)
                    {
                        go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        go.name = $"Obj_{o.ObjectId}";
                        go.transform.SetParent(chunkRoot, worldPositionStays: false);
                        go.transform.localScale = Vector3.one * (tileWorldSize * 0.6f);
                        _byId[o.ObjectId] = go;
                    }

                    // tile -> local position (chunk plane is XY)
                    var x = o.TileX * tileWorldSize + (o.OffsetX / 65535f) * tileWorldSize;
                    var y = o.TileY * tileWorldSize + (o.OffsetY / 65535f) * tileWorldSize;
                    go.transform.localPosition = new Vector3(x, y, -0.1f); // slightly in front

                    // type coloring
                    var mr = go.GetComponent<MeshRenderer>();
                    if (mr != null)
                    {
                        var mat = mr.material;
                        if (mat != null && mat.HasProperty(ColorId))
                        {
                            var c = Color.HSVToRGB(((o.TypeId * 0.123f) % 1f), 0.7f, 0.9f);
                            mat.SetColor(ColorId, c);
                        }
                    }
                }
            }

            // 2) 删除不该存在的对象
            if (_byId.Count == 0) return;

            var toRemove = new List<long>();
            foreach (var kv in _byId)
            {
                if (!keep.Contains(kv.Key))
                    toRemove.Add(kv.Key);
            }

            for (var i = 0; i < toRemove.Count; i++)
            {
                var id = toRemove[i];
                if (_byId.TryGetValue(id, out var go) && go != null)
                    Object.Destroy(go);
                _byId.Remove(id);
            }
        }
    }
}
