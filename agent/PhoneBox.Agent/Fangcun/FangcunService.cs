using System.Collections.Concurrent;

namespace PhoneBox.Agent;

/// <summary>单台电脑的硬件状态与串行控制；配对和电脑选择继续由 PhoneBox 管理。</summary>
public sealed class FangcunService : BackgroundService
{
    private readonly IFangcunBackend backend;
    private readonly ConfigStore config;
    private readonly ILogger<FangcunService> log;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<(string Client, string Widget, string Request), (string Action, string Value, FangcunActionResult Result)> completed = new();
    private readonly ConcurrentDictionary<(string Client, string Widget, string Request), (string Action, string Value)> running = new();
    private readonly Queue<(string Client, string Widget, string Request)> order = [];
    private readonly string instanceId = Guid.NewGuid().ToString("N");
    private volatile FangcunSnapshot snapshot = new("unknown", "设备控制", false, "正在读取设备能力。", [], new());
    private long lastRead = long.MinValue / 2;
    // 后台停止时的令牌：已开始的操作据此收尾，不再发起新的硬件动作
    private CancellationToken stopping = CancellationToken.None;
    // 最近一次操作的结果与正在执行的操作：两者跨状态刷新保留，面板据此显示结果与"应用中"
    private string lastResult = "";
    private string busy = "";

    public FangcunService(ConfigStore config, ILogger<FangcunService> log)
        : this(config, log, OperatingSystem.IsWindows() ? new P16Backend() : OperatingSystem.IsLinux() ? new G15Backend() : new UnsupportedBackend()) { }

    internal FangcunService(ConfigStore config, ILogger<FangcunService> log, IFangcunBackend backend)
    { this.config = config; this.log = log; this.backend = backend; }

    public FangcunSnapshot Read()
    {
        Volatile.Write(ref lastRead, Environment.TickCount64);
        // 没有放设备控制组件时，不读取硬件，也不显示上次的结果：上一次的内容可能已经过时
        if (!Wanted()) return new("none", "设备控制", false, "当前布局没有设备控制组件。", [], new(), 0, null, instanceId);
        return snapshot with { InstanceId = instanceId };
    }

