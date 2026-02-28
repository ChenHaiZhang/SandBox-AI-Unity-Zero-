﻿using System;
using UnityEngine;

/// <summary>
/// L2dMapDirtyDebugControls：
/// 
/// 用于验证 DirtyChunks 增量刷新是否生效的最小 Debug 控制器：
/// - 按键触发：修改“当前相机中心 chunk”的 terrain 数据
/// - 修改发生在服务侧（通过指令流写入 Store）
/// - 写入会自动标记 dirty（依赖 <see cref="L2dMap.L2dMapStreamingInstructions.UpsertChunkTerrain"/>）
///
/// - 表现层（L2dMapFileLoadAndRenderTest）会仅刷新 dirty 且可见的 chunk
/// 
/// 使用：
/// - 场景里挂到任意物体（可与 L2dMapFileLoadAndRenderTest 同一物体）
/// - Play 后按 M 触发一次“中心 chunk 变色”
/// </summary>
public sealed class L2dMapDirtyDebugControls : MonoBehaviour
{
    [SerializeField] private Camera targetCamera;

    [Tooltip("必须与 L2dMapFileLoadAndRenderTest.demoTileWorldSize 一致（Demo 约定）。")]
    [SerializeField] private float demoTileWorldSize = 0.2f;

    [Tooltip("按下该键时，对当前相机中心 chunk 进行一次扰动写入。")]
    [SerializeField] private KeyCode mutateKey = KeyCode.M;

    [Tooltip("每次触发时在 terrain byte 上增加的偏移（会 wrap 到 0..255）。")]
    [SerializeField] private int addDelta = 40;

    [Header("Layer Snapshot Debug")]
    [Tooltip("按下该键时，打印当前相机中心 chunk 的 terrain slice / weather / objects 的快照摘要。")]
    [SerializeField] private KeyCode dumpSnapshotKey = KeyCode.P;

    [Tooltip("用于 terrain slice 的可视高度层索引（visibleHeightIndex）。")]
    [SerializeField] private int debugVisibleHeightIndex;

    [Header("Reliability")]
    [Tooltip("启动后等待 definition 就绪的最大帧数。避免在地图还没加载完成时按键导致 'No definition'。")]
    [SerializeField] private int waitDefinitionMaxFrames = 240;

    [Header("Step4: Write Demo Height Layers")]
    [Tooltip("按下该键时，给当前相机中心 chunk 写入 height=0/1 两层不同的 terrain slice（用于验证按高度切片渲染）。")]
    [SerializeField] private KeyCode writeDemoHeightLayersKey = KeyCode.L;

    [SerializeField] private int demoHeight0;
    [SerializeField] private int demoHeight1 = 1;

    [Header("Step6: Write Weather / Objects")]
    [SerializeField] private KeyCode writeDemoWeatherKey = KeyCode.K;
    [SerializeField] private KeyCode toggleDemoObjectKey = KeyCode.O;

    [Tooltip("Demo object id（用于 O 键切换：不存在则加入，存在则移除）。")]
    [SerializeField] private long demoObjectId = 1;

    [SerializeField] private int demoObjectTypeId = 1;

    private bool _definitionReady;

    private void Awake()
    {
        if (targetCamera == null) targetCamera = Camera.main;
    }

