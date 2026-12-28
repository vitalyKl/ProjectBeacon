namespace ProjectBeacon.Application.Devices;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Runtime;
using Application.Tasks;
using Application.Security;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Common;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Issues a one-shot API credential for a currently running workstation chat command.
/// The raw credential is returned once only; the database stores its hash.
/// </summary>
public sealed record IssueHarnessTokenCommand(Guid CommandId, int Generation, ActorContext Actor)
    : ICommand<Result<HarnessTokenDto>>;

/// <summary>Ephemeral credential returned only to the authenticated workstation.</summary>
public sealed record HarnessTokenDto(
    string Token,
    Guid ProjectId,
    Guid CommandId,
    int Generation,
    DateTime ExpiresAt,
    IReadOnlyList<string>? AllowedMcpTools = null,
    IReadOnlyList<McpServerConfiguration>? McpServers = null,
    IReadOnlyList<string>? AllowedPaths = null,
    string? ProfileKey = null,
    string ApplyPolicy = "Review",
    IReadOnlyList<string>? McpServersWithheldSecrets = null,
    Guid? TaskId = null);

public sealed class IssueHarnessTokenHandler(
    IBeaconDbFactory dbFactory,
    ISecretProtector secrets,
    TimeProvider? timeProvider = null)
    : ICommandHandler<IssueHarnessTokenCommand, Result<HarnessTokenDto>>
{
    public async Task<Result<HarnessTokenDto>> HandleAsync(
        IssueHarnessTokenCommand command,
        CancellationToken ct = default)
    {
        var actor = command.Actor;
        if (!actor.IsDevice || actor.DeviceId is not { } deviceId || deviceId == Guid.Empty)
            return Result.Failure<HarnessTokenDto>("A device token is required.", ErrorKind.Forbidden);
        if (command.Generation < 1)
            return Result.Failure<HarnessTokenDto>("A valid command generation is required.", ErrorKind.Conflict);

        await using var db = dbFactory.CreateDbContext();
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        var device = await db.DaemonDevices.IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device is null || device.IsRevoked || !device.IsOnline(now))
            return Result.Failure<HarnessTokenDto>("The workstation is offline or revoked.", ErrorKind.Forbidden);

        var work = await db.WorkstationCommands.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == command.CommandId && c.DeviceId == deviceId, ct);
        if (work is null
            || work.Kind is not (WorkstationCommandKind.ChatPrompt or WorkstationCommandKind.RunPipelineSession or WorkstationCommandKind.RunEvalTurn)
            || work.ProjectId is not { } projectId
            || work.Status != WorkstationCommandStatus.Running
            || work.StartedAt is null
            || work.LeaseExpiresAt is not { } leaseExpiresAt
            || leaseExpiresAt <= now)
        {
            return Result.Failure<HarnessTokenDto>("The harness command is not running under an active lease.", ErrorKind.Forbidden);
        }

        if (work.Attempts + 1 != command.Generation)
            return Result.Failure<HarnessTokenDto>("The chat command generation is stale.", ErrorKind.Conflict);

        if (!string.Equals(work.ClaimInstanceId, device.ActiveInstanceId, StringComparison.Ordinal))
            return Result.Failure<HarnessTokenDto>("The command belongs to a different workstation process instance.", ErrorKind.Forbidden);

        // A refresh attempt must invalidate any prior harness credential before validating
        // mutable project/session permissions. Otherwise a rejected refresh (for example after
        // a local MCP approval is revoked) could leave the previous token live until lease expiry.
        var previous = await db.ApiTokens.IgnoreQueryFilters()
            .Where(t => t.ClientKind == ApiTokenClientKind.Harness
                && t.CommandId == work.Id
                && t.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var token in previous)
            token.Revoke();
        if (previous.Count > 0)
            await db.SaveChangesAsync(ct);

        // A running command is not sufficient authority after its owning Organization
        // was suspended or its Project entered Trash. Reject before reading project MCP
        // configuration or returning any credential material.
        if (!await ProjectRuntimeMutationGate.TryLockActiveProjectAsync(db, projectId, ct))
            return Result.Failure<HarnessTokenDto>(
                "The harness project is inactive or no longer available.",
                ErrorKind.Forbidden);

        IReadOnlyList<string>? allowedMcpTools = null;
        IReadOnlyList<string>? allowedPaths = null;
        string? profileKey = null;
        var applyPolicy = "Review";
        Guid? chatTaskId = null;
        if (work.Kind == WorkstationCommandKind.ChatPrompt)
        {
            if (!WorkstationCommandPayloads.TryReadChatPrompt(work.PayloadJson, out var chatPayload))
                return Result.Failure<HarnessTokenDto>("The chat command has an invalid session scope.", ErrorKind.Forbidden);

            var chat = await db.ChatSessions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == chatPayload.ChatSessionId
                    && s.ProjectId == projectId
                    && s.DeviceId == deviceId
                    && s.ArchivedAt == null
                    && s.Status == ChatSessionStatus.Streaming
                    && s.ExternalSessionId == chatPayload.ExternalSessionId
                    && s.TaskId == chatPayload.TaskId, ct);
            if (chat is null)
                return Result.Failure<HarnessTokenDto>("The chat command does not match an active database session and its persisted task binding.", ErrorKind.Forbidden);
            if (chat.TaskId is { } boundTaskId)
            {
                if (!await db.Tasks.IgnoreQueryFilters()
                    .AnyAsync(task => task.Id == boundTaskId && task.ProjectId == projectId, ct))
                    return Result.Failure<HarnessTokenDto>("The task bound to this chat is no longer available.", ErrorKind.Forbidden);
                chatTaskId = boundTaskId;
            }
        }
        else if (work.Kind == WorkstationCommandKind.RunPipelineSession)
        {
            if (!WorkstationCommandPayloads.TryReadPipelineSession(work.PayloadJson, out var scope) || scope.ProjectId != projectId)
                return Result.Failure<HarnessTokenDto>("The pipeline command has an invalid session scope.", ErrorKind.Forbidden);

            var configuredRuntime = ProjectGitSyncPreflight.ReadAgentRuntime(device.WorkstationJson);
            var activeRuntime = ProjectGitSyncPreflight.ReadActiveAgentRuntime(device.ProbeJson);
            if (!string.Equals(configuredRuntime, scope.Runtime, StringComparison.Ordinal)
                || !string.Equals(activeRuntime, scope.Runtime, StringComparison.Ordinal))
                return Result.Failure<HarnessTokenDto>(
                    "The pipeline command's pinned runtime does not match the configured and active workstation runtimes. Restart the workstation client before retrying.",
                    ErrorKind.Forbidden);
            if (!ProjectGitSyncPreflight.IsActiveAgentRuntimeReady(device.ProbeJson))
                return Result.Failure<HarnessTokenDto>(
                    $"The active '{activeRuntime}' workstation runtime reports that it is unavailable or unhealthy. Check runtime diagnostics and retry before issuing another harness token.",
                    ErrorKind.Forbidden);

            var session = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == scope.SessionId && s.ProjectId == projectId, ct);
            var task = await db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == scope.TaskId && t.ProjectId == projectId, ct);
            if (session is null
                || task is null
                || session.Status != SessionStatus.Active
                || session.TaskId != scope.TaskId
                || session.Role != scope.Role
                || session.SubtaskId != scope.SubtaskId)
                return Result.Failure<HarnessTokenDto>("The pipeline command does not match its active database session.", ErrorKind.Forbidden);

            if (scope.Role == PipelineRole.Actor)
            {
                if (scope.SubtaskId is not { } subtaskId)
                    return Result.Failure<HarnessTokenDto>("Actor sessions require a subtask scope.", ErrorKind.Forbidden);

                var subtask = await db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == subtaskId
                        && s.TaskId == scope.TaskId
                        && s.ProjectId == projectId, ct);
                if (subtask is null || subtask.Status != SubtaskStatus.InProgress)
                    return Result.Failure<HarnessTokenDto>("The Actor subtask is not active for this pipeline session.", ErrorKind.Forbidden);

                allowedMcpTools = subtask.AllowedMcpTools.ToArray();
                if (allowedMcpTools.Any(tool => tool.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
                    && task.PipelineDeviceId != deviceId)
                    return Result.Failure<HarnessTokenDto>(
                        "The Actor task is pinned to a different workstation. External MCP credentials are not issued to a device that no longer owns the task workspace.",
                        ErrorKind.Forbidden);

                profileKey = subtask.ProfileKey;

                var profile = BuiltInAgentProfiles.Resolve(subtask.ProfileKey, subtask.ProfileSnapshotJson);
                if (string.Equals(subtask.ProfileKey, "docs-writer", StringComparison.OrdinalIgnoreCase))
                {
                    if (profile is null
                        || !string.Equals(profile.Key, "docs-writer", StringComparison.OrdinalIgnoreCase)
                        || profile.PathPolicy != AgentProfilePathPolicy.Defaults
                        || profile.DefaultPaths.Count == 0)
                        return Result.Failure<HarnessTokenDto>("The docs-writer profile has no safe documentation path grant.", ErrorKind.Forbidden);

                    var selectedPaths = subtask.AllowedPaths.Count == 0
                        ? profile.DefaultPaths
                        : subtask.AllowedPaths;
                    if (selectedPaths.Any(path => !BuiltInAgentProfiles.IsWithinDefaults(path, profile.DefaultPaths)))
                        return Result.Failure<HarnessTokenDto>("The docs-writer subtask contains a path outside its documentation-only defaults.", ErrorKind.Forbidden);

                    allowedPaths = selectedPaths.ToArray();
                    if (!Enum.TryParse<AgentProfileApplyPolicy>(profile.ApplyPolicy, true, out var selectedPolicy)
                        || !Enum.IsDefined(selectedPolicy))
                        return Result.Failure<HarnessTokenDto>("The docs-writer apply policy is invalid.", ErrorKind.Forbidden);
                    applyPolicy = selectedPolicy.ToString();
                }
                else
                {
                    // Non-documentation profiles can never opt into RepoPatch or Auto apply.
                    allowedPaths = subtask.AllowedPaths.ToArray();
                    applyPolicy = "Review";
                }
            }
            else
            {
                if (scope.SubtaskId is not null)
                    return Result.Failure<HarnessTokenDto>("Only Actor sessions may carry a subtask scope.", ErrorKind.Forbidden);
                allowedMcpTools = [];
            }
        }

        else if (work.Kind == WorkstationCommandKind.RunEvalTurn)
        {
            if (!WorkstationCommandPayloads.TryReadEvalTurn(work.PayloadJson, out var evalScope))
                return Result.Failure<HarnessTokenDto>("The eval command has an invalid run scope.", ErrorKind.Forbidden);

            var evalRun = await db.EvalRuns.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(run => run.Id == evalScope.EvalRunId
                    && run.ProjectId == projectId
                    && run.TaskId == evalScope.TaskId, ct);
            var configuredRuntime = ProjectGitSyncPreflight.ReadAgentRuntime(device.WorkstationJson);
            var activeRuntime = ProjectGitSyncPreflight.ReadActiveAgentRuntime(device.ProbeJson);
            if (evalRun is null
                || !string.Equals(evalRun.Runtime, evalScope.Runtime, StringComparison.Ordinal)
                || !string.Equals(configuredRuntime, evalScope.Runtime, StringComparison.Ordinal)
                || !string.Equals(activeRuntime, evalScope.Runtime, StringComparison.Ordinal))
                return Result.Failure<HarnessTokenDto>(
                    "The eval run is missing, out of scope, or its pinned runtime does not match the configured and active workstation runtimes.",
                    ErrorKind.Forbidden);
            if (!ProjectGitSyncPreflight.IsActiveAgentRuntimeReady(device.ProbeJson))
                return Result.Failure<HarnessTokenDto>(
                    $"The active '{activeRuntime}' workstation runtime reports that it is unavailable or unhealthy. Check runtime diagnostics and retry before issuing another eval token.",
                    ErrorKind.Forbidden);
        }

        // Project MCP secrets are released to a device only after its authenticated heartbeat
        // reports the matching local approval and the workstation master switch is enabled.
        // Chat can receive a secretless descriptor first so the daemon can compute the exact
        // fingerprint and print the local approval command without receiving credentials.
        IReadOnlyList<McpServerConfiguration> mcpServers = [];
        IReadOnlyList<string>? mcpServersWithheldSecrets = null;
        var project = await db.Projects.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == projectId, ct);
        if (project is null)
            return Result.Failure<HarnessTokenDto>("The harness project no longer exists.", ErrorKind.Forbidden);
        var externalGrants = (allowedMcpTools ?? [])
            .Where(tool => tool.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var mayUseExternalMcp = work.Kind == WorkstationCommandKind.ChatPrompt
            || (work.Kind == WorkstationCommandKind.RunPipelineSession && externalGrants.Length > 0);
        if (work.Kind == WorkstationCommandKind.RunPipelineSession
            && externalGrants.Length > 0
            && string.IsNullOrWhiteSpace(project.McpServersCipher))
            return Result.Failure<HarnessTokenDto>(
                "The Actor has external MCP grants but the project MCP configuration is missing.",
                ErrorKind.Forbidden);
        if (mayUseExternalMcp && !string.IsNullOrWhiteSpace(project.McpServersCipher))
        {
            try
            {
                var json = secrets.Open(project.McpServersCipher);
                var configured = JsonSerializer.Deserialize<List<McpServerConfiguration>>(
                    json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
                var configuredServerNames = configured.Select(server => server.Name).ToArray();
                var enabledServers = configured.Where(server => server.Enabled).ToArray();
                var masterSwitchEnabled = TryReadMasterMcpSwitch(device.WorkstationJson);
                var selectedServers = work.Kind == WorkstationCommandKind.ChatPrompt
                    ? enabledServers
                    : enabledServers.Where(server => McpServerGrantPolicy.IsGrantedToServer(
                        server.Name, configuredServerNames, externalGrants)).ToArray();

                if (work.Kind == WorkstationCommandKind.RunPipelineSession && externalGrants.Length > 0)
                {
                    if (!masterSwitchEnabled)
                        return Result.Failure<HarnessTokenDto>(
                            "The workstation-wide AllowProjectMcpServers switch is off. External MCP credentials were not issued.",
                            ErrorKind.Forbidden);

                    foreach (var grant in externalGrants)
                    {
                        if (!selectedServers.Any(server => McpServerGrantPolicy.IsGrantedToServer(
                            server.Name, configuredServerNames, [grant])))
                            return Result.Failure<HarnessTokenDto>(
                                $"Actor MCP grant '{grant}' no longer matches an enabled project server. Recreate the subtask before retrying.",
                                ErrorKind.Forbidden);
                    }
                }

                var issuedServers = new List<McpServerConfiguration>(selectedServers.Length);
                var withheldServers = new List<string>();
                foreach (var server in selectedServers)
                {
                    _ = ProjectMcpApprovalFingerprint.WithoutEndpointCredentials(
                        server, out var endpointValueWithheld);
                    if (endpointValueWithheld)
                    {
                        if (work.Kind == WorkstationCommandKind.RunPipelineSession)
                            return Result.Failure<HarnessTokenDto>(
                                $"Actor MCP server '{server.Name}' has a legacy endpoint containing user-info, a query string, a fragment, or an invalid URL. Remove those URL components in project settings before retrying; URL credentials are not issued to Actor sessions.",
                                ErrorKind.Forbidden);

                        var safeEndpointServer = ProjectMcpApprovalFingerprint.WithoutSecretValues(server, out _);
                        issuedServers.Add(safeEndpointServer);
                        withheldServers.Add(server.Name);
                        continue;
                    }

                    var descriptor = ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(projectId, server);
                    var approved = masterSwitchEnabled
                        && ProjectMcpApprovalFingerprint.IsReportedApproved(
                            device.WorkstationJson, projectId, server.Name, descriptor);

                    if (work.Kind == WorkstationCommandKind.RunPipelineSession && !approved)
                        return Result.Failure<HarnessTokenDto>(
                            $"MCP server '{server.Name}' is no longer reported as locally approved by this workstation. Approve it locally and retry the Actor.",
                            ErrorKind.Forbidden);

                    if (approved)
                    {
                        issuedServers.Add(server);
                        continue;
                    }

                    var safeServer = ProjectMcpApprovalFingerprint.WithoutSecretValues(server, out var withheld);
                    issuedServers.Add(safeServer);
                    if (withheld)
                        withheldServers.Add(server.Name);
                }

                mcpServers = issuedServers;
                mcpServersWithheldSecrets = withheldServers.Count > 0 ? withheldServers : null;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
            {
                return Result.Failure<HarnessTokenDto>("The project's MCP configuration cannot be decrypted. Reconfigure its MCP servers before starting a harness session.");
            }
        }


        var rawToken = "bcn_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var tokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        var tokenPrefix = rawToken[..Math.Min(8, rawToken.Length)];
        var tokenCapabilities = HarnessApiTokenCapabilities.For(work.Kind);
        var tokenRow = ApiToken.Create(
            $"harness:{work.Id:N}",
            tokenHash,
            tokenPrefix,
            projectId,
            tokenCapabilities,
            leaseExpiresAt,
            device.UserId,
            ApiTokenClientKind.Harness,
            deviceId,
            work.Id);

        // Bind token issuance to the active Project row and exact runtime row. Runtime
        // revocation takes the runtime lock before querying/revoking command credentials,
        // so a concurrent detach cannot miss a token that is being issued at the same time.
        var tokenTenant = new TenantContext();
        tokenTenant.Assign(projectId, null, unscoped: false);
        await using var tokenDb = dbFactory.CreateDbContext(tokenTenant);
        var strategy = tokenDb.Database.CreateExecutionStrategy();
        var persisted = await strategy.ExecuteAsync(async () =>
        {
            tokenDb.ChangeTracker.Clear();
            await using var transaction = await tokenDb.Database.BeginTransactionAsync(ct);
            if (!await ProjectRuntimeMutationGate.TryLockActiveProjectAsync(tokenDb, projectId, ct))
            {
                await transaction.RollbackAsync(ct);
                return false;
            }

            var locked = await tokenDb.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId && runtime.DeviceId == deviceId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(runtime => runtime.LocalRoot, runtime => runtime.LocalRoot), ct);
            if (locked != 1)
            {
                await transaction.RollbackAsync(ct);
                return false;
            }

            tokenDb.ApiTokens.Add(tokenRow);
            await tokenDb.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        });

        if (!persisted)
            return Result.Failure<HarnessTokenDto>(
                "The project is no longer active or the workstation is no longer attached. Reconnect an active project runtime before requesting an agent credential.",
                ErrorKind.Forbidden);

        return Result.Ok(new HarnessTokenDto(
            rawToken, projectId, work.Id, command.Generation, leaseExpiresAt,
            allowedMcpTools, mcpServers, allowedPaths, profileKey, applyPolicy, mcpServersWithheldSecrets, chatTaskId));
    }


    private static bool TryReadMasterMcpSwitch(string? workstationJson)
    {
        if (string.IsNullOrWhiteSpace(workstationJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(workstationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "allowProjectMcpServers", StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.True;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

}
