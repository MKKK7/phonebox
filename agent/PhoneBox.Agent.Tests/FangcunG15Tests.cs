using System.Diagnostics;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class FangcunG15Tests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("phonebox-g15-").FullName;
    private string Hwmon => Path.Combine(root, "hwmon0");
    private string Helper => Path.Combine(root, "display.py");

    public FangcunG15Tests()
    {
        Directory.CreateDirectory(Hwmon);
        File.WriteAllText(Path.Combine(Hwmon, "name"), "alienware_wmi\n");
        File.WriteAllText(Helper, "fixture");
    }

    private void Field(string name, string value) => File.WriteAllText(Path.Combine(Hwmon, name), value);
    private G15Backend Backend(G15Backend.Runner? runner = null, Func<string, bool>? writable = null, Action<string, string>? write = null) =>
        new(root, Helper, runner ?? Missing, writable ?? (_ => true), write);
    private static Task<ToolProcess.Result> Missing(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct, string? stdin) =>
        throw new IOException("private diagnostic must not reach phone");

    [Fact]
    public async Task SamplesFieldsIndependentlyWithoutDesktopOrPowerDaemon()
    {
        Field("temp1_input", "bad");
        Field("temp2_input", "62000");
        Field("fan1_input", "2400");
        Field("fan2_input", "3500");
        Field("fan1_boost", "30");
        Field("fan2_boost", "40");
        var state = await Backend().ReadAsync(default);
        Assert.True(state.Available);
        Assert.Null(state.Readings.CpuTemp);
        Assert.Equal(62, state.Readings.GpuTemp);
        Assert.Equal(2400, state.Readings.CpuFanRpm);
        Assert.Equal(3500, state.Readings.GpuFanRpm);
        var fan = Assert.Single(state.Controls, c => c.Id == "fan");
        Assert.True(fan.Writable);
        Assert.Null(fan.Value);
        Assert.Equal(11, fan.Choices.Count);
        Assert.DoesNotContain(fan.Choices, c => c.Id == "auto");
        Assert.All(state.Controls.Where(c => c.Id != "fan"), c => Assert.False(c.Writable));
        Assert.DoesNotContain("private diagnostic", JsonSerializer.Serialize(state));
    }

    [Fact]
    public async Task MissingSecondBoostDisablesWritingButKeepsOtherFields()
    {
        Field("fan1_boost", "30");
        Field("fan1_input", "2100");
        var backend = Backend();
        var state = await backend.ReadAsync(default);
        Assert.Equal(2100, state.Readings.CpuFanRpm);
        Assert.False(Assert.Single(state.Controls, c => c.Id == "fan").Writable);
        Assert.False((await backend.ExecuteAsync("fan", "50", default)).Ok);
        Assert.Equal("30", File.ReadAllText(Path.Combine(Hwmon, "fan1_boost")));
    }

    [Fact]
    public async Task BothFansNeedPermissionBeforeAnyWrite()
    {
        Field("fan1_boost", "30");
        Field("fan2_boost", "40");
        var writes = 0;
        var backend = Backend(writable: p => !p.EndsWith("fan2_boost", StringComparison.Ordinal), write: (_, _) => writes++);
        Assert.False((await backend.ExecuteAsync("fan", "50", default)).Ok);
        Assert.Equal(0, writes);
        Assert.False(Assert.Single((await backend.ReadAsync(default)).Controls, c => c.Id == "fan").Writable);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("1; anything")]
    [InlineData("2.5")]
    public async Task RejectsInvalidBoostBeforeWriting(string input)
    {
        var writes = 0;
        var result = await Backend(write: (_, _) => writes++).ExecuteAsync("fan", input, default);
        Assert.False(result.Ok);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task SecondWriteFailureRestoresBothFansAndReportsResult()
    {
        Field("fan1_boost", "20");
        Field("fan2_boost", "30");
        void Write(string path, string value)
        {
            // 驱动可能先接受值再报错；必须恢复报告失败的第二路。
            File.WriteAllText(path, value);
            if (path.EndsWith("fan2_boost", StringComparison.Ordinal) && value == "80") throw new IOException();
        }
        var result = await Backend(write: Write).ExecuteAsync("fan", "80", default);
        Assert.False(result.Ok);
        Assert.Contains("已恢复", result.Message);
        Assert.Equal("20", File.ReadAllText(Path.Combine(Hwmon, "fan1_boost")));
        Assert.Equal("30", File.ReadAllText(Path.Combine(Hwmon, "fan2_boost")));
    }

    [Fact]
    public async Task ReportsIncompleteRollbackAndDoesNotPretendSuccess()
    {
        Field("fan1_boost", "20");
        Field("fan2_boost", "30");
        void Write(string path, string value)
        {
            if (path.EndsWith("fan2_boost", StringComparison.Ordinal)) throw new UnauthorizedAccessException();
            if (value == "20") throw new IOException();
            File.WriteAllText(path, value);
        }
        var result = await Backend(write: Write).ExecuteAsync("fan", "80", default);
        Assert.False(result.Ok);
        Assert.Contains("恢复失败", result.Message);
        Assert.Equal("80", File.ReadAllText(Path.Combine(Hwmon, "fan1_boost")));
    }

    [Fact]
    public async Task VerifiesBothFanReadingsAndSupportsEveryInteger()
    {
        Field("fan1_boost", "20");
        Field("fan2_boost", "30");
        Assert.True((await Backend().ExecuteAsync("fan", "37", default)).Ok);
        Assert.Equal("37", File.ReadAllText(Path.Combine(Hwmon, "fan1_boost")));
        Assert.Equal("37", File.ReadAllText(Path.Combine(Hwmon, "fan2_boost")));
        var rejected = await Backend(write: (_, _) => { }).ExecuteAsync("fan", "42", default);
        Assert.False(rejected.Ok);
        Assert.Contains("已恢复", rejected.Message);
    }

    [Fact]
    public void ParsesOnlyActualProfileHeadings()
    {
        Assert.Equal(new[] { "power-saver", "balanced" }, G15Backend.ParseProfiles("  power-saver:\n* balanced:\n Driver: performance\n"));
    }

    [Fact]
    public async Task DoesNotOfferUnsupportedPerformanceAndUsesFixedArguments()
    {
        Task<ToolProcess.Result> Run(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct, string? stdin)
        {
            Assert.Equal("powerprofilesctl", start.FileName);
            Assert.Equal("C", start.Environment["LC_ALL"]);
            Assert.Equal("", start.Arguments);
            var args = start.ArgumentList.ToArray();
            return Task.FromResult(new ToolProcess.Result(0, args[0] == "get" ? "balanced\n" : " power-saver:\n* balanced:\n", ""));
        }
        var result = await Backend(Run).ExecuteAsync("mode", "performance", default);
        Assert.False(result.Ok);
    }

    [Fact]
    public async Task FailedModeReadbackRestoresOriginalMode()
    {
        var current = "balanced";
        var fail = false;
        Task<ToolProcess.Result> Run(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct, string? stdin)
        {
            var args = start.ArgumentList;
            if (args[0] == "set")
            {
                current = args[1];
                fail = current == "performance";
                return Task.FromResult(new ToolProcess.Result(0, "", ""));
            }
            return Task.FromResult(new ToolProcess.Result(0, args[0] == "list" ? "power-saver:\nbalanced:\nperformance:\n" : fail ? "power-saver" : current, ""));
        }
        var result = await Backend(Run).ExecuteAsync("mode", "performance", default);
        Assert.False(result.Ok);
        Assert.Contains("已恢复", result.Message);
        Assert.Equal("balanced", current);
    }

    [Fact]
    public async Task HelperUsesIsolatedPythonAndStdinJsonIncludingRecovery()
    {
        Task<ToolProcess.Result> Run(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct, string? stdin)
        {
            Assert.Equal("python3", start.FileName);
            Assert.Equal(new[] { "-I", Helper }, start.ArgumentList);
            Assert.Equal("", start.Arguments);
            using var request = JsonDocument.Parse(stdin!);
            Assert.Equal("display", request.RootElement.GetProperty("action").GetString());
            Assert.Equal("restore", request.RootElement.GetProperty("value").GetString());
            return Task.FromResult(new ToolProcess.Result(0, "{\"ok\":true,\"message\":\"已恢复\"}", ""));
        }
        Assert.True((await Backend(Run).ExecuteAsync("display", "restore", default)).Ok);
        Assert.False((await Backend().ExecuteAsync("display", "internal;anything", default)).Ok);
    }

    [Fact]
    public async Task CanceledRequestRemainsCanceled()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Backend().ReadAsync(source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Backend().ExecuteAsync("fan", "40", source.Token));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