    private void Update()
    {
        // 尽量自动等待 definition 就绪（很多场景是异步加载 map store，definition 会晚几帧出现）
        if (!_definitionReady)
        {
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            if (def != null)
                _definitionReady = true;
            else if (waitDefinitionMaxFrames > 0)
                waitDefinitionMaxFrames--; // 倒计时
        }

        if (Input.GetKeyDown(mutateKey))
        {
            if (!TryGetCameraCenterChunk(out var cx, out var cy, out var chunkSize, out var reason))
            {
                Debug.LogWarning($"[L2dMapDirtyDebugControls] Cannot mutate: {reason}");
                return;
            }

            // 读取当前 chunk 快照（异步），然后写回一个被扰动的新版本。
            _ = MutateChunkAsync(cx, cy, chunkSize);
        }

        if (Input.GetKeyDown(dumpSnapshotKey))
        {
            if (!TryGetCameraCenterChunk(out var cx, out var cy, out var chunkSize, out var reason))
            {
                Debug.LogWarning($"[L2dMapDirtyDebugControls] Cannot dump snapshots: {reason}");
                return;
            }

            _ = DumpSnapshotsAsync(cx, cy, chunkSize);
        }

        if (Input.GetKeyDown(writeDemoHeightLayersKey))
        {
            if (!TryGetCameraCenterChunk(out var cx, out var cy, out var chunkSize, out var reason))
            {
                Debug.LogWarning($"[L2dMapDirtyDebugControls] Cannot write demo height layers: {reason}");
                return;
            }

            _ = WriteDemoHeightLayersAsync(cx, cy, chunkSize);
        }

        if (Input.GetKeyDown(writeDemoWeatherKey))
        {
            if (!TryGetCameraCenterChunk(out var cx, out var cy, out var chunkSize, out var reason))
            {
                Debug.LogWarning($"[L2dMapDirtyDebugControls] Cannot write demo weather: {reason}");
                return;
            }

            _ = WriteDemoWeatherAsync(cx, cy, chunkSize);
        }

        if (Input.GetKeyDown(toggleDemoObjectKey))
        {
            if (!TryGetCameraCenterChunk(out var cx, out var cy, out var chunkSize, out var reason))
            {
                Debug.LogWarning($"[L2dMapDirtyDebugControls] Cannot toggle demo object: {reason}");
                return;
            }

            _ = ToggleDemoObjectAsync(cx, cy, chunkSize);
        }
    }

