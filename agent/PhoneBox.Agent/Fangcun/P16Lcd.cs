using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ColorfulLite.Lcd;

namespace PhoneBox.Agent;

/// <summary>内屏工作进程的一次回应；字段与工作进程的 JSON 一一对应。</summary>
internal sealed record LcdReply(bool Ok, bool Available, bool ForceEnabled, bool Owned, bool AutomaticHold, string? Error, int LastReturn);

/// <summary>代理与内屏工作进程之间的接口；实现只发送固定命令，不直接碰硬件。</summary>
internal interface IP16Lcd
{
    Task<LcdReply> SendAsync(string command, CancellationToken ct);
}

/// <summary>通过随包辅助程序与高权限工作进程通信。</summary>
internal sealed class P16LcdTools : IP16Lcd
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Fangcun", "P16");

    /// <summary>发送一条固定命令；命令只有状态、租约、释放、强制关闭与恢复几种。</summary>
    public async Task<LcdReply> SendAsync(string command, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(Root, "PhoneBox.P16.Lcd.exe"));
        start.ArgumentList.Add("--client");
        start.ArgumentList.Add(command);
        ToolProcess.Result result;
        try
        {
            result = await ToolProcess.RunAsync(start, TimeSpan.FromSeconds(10), ct);
        }
        catch (FileNotFoundException) { throw new IOException("缺少 P16 内屏辅助程序；请重新安装包含内屏电源组件的 PhoneBox。"); }
        catch (DirectoryNotFoundException) { throw new IOException("缺少 P16 内屏辅助程序；请重新安装包含内屏电源组件的 PhoneBox。"); }
        string output = result.Output.Trim();
        if (output.Length == 0) throw new IOException("内屏工作进程没有返回结果；请刷新状态。");
        try
        {
            using JsonDocument document = JsonDocument.Parse(output);
            JsonElement root = document.RootElement;
            bool ok = root.TryGetProperty("ok", out var okValue) && okValue.GetBoolean();
            return new LcdReply(ok,
                Flag(root, "available"),
                Flag(root, "forceEnabled"),
                Flag(root, "owned"),
                Flag(root, "automaticHold"),
                Text(root, "error"),
                root.TryGetProperty("lastReturn", out var last) && last.ValueKind == JsonValueKind.Number ? last.GetInt32() : -1);
        }
        catch (JsonException) { throw new IOException("内屏工作进程返回无效结果；请刷新状态。"); }
    }

    private static bool Flag(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>本机会话状态查询；只用于判断是否锁屏，不做其他系统改动。</summary>
internal static class P16SessionState
{
    private const int WTSSessionInfoEx = 25;

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsInfoEx
    {
        public uint Level;
        public uint SessionId;
        public IntPtr UserName;
        public IntPtr DomainName;
        public IntPtr ConnectState;
        public uint SessionFlags;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    /// <summary>当前会话是否已锁定；状态未知时返回 null，调用方不得按未锁定处理。</summary>
    public static bool? Locked()
    {
        uint session = (uint)Process.GetCurrentProcess().SessionId;
        IntPtr buffer;
        int bytes;
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, WTSSessionInfoEx, out buffer, out bytes)) return null;
        try
        {
            if (bytes < Marshal.SizeOf(typeof(WtsInfoEx))) return null;
            WtsInfoEx info = (WtsInfoEx)Marshal.PtrToStructure(buffer, typeof(WtsInfoEx));
            if (info.Level != 1) return null;
            if (info.SessionFlags == 0) return true;
            if (info.SessionFlags == 1) return false;
            return null;
        }
        finally { WTSFreeMemory(buffer); }
    }
}

/// <summary>
/// 锁屏自动关闭内屏的执行方：锁屏后延迟关闭并持续续租，解锁后释放。
/// 强制关闭优先于自动策略，两者的恢复动作互不覆盖。
/// </summary>
internal sealed class P16LcdMonitor : IDisposable
{
    private readonly IP16Lcd lcd;
    private readonly Func<bool> enabled;
    private readonly LcdAutoPolicy policy = new();
    private readonly CancellationTokenSource stopping = new();
    private Task? loop;

    public P16LcdMonitor(IP16Lcd lcd, Func<bool> enabled)
    {
        this.lcd = lcd;
        this.enabled = enabled;
    }

    /// <summary>最近一次失败原因；面板上据此说明内屏是否真的被关闭。</summary>
    public string? Error { get; private set; }

    /// <summary>自动策略当前是否要求保持内屏关闭。</summary>
    public bool Holding { get { return policy.Owned; } }

    /// <summary>启动后台循环；重复调用无副作用。</summary>
    public void Start()
    {
        if (loop != null) return;
        loop = Task.Run(() => Run(stopping.Token));
    }

    private async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Tick(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Error = ex.Message; Trace.TraceWarning("P16 内屏自动策略异常：{0}", ex.Message); }
            try { await Task.Delay((int)LcdAutoOptions.PollMilliseconds, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>一次策略推进：查询锁屏状态，按需取得或释放自动保持。</summary>
    private async Task Tick(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        policy.Setting(enabled(), now);
        bool? locked = P16SessionState.Locked();
        if (locked.HasValue) policy.Session(locked.Value, now);

        if (policy.ShouldRestore(now))
        {
            LcdReply release = await lcd.SendAsync("release", ct);
            policy.RestoreResult(release.Ok, now);
            Error = release.Ok ? null : release.Error;
            return;
        }
        if (policy.ShouldOff(now))
        {
            LcdReply lease = await lcd.SendAsync("lease", ct);
            if (lease.Ok)
            {
                policy.BeforeOff();
                Error = null;
            }
            else
            {
                Error = lease.Error;
                policy.OffFailed(now);
            }
            return;
        }
        if (policy.Owned && policy.Enabled && policy.Known && policy.Locked && !policy.Suspended)
        {
            // 租约只有十秒，锁屏期间每两秒续一次；代理异常退出时租约到期，内屏自动恢复。
            LcdReply lease = await lcd.SendAsync("lease", ct);
            Error = lease.Ok ? null : lease.Error;
        }
    }

    /// <summary>解除自动保持；用于代理退出或策略停用。</summary>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        try
        {
            LcdReply reply = await lcd.SendAsync("release", ct);
            policy.RestoreResult(reply.Ok, Environment.TickCount64);
        }
        catch (Exception ex) { Trace.TraceWarning("P16 内屏自动释放失败：{0}", ex.Message); }
    }

    public void Dispose()
    {
        stopping.Cancel();
        stopping.Dispose();
    }
}
