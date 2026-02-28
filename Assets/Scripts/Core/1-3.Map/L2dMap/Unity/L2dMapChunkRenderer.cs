using System;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// L2dMapChunkRenderer：
/// 
/// “最小可跑 Demo”的表现层实现（路线 1：Texture2D）。
/// - 每个 chunk 对应一个 Quad（MeshRenderer）+ 一张 Texture2D。
/// - 通过 MapServer 指令流请求 chunk 数据：<see cref="L2dMapInstructions.GetChunkTerrainCopy"/>。
/// 
/// 设计说明：
/// - 本脚本只负责把 byte[] terrain 映射到颜色并贴到材质；它不直接访问 L2dMapStore。
/// - 请求走指令流：保证服务侧仍然可以保持“Pump 单线程写读”的线程契约。
/// - 这里用 byte->Color32 的 LUT，最简单直观，后续你可以替换为 Tilemap 或 Mesh。
/// </summary>
[DisallowMultipleComponent]
public sealed class L2dMapChunkRenderer : MonoBehaviour
{
    [Header("Chunk")]
    [SerializeField] private int chunkX;
    [SerializeField] private int chunkY;

    [Header("Visual Scale")]
    [Tooltip("每个 tile 在世界坐标里占多少单位长度（用于 Demo 可视化，不影响真实米制）。")]
    [SerializeField] private float tileWorldSize = 0.2f;

    [Header("Material")]
    [Tooltip("可选：指定材质。若为空会自动创建一个 Unlit/Texture 材质实例。")]
    [SerializeField] private Material material;

    [Header("Terrain Slice")]
    [Tooltip("用于按高度切片显示的可视高度层索引。默认 0（与旧版一致）。")]
    [SerializeField] private int visibleHeightIndex;

    // runtime
    private Texture2D _tex;
    private MeshRenderer _renderer;
    private int _chunkSize;

    // 简单 LUT：0..255 -> Color32（你可以改成 ScriptableObject 配置）
    private readonly Color32[] _lut = new Color32[256];

    /// <summary>
    /// 初始化渲染器，指定 chunk 坐标与 chunkSize。
    /// </summary>
    public void Init(int cx, int cy, int chunkSize)
    {
        chunkX = cx;
        chunkY = cy;
        _chunkSize = chunkSize;

        EnsureSetup();
        ApplyTransform();
    }

    private void Awake()
    {
        BuildDefaultLut();
        EnsureSetup();
        ApplyTransform();
    }

    private void OnDestroy()
    {
        // 运行时创建的对象需要释放
        if (_tex != null)
        {
            Destroy(_tex);
            _tex = null;
        }

        // material 如果是我们自己 new 的实例，也要销毁
        // 这里用 hideFlags 判断不可靠；最小 demo 简化：不销毁外部传入材质，只销毁自动创建的实例
        //（在编辑器模式下 Unity 会管理 asset 实例）
    }

    private void BuildDefaultLut()
    {
        // 基础：海洋/陆地/山地
        _lut[0] = new Color32(0, 90, 180, 255);
        _lut[1] = new Color32(40, 160, 80, 255);
        _lut[2] = new Color32(120, 120, 120, 255);

        // Stage B.5 debug constants (also used as generic markers)
        _lut[140] = new Color32(255, 220, 40, 255); // outflow path (yellow)
        _lut[220] = new Color32(255, 60, 60, 255);  // pour point (red)
        _lut[210] = new Color32(190, 80, 255, 255); // confluence (purple)

        for (var i = 3; i < 256; i++)
        {
            // Preserve explicit debug colors
            if (i == 140 || i == 210 || i == 220) continue;

            // Lakes (Stage B.3): 200..255 -> cyan/greenish water
            if (i >= 200)
            {
                var t = (i - 200) / 55f;
                var r = (byte)Mathf.Lerp(0, 0, t);
                var g = (byte)Mathf.Lerp(170, 235, t);
                var b = (byte)Mathf.Lerp(190, 255, t);
                _lut[i] = new Color32(r, g, b, 255);
            }
            // Rivers (Stage B): 80..199 -> light blue -> bright blue
            else if (i >= 80)
            {
                var t = (i - 80) / 119f;
                var r = (byte)Mathf.Lerp(10, 0, t);
                var g = (byte)Mathf.Lerp(140, 220, t);
                var b = (byte)Mathf.Lerp(210, 255, t);
                _lut[i] = new Color32(r, g, b, 255);
            }
            else
            {
                var t = (i - 3) / 77f;
                t = Mathf.Clamp01(t);
                var r = (byte)Mathf.Lerp(40, 240, t);
                var g = (byte)Mathf.Lerp(160, 240, t);
                var b = (byte)Mathf.Lerp(80, 240, t);
                _lut[i] = new Color32(r, g, b, 255);
            }
        }
    }

