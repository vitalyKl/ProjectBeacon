namespace ProjectBeacon.Domain.Entities.Devices;

using ProjectBeacon.Domain.Common;

/// <summary>
/// One runtime-metric sample for a <see cref="DaemonDevice"/> (TZ §19). User-owned via
/// <see cref="DeviceId"/> and not tenant-filtered. Counter columns carry the device
/// process-lifetime cumulative values at sample time; the JSON columns hold the normalized
/// provider-failure categories and the bounded switch ring as reported on the wire.
/// </summary>
public class DeviceRuntimeMetricSample : Entity
{
    public DeviceRuntimeMetricSample() { }

    public Guid DeviceId { get; private set; }
    public DateTime SampledAt { get; private set; }
    public double? ModelSwitchDurationMs { get; private set; }
    public double? RuntimeStartDurationMs { get; private set; }
    public double? RuntimeStopDurationMs { get; private set; }
    public double? RuntimeModelReadyDurationMs { get; private set; }
    public double? SchedulerQueueWaitMs { get; private set; }
    public long? ActiveRequests { get; private set; }
    public long? ResidentModels { get; private set; }
    public long? VramUsedBytes { get; private set; }
    public long? AdmissionRejectedTotal { get; private set; }
    public long? StartFailuresTotal { get; private set; }
    public long? RecoveryTotal { get; private set; }
    public double? ProviderFirstTokenLatencyMs { get; private set; }
    public string? ProviderFailuresJson { get; private set; }
    public string? RecentSwitchesJson { get; private set; }

    public static DeviceRuntimeMetricSample Create(
        Guid deviceId,
        DateTime sampledAt,
        double? modelSwitchDurationMs,
        double? runtimeStartDurationMs,
        double? runtimeStopDurationMs,
        double? runtimeModelReadyDurationMs,
        double? schedulerQueueWaitMs,
        long? activeRequests,
        long? residentModels,
        long? vramUsedBytes,
        long? admissionRejectedTotal,
        long? startFailuresTotal,
        long? recoveryTotal,
        double? providerFirstTokenLatencyMs,
        string? providerFailuresJson,
        string? recentSwitchesJson)
    {
        var sample = Entity.New<DeviceRuntimeMetricSample>();
        sample.DeviceId = deviceId;
        sample.SampledAt = sampledAt;
        sample.ModelSwitchDurationMs = modelSwitchDurationMs;
        sample.RuntimeStartDurationMs = runtimeStartDurationMs;
        sample.RuntimeStopDurationMs = runtimeStopDurationMs;
        sample.RuntimeModelReadyDurationMs = runtimeModelReadyDurationMs;
        sample.SchedulerQueueWaitMs = schedulerQueueWaitMs;
        sample.ActiveRequests = activeRequests;
        sample.ResidentModels = residentModels;
        sample.VramUsedBytes = vramUsedBytes;
        sample.AdmissionRejectedTotal = admissionRejectedTotal;
        sample.StartFailuresTotal = startFailuresTotal;
        sample.RecoveryTotal = recoveryTotal;
        sample.ProviderFirstTokenLatencyMs = providerFirstTokenLatencyMs;
        sample.ProviderFailuresJson = providerFailuresJson;
        sample.RecentSwitchesJson = recentSwitchesJson;
        return sample;
    }
}