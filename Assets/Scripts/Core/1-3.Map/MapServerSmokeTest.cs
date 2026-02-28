using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// 挂到任意场景物体上即可：启动时并发提交一批 MapServer 指令，验证都能返回。
/// 
/// 说明：
/// - MapServer 会在 Unity 启动时捕获主线程 SynchronizationContext，并在首次 Submit/Instance 时自动创建 ~MapServer Runner。
/// - 因此这里不需要“先在主线程触发 Instance”。
/// </summary>
public sealed class MapServerSmokeTest : MonoBehaviour
{
    [Header("Load")]
    [SerializeField] private int concurrentRequests = 50;
    [SerializeField] private int rounds = 3;

    [Header("Cancellation")]
    [SerializeField] private bool testCancellation = true;
    [SerializeField] private int cancellationRequests = 10;

    [Header("Backpressure")]
    [SerializeField] private bool testQueueOverflow = true;
    [SerializeField] private int overflowMaxQueueSize = 8;

    private async void Start()
    {
        try
        {
            // 关键点：
            // - Submit 可以从任意线程并发调用（这里用 Task.Run 模拟线程池并发）。
            // - 指令的 Execute 一定在 Unity 主线程 PlayerLoop 的 Pump 中执行。

            await TestBuiltinInstruction_ConcurrentGetFrameCount();
            await TestCoreBusinessInstructions_MapQuery();

            if (testCancellation)
                await TestCancellation_SubmitTask();

            if (testQueueOverflow)
                await TestBackpressure_QueueOverflow();

            Debug.Log("[MapServerSmokeTest] All smoke tests finished.");
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    /// <summary>
    /// 测试 1：沿用你现在的方式，验证大量并发 Submit + Task 返回。
    /// </summary>
    private async Task TestBuiltinInstruction_ConcurrentGetFrameCount()
    {
        for (var r = 0; r < Mathf.Max(1, rounds); r++)
        {
            var tasks = new Task<int>[Mathf.Max(1, concurrentRequests)];
            for (var i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() => MapServer.Instance.Submit(new MapServer.GetFrameCount()));
            }

            var results = await Task.WhenAll(tasks);
            Debug.Log($"[MapServerSmokeTest] Round {r + 1}/{rounds}: Completed {results.Length} GetFrameCount. Sample={results[0]}");
        }
    }

    /// <summary>
    /// 测试 2：覆盖“第二种方式”里推荐的业务写法：
    /// - 业务写在 MapServerCore.Services 里（纯 C#）
    /// - 对外通过指令流 MapInstructions.* 访问
    /// </summary>
    private async Task TestCoreBusinessInstructions_MapQuery()
    {
        // 写入（命令指令，无返回）
        MapServer.Instance.Submit(new MapInstructions.UpsertMap(1, "Map_One"));
        MapServer.Instance.Submit(new MapInstructions.UpsertMap(2, "Map_Two"));

        // 查询（有返回）
        var t1 = Task.Run(() => MapServer.Instance.Submit(new MapInstructions.GetMapName(1)));
        var t2 = Task.Run(() => MapServer.Instance.Submit(new MapInstructions.GetMapName(2)));
        var t3 = Task.Run(() => MapServer.Instance.Submit(new MapInstructions.GetMapName(999))); // 不存在

        var results = await Task.WhenAll(t1, t2, t3);

        Debug.Log($"[MapServerSmokeTest] MapQuery results: id=1 => {results[0]}, id=2 => {results[1]}, id=999 => {(results[2] ?? "<null>")}");

        if (results[0] != "Map_One" || results[1] != "Map_Two")
            throw new InvalidOperationException("[MapServerSmokeTest] MapQueryService returned unexpected results.");
    }

    /// <summary>
    /// 测试 3：取消 Submit 的 Task。
    /// 预期：
    /// - 被取消的请求应抛出 TaskCanceledException（或 OperationCanceledException）。
    /// - 未取消的请求正常返回。
    /// </summary>
    private async Task TestCancellation_SubmitTask()
    {
        var n = Mathf.Max(1, cancellationRequests);
        var tasks = new Task<int>[n];
        var cts = new CancellationTokenSource();

        // 让一部分请求共享同一个 token，随后立即取消。
        for (var i = 0; i < n; i++)
        {
            var useCt = (i % 2 == 0);
            tasks[i] = Task.Run(async () =>
            {
                if (useCt)
                    return await MapServer.Instance.Submit(new MapServer.GetFrameCount(), cts.Token);

                return await MapServer.Instance.Submit(new MapServer.GetFrameCount());
            });
        }

        cts.Cancel();

        var canceled = 0;
        var completed = 0;

        foreach (var t in tasks)
        {
            try
            {
                _ = await t;
                completed++;
            }
            catch (OperationCanceledException)
            {
                canceled++;
            }
        }

        Debug.Log($"[MapServerSmokeTest] Cancellation: canceled={canceled}, completed={completed}");

        if (canceled == 0)
            throw new InvalidOperationException("[MapServerSmokeTest] Expected at least one canceled task, but got 0.");
    }

    /// <summary>
    /// 测试 4：背压（MaxQueueSize）溢出。
    /// 预期：
    /// - 当瞬间并发提交数量远大于 MaxQueueSize 时，部分 Submit 会抛 InvalidOperationException。
    /// 
    /// 注意：
    /// - 这个测试会临时改动 MapServer.Instance.MaxQueueSize，结束后会恢复。
    /// </summary>
    private async Task TestBackpressure_QueueOverflow()
    {
        var oldMax = MapServer.Instance.MaxQueueSize;
        try
        {
            MapServer.Instance.MaxQueueSize = Mathf.Max(1, overflowMaxQueueSize);

            var n = Mathf.Max(MapServer.Instance.MaxQueueSize * 10, 50);
            var tasks = new Task[n];

            for (var i = 0; i < n; i++)
            {
                var id = i; // 避免闭包捕获循环变量
                tasks[id] = Task.Run(() =>
                {
                    MapServer.Instance.Submit(new MapInstructions.UpsertMap(id + 1000, "Overflow_Test"));
                });
            }

            var overflow = 0;
            foreach (var t in tasks)
            {
                try
                {
                    await t;
                }
                catch (InvalidOperationException)
                {
                    overflow++;
                }
            }

            Debug.Log($"[MapServerSmokeTest] Backpressure: MaxQueueSize={MapServer.Instance.MaxQueueSize}, overflowExceptions={overflow}");

            if (overflow == 0)
            {
                // 这不一定是 bug（因为 Pump 每帧会消耗队列，取决于机器/帧率/时机），
                // 但通常在 n 很大且上限很小的情况下会出现溢出。
                Debug.LogWarning("[MapServerSmokeTest] No overflow exceptions observed. Try increasing n or lowering MaxQueueSize.");
            }
        }
        finally
        {
            MapServer.Instance.MaxQueueSize = oldMax;
        }
    }
}
