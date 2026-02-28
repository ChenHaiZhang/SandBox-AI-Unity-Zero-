using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// 将 Unity Camera 的屏幕中心转换为地图 tile 坐标。
    /// 
    /// 说明：
    /// - 这是 Presentation 层（Unity 相关）逻辑。
    /// - 目前采用：viewport center raycast 到 Z=0 平面。
    /// </summary>
    public static class CameraCenterTileResolver
    {
        public static bool TryGetCenterTile(Camera camera, float demoTileWorldSize, int tileCountX, int tileCountY, out TileCoord tile)
        {
            tile = default;
            if (camera == null) return false;

            var ray = camera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
            var plane = new Plane(Vector3.forward, Vector3.zero);
            if (!plane.Raycast(ray, out var enter)) return false;

            var hit = ray.GetPoint(enter);
            var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);

            var tx = Mathf.FloorToInt(hit.x / tileSize);
            var ty = Mathf.FloorToInt(hit.y / tileSize);

            tx = GeoTileMapper.WrapTileX(tx, tileCountX);
            ty = GeoTileMapper.ClampTileY(ty, tileCountY);

            tile = new TileCoord(tx, ty);
            return true;
        }
    }
}

