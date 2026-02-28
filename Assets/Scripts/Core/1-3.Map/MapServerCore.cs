using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// MapServerCore（纯 C# 核心，不依赖 UnityEngine）：
/// 
/// 这是“指令流微服务”的核心实现：
/// - 并发 Submit（任意线程入队）
/// - 单线程 Pump（由宿主在某个线程/循环中驱动执行；在 Unity 里通常是主线程）
/// - Task 形式返回结果
/// 
/// 为什么要拆出 core：
/// - 可复用：同一套服务核心可以跑在 Unity / 服务器 / 纯单元测试环境。
/// - 更好测：测试里手动调用 Pump 就能 deterministically 驱动执行。
/// - 更少耦合：核心不负责“怎么回到 Unity 主线程”，这属于宿主（Host）环境能力。
/// 
/// 线程模型（契约）：
/// - Submit 可以多线程并发调用。
/// - Pump 必须由“宿主指定的那条线程”调用（在 Unity Host 中就是主线程）。
///   若你在多个线程并发 Pump，会破坏“Unity API 只能主线程”这一根本约束。
/// </summary>
public sealed class MapServerCore
{
    /// <summary>
    /// 业务服务容器（每个 MapServerCore 实例一份“单例”）。
    /// 
    /// 这就是你实现“微服务业务逻辑”应该放的位置：
    /// - 指令（Instruction）负责把外部输入参数打包进指令流。
    /// - Services 负责真实业务：读/写状态、做校验、做查询返回。
    /// 
    /// 为什么不把业务写进 Host/Unity 层：
    /// - Host 只负责 Pump 驱动与异常/日志策略；业务放 Host 会导致 UnityEngine 耦合、难测。
    /// </summary>
    public MapServerServices Services { get; } = new MapServerServices();

    // -------------------- 指令约定 --------------------

    public interface IInstruction
    {
        void Execute(MapServerCore server);
    }

    public interface IInstruction<TResult>
    {
        TResult Execute(MapServerCore server);
    }

    // -------------------- 并发输入队列 --------------------

    private readonly ConcurrentQueue<IInstruction> _inbox = new ConcurrentQueue<IInstruction>();

    /// <summary>
    /// 可选：队列上限（背压）。
    /// 0 表示不限制。
    /// </summary>
    public int MaxQueueSize { get; set; } = 0;

    private int _queueSize;

    private void EnqueueOrThrow(IInstruction instruction)
    {
        if (MaxQueueSize > 0)
        {
            var newSize = Interlocked.Increment(ref _queueSize);
            if (newSize > MaxQueueSize)
            {
                Interlocked.Decrement(ref _queueSize);
                throw new InvalidOperationException($"MapServerCore inbox overflow. MaxQueueSize={MaxQueueSize}");
            }
        }

        _inbox.Enqueue(instruction);
    }

    // -------------------- 对外 API：并发 Submit --------------------

    public void Submit(IInstruction instruction)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));
        EnqueueOrThrow(instruction);
    }

    public Task<TResult> Submit<TResult>(IInstruction<TResult> instruction, CancellationToken cancellationToken = default)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));

        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        CancellationTokenRegistration ctr = default;
        if (cancellationToken.CanBeCanceled)
        {
            ctr = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        }

        EnqueueOrThrow(new TaskInstruction<TResult>(instruction, tcs, cancellationToken, ctr));
        return tcs.Task;
    }

    private sealed class TaskInstruction<TResult> : IInstruction
    {
        private readonly IInstruction<TResult> _inner;
        private readonly TaskCompletionSource<TResult> _tcs;
        private readonly CancellationToken _ct;
        private readonly CancellationTokenRegistration _ctr;

        public TaskInstruction(IInstruction<TResult> inner, TaskCompletionSource<TResult> tcs, CancellationToken ct, CancellationTokenRegistration ctr)
        {
            _inner = inner;
            _tcs = tcs;
            _ct = ct;
            _ctr = ctr;
        }

        public void Execute(MapServerCore server)
        {
            // 执行后释放注册，避免 token 长生命周期导致闭包泄漏
            _ctr.Dispose();

            if (_tcs.Task.IsCompleted) return;

            if (_ct.IsCancellationRequested)
            {
                _tcs.TrySetCanceled(_ct);
                return;
            }

            try
            {
                var result = _inner.Execute(server);
                _tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }

    // -------------------- 宿主驱动：Pump --------------------

    /// <summary>
    /// 执行一批入队指令。
    /// 
    /// 由宿主决定 Pump 在哪条线程调用：
    /// - UnityHost：在 Unity 主线程 (PlayerLoop) 调用，以便指令安全访问 Unity API。
    /// - ServerHost：可在单线程循环、定时器线程等调用。
    /// 
    /// 注意：不要多线程并发 Pump。
    /// </summary>
    public void Pump(int maxPerTick = 128)
    {
        var count = 0;
        while (count < maxPerTick && _inbox.TryDequeue(out var instruction))
        {
            if (MaxQueueSize > 0) Interlocked.Decrement(ref _queueSize);

            // core 层不依赖任何日志系统：异常直接冒泡 or 由宿主包裹。
            // 这里选择“让宿主决定怎么处理”，所以不 catch。
            instruction.Execute(this);
            count++;
        }
    }
}