    private void EnsureSetup()
    {
        if (_renderer == null) _renderer = GetComponent<MeshRenderer>();

        // 确保有一个 Quad 可渲染
        var mf = GetComponent<MeshFilter>();
        if (mf == null) mf = gameObject.AddComponent<MeshFilter>();
        if (_renderer == null) _renderer = gameObject.AddComponent<MeshRenderer>();

        if (mf.sharedMesh == null)
            mf.sharedMesh = CreateUnitQuad();

        if (material == null)
        {
            // 尽量使用常见内置 shader。若项目没有该 shader，可在 Inspector 手动指定。
            var shader = Shader.Find("Unlit/Texture");
            if (shader == null) shader = Shader.Find("Unlit/Transparent");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            material = new Material(shader);
        }

        _renderer.sharedMaterial = material;

        if (_chunkSize <= 0)
        {
            // 未 Init 时，尝试从 L2dMap definition 读取 chunkSize
            var def = UnityMapServerHost.Core.Services.L2dMap.Store.Definition;
            _chunkSize = def?.Grid.ChunkSize ?? 32;
        }

        if (_tex == null || _tex.width != _chunkSize || _tex.height != _chunkSize)
        {
            _tex = new Texture2D(_chunkSize, _chunkSize, TextureFormat.RGBA32, mipChain: false);
            _tex.filterMode = FilterMode.Point;
            _tex.wrapMode = TextureWrapMode.Clamp;
            material.mainTexture = _tex;
        }
    }

    private void ApplyTransform()
    {
        // 把 chunk 摆成一个平面网格（X/Y 平面）。
        // 每个 chunk 的宽高 = chunkSize * tileWorldSize。
        var size = _chunkSize * tileWorldSize;
        transform.localScale = new Vector3(size, size, 1f);

        // chunkIndex -> 位置：把 chunk 的原点放到左下角，Quad 默认中心在 (0,0)
        // 因此我们让每个 chunk 之间无缝拼接。
        var x = (chunkX + 0.5f) * size;
        var y = (chunkY + 0.5f) * size;
        transform.localPosition = new Vector3(x, y, 0f);
    }

    /// <summary>
    /// 异步请求并刷新该 chunk 的贴图。
    /// </summary>
    public async Task RefreshAsync()
    {
        await RefreshAsync(visibleHeightIndex, useSlice: false);
    }

    /// <summary>
    /// 新版：按指定高度切片刷新。
    /// - useSlice=true：调用 GetChunkTerrainSliceCopy
    /// - useSlice=false：调用 GetChunkTerrainCopy（兼容旧数据源）
    /// </summary>
    public async Task RefreshAsync(int heightIndex, bool useSlice = true)
    {
        EnsureSetup();

        byte[] bytes;
        if (useSlice)
            bytes = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkTerrainSliceCopy(chunkX, chunkY, heightIndex));
        else
            bytes = await MapServer.Instance.Submit(new L2dMapInstructions.GetChunkTerrainCopy(chunkX, chunkY));

        ApplyTerrain(bytes);
    }

    private void ApplyTerrain(byte[] terrain)
    {
        if (terrain == null || terrain.Length != _chunkSize * _chunkSize)
            throw new ArgumentException($"Invalid terrain length. Expected {_chunkSize * _chunkSize}.", nameof(terrain));

        var pixels = new Color32[terrain.Length];

        // 纹理坐标：Texture2D 的 (0,0) 是左下；我们按 y 从 0..chunkSize-1 写入即可。
        for (int i = 0; i < terrain.Length; i++)
            pixels[i] = _lut[terrain[i]];

        _tex.SetPixels32(pixels);
        _tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
    }

    private static Mesh CreateUnitQuad()
    {
        // 一个以原点为中心、边长为 1 的 Quad，UV 覆盖 (0,0)-(1,1)
        var m = new Mesh { name = "UnitQuad" };
        m.vertices = new[]
        {
            new Vector3(-0.5f, -0.5f, 0f),
            new Vector3( 0.5f, -0.5f, 0f),
            new Vector3(-0.5f,  0.5f, 0f),
            new Vector3( 0.5f,  0.5f, 0f),
        };
        m.uv = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(0f, 1f),
            new Vector2(1f, 1f),
        };
        m.triangles = new[] { 0, 2, 1, 2, 3, 1 };
        m.RecalculateNormals();
        m.RecalculateBounds();
        return m;
    }
}
