using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using ColorfulLite;

namespace PhoneBox.Agent;

/// <summary>通过随包的固定命令辅助程序访问 P16 原厂接口；不连接旧方寸服务。</summary>
internal sealed class P16Backend : IFangcunBackend
{
    private readonly IP16Tools tools;
    private string? lastResult;

    public P16Backend() : this(new P16Tools()) { }
    internal P16Backend(IP16Tools tools) => this.tools = tools;

    public async Task<FangcunSnapshot> ReadAsync(CancellationToken ct)
    {
        try
        {
            var status = await tools.ReadAsync(ct);
            var settings = new Snapshot(status.Settings, false);
            settings.ValidateDevice();
            var controls = BuildControls(settings).ToList();
            P16DisplayStatus display;
            try { display = await tools.ReadDisplaysAsync(ct); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            { display = new(false, null, ex.Message); }
            controls.Add(DisplayControl(display));
            controls.Add(new("display-refresh", "刷新屏幕状态", null, [new("refresh", "刷新")], display.Available, display.Problem));
            controls.Add(new("display-restore", "恢复上次屏幕组合", null, [new("restore", "恢复")], display.Available, display.Problem));
            controls.Add(new("lcd", "内屏 LCD 电源", null, [new("on", "恢复"), new("off", "关闭")], false,
                "LCD 高权限 worker 尚未迁移；请通过原厂程序操作。"));
            return new("P16", "七彩虹 P16 Pro IXA1", true, status.Warning, controls,
                ParseReadings(status.Telemetry), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), lastResult);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            return new("P16", "七彩虹 P16 Pro IXA1", false, ex.Message, [], new(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), lastResult);
        }
    }

