namespace ProjectBeacon.Application.Readiness;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Agents;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Runtime;
using Application.Security;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Entities.Readiness;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Opt-in readiness diagnostic (notifications/readiness contract 2026-12-16 §6, §10.6, §9 step 5).
/// The diagnostic is a separate, non-blocking surface: it never gates task creation, editing or
/// chat. Runs happen only after an explicit user action with a recorded consent version, are
/// rate-limited per user and target, and persist only sanitized metadata (status enum, reason
/// code, check version, SHA-256 configuration fingerprint, consent text version). Incomplete
/// configurations are evaluated from sanitized persisted facts; fully configured provider
/// connections are probed by one bounded outbound request on the credential-owning device
/// (§10.6.1), so <see cref="ReadinessStatus.Ready"/> for a provider always comes from that
/// device's sanitized outcome and never from the server alone.
/// </summary>
public static class ReadinessConsent
{
    public const string CurrentVersion = "readiness-optin-v2";

    public static string PromptForProvider(string providerId) =>
        $"Run the readiness check for provider '{providerId}'? The check runs on the workstation " +
        "that owns the credentials; for a fully configured connection that workstation makes one " +
        "bounded request to the provider endpoint to verify reachability and the stored credential. " +
        "No response body or secret is stored.";

    public static string PromptForProjectMcp() =>
        "Run the readiness check for the project's MCP configuration? The check reads sanitized " +
        "configuration, the workstation master switch and workstation-reported approvals; it " +
        "never contacts the MCP servers.";
}

public sealed record ReadinessCheckDto(
    ReadinessTargetKind TargetKind,
    Guid TargetId,
    Guid? ProjectId,
    ReadinessStatus Status,
    ReadinessReason Reason,
    bool Stale,
    DateTime? TestedAt);

public sealed record ReadinessChecklistDto(IReadOnlyList<ReadinessCheckDto> Items);

public sealed record RunReadinessCheckCommand(
    ActorContext Actor,
    ReadinessTargetKind TargetKind,
    Guid TargetId,
    bool ConsentConfirmed = false,
    string? ConsentVersion = null) : ICommand<Result<ReadinessCheckDto>>;

public sealed record EvaluateReadinessQuery(ActorContext Actor, Guid? ProjectId)
    : IQuery<Result<ReadinessChecklistDto>>;

/// <summary>Shared evaluation of sanitized configuration facts; pure reads, no external calls.</summary>
internal static class ReadinessEvaluator
{
    internal const int CheckVersion = 1;
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    internal static string Fingerprint(string canonical)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static string ProviderFingerprint(AgentProviderConnection connection) =>
        Fingerprint("provider|" + connection.ProviderId + "|" + connection.ModelId + "|"
            + connection.BaseUrl + "|" + (string.IsNullOrEmpty(connection.ApiKeyCipher) ? "0" : "1"));

    /// <summary>
    /// The URL the connection actually resolves to: the stored one, or the built-in default for
    /// a known provider when a legacy row was saved without one (TZ multi-provider §5.2).
    /// </summary>
    internal static string EffectiveBaseUrl(AgentProviderConnection connection) =>
        string.IsNullOrWhiteSpace(connection.BaseUrl)
            ? ProviderConnectionDefaults.DefaultBaseUrl(connection.ProviderId) ?? string.Empty
            : connection.BaseUrl.Trim();

