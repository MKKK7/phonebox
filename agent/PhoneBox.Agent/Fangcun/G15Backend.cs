using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Dell G15 的本机 Linux 接口；传感器、电源模式与桌面会话分别报告能力。</summary>
internal sealed class G15Backend : IFangcunBackend
{
    internal delegate Task<ToolProcess.Result> Runner(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct, string? stdin);
    private static readonly string[] Profiles = ["power-saver", "balanced", "performance"];
    private static readonly string[] ProfileLabels = ["省电", "平衡", "性能"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string hwmonRoot;
    private readonly string helper;
    private readonly Runner run;
    private readonly Func<string, bool> writable;
    private readonly Action<string, string> write;
    private readonly bool supported;

    public G15Backend() : this("/sys/class/hwmon", Path.Combine(AppContext.BaseDirectory, "helpers", "g15", "g15_display.py"),
        ToolProcess.RunAsync, CanWrite, File.WriteAllText, OperatingSystem.IsLinux()) { }

    internal G15Backend(string hwmonRoot, string helper, Runner run, Func<string, bool> writable,
        Action<string, string>? write = null, bool supported = true)
    {
        this.hwmonRoot = hwmonRoot;
        this.helper = helper;
        this.run = run;
        this.writable = writable;
        this.write = write ?? File.WriteAllText;
        this.supported = supported;
    }

    public async Task<FangcunSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!supported) return new("g15", "Dell G15", false, "G15 原厂接口仅适用于 Linux。", [], new());
        var hwmon = FindHwmon();
        // 每个字段独立读取，不能让温度缺失移动风扇索引，或让一条坏数据遮住其他传感器。
        var cpuTemp = ReadNumber(hwmon, "temp1_input", -100000, 200000) / 1000;
        var gpuTemp = ReadNumber(hwmon, "temp2_input", -100000, 200000) / 1000;
        var cpuFan = ReadNumber(hwmon, "fan1_input", 0, 100000);
        var gpuFan = ReadNumber(hwmon, "fan2_input", 0, 100000);
        var first = ReadNumber(hwmon, "fan1_boost", 0, 100);
        var second = ReadNumber(hwmon, "fan2_boost", 0, 100);
        var fanReason = hwmon is null ? "未找到 alienware_wmi 风扇接口。" : first is null || second is null
            ? "无法读取两路风扇增压值，已禁用写入。" : !CanWriteFans(hwmon)
            ? "两路风扇接口需要当前用户的写权限，请在电脑端配置。" : null;
        var fanValue = first is not null && second is not null && first == second ? first.Value.ToString(CultureInfo.InvariantCulture) : null;
        var fan = new FangcunControl("fan", "双风扇增压", fanValue,
            Enumerable.Range(0, 11).Select(i => new FangcunChoice((i * 10).ToString(CultureInfo.InvariantCulture), $"{i * 10}%", fanReason is null, fanReason)).ToArray(),
            fanReason is null, fanReason ?? (first != second ? "两路增压值不同；选择数值会同时设置两路风扇。" : null));
        var modeTask = ReadMode(ct);
        var displayTask = ReadDisplay(ct);
        await Task.WhenAll(modeTask, displayTask);
        var mode = await modeTask;
        var displays = await displayTask;
        var available = hwmon is not null || mode.Value is not null || displays.Any(c => c.Value is not null);
        return new("g15", "Dell G15", available, available ? null : "未检测到 G15 原厂接口、电源模式或 GNOME 显示会话。",
            new[] { mode, fan }.Concat(displays).ToArray(), new(cpuTemp, gpuTemp, cpuFan, gpuFan), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<FangcunActionResult> ExecuteAsync(string action, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!supported) return new(false, "G15 原厂接口仅适用于 Linux。");
        if (action == "fan")
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var boost) || boost is < 0 or > 100)
                return new(false, "风扇增压必须是 0–100 的整数；此接口不提供自动模式。");
            return SetFan(boost);
        }
        if (action == "mode")
            return Profiles.Contains(value, StringComparer.Ordinal) ? await SetMode(value, ct) : new(false, "不支持此电源模式。");
        if ((action == "display" && value is "internal" or "clone" or "extend" or "external" or "restore") ||
            (action == "lcd" && value is "on" or "off"))
        {
            try
            {
                var reply = await CallHelper(action, value, ct);
                return new(reply.Ok, reply.Message ?? "屏幕操作未返回明确结果，请刷新状态。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsExpected(ex))
            {
                return new(false, "屏幕操作未完成。请刷新状态并使用“恢复上次布局”；恢复记录保存在电脑端。");
            }
        }
        return new(false, "不支持此 G15 操作或参数。");
    }

    private string? FindHwmon()
    {
        try
        {
            return Directory.EnumerateDirectories(hwmonRoot, "hwmon*")
                .FirstOrDefault(p => ReadText(Path.Combine(p, "name")) == "alienware_wmi");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static double? ReadNumber(string? dir, string file, double min, double max)
    {
        if (dir is null) return null;
        return double.TryParse(ReadText(Path.Combine(dir, file)), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.IsFinite(n) && n >= min && n <= max ? n : null;
    }

    // access() 包含当前用户及 ACL 权限；仅读权限位会误报组权限和 ACL 授权。
    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    private static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    private static bool CanWrite(string path) => OperatingSystem.IsLinux() && Access(path, 2) == 0;
    private bool CanWriteFans(string dir) => writable(Path.Combine(dir, "fan1_boost")) && writable(Path.Combine(dir, "fan2_boost"));

    private FangcunActionResult SetFan(int value)
    {
        var dir = FindHwmon();
        if (dir is null) return new(false, "未找到 alienware_wmi 风扇接口。");
        var old = new[] { ReadNumber(dir, "fan1_boost", 0, 100), ReadNumber(dir, "fan2_boost", 0, 100) };
        if (old.Any(v => v is null) || !CanWriteFans(dir)) return new(false, "两路风扇必须都可读写；请在电脑端检查驱动和权限。");
        var paths = new[] { Path.Combine(dir, "fan1_boost"), Path.Combine(dir, "fan2_boost") };
        // sysfs 没有跨文件事务。任何写入或回读失败均恢复两路，包括报告异常的那一路。
        try
        {
            for (var i = 0; i < paths.Length; i++) write(paths[i], value.ToString(CultureInfo.InvariantCulture));
            if (Enumerable.Range(1, 2).Any(i => ReadNumber(dir, $"fan{i}_boost", 0, 100) != value)) throw new IOException();
            return new(true, $"两路风扇增压已设置为 {value}%，并已回读确认。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var restored = true;
            for (var i = 0; i < paths.Length; i++)
            {
                try { write(paths[i], old[i]!.Value.ToString(CultureInfo.InvariantCulture)); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException) { restored = false; }
            }
            restored &= Enumerable.Range(1, 2).All(i => ReadNumber(dir, $"fan{i}_boost", 0, 100) == old[i - 1]);
            return new(false, restored ? "风扇设置未完成，已恢复两路原值。" : "风扇设置未完成，部分原值恢复失败；请在电脑端检查两路增压值。");
        }
    }

    private async Task<FangcunControl> ReadMode(CancellationToken ct)
    {
        try
        {
            var current = await Power(["get"], ct);
            var list = await Power(["list"], ct);
            var known = current.ExitCode == 0 && Profiles.Contains(current.Output.Trim(), StringComparer.Ordinal);
            var offered = list.ExitCode == 0 ? ParseProfiles(list.Output) : [];
            var reason = !known ? "无法读取 power-profiles-daemon 电源模式。" : offered.Length == 0 ? "无法获取系统可用电源模式。" : null;
            return new("mode", "电源模式", known ? current.Output.Trim() : null,
                Profiles.Select((id, i) => new FangcunChoice(id, ProfileLabels[i], known && offered.Contains(id),
                    known && offered.Contains(id) ? null : reason ?? "当前系统未提供此模式。")).ToArray(), reason is null, reason);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (IsExpected(ex))
        {
            const string reason = "powerprofilesctl 不可用，请在电脑端检查 power-profiles-daemon。";
            return new("mode", "电源模式", null, Profiles.Select((id, i) => new FangcunChoice(id, ProfileLabels[i], false, reason)).ToArray(), false, reason);
        }
    }

    internal static string[] ParseProfiles(string output) => Profiles.Where(p => Regex.IsMatch(output,
        @"(?m)^\s*\*?\s*" + Regex.Escape(p) + @":\s*$", RegexOptions.CultureInvariant)).ToArray();

    private async Task<FangcunActionResult> SetMode(string value, CancellationToken ct)
    {
        var mode = await ReadMode(ct);
        if (!mode.Choices.Any(c => c.Id == value && c.Enabled)) return new(false, mode.Reason ?? "当前系统未提供此模式。");
        if (mode.Value == value) return new(true, "当前已是所选电源模式。");
        try
        {
            var result = await Power(["set", value], ct);
            if (result.ExitCode == 0 && await IsMode(value, ct)) return new(true, "电源模式已设置，并已回读确认。");
        }
        catch (OperationCanceledException)
        {
            await RestoreMode(mode.Value!);
            throw;
        }
        catch (Exception ex) when (IsExpected(ex)) { }
        var restored = await RestoreMode(mode.Value!);
        return new(false, restored ? "电源模式设置未完成，已恢复原模式。" : "电源模式设置未完成且恢复失败，请在电脑端检查当前模式。");
    }

    private async Task<bool> RestoreMode(string value)
    {
        try { return (await Power(["set", value], CancellationToken.None)).ExitCode == 0 && await IsMode(value, CancellationToken.None); }
        catch (Exception ex) when (IsExpected(ex)) { return false; }
    }

    private async Task<bool> IsMode(string value, CancellationToken ct)
    {
        var result = await Power(["get"], ct);
        return result.ExitCode == 0 && result.Output.Trim() == value;
    }

    private Task<ToolProcess.Result> Power(string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo("powerprofilesctl") { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return run(start, TimeSpan.FromSeconds(6), ct, null);
    }

    private sealed record HelperReply(bool Ok, string? Message, FangcunControl[]? Controls);

    private async Task<HelperReply> CallHelper(string action, string? value, CancellationToken ct)
    {
        if (!File.Exists(helper)) throw new IOException();
        var start = new ProcessStartInfo("python3") { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(helper);
        var result = await run(start, TimeSpan.FromSeconds(40), ct, JsonSerializer.Serialize(new { action, value }, Json));
        if (result.ExitCode != 0 || result.Output.Length > 131072) throw new IOException();
        return JsonSerializer.Deserialize<HelperReply>(result.Output, Json) ?? throw new JsonException();
    }

    private async Task<FangcunControl[]> ReadDisplay(CancellationToken ct)
    {
        const string unavailable = "GNOME 显示接口不可用，请检查桌面会话、Python Gio 和随包 helper。";
        try
        {
            var reply = await CallHelper("status", null, ct);
            if (reply.Ok && reply.Controls is { Length: 2 } controls && controls[0].Id == "display" && controls[1].Id == "lcd") return controls;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (IsExpected(ex)) { }
        return [new("display", "屏幕组合", null, [], false, unavailable), new("lcd", "内屏", null, [], false, unavailable)];
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or TimeoutException or
        System.ComponentModel.Win32Exception or JsonException or InvalidOperationException;
}
