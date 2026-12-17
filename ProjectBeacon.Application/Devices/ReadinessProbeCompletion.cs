namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using Application.Persistence;
using Application.Readiness;
using Domain.Entities.Devices;
using Domain.Entities.Readiness;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Applies the sanitized outcome of a <see cref="WorkstationCommandKind.ProviderReadinessProbe"/>
/// (contract §10.6.1) onto the owner's readiness row. The device reports only an outcome class
/// and at most the HTTP status code; nothing else from the probe response is persisted, and a
/// command that fails or is cancelled records the workstation-not-reported unavailable state.
/// </summary>
internal sealed class ReadinessProbeCompletion : ICommandCompletion
{
    public async Task ApplyAsync(
        IBeaconDb db,
        WorkstationCommand row,
        bool success,
        string? resultJson,
        string? error,
        CancellationToken ct)
    {
        if (row.Kind != WorkstationCommandKind.ProviderReadinessProbe
            || row.RequestedByUserId is not { } userId)
            return;

        if (!TryReadProbeTarget(row.PayloadJson, out var connectionId))
            return;

        var (status, reason) = success
            ? MapOutcome(resultJson)
            : (ReadinessStatus.Unavailable, ReadinessReason.WorkstationNotReported);

        var nowUtc = DateTime.UtcNow;
        var existing = await db.ReadinessChecks.FirstOrDefaultAsync(
            check => check.UserId == userId
                && check.TargetKind == ReadinessTargetKind.AgentProviderConnection
                && check.TargetId == connectionId, ct);
        if (existing is null)
        {
            // The run handler records the Checking row before the command is queued, so a missing
            // row here means the result has nothing to attach to; never fabricate a fingerprint.
            return;
        }

        // The run that queued this command stamped the row at the command's creation time, so
        // the row cannot meaningfully predate the command. A materially newer tested time means
        // a later run or a newer command's result already moved the row on: this resolution —
        // an expired pending probe or a recovered stale lease — must not overwrite it. Runs for
        // one connection are at least the readiness cooldown apart, so a one-minute tolerance
        // separates the command's own stamp from any newer one.
        if (existing.TestedAt > row.CreatedAt.AddMinutes(1))
            return;

        existing.RecordRun(
            status,
            reason,
            ReadinessEvaluator.CheckVersion,
            existing.ConfigFingerprint,
            ReadinessConsent.CurrentVersion,
            nowUtc);

        await db.SaveChangesAsync(ct);
    }

    private static bool TryReadProbeTarget(string? json, out Guid connectionId)
    {
        connectionId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("connectionId", out var value)
                || value.ValueKind != JsonValueKind.String
                || !Guid.TryParse(value.GetString(), out var parsed)
                || parsed == Guid.Empty)
                return false;

            connectionId = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (ReadinessStatus Status, ReadinessReason Reason) MapOutcome(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
            return (ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable);

        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("outcome", out var outcome)
                || outcome.ValueKind != JsonValueKind.String)
                return (ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable);

            return outcome.GetString() switch
            {
                "ok" => (ReadinessStatus.Ready, ReadinessReason.None),
                "authRejected" => (ReadinessStatus.Failed, ReadinessReason.CredentialRejected),
                "credentialMissing" => (ReadinessStatus.Failed, ReadinessReason.CredentialMissing),
                "rateLimited" => (ReadinessStatus.Degraded, ReadinessReason.RateLimited),
                "unreachable" => (ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable),
                _ => (ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable),
            };
        }
        catch (JsonException)
        {
            return (ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable);
        }
    }
}