    internal static (ReadinessStatus Status, ReadinessReason Reason) EvaluateProvider(
        AgentProviderConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.ModelId))
            return (ReadinessStatus.NotConfigured, ReadinessReason.ConfigIncomplete);
        if (string.IsNullOrWhiteSpace(EffectiveBaseUrl(connection)))
            return (ReadinessStatus.NotConfigured, ReadinessReason.ConfigIncomplete);
        // A credential is mandatory only for providers whose public API requires one; custom and
        // local OpenAI-compatible endpoints may allow anonymous access (TZ §3.2.4).
        if (string.IsNullOrEmpty(connection.ApiKeyCipher)
            && ProviderConnectionDefaults.RequiresCredential(connection.ProviderId))
            return (ReadinessStatus.NotConfigured, ReadinessReason.CredentialMissing);
        return (ReadinessStatus.Ready, ReadinessReason.None);
    }

    internal static string McpFingerprint(
        IReadOnlyList<McpServerConfiguration> servers,
        IReadOnlyList<string> descriptorFingerprints,
        bool? masterSwitchOn)
    {
        var builder = new StringBuilder("mcp|switch=");
        builder.Append(masterSwitchOn switch { true => "1", false => "0", _ => "?" });
        for (var index = 0; index < servers.Count; index++)
            builder.Append('|').Append(servers[index].Name).Append('=').Append(descriptorFingerprints[index]);
        return Fingerprint(builder.ToString());
    }

    internal static (ReadinessStatus Status, ReadinessReason Reason) EvaluateMcp(
        IReadOnlyList<McpServerConfiguration> servers,
        IReadOnlyList<string> descriptorFingerprints,
        bool? masterSwitchOn,
        bool anyApproved)
    {
        if (servers.Count == 0)
            return (ReadinessStatus.NotConfigured, ReadinessReason.NoEnabledServer);
        if (masterSwitchOn is null)
            return (ReadinessStatus.Unavailable, ReadinessReason.WorkstationNotReported);
        if (masterSwitchOn is false)
            return (ReadinessStatus.BlockedByPolicy, ReadinessReason.MasterSwitchOff);
        if (!anyApproved)
            return (ReadinessStatus.NotTested, ReadinessReason.NoApprovedServer);
        return (ReadinessStatus.Ready, ReadinessReason.None);
    }

    /// <summary>
    /// The workstation-wide AllowProjectMcpServers master switch, mirrored from the pipeline
    /// handlers; kept local so the readiness surface stays free of pipeline dependencies.
    /// Returns null when no attached workstation has reported the fact: "unknown" is not the
    /// same as "off", and the diagnostic must not store a policy block that was never observed.
    /// </summary>
    internal static bool? TryReadMasterMcpSwitch(string? workstationJson)
    {
        if (string.IsNullOrWhiteSpace(workstationJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(workstationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(document.RootElement, "allowProjectMcpServers", out var value))
                return null;
            return value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True wins over any reported false; null only when no device reported at all.</summary>
    internal static bool? AggregateMasterSwitch(IEnumerable<string?> workstationJsons)
    {
        bool? aggregated = null;
        foreach (var json in workstationJsons)
        {
            var reported = TryReadMasterMcpSwitch(json);
            if (reported is null)
                continue;
            aggregated = aggregated == true ? true : reported;
        }
        return aggregated;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
            return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}

/// <summary>
/// Recomputes the sanitized configuration fingerprint for a target from live persisted facts,
/// so a stored result can be presented as stale when the configuration changed after the run.
/// Returns null when the target no longer exists, so callers can drop rows for deleted
/// connections or projects instead of presenting them as permanently stale.
/// </summary>
internal static class ReadinessFingerprints
{
    internal static async Task<string?> ForTargetAsync(
        IBeaconDb db,
        ISecretProtector secrets,
        Guid userId,
        ReadinessTargetKind targetKind,
        Guid targetId,
        CancellationToken ct)
    {
        if (targetKind == ReadinessTargetKind.AgentProviderConnection)
        {
            var connection = await db.AgentProviderConnections.FirstOrDefaultAsync(
                row => row.Id == targetId && row.UserId == userId, ct);
            return connection is null ? null : ReadinessEvaluator.ProviderFingerprint(connection);
        }

        var project = await db.Projects.FirstOrDefaultAsync(row => row.Id == targetId, ct);
        if (project is null)
            return null;
        return await McpAsync(db, secrets, project, ct);
    }

    internal static async Task<string?> McpAsync(
        IBeaconDb db,
        ISecretProtector secrets,
        Project project,
        CancellationToken ct)
    {
        var loaded = ListProjectMcpServersHandler.ReadStored(project.McpServersCipher, secrets);
        // An unreadable cipher is not a deleted target: evaluate it as "no servers", which can
        // only disagree with the stored fingerprint and therefore present the row as stale.
        var servers = loaded.Success ? loaded.Value! : [];
        var deviceIds = await db.ProjectRuntimes
            .Where(runtime => runtime.ProjectId == project.Id)
            .Select(runtime => runtime.DeviceId)
            .Distinct()
            .ToListAsync(ct);
        var devices = await db.DaemonDevices
            .Where(device => deviceIds.Contains(device.Id))
            .ToListAsync(ct);
        var masterSwitchOn = ReadinessEvaluator.AggregateMasterSwitch(
            devices.Select(device => device.WorkstationJson));
        var descriptors = servers
            .Select(server => ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(project.Id, server))
            .ToArray();
        return ReadinessEvaluator.McpFingerprint(servers, descriptors, masterSwitchOn);
    }
}

public sealed class RunReadinessCheckHandler : ICommandHandler<RunReadinessCheckCommand, Result<ReadinessCheckDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISecretProtector _secrets;
    private readonly IAuthorizationService _authorization;

    public RunReadinessCheckHandler(
        IBeaconDbFactory dbFactory,
        ISecretProtector secrets,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _secrets = secrets;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<ReadinessCheckDto>> HandleAsync(
        RunReadinessCheckCommand command, CancellationToken ct = default)
    {
        if (command.Actor.UserId is not { } userId)
            return Result.Forbidden<ReadinessCheckDto>();

        // The opt-in confirmation is part of the command: a run without a recorded consent of
        // the current version is refused (§6, §10.6), and the consent is stored with the run.
        if (!command.ConsentConfirmed
            || !string.Equals(command.ConsentVersion, ReadinessConsent.CurrentVersion, StringComparison.Ordinal))
            return Result.Failure<ReadinessCheckDto>(
                ReadinessReason.ConsentRequired.ToString(), ErrorKind.Forbidden);

        await using var db = _dbFactory.CreateDbContext();
        var nowUtc = DateTime.UtcNow;
        var existing = await db.ReadinessChecks.FirstOrDefaultAsync(
            row => row.UserId == userId
                && row.TargetKind == command.TargetKind
                && row.TargetId == command.TargetId, ct);

        // The project permission is checked before the cooldown early return, so a user whose
        // access was revoked cannot read the last stored result through the rate-limit path.
        if (command.TargetKind == ReadinessTargetKind.ProjectMcp)
        {
            var permission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Project, AuthAction.Read,
                projectId: command.TargetId, ct: ct);
            if (!permission.Success)
                return Result.Forbidden<ReadinessCheckDto>();
        }

        if (existing is not null && nowUtc - existing.TestedAt < ReadinessEvaluator.Cooldown)
        {
            // Rate limit: within the cooldown a fresh evaluation is suppressed so a client
            // hammering the button cannot amplify check work (§6 bounded tests).
            var currentFingerprint = await ReadinessFingerprints.ForTargetAsync(
                db, _secrets, userId, command.TargetKind, command.TargetId, ct);
            if (currentFingerprint is null)
                return Result.Failure<ReadinessCheckDto>(
                    ReadinessReason.TargetNotFound.ToString(), ErrorKind.NotFound);
            if (!string.Equals(existing.ConfigFingerprint, currentFingerprint, StringComparison.Ordinal))
            {
                // The configuration changed while the cooldown still suppresses a fresh
                // evaluation; the checklist's stale hint promises a re-run the cooldown
                // refuses, so report the suppression instead of replaying the stored
                // result as a success the user cannot distinguish from a real run.
                return Result.Failure<ReadinessCheckDto>(
                    ReadinessReason.RateLimited.ToString(), ErrorKind.Conflict);
            }

            return Result.Ok(Map(existing, currentFingerprint));
        }

        switch (command.TargetKind)
        {
            case ReadinessTargetKind.AgentProviderConnection:
                {
                    var connection = await db.AgentProviderConnections.FirstOrDefaultAsync(
                        row => row.Id == command.TargetId && row.UserId == userId, ct);
                    if (connection is null)
                        return Result.Failure<ReadinessCheckDto>(
                            ReadinessReason.TargetNotFound.ToString(), ErrorKind.NotFound);

                    var fingerprint = ReadinessEvaluator.ProviderFingerprint(connection);

                    // An incomplete configuration keeps the synchronous persisted-facts result:
                    // no outbound call is made for obviously unconfigured targets (§10.6.1).
                    var configured = ReadinessEvaluator.EvaluateProvider(connection);
                    if (configured.Status == ReadinessStatus.NotConfigured)
                        return Result.Ok(await UpsertAsync(
                            db, userId, command.TargetKind, command.TargetId,
                            configured.Status, configured.Reason, fingerprint, nowUtc, ct));

                    // A fully configured connection is probed on the credential-owning device:
                    // the server stores only ciphertext and must not contact the provider on the
                    // user's behalf (§10.6.1). One command per run; the readiness row moves to
                    // Checking now and to the device's sanitized outcome at command completion.
                    // Only devices inside the online window are candidates: an enrolled device
                    // whose daemon never heartbeated (NULL heartbeat) must not shadow an online
                    // device, which PostgreSQL's NULLS-FIRST DESC ordering would otherwise pick.
                    var onlineBefore = nowUtc - TimeSpan.FromSeconds(DaemonDevice.OnlineWindowSeconds);
                    var device = await db.DaemonDevices
                        .Where(candidate => candidate.UserId == userId
                            && candidate.RevokedAt == null
                            && candidate.LastHeartbeatAt != null
                            && candidate.LastHeartbeatAt >= onlineBefore)
                        .OrderByDescending(candidate => candidate.LastHeartbeatAt)
                        .FirstOrDefaultAsync(ct);
                    if (device is null)
                    {
                        return Result.Ok(await UpsertAsync(
                            db, userId, command.TargetKind, command.TargetId,
                            ReadinessStatus.Unavailable, ReadinessReason.WorkstationNotReported,
                            fingerprint, nowUtc, ct));
                    }

                    db.WorkstationCommands.Add(WorkstationCommand.Create(
                        device.Id,
                        WorkstationCommandKind.ProviderReadinessProbe,
                        JsonSerializer.Serialize(new
                        {
                            connectionId = connection.Id,
                            providerId = connection.ProviderId,
                            modelId = connection.ModelId,
                            baseUrl = ReadinessEvaluator.EffectiveBaseUrl(connection),
                            protocol = connection.Protocol.ToString(),
                        }),
                        requestedByUserId: userId));
                    return Result.Ok(await UpsertAsync(
                        db, userId, command.TargetKind, command.TargetId,
                        ReadinessStatus.Checking, ReadinessReason.None, fingerprint, nowUtc, ct));
                }
            case ReadinessTargetKind.ProjectMcp:
                {
                    var project = await db.Projects.FirstOrDefaultAsync(
                        row => row.Id == command.TargetId, ct);
                    if (project is null)
                        return Result.Failure<ReadinessCheckDto>(
                            ReadinessReason.TargetNotFound.ToString(), ErrorKind.NotFound);

                    var loaded = ListProjectMcpServersHandler.ReadStored(project.McpServersCipher, _secrets);
                    if (!loaded.Success)
                        return Result.Failure<ReadinessCheckDto>(
                            ReadinessReason.ConfigIncomplete.ToString(), ErrorKind.Conflict);

                    var servers = loaded.Value!;
                    var deviceIds = await db.ProjectRuntimes
                        .Where(runtime => runtime.ProjectId == command.TargetId)
                        .Select(runtime => runtime.DeviceId)
                        .Distinct()
                        .ToListAsync(ct);
                    var devices = await db.DaemonDevices
                        .Where(device => deviceIds.Contains(device.Id))
                        .ToListAsync(ct);
                    var masterSwitchOn = ReadinessEvaluator.AggregateMasterSwitch(
                        devices.Select(device => device.WorkstationJson));

                    var descriptors = servers
                        .Select(server => ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(
                            command.TargetId, server))
                        .ToArray();
                    var anyApproved = false;
                    for (var index = 0; index < servers.Count; index++)
                    {
                        var server = servers[index];
                        if (devices.Any(device => ProjectMcpApprovalFingerprint.IsReportedApproved(
                                device.WorkstationJson, command.TargetId, server.Name, descriptors[index])))
                        {
                            anyApproved = true;
                            break;
                        }
                    }

                    var statusReason = ReadinessEvaluator.EvaluateMcp(servers, descriptors, masterSwitchOn, anyApproved);
                    var fingerprint = ReadinessEvaluator.McpFingerprint(servers, descriptors, masterSwitchOn);
                    return Result.Ok(await UpsertAsync(
                        db, userId, command.TargetKind, command.TargetId,
                        statusReason.Status, statusReason.Reason, fingerprint, nowUtc, ct));
                }
            default:
                return Result.Failure<ReadinessCheckDto>(
                    ReadinessReason.TargetNotFound.ToString(), ErrorKind.NotFound);
        }
    }

    private static async Task<ReadinessCheckDto> UpsertAsync(
        IBeaconDb db,
        Guid userId,
        ReadinessTargetKind targetKind,
        Guid targetId,
        ReadinessStatus status,
        ReadinessReason reason,
        string fingerprint,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var existing = await db.ReadinessChecks.FirstOrDefaultAsync(
            row => row.UserId == userId
                && row.TargetKind == targetKind
                && row.TargetId == targetId, ct);
        var inserted = existing is null;
        if (existing is null)
        {
            existing = ReadinessCheck.Create(
                userId, targetKind, targetId,
                status, reason, ReadinessEvaluator.CheckVersion,
                fingerprint, ReadinessConsent.CurrentVersion, nowUtc);
            db.ReadinessChecks.Add(existing);
        }
        else
        {
            existing.RecordRun(
                status, reason, ReadinessEvaluator.CheckVersion,
                fingerprint, ReadinessConsent.CurrentVersion, nowUtc);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (inserted)
        {
            // Only the INSERT branch races: two concurrent first-ever runs for one target both
            // pass the lookup above, and the loser hits the unique index. Recover with the
            // committed row instead of letting a raw database exception escape as a 500. On the
            // UPDATE branch any write failure is rethrown: recovering there could silently
            // discard the new run and report the previous one as a success.
            var committed = await db.ReadinessChecks.AsNoTracking().FirstOrDefaultAsync(
                row => row.UserId == userId
                    && row.TargetKind == targetKind
                    && row.TargetId == targetId, ct);
            if (committed is null)
                throw;
            return Map(committed, fingerprint);
        }

        return Map(existing, fingerprint);
    }

    internal static ReadinessCheckDto Map(ReadinessCheck row, string currentFingerprint) =>
        new(
            row.TargetKind,
            row.TargetId,
            // The row is account-owned and carries no tenant column; the project reference in
            // the DTO is derived from the target so the checklist can link to the project.
            row.TargetKind == ReadinessTargetKind.ProjectMcp ? row.TargetId : null,
            row.Status,
            row.Reason,
            !string.Equals(row.ConfigFingerprint, currentFingerprint, StringComparison.Ordinal),
            row.TestedAt);
}

public sealed class EvaluateReadinessQueryHandler
    : IQueryHandler<EvaluateReadinessQuery, Result<ReadinessChecklistDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISecretProtector _secrets;
    private readonly IAuthorizationService _authorization;

    public EvaluateReadinessQueryHandler(
        IBeaconDbFactory dbFactory,
        ISecretProtector secrets,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _secrets = secrets;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<ReadinessChecklistDto>> HandleAsync(
        EvaluateReadinessQuery query, CancellationToken ct = default)
    {
        if (query.Actor.UserId is not { } userId)
            return Result.Forbidden<ReadinessChecklistDto>();

        await using var db = _dbFactory.CreateDbContext();
        var items = new List<ReadinessCheckDto>();

        // Account-owned rows are private to their owner; only the caller's own runs are listed.
        var rows = await db.ReadinessChecks
            .Where(row => row.UserId == userId)
            .OrderBy(row => row.TargetKind)
            .ThenBy(row => row.TargetId)
            .ToListAsync(ct);
        var testedKeys = rows
            .Select(row => (row.TargetKind, row.TargetId))
            .ToHashSet();
        foreach (var row in rows)
        {
            // Stored project rows are re-authorized on every read: membership can be revoked
            // after a run, and the diagnostic must not keep disclosing the result then.
            if (row.TargetKind == ReadinessTargetKind.ProjectMcp)
            {
                var permission = await _authorization.CanAsync(
                    db, query.Actor, ResourceType.Project, AuthAction.Read,
                    projectId: row.TargetId, ct: ct);
                if (!permission.Success)
                    continue;
            }

            var current = await ReadinessFingerprints.ForTargetAsync(
                db, _secrets, userId, row.TargetKind, row.TargetId, ct);
            if (current is null)
                continue; // the target was deleted; do not list a permanently stale row
            items.Add(RunReadinessCheckHandler.Map(row, current));
        }

        // Targets without a run yet appear as NotTested so the checklist explains itself.
        var connections = await db.AgentProviderConnections
            .Where(row => row.UserId == userId)
            .OrderBy(row => row.ProviderId)
            .ToListAsync(ct);
        foreach (var connection in connections)
        {
            if (testedKeys.Contains((ReadinessTargetKind.AgentProviderConnection, connection.Id)))
                continue;
            var statusReason = ReadinessEvaluator.EvaluateProvider(connection);
            if (statusReason.Status == ReadinessStatus.Ready)
            {
                // A target without a run has never been probed: configuration facts alone must
                // not render as live reachability (§10.6.1). NotTested explains the empty state.
                statusReason = (ReadinessStatus.NotTested, ReadinessReason.None);
            }

            items.Add(new ReadinessCheckDto(
                ReadinessTargetKind.AgentProviderConnection,
                connection.Id,
                null,
                statusReason.Status,
                statusReason.Reason,
                false,
                null));
        }

        if (query.ProjectId is { } projectId
            && !testedKeys.Contains((ReadinessTargetKind.ProjectMcp, projectId)))
        {
            var permission = await _authorization.CanAsync(
                db, query.Actor, ResourceType.Project, AuthAction.Read,
                projectId: projectId, ct: ct);
            if (permission.Success)
            {
                var project = await db.Projects.FirstOrDefaultAsync(row => row.Id == projectId, ct);
                if (project is not null)
                {
                    var loaded = ListProjectMcpServersHandler.ReadStored(project.McpServersCipher, _secrets);
                    var servers = loaded.Success ? loaded.Value! : [];
                    var deviceIds = await db.ProjectRuntimes
                        .Where(runtime => runtime.ProjectId == projectId)
                        .Select(runtime => runtime.DeviceId)
                        .Distinct()
                        .ToListAsync(ct);
                    var devices = await db.DaemonDevices
                        .Where(device => deviceIds.Contains(device.Id))
                        .ToListAsync(ct);
                    var masterSwitchOn = ReadinessEvaluator.AggregateMasterSwitch(
                        devices.Select(device => device.WorkstationJson));
                    var descriptors = servers
                        .Select(server => ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(projectId, server))
                        .ToArray();
                    var anyApproved = false;
                    for (var index = 0; index < servers.Count; index++)
                    {
                        var server = servers[index];
                        if (devices.Any(device => ProjectMcpApprovalFingerprint.IsReportedApproved(
                                device.WorkstationJson, projectId, server.Name, descriptors[index])))
                        {
                            anyApproved = true;
                            break;
                        }
                    }
                    var statusReason = ReadinessEvaluator.EvaluateMcp(servers, descriptors, masterSwitchOn, anyApproved);
                    items.Add(new ReadinessCheckDto(
                        ReadinessTargetKind.ProjectMcp, projectId, projectId,
                        statusReason.Status, statusReason.Reason, false, null));
                }
            }
        }

        return Result.Ok(new ReadinessChecklistDto(items));
    }
}