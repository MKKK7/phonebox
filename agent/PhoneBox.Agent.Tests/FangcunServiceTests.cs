using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// 后台层的设备控制：权限、电脑切换、重复请求和排队规则。这些规则由手机无法绕过的服务端保证。
/// </summary>
public sealed class FangcunServiceTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("phonebox-fangcun-").FullName;

    public void Dispose() => Directory.Delete(dir, true);

    private sealed class Backend : IFangcunBackend
    {
        public List<(string Action, string Value)> Calls { get; } = [];
        public bool Available { get; set; } = true;
        /// <summary>How long the operation takes before it finishes, so a test can watch it running.</summary>
        public TimeSpan Duration { get; set; } = TimeSpan.Zero;
        public TaskCompletionSource Finished { get; } = new();
        public Task<FangcunSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(new FangcunSnapshot("p16", "P16", Available, null,
            [new FangcunControl("mode", "模式", "entertainment",
                [new FangcunChoice("quiet", "安静"), new FangcunChoice("performance", "性能")])],
            new FangcunReadings(CpuTemp: 50)));
        public async Task<FangcunActionResult> ExecuteAsync(string action, string value, CancellationToken ct)
        {
            Calls.Add((action, value));
            if (Duration > TimeSpan.Zero) await Task.Delay(Duration, ct);
            Finished.TrySetResult();
            return new FangcunActionResult(true, "已应用");
        }
    }

    /// <summary>等后台把操作做完：手机先收到"已开始"，结果随后由状态更新带出。</summary>
    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private ConfigStore Store(bool withWidget, bool control = true)
    {
        var path = Path.Combine(dir, "config.json");
        var config = new AgentConfig
        {
            Pages = withWidget
                ? [new PageConfig { Id = "p1", Title = "主页", Widgets = [new WidgetConfig
                {
                    Id = "w1", Type = "device-control",
                    Options = new Dictionary<string, JsonElement>
                    {
                        ["control"] = JsonSerializer.SerializeToElement(control),
                    },
                }] }]
                : [],
        };
        File.WriteAllText(path, JsonSerializer.Serialize(config));
        return new ConfigStore(path);
    }

    private static string Instance(FangcunService service) => service.Read().InstanceId!;

    [Fact]
    public async Task RefusesWhenTheWidgetHasNoControlOption()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true, control: false), NullLogger<FangcunService>.Instance, backend);
        var (status, result) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-1", "mode", "quiet");
        Assert.Equal(403, status);
        Assert.False(result.Ok);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task RefusesWhenTheWidgetIsNotOnAPage()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: false), NullLogger<FangcunService>.Instance, backend);
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-1", "mode", "quiet");
        Assert.Equal(403, status);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task RefusesARequestMeantForAnotherComputer()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        // 切换电脑后，迟到的旧请求带着上一次的实例标识
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, "old-instance", "req-1", "mode", "quiet");
        Assert.Equal(409, status);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task RefusesAnotherHostName()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var (status, _) = await service.Act("phone", "p1/w1", "some-other-pc", Instance(service), "req-1", "mode", "quiet");
        Assert.Equal(409, status);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task RunsTheChosenOptionOnce()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var (status, result) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-1", "mode", "quiet");
        Assert.Equal(202, status);
        Assert.True(result.Ok);
        Assert.True(await WaitUntil(() => backend.Calls.Count == 1));
        Assert.Equal([("mode", "quiet")], backend.Calls);
    }

    [Fact]
    public async Task ReportsTheOutcomeWithTheStateUpdate()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var instance = Instance(service);
        await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "quiet");
        Assert.True(await WaitUntil(() => service.Read().LastResult == "已应用"));
        Assert.Equal("已应用", service.Read().LastResult);
    }

    [Fact]
    public async Task ShowsTheRunningOperationWhileItWorks()
    {
        var backend = new Backend { Duration = TimeSpan.FromSeconds(5) };
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-1", "mode", "quiet");
        Assert.True(await WaitUntil(() => backend.Calls.Count == 1));
        Assert.Equal("mode", service.Read().Busy);
        // 另一项操作此时不能插进来
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-2", "mode", "performance");
        Assert.Equal(409, status);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task RepeatsTheSameRequestIdWithoutRunningItTwice()
    {
        var backend = new Backend { Duration = TimeSpan.FromSeconds(1) };
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var instance = Instance(service);
        var first = await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "quiet");
        var second = await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "quiet");
        Assert.Equal(202, first.Status);
        Assert.Equal(202, second.Status); // 同一请求仍在执行时再次到达，返回进行中而不重启
        Assert.True(await WaitUntil(() => service.Read().LastResult == "已应用"));
        var afterCompletion = await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "quiet");
        Assert.Equal(200, afterCompletion.Status);
        Assert.Equal("已应用", afterCompletion.Body.Message);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task RefusesARequestIdUsedForAnotherOption()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var instance = Instance(service);
        await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "quiet");
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, instance, "req-1", "mode", "performance");
        Assert.Equal(409, status);
        Assert.True(await WaitUntil(() => backend.Calls.Count == 1));
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task RefusesAnOptionTheDeviceDoesNotOffer()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), "req-1", "fan", "turbo");
        Assert.Equal(409, status);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task RefusesAMissingRequestId()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: true), NullLogger<FangcunService>.Instance, backend);
        var (status, _) = await service.Act("phone", "p1/w1", Environment.MachineName, Instance(service), null, "mode", "quiet");
        Assert.Equal(400, status);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task ReadsNothingWithoutTheWidgetOnAPage()
    {
        var backend = new Backend();
        var service = new FangcunService(Store(withWidget: false), NullLogger<FangcunService>.Instance, backend);
        var state = service.Read();
        Assert.False(state.Available);
        Assert.Equal("none", state.Device);
        Assert.NotNull(state.InstanceId);
    }
}
