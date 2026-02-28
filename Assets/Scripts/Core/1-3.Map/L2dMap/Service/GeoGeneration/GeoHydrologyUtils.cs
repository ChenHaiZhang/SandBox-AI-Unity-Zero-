using System;

namespace L2dMap.GeoGen
{
    /// <summary>
    /// GeoHydrologyUtils：
    /// 
    /// 纯 C#（无 UnityEngine）水文工具函数。
    /// 
    /// 当前提供：
    /// - FillSinks01：简化的“填洼/溢流”算法，保证大多数 tile 都能沿下降路径流出。
    /// 
    /// 说明：
    /// - 真实世界级别会更复杂（D∞、带地形侵蚀与沉积）。
    /// - 但 FillSinks 是让 Stage B 河网“像真的”的第一关键步：
    ///   没有它，很多水会卡在局部盆地里，河道会断。
    /// </summary>
    internal static class GeoHydrologyUtils
    {
        /// <summary>
        /// FillSinks01：
        /// 
        /// 输入：原始高程（0..1）
        /// 输出：填洼后的高程（0..1，可略微抬高低洼区域）
        /// 
        /// 实现：priority-flood（近似）
        /// - 将边界（以及海洋）作为“出口”放入优先队列
        /// - 从低到高扩张：若邻居比当前水位低，则抬到当前水位
        /// 
        /// 参数：
        /// - seaLevel01：把海洋也当作出口
        /// - epsilon：用于打破完全平坦导致的环（越小越好，维持稳定性）
        /// 
        /// 注意：
        /// - tileX wrap, tileY clamp 的世界：
        ///   - 我们认为：Y 边界（北/南极）是边界。
        ///   - X 是 wrap，不作为边界出口。
        /// </summary>
        public static float[] FillSinks01(float[] elevation01, int tileCountX, int tileCountY, float seaLevel01, float epsilon = 1e-5f)
        {
            if (elevation01 == null) throw new ArgumentNullException(nameof(elevation01));
            if (elevation01.Length != tileCountX * tileCountY)
                throw new ArgumentException("Invalid elevation length", nameof(elevation01));

            seaLevel01 = Clamp01(seaLevel01);
            epsilon = Math.Max(0f, epsilon);

            var outE = new float[elevation01.Length];
            Array.Copy(elevation01, outE, elevation01.Length);

            var visited = new byte[elevation01.Length];

            var pq = new MinHeap(elevation01.Length);

            // 1) 初始：把北/南边界作为出口，入队。
            for (var x = 0; x < tileCountX; x++)
            {
                Enqueue(x, 0);
                Enqueue(x, tileCountY - 1);
            }

            // 2) 把海洋 tile 也作为出口（更符合“水最终汇入海洋”）
            for (var y = 0; y < tileCountY; y++)
            for (var x = 0; x < tileCountX; x++)
            {
                var idx = y * tileCountX + x;
                if (outE[idx] < seaLevel01)
                    Enqueue(x, y);
            }

            // 3) 扩张
            while (pq.Count > 0)
            {
                var n = pq.Pop();
                var x = n.X;
                var y = n.Y;
                var idx = y * tileCountX + x;
                var baseE = outE[idx];

                // 4-neighbor（更稳，避免对角线穿墙）；河流方向后面仍然用 8-neighbor。
                for (var k = 0; k < 4; k++)
                {
                    var nx = x;
                    var ny = y;
                    switch (k)
                    {
                        case 0: nx = x + 1; ny = y; break;
                        case 1: nx = x - 1; ny = y; break;
                        case 2: nx = x; ny = y + 1; break;
                        case 3: nx = x; ny = y - 1; break;
                    }

                    if (ny < 0 || ny >= tileCountY) continue;

                    // wrap X
                    if (nx < 0) nx += tileCountX;
                    if (nx >= tileCountX) nx -= tileCountX;

                    var nIdx = ny * tileCountX + nx;
                    if (visited[nIdx] == 1) continue;

                    // 关键：若邻居低于当前水位，则抬高到水位（+epsilon 防止平地环）
                    if (outE[nIdx] < baseE)
                        outE[nIdx] = Math.Min(1f, baseE + epsilon);

                    Enqueue(nx, ny);
                }
            }

            return outE;

            void Enqueue(int x, int y)
            {
                var idx = y * tileCountX + x;
                if (visited[idx] == 1) return;
                visited[idx] = 1;
                pq.Push(x, y, outE[idx]);
            }
        }

        // ---- minimal heap (no allocations) ----

        private readonly struct Node
        {
            public readonly int X;
            public readonly int Y;
            public readonly float E;
            public Node(int x, int y, float e) { X = x; Y = y; E = e; }
        }

        private sealed class MinHeap
        {
            private readonly Node[] _a;
            public int Count { get; private set; }

            public MinHeap(int capacity)
            {
                _a = new Node[Math.Max(4, capacity)];
            }

            public void Push(int x, int y, float e)
            {
                if (Count >= _a.Length)
                    throw new InvalidOperationException("Heap overflow (unexpected)");

                var i = Count++;
                _a[i] = new Node(x, y, e);
                while (i > 0)
                {
                    var p = (i - 1) >> 1;
                    if (_a[p].E <= _a[i].E) break;
                    (_a[p], _a[i]) = (_a[i], _a[p]);
                    i = p;
                }
            }

            public Node Pop()
            {
                if (Count <= 0) throw new InvalidOperationException("Heap empty");
                var root = _a[0];
                Count--;
                if (Count > 0)
                {
                    _a[0] = _a[Count];
                    Heapify(0);
                }
                return root;
            }

            private void Heapify(int i)
            {
                while (true)
                {
                    var l = i * 2 + 1;
                    if (l >= Count) return;
                    var r = l + 1;
                    var s = (r < Count && _a[r].E < _a[l].E) ? r : l;
                    if (_a[i].E <= _a[s].E) return;
                    (_a[i], _a[s]) = (_a[s], _a[i]);
                    i = s;
                }
            }
        }

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