    public async Task<FangcunActionResult> ExecuteAsync(string action, string value, CancellationToken ct)
    {
        try
        {
            ValidateAction(action, value);
            if (action == "lcd") return Result(false, "LCD 高权限 worker 尚未迁移；请通过原厂程序操作。");
            if (action is "display" or "display-refresh" or "display-restore")
            {
                var message = await tools.ExecuteDisplayAsync(action, value, ct);
                return Result(true, message);
            }
            var status = await tools.ReadFreshAsync(ct);
            var snapshot = new Snapshot(status.Settings, false);
            snapshot.ValidateDevice();
            var selection = Select(snapshot, action, value);
            snapshot.ValidateSelection(selection);
            await tools.ApplyAsync(Wire.Encode(selection), ct);
            return Result(true, "已应用并回读确认：" + selection.Summary);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        { return Result(false, ex.Message); }
    }

    private FangcunActionResult Result(bool ok, string message) { lastResult = message; return new(ok, message); }

    internal static void ValidateAction(string action, string value)
    {
        bool valid = action switch
        {
            "mode" => value is "performance" or "entertainment" or "quiet",
            "fan" => value is "auto" or "maximum" or "iqst" or "turbo",
            "silent" or "low-refresh" or "lcd" => value is "on" or "off",
            "display" => value is "23" or "3" or "all",
            "display-refresh" => value == "refresh",
            "display-restore" => value == "restore",
            _ => false
        };
        if (!valid) throw new ArgumentException("不支持的 P16 操作或取值。");
    }

    internal static Selection Select(Snapshot snapshot, string action, string value)
    {
        var current = snapshot.Current();
        var selected = current.Copy();
        switch (action)
        {
            case "mode":
                selected = snapshot.SelectionFor(value switch { "performance" => Mode.Performance, "quiet" => Mode.Quiet, _ => Mode.Entertainment });
                break;
            case "fan":
                selected.Fan = value switch { "maximum" => Fan.Maximum, "iqst" => Fan.Iqst, "turbo" => Fan.Turbo, _ => Fan.Auto };
                break;
            case "silent":
                if (current.Mode != Mode.Entertainment || current.Fan != Fan.Auto || snapshot.At(0x405) != 0)
                    throw new InvalidOperationException("寂静仅适用于娱乐模式的自动风扇。");
                if ((snapshot.At(0x714) & 1) == 0) throw new InvalidOperationException("设备未报告寂静风扇能力。");
                selected.Silent = value == "on";
                break;
            case "low-refresh":
                if (current.Mode != Mode.Quiet) throw new InvalidOperationException("低刷新率仅适用于安静模式。");
                if (snapshot.At(0x11b) != 1) throw new InvalidOperationException("设备未报告低刷新率能力。");
                if (snapshot.At(0x405) is not (0 or 1)) throw new InvalidOperationException("当前为原厂自定义或未知风扇策略，请先明确选择风扇策略。");
                selected.LowRefresh = value == "on";
                break;
            default: throw new ArgumentException("不支持的原厂组合操作。");
        }
        selected.Validate();
        return selected;
    }

    internal static IReadOnlyList<FangcunControl> BuildControls(Snapshot s)
    {
        var current = s.Current();
        bool supportedFan = s.At(0x405) is 0 or 1 || (s.At(0x405) == 9 && current.Mode == Mode.Entertainment);
        var choices = new[] { Fan.Auto, Fan.Maximum, Fan.Iqst, Fan.Turbo }.Select(f =>
        {
            bool valid = Names.Fans(current.Mode).Contains(f) &&
                (f != Fan.Turbo || (s.At(0x710) & 0x10) != 0) && (f != Fan.Iqst || (s.At(0x715) & 2) != 0);
            return new FangcunChoice(FanId(f), Names.Fan(f), valid, valid ? null : "当前模式或设备能力不支持此风扇策略。");
        }).ToArray();
        bool silent = current.Mode == Mode.Entertainment && current.Fan == Fan.Auto && s.At(0x405) == 0 && (s.At(0x714) & 1) != 0;
        bool lowRefresh = current.Mode == Mode.Quiet && s.At(0x11b) == 1 && supportedFan;
        return [
            new("mode", "运行模式", ModeId(current.Mode), [new("performance", "性能"), new("entertainment", "娱乐"), new("quiet", "安静")]),
            new("fan", "风扇策略", supportedFan ? FanId(current.Fan) : "unsupported", choices, true,
                supportedFan ? null : "当前为原厂自定义或未知策略；选择后将替换为所选策略。"),
            new("silent", "寂静风扇", silent && current.Silent ? "on" : "off", Toggle(silent), silent,
                silent ? null : "仅支持娱乐模式的自动风扇，且需要设备报告寂静能力。"),
            new("low-refresh", "低刷新率", lowRefresh && current.LowRefresh ? "on" : "off", Toggle(lowRefresh), lowRefresh,
                lowRefresh ? null : "仅支持安静模式，且需要设备报告低刷新率能力。")
        ];
    }

    private static FangcunChoice[] Toggle(bool enabled) => [new("on", "开启", enabled), new("off", "关闭", enabled)];
    private static string ModeId(Mode mode) => mode switch { Mode.Performance => "performance", Mode.Quiet => "quiet", _ => "entertainment" };
    private static string FanId(Fan fan) => fan switch { Fan.Maximum => "maximum", Fan.Iqst => "iqst", Fan.Turbo => "turbo", _ => "auto" };
    private static FangcunControl DisplayControl(P16DisplayStatus s) => new("display", "屏幕组合", DisplayGroupId(s.Active),
        [new("23", "屏幕 2＋3", s.Available), new("3", "仅屏幕 3", s.Available), new("all", "全部屏幕", s.Available)], s.Available, s.Problem);

    /// <summary>当前点亮组合不在预设里时如实标出，不套用最接近的组合。</summary>
    private static string DisplayGroupId(string? active) => active switch
    {
        "123" => "all",
        "23" => "23",
        "3" => "3",
        _ => "unknown"
    };

    internal static FangcunReadings ParseReadings(byte[]? data)
    {
        // 原厂包只确认了 CPU 温度与两个风扇转速；21 字节的原厂温度含义未经核实，
        // GPU 温度留给 PhoneBox 的通用遥测，避免用不确定的读数覆盖更准的来源。
        if (data is null || data.Length != 256 || data[18] is 0 or >= 130) return new();
        return new(CpuTemp: data[18], CpuFanRpm: data[2] * 256 + data[3], GpuFanRpm: data[4] * 256 + data[5]);
    }
}

internal sealed record P16Status(byte[] Settings, byte[]? Telemetry = null, string? Warning = null);
internal sealed record P16DisplayStatus(bool Available, string? Active, string? Problem = null);

internal interface IP16Tools
{
    Task<P16Status> ReadAsync(CancellationToken ct);
    /// <summary>忽略缓存的读取：切换组合前必须知道设备当前状态。</summary>
    Task<P16Status> ReadFreshAsync(CancellationToken ct);
    Task ApplyAsync(string wire, CancellationToken ct);
    Task<P16DisplayStatus> ReadDisplaysAsync(CancellationToken ct);
    Task<string> ExecuteDisplayAsync(string action, string value, CancellationToken ct);
}

internal sealed class P16Tools : IP16Tools
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Fangcun", "P16");
    // 后台每两秒刷新一次状态；每次都启动辅助进程并加载原厂 DLL 没有必要。
    // 缓存只用于只读展示，切换操作前一定重新读取。
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim gate = new(1, 1);
    private P16Status? cachedStatus;
    private DateTimeOffset cachedAt = DateTimeOffset.MinValue;
    private P16DisplayStatus? cachedDisplays;
    private DateTimeOffset displaysAt = DateTimeOffset.MinValue;

