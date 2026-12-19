using ColorfulLite;
using PhoneBox.Agent;
using Xunit;

public sealed class FangcunP16Tests
{
    private sealed class Device : IDevice
    {
        public byte[] Data { get; } = Settings();
        public List<string> Calls { get; } = [];
        public int FailWrite { get; set; } = -1;
        private int writes;
        public void Preflight() => Calls.Add("preflight");
        public Snapshot Read() { Calls.Add("read"); return new(Data, false); }
        public void WriteSetting(int index, byte value)
        {
            Calls.Add($"write:{index}:{value}");
            if (++writes == FailWrite) throw new InvalidOperationException("原厂接口失败");
            Data[index] = value;
        }
        public void SendMode(byte mode) { Calls.Add($"mode:{mode}"); Data[0x101] = mode; }
        public void WaitCompletion(int mode)
        {
            Calls.Add($"complete:{mode}");
            Data[0x405] = Data[mode == 2 ? 0x448 : mode == 4 ? 0x446 : 0x449];
        }
        public void SetFirmwareFan(byte mode) => Calls.Add($"fan:{mode}");
    }

    private sealed class Tools : IP16Tools
    {
        public byte[] Data { get; } = Settings();
        public byte[]? Telemetry { get; set; }
        public List<string> Applied { get; } = [];
        public List<(string Action, string Value)> Displays { get; } = [];
        public int Reads { get; private set; }
        public int Fresh { get; private set; }
        public Exception? Failure { get; set; }
        public Task<P16Status> ReadAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); Reads++; return Task.FromResult(new P16Status(Data, Telemetry)); }
        public Task<P16Status> ReadFreshAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); Fresh++; return Task.FromResult(new P16Status(Data, Telemetry)); }
        public Task ApplyAsync(string wire, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            Applied.Add(wire);
            return Task.CompletedTask;
        }
        public Task<P16DisplayStatus> ReadDisplaysAsync(CancellationToken ct) => Task.FromResult(new P16DisplayStatus(true, "23"));
        public Task<string> ExecuteDisplayAsync(string action, string value, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            Displays.Add((action, value));
            return Task.FromResult("已验证并保存开机配置。");
        }
    }

    private static byte[] Settings()
    {
        var data = new byte[4096];
        data[0] = data[2] = 0x65; data[1] = data[3] = 0x86;
        data[0x700] = 1; data[0x711] = 0x8c; data[0x710] = 0x10;
        data[0x714] = 0x11; data[0x715] = 2;
        data[0x101] = 3; data[0x409] = 1; data[0x11b] = data[0x11c] = 1;
        return data;
    }

    [Fact]
    public void EveryLegalCombinationUsesTheVerifiedPlannerAndMaximumFollowsCompletion()
    {
        int combinations = 0;
        foreach (Mode mode in new[] { Mode.Performance, Mode.Entertainment, Mode.Quiet })
        foreach (Fan fan in Names.Fans(mode))
        foreach (bool silent in new[] { false, true })
        foreach (bool low in new[] { false, true })
        {
            var selection = new Selection { Mode = mode, Fan = fan, Silent = silent, LowRefresh = low };
            var device = new Device();
            var result = Executor.Apply(device, selection);
            Assert.True(result.Matches(selection));
            Assert.Equal(Wire.Encode(selection), Wire.Encode(Wire.Decode(Wire.Encode(selection))));
            Assert.Single(device.Calls, x => x.StartsWith("mode:"));
            if (fan == Fan.Maximum) Assert.True(device.Calls.IndexOf("fan:1") > device.Calls.IndexOf($"complete:{(int)mode}"));
            Assert.DoesNotContain(device.Calls, x => x.StartsWith("write:288:"));
            Assert.Equal(0, device.Data[0x120]);
            combinations++;
        }
        Assert.Equal(32, combinations);
    }

    [Fact]
    public void InvalidModeAndFanCombinationsDoNotReachAnyDeviceCall()
    {
        var device = new Device();
        Assert.Throws<ArgumentException>(() => Executor.Apply(device, new Selection { Mode = Mode.Quiet, Fan = Fan.Turbo }));
        Assert.Empty(device.Calls);
        foreach (var wire in new[] { "3,6,1,0", "4,9,0,0", "0,0,0,0", "3,0,yes,0" })
            Assert.ThrowsAny<ArgumentException>(() => Wire.Decode(wire));
    }

    [Fact]
    public void CapabilityMismatchStopsBeforeWritesAndPartialFailureNeverRetries()
    {
        var incompatible = new Device();
        incompatible.Data[0x711] = 0;
        Assert.Throws<InvalidOperationException>(() => Executor.Apply(incompatible, new Selection()));
        Assert.DoesNotContain(incompatible.Calls, x => x.StartsWith("write:"));
        var failing = new Device { FailWrite = 2 };
        Assert.Throws<InvalidOperationException>(() => Executor.Apply(failing, new Selection()));
        Assert.Equal(2, failing.Calls.Count(x => x.StartsWith("write:")));
        Assert.DoesNotContain(failing.Calls, x => x.StartsWith("mode:"));
    }

    [Fact]
    public async Task SwitchingModeUsesItsRememberedLegalFanInsteadOfThePreviousModesFan()
    {
        var tools = new Tools();
        tools.Data[0x405] = 9;
        tools.Data[0x448] = 0; tools.Data[0x408] = 1;
        var result = await new P16Backend(tools).ExecuteAsync("mode", "performance", default);
        Assert.True(result.Ok);
        Assert.Equal("2,64,1,1", Assert.Single(tools.Applied));
    }

    [Theory]
    [InlineData(2, "iqst")]
    [InlineData(3, "turbo")]
    [InlineData(4, "iqst")]
    [InlineData(4, "turbo")]
    public async Task BackendRejectsIllegalFanForCurrentMode(int mode, string fan)
    {
        var tools = new Tools(); tools.Data[0x101] = (byte)mode;
        var result = await new P16Backend(tools).ExecuteAsync("fan", fan, default);
        Assert.False(result.Ok);
        Assert.Empty(tools.Applied);
    }

    [Fact]
    public async Task SilentAndLowRefreshRespectTheirNestedModesAndUnknownCurves()
    {
        var tools = new Tools();
        var backend = new P16Backend(tools);
        tools.Data[0x405] = 1;
        Assert.False((await backend.ExecuteAsync("silent", "on", default)).Ok);
        Assert.False((await backend.ExecuteAsync("low-refresh", "on", default)).Ok);
        tools.Data[0x101] = 4; tools.Data[0x405] = 6;
        Assert.False((await backend.ExecuteAsync("low-refresh", "off", default)).Ok);
        Assert.Empty(tools.Applied);
    }

    [Fact]
    public async Task UnknownActionsAndValuesAreRejectedBeforeToolsAreRead()
    {
        var tools = new Tools(); var backend = new P16Backend(tools);
        foreach (var (action, value) in new[] { ("shell", "whoami"), ("mode", "performance;bad"), ("display", "12"), ("lcd", "false"), ("display-refresh", "all") })
            Assert.False((await backend.ExecuteAsync(action, value, default)).Ok);
        Assert.Equal(0, tools.Reads); Assert.Equal(0, tools.Fresh); Assert.Empty(tools.Applied); Assert.Empty(tools.Displays);
    }

    [Fact]
    public async Task SwitchingAlwaysReadsTheCurrentDeviceStateInsteadOfTheCachedOne()
    {
        var tools = new Tools(); var backend = new P16Backend(tools);
        Assert.True((await backend.ExecuteAsync("fan", "maximum", default)).Ok);
        Assert.Equal(1, tools.Fresh);
        Assert.Equal(0, tools.Reads);
        Assert.Equal("3,1,1,1", Assert.Single(tools.Applied));
    }

    [Fact]
    public async Task UnsupportedLcdIsShownDisabledAndNeverReturnsSuccess()
    {
        var tools = new Tools(); var backend = new P16Backend(tools);
        var state = await backend.ReadAsync(default);
        Assert.False(Assert.Single(state.Controls, c => c.Id == "lcd").Writable);
        Assert.False((await backend.ExecuteAsync("lcd", "off", default)).Ok);
        Assert.Empty(tools.Applied); Assert.Empty(tools.Displays);
    }

    [Fact]
    public async Task SameDisplayCombinationStillReachesPersistenceAndFailuresAreVisible()
    {
        var tools = new Tools(); var backend = new P16Backend(tools);
        Assert.True((await backend.ExecuteAsync("display", "23", default)).Ok);
        Assert.Equal(("display", "23"), Assert.Single(tools.Displays));
        tools.Failure = new IOException("Windows 开机显示配置核对失败，已恢复。");
        var result = await backend.ExecuteAsync("display", "all", default);
        Assert.False(result.Ok); Assert.Contains("已恢复", result.Message);
    }

    [Fact]
    public async Task HelperFailureIsNotReportedAsAppliedAndCancellationPropagates()
    {
        var tools = new Tools { Failure = new TimeoutException("操作超时，可能部分生效。") };
        var backend = new P16Backend(tools);
        Assert.False((await backend.ExecuteAsync("fan", "maximum", default)).Ok);
        Assert.Empty(tools.Applied);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ExecuteAsync("fan", "auto", cancelled.Token));
    }

    [Fact]
    public void UnknownVendorCurvesAreNotMisreportedAsAutoAndUnavailableChoicesAreDisabled()
    {
        var data = Settings(); data[0x405] = 6;
        var controls = P16Backend.BuildControls(new(data, false));
        Assert.Equal("unsupported", Assert.Single(controls, c => c.Id == "fan").Value);
        Assert.False(Assert.Single(controls, c => c.Id == "silent").Writable);
        data[0x101] = 2;
        controls = P16Backend.BuildControls(new(data, false));
        var fan = Assert.Single(controls, c => c.Id == "fan");
        Assert.False(Assert.Single(fan.Choices, c => c.Id == "iqst").Enabled);
        Assert.True(Assert.Single(fan.Choices, c => c.Id == "turbo").Enabled);
    }

    [Fact]
    public void TelemetryUsesVerifiedPackageLayoutAndInvalidPacketsRemainUnknown()
    {
        var bytes = new byte[256]; bytes[18] = 62; bytes[21] = 49;
        bytes[2] = 12; bytes[3] = 34; bytes[4] = 10; bytes[5] = 4;
        var result = P16Backend.ParseReadings(bytes);
        Assert.Equal(62, result.CpuTemp);
        Assert.Equal(3106, result.CpuFanRpm); Assert.Equal(2564, result.GpuFanRpm);
        // 原厂包里的第二个温度字节含义未经核实，GPU 温度留给通用遥测。
        Assert.Null(result.GpuTemp);
        bytes[18] = 0;
        Assert.Null(P16Backend.ParseReadings(bytes).CpuFanRpm);
        Assert.Null(P16Backend.ParseReadings(new byte[2]).CpuTemp);
    }

    [Fact]
    public void ProcessArgumentsUseFixedArgumentListsAndNeverShellStrings()
    {
        const string root = "C:/Program Files/PhoneBox/Fangcun/P16";
        var helper = P16Tools.HelperStart(root, "--apply", "2,64,1,1");
        Assert.Equal(new[] { "--apply", "2,64,1,1" }, helper.ArgumentList);
        Assert.Empty(helper.Arguments);
        var display = P16Tools.DisplayStart(root, "apply", "123");
        Assert.Contains("-File", display.ArgumentList);
        Assert.DoesNotContain("-Command", display.ArgumentList);
        Assert.DoesNotContain("-ExecutionPolicy", display.ArgumentList);
        Assert.Equal("123", display.ArgumentList.Last());
        var watchdog = P16Tools.WatchdogStart(root, new string('a', 32));
        Assert.EndsWith("Watchdog.ps1", watchdog.ArgumentList[4]);
        Assert.Equal(new string('a', 32), watchdog.ArgumentList.Last());
    }
}
