using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

/// <summary>
/// UnityMapServerHost（Unity 适配层）：
/// 
/// 你选择的“方式 2：PlayerLoop 注入”。
/// - 不创建 GameObject / MonoBehaviour
/// - 把 MapServerCore.Pump 注入到 Unity PlayerLoop，让它每帧自动执行
/// 
/// 这层的职责只有一个：
/// - 提供 Unity 主线程驱动（每帧 Pump）
/// - 因为是 Unity 环境能力，所以这里允许依赖 UnityEngine
/// 
/// 注意：
/// - 指令如果要访问 Unity API，必须通过这个 Host 的 Pump 运行在主线程。
/// - 如果你在非 Unity 环境使用 MapServerCore，就自己写另一个 Host（比如 while 循环或 Timer）。
/// </summary>
public static class UnityMapServerHost
{
    // 核心实现（不依赖 UnityEngine）
    private static readonly Lazy<MapServerCore> LazyCore = new Lazy<MapServerCore>(() => new MapServerCore());

    public static MapServerCore Core => LazyCore.Value;

    /// <summary>
    /// 给上层保留一个“微服务 facade”：
    /// - 调用方依然用 MapServer.Instance.Submit(...) 的形状
    /// - 内部委托给 Core
    /// </summary>
    public static MapServer Instance => MapServer.Instance;

    // 捕获 Unity 主线程 id，方便做断言/调试
    private static int _unityThreadId;

    /// <summary>
    /// 调试用：断言当前是否在 Unity 主线程。
    /// 说明：
    /// - Host 的 PumpSystem 肯定在主线程。
    /// - 业务代码一般不要直接依赖这个方法（避免 Unity 耦合），但在 Unity 环境调试时很有用。
    /// </summary>
    public static bool IsOnUnityMainThread => Thread.CurrentThread.ManagedThreadId == _unityThreadId;

    private static int _installed;

    /// <summary>
    /// 自动安装 PlayerLoop 回调。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Install()
    {
        // 仅安装一次
        if (Interlocked.CompareExchange(ref _installed, 1, 0) != 0)
            return;

        _unityThreadId = Thread.CurrentThread.ManagedThreadId;

        var loop = PlayerLoop.GetCurrentPlayerLoop();
        var installed = TryInject(ref loop, typeof(Update), PumpSystem);
        if (!installed)
        {
            // 大多数情况下能注入到 Update；如果失败，退化到 root 末尾。
            InjectAtEnd(ref loop, PumpSystem);
        }

        PlayerLoop.SetPlayerLoop(loop);
    }

    private static void PumpSystem()
    {
        // 这里一定在主线程（PlayerLoop 调用）。
        try
        {
            Core.Pump(maxPerTick: 256);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    private static bool TryInject(ref PlayerLoopSystem root, Type targetSubsystemType, PlayerLoopSystem.UpdateFunction func)
    {
        if (root.subSystemList == null)
            return false;

        for (var i = 0; i < root.subSystemList.Length; i++)
        {
            ref var sys = ref root.subSystemList[i];
            if (sys.type == targetSubsystemType)
            {
                var list = sys.subSystemList;
                var newList = new PlayerLoopSystem[(list?.Length ?? 0) + 1];

                // 放在 Update 的末尾（避免影响 Unity 内部 update 顺序）
                if (list != null && list.Length > 0)
                    Array.Copy(list, 0, newList, 0, list.Length);

                newList[newList.Length - 1] = new PlayerLoopSystem
                {
                    type = typeof(UnityMapServerHost),
                    updateDelegate = func
                };

                sys.subSystemList = newList;
                return true;
            }

            if (TryInject(ref sys, targetSubsystemType, func))
                return true;
        }

        return false;
    }

    private static void InjectAtEnd(ref PlayerLoopSystem root, PlayerLoopSystem.UpdateFunction func)
    {
        var list = root.subSystemList;
        var newList = new PlayerLoopSystem[(list?.Length ?? 0) + 1];
        if (list != null && list.Length > 0)
            Array.Copy(list, 0, newList, 0, list.Length);

        newList[newList.Length - 1] = new PlayerLoopSystem
        {
            type = typeof(UnityMapServerHost),
            updateDelegate = func
        };

        root.subSystemList = newList;
    }
}

/// <summary>
/// MapServer（Unity facade）：
/// 
/// 这是对外保留的“单例微服务入口”，但内部不再实现队列/Runner。
/// 它只是把调用转发给 MapServerCore（由 UnityMapServerHost 在 PlayerLoop 中 Pump）。
/// 
/// 这样你既能：
/// - 让核心不耦合 UnityEngine（MapServerCore 可复用）
/// - 又能在 Unity 里保持最易用的 MapServer.Instance.Submit(...) API
/// </summary>
public sealed class MapServer
{
    public interface IMapInstruction
    {
        void Execute(MapServerCore server);
    }

    public interface IMapInstruction<TResult>
    {
        TResult Execute(MapServerCore server);
    }

    private static readonly Lazy<MapServer> Lazy = new Lazy<MapServer>(() => new MapServer());
    public static MapServer Instance => Lazy.Value;

    private MapServer() { }

    /// <summary>透传到 core。</summary>
    public int MaxQueueSize
    {
        get => UnityMapServerHost.Core.MaxQueueSize;
        set => UnityMapServerHost.Core.MaxQueueSize = value;
    }

    public void Submit(IMapInstruction instruction)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));
        UnityMapServerHost.Core.Submit(new Adapter(instruction));
    }

    public Task<TResult> Submit<TResult>(IMapInstruction<TResult> instruction, CancellationToken cancellationToken = default)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));
        return UnityMapServerHost.Core.Submit(new Adapter<TResult>(instruction), cancellationToken);
    }

    /// <summary>
    /// 便捷重载（推荐用于“第二种方式 / Core 不耦合 UnityEngine”）：
    /// 
    /// 允许你直接提交 core 指令（MapServerCore.IInstruction / IInstruction&lt;TResult&gt;）。
    /// 这样业务指令可以完全放在纯 C#（不必实现 IMapInstruction）。
    /// </summary>
    public void Submit(MapServerCore.IInstruction instruction)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));
        UnityMapServerHost.Core.Submit(instruction);
    }

    /// <summary>
    /// 便捷重载：提交 core 查询指令并返回 Task。
    /// </summary>
    public Task<TResult> Submit<TResult>(MapServerCore.IInstruction<TResult> instruction, CancellationToken cancellationToken = default)
    {
        if (instruction == null) throw new ArgumentNullException(nameof(instruction));
        return UnityMapServerHost.Core.Submit(instruction, cancellationToken);
    }

    private readonly struct Adapter : MapServerCore.IInstruction
    {
        private readonly IMapInstruction _inner;

        public Adapter(IMapInstruction inner) => _inner = inner;

        public void Execute(MapServerCore server) => _inner.Execute(server);
    }

    private readonly struct Adapter<TResult> : MapServerCore.IInstruction<TResult>
    {
        private readonly IMapInstruction<TResult> _inner;

        public Adapter(IMapInstruction<TResult> inner) => _inner = inner;

        public TResult Execute(MapServerCore server) => _inner.Execute(server);
    }

    // ------ 示例指令（仍然可以用 Unity API，因为会在 PlayerLoop 主线程 Pump 执行） ------

    public readonly struct GetFrameCount : IMapInstruction<int>
    {
        public int Execute(MapServerCore server) => Time.frameCount;
    }
}