    internal static ProcessStartInfo HelperStart(string root, string command, string? value = null)
    {
        var start = new ProcessStartInfo(Path.Combine(root, "PhoneBox.P16.exe"));
        start.ArgumentList.Add(command);
        if (value is not null) start.ArgumentList.Add(value);
        return start;
    }

    internal static ProcessStartInfo DisplayStart(string root, string action, string? group = null)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(exe);
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(root, "screens", "ScreenCommand.ps1"), "-Action", action }) start.ArgumentList.Add(arg);
        if (group is not null) { start.ArgumentList.Add("-Group"); start.ArgumentList.Add(group); }
        return start;
    }

    internal static ProcessStartInfo WatchdogStart(string root, string transactionId)
    {
        var start = DisplayStart(root, "status");
        start.ArgumentList.Clear();
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(root, "screens", "Watchdog.ps1"), "-TransactionId", transactionId }) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task ObserveWatchdogAsync(string transactionId)
    {
        try
        {
            // 恢复进程是切换进程的同级进程；取消请求只终止切换进程。
            // 超时比切换进程长：切换进程被杀后由它恢复原布局。
            var result = await ToolProcess.RunAsync(WatchdogStart(Root, transactionId), TimeSpan.FromSeconds(150), CancellationToken.None);
            if (result.ExitCode != 0) Trace.TraceWarning("P16 屏幕恢复进程已报告失败；请刷新实际状态。事务 {0}", transactionId);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        { Trace.TraceError("P16 屏幕恢复进程异常：{0}", ex); }
    }

    private static async Task<JsonElement> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("P16 原厂控制仅支持 Windows。");
        if (!File.Exists(start.FileName)) throw new IOException("缺少 P16 随包辅助程序；请重新安装包含 P16 控制模块的 PhoneBox。");
        try
        {
            var result = await ToolProcess.RunAsync(start, timeout, ct);
            JsonElement json;
            try { using var doc = JsonDocument.Parse(result.Output.Trim()); json = doc.RootElement.Clone(); }
            catch (JsonException) { throw new IOException("P16 辅助程序返回无效结果；请检查原厂驱动与安装文件。"); }
            if (result.ExitCode != 0 || (json.TryGetProperty("ok", out var ok) && !ok.GetBoolean()))
                throw new InvalidOperationException(Text(json, "error") ?? "P16 操作失败；可能已部分生效，请刷新实际状态。");
            return json;
        }
        catch (Win32Exception ex)
        {
            Trace.TraceError("P16 辅助进程启动失败：{0}", ex);
            throw new IOException("P16 辅助进程无法启动；请检查安装文件及系统执行权限。");
        }
        catch (TimeoutException) { throw new TimeoutException("P16 操作超时；可能已部分生效，请刷新状态。屏幕操作由恢复看门狗处理，不要自动重试。"); }
    }

    private static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async Task<P16Status> ReadAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await ReadCoreAsync(ct, false); }
        finally { gate.Release(); }
    }

    /// <summary>切换前必须读到当前状态，缓存可能已经过时。</summary>
    public async Task<P16Status> ReadFreshAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await ReadCoreAsync(ct, true); }
        finally { gate.Release(); }
    }

    private async Task<P16Status> ReadCoreAsync(CancellationToken ct, bool fresh)
    {
        if (!fresh && cachedStatus is not null && DateTimeOffset.UtcNow - cachedAt < CacheFor) return cachedStatus;
        var json = await RunAsync(HelperStart(Root, "--read"), TimeSpan.FromSeconds(8), ct);
        P16Status status;
        try { status = new(Convert.FromBase64String(Text(json, "settings") ?? ""), Text(json, "telemetry") is { } t ? Convert.FromBase64String(t) : null, Text(json, "warning")); }
        catch (FormatException) { throw new IOException("P16 辅助程序返回无效原厂状态。"); }
        cachedStatus = status; cachedAt = DateTimeOffset.UtcNow;
        return status;
    }

    public async Task ApplyAsync(string wire, CancellationToken ct)
    {
        var json = await RunAsync(HelperStart(Root, "--apply", wire), TimeSpan.FromSeconds(20), ct);
        try
        {
            var snapshot = new Snapshot(Convert.FromBase64String(Text(json, "settings") ?? ""), true);
            snapshot.ValidateDevice();
            if (!snapshot.Matches(Wire.Decode(wire))) throw new InvalidOperationException("原厂回读与目标组合不一致；请刷新状态。");
            // 切换后的状态立即可用，不等缓存到期。
            cachedStatus = new(snapshot.Bytes, cachedStatus?.Telemetry, cachedStatus?.Warning);
            cachedAt = DateTimeOffset.UtcNow;
        }
        catch (FormatException) { throw new IOException("P16 操作没有返回有效回读状态；请刷新实际状态。"); }
    }

    public async Task<P16DisplayStatus> ReadDisplaysAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (cachedDisplays is not null && DateTimeOffset.UtcNow - displaysAt < CacheFor) return cachedDisplays;
            var json = await RunAsync(DisplayStart(Root, "status"), TimeSpan.FromSeconds(10), ct);
            var status = new P16DisplayStatus(json.TryGetProperty("available", out var a) && a.GetBoolean(), Text(json, "active"), Text(json, "warning"));
            cachedDisplays = status; displaysAt = DateTimeOffset.UtcNow;
            return status;
        }
        finally { gate.Release(); }
    }

    public async Task<string> ExecuteDisplayAsync(string action, string value, CancellationToken ct)
    {
        string operation = action switch { "display" => "apply", "display-refresh" => "status", "display-restore" => "restore", _ => throw new ArgumentException("不支持的屏幕操作。") };
        ct.ThrowIfCancellationRequested();
        var start = DisplayStart(Root, operation, action == "display" ? value == "all" ? "123" : value : null);
        if (operation != "status")
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("P16 屏幕控制仅支持 Windows。");
            if (!File.Exists(Path.Combine(Root, "screens", "Watchdog.ps1")) || !File.Exists(Path.Combine(Root, "screens", "ScreenCommand.ps1")))
                throw new IOException("缺少 P16 屏幕辅助程序；请重新安装控制模块。");
            var transactionId = Guid.NewGuid().ToString("N");
            _ = ObserveWatchdogAsync(transactionId);
            start.ArgumentList.Add("-TransactionId");
            start.ArgumentList.Add(transactionId);
        }
        var json = await RunAsync(start, TimeSpan.FromSeconds(60), ct);
        // 屏幕已变或已被重新采集，缓存里的组合不再可信。
        cachedDisplays = null; displaysAt = DateTimeOffset.MinValue;
        if (operation == "status") return "已刷新屏幕状态。";
        if (!json.TryGetProperty("persisted", out var p) || !p.GetBoolean()) throw new InvalidOperationException("屏幕配置未完成验证保存；请核对屏幕实际状态并使用恢复入口。");
        return operation == "restore" ? "已恢复上次屏幕组合并保存开机配置。" : "已切换、验证屏幕组合并保存开机配置。";
    }
}
