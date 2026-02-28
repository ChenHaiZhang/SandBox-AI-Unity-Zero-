using System;

namespace L2dMap
{
    /// <summary>
    /// MapObjectTile：对象层里的一条记录（tile 级定位）。
    /// 
    /// 位置语义：
    /// - TileX/TileY：全局 tile 坐标。
    /// - HeightIndex：对象所在高度层。
    /// - OffsetX/OffsetY：tile 内偏移（可选，0..65535 映射到 0..1 tile）。
    /// 
    /// 设计原因：
    /// - 对象通常稀疏、增删频繁，适合 List 存储。
    /// - 不依赖 UnityEngine，便于在服务侧做实时更新与测试。
    /// </summary>
    [Serializable]
    public struct MapObjectTile
    {
        public long ObjectId;
        public int TypeId;

        public int TileX;
        public int TileY;
        public int HeightIndex;

        public ushort OffsetX;
        public ushort OffsetY;

        public override string ToString() => $"Obj({ObjectId}) Type={TypeId} Pos=({TileX},{TileY},{HeightIndex})";
    }
}