    /// <summary>
    /// 只有电脑上确实放了设备控制组件时才读取硬件：否则既不启动原厂辅助程序，也不打扰设备。
    /// </summary>
    private bool Wanted() => PanelWidgets.OnEnabledPages(config.Get(), "device-control").Any();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        stopping = ct;
        while (!ct.IsCancellationRequested)
        {
            if (Wanted() && Environment.TickCount64 - Volatile.Read(ref lastRead) < 15000 && await gate.WaitAsync(0, ct))
            {
                try { await Refresh(ct); }
                finally { gate.Release(); }
            }
            await Task.Delay(2000, ct);
        }
    }

    private async Task Refresh(CancellationToken ct)
    {
        try
        {
            var next = await backend.ReadAsync(ct);
            // 采样时间用后台自己的时钟，面板据此判断状态是否过时；结果与进行中的操作跨刷新保留
            snapshot = next with
            {
                SampledAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LastResult = lastResult == "" ? null : lastResult,
                Busy = busy == "" ? null : busy,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "读取设备硬件状态失败");
            snapshot = snapshot with { Available = false, Problem = "设备状态读取失败，请检查电脑端硬件组件后重试。", Readings = new(), Controls = [] };
        }
    }

    /// <summary>控制绑定本次后台实例、发起手机和组件。客户端断线不会中断已开始的恢复流程。</summary>
    /// <remarks>
    /// 手机的一次请求最多等二十秒，而切屏本身要更久。因此请求只负责确认与开始，
    /// 结果由随后到来的状态更新带出；同一请求标识不会让操作跑第二遍。
    /// </remarks>
    internal async Task<(int Status, FangcunActionResult Body)> Act(string? client, string? widget, string? host,
        string? target, string? requestId, string? action, string? value)
    {
        if (host != Environment.MachineName || target != instanceId)
            return (409, new(false, "电脑连接已变化，请刷新状态后重新操作。"));
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 80 || action is null || action.Length > 40 || value is null || value.Length > 80)
            return (400, new(false, "操作参数不完整或超出范围。"));
        if (!Allowed(client, widget)) return (403, new(false, "请在电脑布局编辑器中启用当前设备组件的控制权限。"));
        var key = (client ?? "", widget ?? "", requestId);
        if (completed.TryGetValue(key, out var previousResult))
            return previousResult.Action == action && previousResult.Value == value ? (200, previousResult.Result)
                : (409, new(false, "请求标识已用于另一项操作，请刷新后重试。"));
        if (running.TryGetValue(key, out var inFlight))
            return inFlight.Action == action && inFlight.Value == value ? (202, new(true, "该操作仍在执行，请等待状态更新。"))
                : (409, new(false, "请求标识已用于另一项操作，请刷新后重试。"));
        if (!await gate.WaitAsync(0)) return (409, new(false, "另一项硬件操作正在执行，请等待状态更新。"));
        var handedOver = false;
        try
        {
            // 取锁后再次核验：编辑器可能刚刚移除组件或关闭控制权限。
            if (!Allowed(client, widget)) return (403, new(false, "当前组件的控制权限已关闭。"));
            if (completed.TryGetValue(key, out var previous))
                return previous.Action == action && previous.Value == value ? (200, previous.Result)
                    : (409, new(false, "请求标识已用于另一项操作，请刷新后重试。"));
            if (running.TryGetValue(key, out var currentRequest))
                return currentRequest.Action == action && currentRequest.Value == value ? (200, new(true, "该操作正在执行，请等待状态更新。"))
                    : (409, new(false, "请求标识已用于另一项操作，请刷新后重试。"));
            // 读一次设备能力：这个选项此刻是否真的可用，要以设备现在的状态为准
            await Refresh(stopping);
            var control = snapshot.Controls.FirstOrDefault(c => c.Id == action);
            if (!snapshot.Available || control?.Writable != true || !control.Choices.Any(c => c.Id == value && c.Enabled))
                return (409, new(false, control?.Reason ?? snapshot.Problem ?? "当前设备不支持此操作或选项。"));
            running[key] = (action, value);
            busy = action;
            snapshot = snapshot with { Busy = action };
            handedOver = true;
            _ = RunAsync(key, action, value);
            return (202, new(true, "已开始执行，结果会在状态更新后显示。"));
        }
        finally { if (!handedOver) gate.Release(); }
    }

    /// <summary>执行一项设备操作：操作期间占用后台的锁，别的操作此时只能等待。</summary>
    private async Task RunAsync((string Client, string Widget, string Request) key, string action, string value)
    {
        try
        {
            FangcunActionResult result;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            // P16 的屏幕切换自身有 60 秒超时和 150 秒看门狗，这里留出余量，避免代理先放弃而后台仍在恢复。
            deadline.CancelAfter(TimeSpan.FromSeconds(180));
            try { result = await backend.ExecuteAsync(action, value, deadline.Token); }
            catch (Exception ex)
            {
                log.LogWarning(ex, "设备操作 {Action} 未完成", action);
                result = new(false, "操作结果尚未确认，请刷新状态；屏幕异常时使用恢复入口，不要重复发送。");
            }
            completed[key] = (action, value, result);
            order.Enqueue(key);
            while (order.Count > 128) completed.TryRemove(order.Dequeue(), out _);
            running.TryRemove(key, out _);
            lastResult = result.Message;
            await Refresh(stopping);
        }
        catch (Exception ex) { log.LogWarning(ex, "设备操作收尾失败"); }
        finally
        {
            busy = "";
            snapshot = snapshot with { Busy = null };
            gate.Release();
        }
    }

    private bool Allowed(string? client, string? widget) =>
        PanelWidgets.Find(config.Get(), client, widget, "device-control")?.Bool("control") == true;

    private sealed class UnsupportedBackend : IFangcunBackend
    {
        public Task<FangcunSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(new FangcunSnapshot("unsupported", "设备控制", false, "当前系统没有对应的原厂控制适配器。", [], new()));
        public Task<FangcunActionResult> ExecuteAsync(string action, string value, CancellationToken ct) => Task.FromResult(new FangcunActionResult(false, "当前系统不支持此操作。"));
    }
}