    private async System.Threading.Tasks.Task MutateChunkAsync(int cx, int cy, int chunkSize)
    {
        try
        {
            var bytes = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkTerrainCopy(cx, cy));
            if (bytes == null || bytes.Length != chunkSize * chunkSize)
                throw new InvalidOperationException("Invalid chunk terrain length");

            // 简单扰动：对每个像素加一个偏移（wrap）
            var d = addDelta;
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)((bytes[i] + d) & 0xFF);
            }

            // 写回 store，并自动 dirty
            MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.UpsertChunkTerrain(cx, cy, bytes));
            Debug.Log($"[L2dMapDirtyDebugControls] Mutated visible chunk ({cx},{cy}) and marked dirty.");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private async System.Threading.Tasks.Task DumpSnapshotsAsync(int cx, int cy, int chunkSize)
    {
        try
        {
            // 1) terrain slice
            var slice = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkTerrainSliceCopy(cx, cy, debugVisibleHeightIndex));
            var sliceLen = slice?.Length ?? 0;

            // 2) weather
            var weather = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkWeatherCopy(cx, cy));

            // 3) objects
            var objects = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkObjectsCopy(cx, cy));

            Debug.Log($"[L2dMapDirtyDebugControls] Snapshots for chunk ({cx},{cy}) height={debugVisibleHeightIndex}: " +
                      $"sliceLen={sliceLen} (expected={chunkSize * chunkSize}), " +
                      $"weatherLen={weather.Length}, objects={objects.Count}");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private async System.Threading.Tasks.Task WriteDemoHeightLayersAsync(int cx, int cy, int chunkSize)
    {
        try
        {
            var len = chunkSize * chunkSize;

            // height=0: checker pattern (1/2)
            var a = new byte[len];
            for (var y = 0; y < chunkSize; y++)
            for (var x = 0; x < chunkSize; x++)
            {
                var idx = y * chunkSize + x;
                a[idx] = (byte)(((x ^ y) & 1) == 0 ? 1 : 2);
            }

            // height=1: gradient pattern (3..255)
            var b = new byte[len];
            for (var i = 0; i < len; i++)
                b[i] = (byte)(3 + (i % 200));

            MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.UpsertChunkTerrainHeightLayer(cx, cy, demoHeight0, a));
            MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.UpsertChunkTerrainHeightLayer(cx, cy, demoHeight1, b));

            Debug.Log($"[L2dMapDirtyDebugControls] Wrote demo terrain slices to chunk ({cx},{cy}) for height={demoHeight0} and height={demoHeight1}. Now use controller [ / ] to switch visibleHeightIndex.");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }

        await System.Threading.Tasks.Task.Yield();
    }

    private async System.Threading.Tasks.Task WriteDemoWeatherAsync(int cx, int cy, int chunkSize)
    {
        try
        {
            var len = chunkSize * chunkSize;
            var temp = new short[len];
            var wt = new byte[len];
            var wd = new byte[len];

            // demo：把温度写成随索引变化的梯度，type/wind 只给几个点非零
            for (var i = 0; i < len; i++)
                temp[i] = (short)(150 + (i % 200)); // 15.0C ..
            if (len > 0)
            {
                wt[0] = 2;
                wd[0] = 64;
            }
            if (len > 10)
            {
                wt[10] = 4;
                wd[10] = 128;
            }

            MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.UpsertChunkWeather(cx, cy, temp, wt, wd));
            Debug.Log($"[L2dMapDirtyDebugControls] Wrote demo weather to chunk ({cx},{cy}) and marked Weather dirty.");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }

        await System.Threading.Tasks.Task.Yield();
    }

    private async System.Threading.Tasks.Task ToggleDemoObjectAsync(int cx, int cy, int chunkSize)
    {
        try
        {
            // 用快照判断当前是否存在该对象
            var objects = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkObjectsCopy(cx, cy));
            var exists = false;
            for (var i = 0; i < objects.Count; i++)
            {
                if (objects.Objects[i].ObjectId == demoObjectId)
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                // 放在 chunk 左下角第一个 tile
                var tileX = cx * chunkSize;
                var tileY = cy * chunkSize;
                MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.UpsertChunkObject(cx, cy, new L2dMap.MapObjectTile
                {
                    ObjectId = demoObjectId,
                    TypeId = demoObjectTypeId,
                    TileX = tileX,
                    TileY = tileY,
                    HeightIndex = 0,
                    OffsetX = 0,
                    OffsetY = 0,
                }));

                Debug.Log($"[L2dMapDirtyDebugControls] Added demo object id={demoObjectId} to chunk ({cx},{cy}) and marked Objects dirty.");
            }
            else
            {
                MapServer.Instance.Submit(new L2dMap.L2dMapStreamingInstructions.RemoveChunkObject(cx, cy, demoObjectId));
                Debug.Log($"[L2dMapDirtyDebugControls] Removed demo object id={demoObjectId} from chunk ({cx},{cy}) and marked Objects dirty.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }

        await System.Threading.Tasks.Task.Yield();
    }

    private bool TryGetCameraCenterChunk(out int chunkX, out int chunkY, out int chunkSize, out string reason)
    {
        chunkX = 0;
        chunkY = 0;
        chunkSize = 0;
        reason = null;

        var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
        if (def == null)
        {
            reason = "Definition is null (service store not ready yet). Ensure a loader/controller has loaded a map and written definition.";
            return false;
        }

        if (targetCamera == null)
        {
            reason = "targetCamera is null (assign in Inspector or ensure Camera.main exists).";
            return false;
        }

        var ray = targetCamera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
        var plane = new Plane(Vector3.forward, Vector3.zero);
        if (!plane.Raycast(ray, out var enter))
        {
            reason = "Camera ray does not hit the XY plane (z=0). Ensure camera faces the map plane (Vector3.forward normal).";
            return false;
        }

        var hit = ray.GetPoint(enter);
        var tileSize = Mathf.Max(0.0001f, demoTileWorldSize);

        var tx = Mathf.FloorToInt(hit.x / tileSize);
        var ty = Mathf.FloorToInt(hit.y / tileSize);

        tx = L2dMap.GeoTileMapper.WrapTileX(tx, def.Grid.TileCountX);
        ty = L2dMap.GeoTileMapper.ClampTileY(ty, def.Grid.TileCountY);

        chunkSize = def.Grid.ChunkSize;
        chunkX = tx / chunkSize;
        chunkY = ty / chunkSize;

        reason = "OK";
        return true;
    }
}
