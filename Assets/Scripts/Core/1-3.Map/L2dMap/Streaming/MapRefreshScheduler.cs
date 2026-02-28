using System;
using System.Collections.Generic;

namespace L2dMap
{
    /// <summary>
    /// 刷新调度器：把“新增可见(Added)”与“服务侧 dirty”两条触发合并、去重，并提供 budget dequeue。
    ///
    /// 说明：
    /// - 这是纯 C# 逻辑，不依赖 UnityEngine。
    /// - 当前策略：
    ///   - 使用 HashSet 去重
    ///   - 使用 Queue 保持 FIFO
    /// </summary>
    public sealed class MapRefreshScheduler
    {
        private readonly Dictionary<long, L2dMapDirtyMask> _inQueue = new Dictionary<long, L2dMapDirtyMask>();
        private readonly Queue<long> _queue = new Queue<long>();

        public void Enqueue(long key, L2dMapDirtyMask mask)
        {
            if (mask == L2dMapDirtyMask.None)
                return;

            if (_inQueue.TryGetValue(key, out var existing))
            {
                // 已在队列中：合并 mask（但无需重复入队）
                _inQueue[key] = existing | mask;
                return;
            }

            _inQueue[key] = mask;
            _queue.Enqueue(key);
        }

        public void OnVisibleAdded(long key) => Enqueue(key, L2dMapDirtyMask.All);

        public void OnChunkDirty(long key) => Enqueue(key, L2dMapDirtyMask.All);

        public void OnChunkDirty(long key, L2dMapDirtyMask mask) => Enqueue(key, mask);

        public void OnVisibleRemoved(long key)
        {
            // 这里不强行从队列中删除（O(n)），交给出队时做可见判断。
            _inQueue.Remove(key);
        }

        /// <summary>
        /// 以 FIFO 方式出队，并返回对应的 dirty mask。
        /// </summary>
        public int Dequeue(int budget, (long key, L2dMapDirtyMask mask)[] output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (budget <= 0) return 0;

            var n = 0;
            while (n < budget && _queue.Count > 0)
            {
                var key = _queue.Dequeue();
                if (!_inQueue.TryGetValue(key, out var mask))
                    continue;

                _inQueue.Remove(key);
                output[n++] = (key, mask);
            }

            return n;
        }

        /// <summary>
        /// 兼容旧接口：只返回 key。
        /// </summary>
        public int Dequeue(int budget, long[] output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (budget <= 0) return 0;

            var n = 0;
            while (n < budget && _queue.Count > 0)
            {
                var key = _queue.Dequeue();
                if (!_inQueue.Remove(key))
                    continue;

                output[n++] = key;
            }

            return n;
        }
    }
}

