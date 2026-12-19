namespace PhoneBox.Agent;

/// <summary>A fixed device action choice. The phone never supplies commands, paths or service addresses.</summary>
public sealed record FangcunChoice(string Id, string Label, bool Enabled = true, string? Reason = null);

/// <summary>A device-specific control and its current value; unavailable controls retain their explanation.</summary>
public sealed record FangcunControl(string Id, string Label, string? Value, IReadOnlyList<FangcunChoice> Choices,
    bool Writable = true, string? Reason = null);

/// <summary>Optional OEM readings. These fill missing PhoneBox fields rather than replace existing sources.</summary>
public sealed record FangcunReadings(double? CpuTemp = null, double? GpuTemp = null,
    double? CpuFanRpm = null, double? GpuFanRpm = null, double? GpuPower = null,
    double? VramUsedGb = null, double? VramTotalGb = null);

/// <summary>The local computer only: the existing paired connection selects which computer the panel reads.</summary>
/// <param name="SampledAtMs">When the reading was taken, on the agent's clock (the same one the state reports).</param>
/// <param name="LastResult">The outcome of the last finished operation, kept until the next one replaces it.</param>
/// <param name="InstanceId">This agent run's identity: a request from an earlier run is refused.</param>
/// <param name="Busy">The control that is running right now, or null when the device is idle.</param>
public sealed record FangcunSnapshot(string Device, string Label, bool Available, string? Problem,
    IReadOnlyList<FangcunControl> Controls, FangcunReadings Readings, long SampledAtMs = 0,
    string? LastResult = null, string? InstanceId = null, string? Busy = null);

public sealed record FangcunActionResult(bool Ok, string Message);

/// <summary>Hardware operations are local to the agent; privileged helpers must not expose another HTTP server.</summary>
internal interface IFangcunBackend
{
    Task<FangcunSnapshot> ReadAsync(CancellationToken ct);
    Task<FangcunActionResult> ExecuteAsync(string action, string value, CancellationToken ct);
}
