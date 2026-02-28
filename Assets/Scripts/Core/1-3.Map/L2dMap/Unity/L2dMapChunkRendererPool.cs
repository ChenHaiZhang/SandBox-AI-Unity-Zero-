using System;
using System.Collections.Generic;
using UnityEngine;

namespace L2dMap
{
    /// <summary>
    /// 默认的 <see cref="IL2dMapChunkRendererPool"/> 实现。
    /// 
    /// 设计说明：
    /// - 使用 Stack 保存空闲实例（LIFO，通常对缓存局部性友好）。
    /// - 归还时 SetActive(false)，租借时 SetActive(true)。
    /// - 可配置 maxPoolSize，防止相机跑远导致临时创建过多对象后长期占用内存。
    /// 
    /// 注意：
    /// - 我们不在 Release 时销毁 Texture/Material，因为 renderer 上的 Texture2D 尺寸与 chunkSize 一致，复用更快。
    /// - 如果未来出现「chunkSize/材质/渲染方式」变化，则应扩展为“按配置分桶的 pool”，或在 Acquire 后强制重建纹理。
    /// </summary>
    public sealed class L2dMapChunkRendererPool : IL2dMapChunkRendererPool
    {
        private readonly Stack<L2dMapChunkRenderer> _free = new Stack<L2dMapChunkRenderer>(64);
        private readonly int _maxPoolSize;
        private readonly Func<L2dMapChunkRenderer> _factory;

        private int _totalCreated;

        /// <param name="maxPoolSize">
        /// 池中最多保留多少个“空闲”实例。超过则在 Release 时 Destroy。
        /// </param>
        /// <param name="factory">
        /// 自定义创建策略。null 时默认创建 GameObject + AddComponent。
        /// </param>
        public L2dMapChunkRendererPool(int maxPoolSize = 256, Func<L2dMapChunkRenderer> factory = null)
        {
            _maxPoolSize = Mathf.Max(0, maxPoolSize);
            _factory = factory;
        }

        public int FreeCount => _free.Count;
        public int TotalCreated => _totalCreated;

        public L2dMapChunkRenderer Acquire(Transform parent)
        {
            L2dMapChunkRenderer r = null;

            while (_free.Count > 0 && r == null)
                r = _free.Pop(); // 可能被外部 Destroy 了

            if (r == null)
            {
                r = _factory != null ? _factory() : CreateDefaultRenderer();
                _totalCreated++;
            }

            if (parent != null)
                r.transform.SetParent(parent, worldPositionStays: false);

            if (!r.gameObject.activeSelf)
                r.gameObject.SetActive(true);

            return r;
        }

        public void Release(L2dMapChunkRenderer renderer)
        {
            if (renderer == null) return;

            // 如果池不需要缓存，直接销毁
            if (_maxPoolSize <= 0)
            {
                UnityEngine.Object.Destroy(renderer.gameObject);
                return;
            }

            // Pool 满了就销毁（避免无限增长）
            if (_free.Count >= _maxPoolSize)
            {
                UnityEngine.Object.Destroy(renderer.gameObject);
                return;
            }

            renderer.gameObject.SetActive(false);
            renderer.transform.SetParent(null, worldPositionStays: false);
            _free.Push(renderer);
        }

        public void Clear()
        {
            while (_free.Count > 0)
            {
                var r = _free.Pop();
                if (r != null)
                    UnityEngine.Object.Destroy(r.gameObject);
            }
        }

        public void Prewarm(int count, Transform parent)
        {
            count = Mathf.Max(0, count);
            if (count == 0) return;

            // Prewarm 基本是“提前创建后立即归还”
            for (var i = 0; i < count; i++)
            {
                var r = Acquire(parent);
                Release(r);
            }
        }

        private static L2dMapChunkRenderer CreateDefaultRenderer()
        {
            var go = new GameObject("PooledChunkRenderer");
            // 交给 renderer 自己保证基础组件齐全（MeshFilter/MeshRenderer/Texture）
            return go.AddComponent<L2dMapChunkRenderer>();
        }
    }
}

