namespace ProjectBeacon.Cli.Client;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;
using Application.Common;
using Application.Devices;
using Application.Tasks;
using Domain.Enums;
using Domain.Common;

internal interface IDaemonCommandExecutor
{
    Task<(bool Ok, string? Result, string? Error)> ExecuteAsync(WorkstationDaemon.CommandWire command, CancellationToken ct);
}

internal sealed class DaemonCommandExecutor : IDaemonCommandExecutor
{
    private readonly HttpClient _http;
    private readonly ClientModelRuntime _modelRuntime;
    private readonly Func<WorkstationSettings> _loadSettings;
    private readonly IDaemonAgentRuntimeGate _gate;
    private readonly IDaemonModelSync _modelSync;
    private readonly IDaemonChatSession _chat;
    private readonly IDaemonRuntimeState _state;
    private readonly DaemonTiming _timing;
    private readonly GitSyncService _gitSync;
    private readonly RepoPatchApplyService _repoPatchApply = new();

    public DaemonCommandExecutor(
        DaemonDependencies deps,
        IDaemonAgentRuntimeGate gate,
        IDaemonModelSync modelSync,
        IDaemonChatSession chat,
        IDaemonRuntimeState state,
        DaemonTiming timing,
        GitSyncService gitSync)
    {
        _http = deps.Http;
        _modelRuntime = deps.ModelRuntime;
        _loadSettings = deps.LoadSettings;
        _gate = gate;
        _modelSync = modelSync;
        _chat = chat;
        _state = state;
        _timing = timing;
        _gitSync = gitSync;
    }

    public async Task<(bool Ok, string? Result, string? Error)> ExecuteAsync(WorkstationDaemon.CommandWire command, CancellationToken ct)
    {
        try
        {
            var version = CommandEnvelope.NormalizeWireVersion(command.Version);
            if (!version.IsOk)
                return (false, null, version.Error);
            if (!CommandEnvelope.HasValidPayload(command.PayloadJson))
                return (false, null, CommandEnvelope.MalformedPayload);
            var kind = command.Kind;
            var payload = CommandEnvelope.NormalizedPayload(command.PayloadJson);
            if (kind == WorkstationCommandKind.CheckClientUpdate)
                return (true, JsonSerializer.Serialize(await ClientUpdater.CheckAsync(ct)), null);
            if (kind == WorkstationCommandKind.UpdateClient)
            {
                async Task ReportProgressAsync(ClientUpdateProgress progress, CancellationToken token)
                {
                    _state.Publish(status => status with { UpdateProgress = progress });
                    try
                    {
                        using var response = await _http.PostAsJsonAsync(
                            ApiRoutes.CommandProgress(command.Id),
                            new CommandProgressRequest(
                                command.Generation,
                                JsonSerializer.Serialize(progress, DaemonJson.Camel)),
                            token);
                        if (!response.IsSuccessStatusCode)
                            _state.Log($"client update progress report returned HTTP {(int)response.StatusCode}");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _state.Log($"client update progress could not be reported: {ex.Message}");
                    }
                }

                var update = await ClientUpdater.DownloadAndScheduleAsync(ReportProgressAsync, ct);
                return update.UpdateAvailable
                    ? (true, JsonSerializer.Serialize(update), null)
                    : (false, null, "The workstation client is already up to date.");
            }
            if (kind is WorkstationCommandKind.RetiredAgentConfigApply or WorkstationCommandKind.RetiredProviderSync)
                return (false, null, "This legacy external-agent command has been retired; use native agent settings.");

            if (CommandSandbox.IsProjectKind(kind))
            {
                if (string.IsNullOrWhiteSpace(command.LocalRoot))
                    return (false, null, CommandSandbox.RuntimeRequired);
                if (kind == WorkstationCommandKind.GitSync)
                    return await _gitSync.ExecuteAsync(command.LocalRoot, command.ProjectId ?? Guid.Empty, payload, ct);
                if (kind == WorkstationCommandKind.ApplyProposalPatch)
                {
                    async Task ReportPatchProgressAsync(string activity, CancellationToken token)
                    {
                        var snapshot = JsonSerializer.Serialize(new
                        {
                            state = "running",
                            activity,
                            updatedAt = _timing.TimeProvider.GetUtcNow(),
                            forms = Array.Empty<object>()
                        }, DaemonJson.Camel);
                        using var response = await _http.PostAsJsonAsync(
                            ApiRoutes.CommandProgress(command.Id),
                            new CommandProgressRequest(command.Generation, snapshot),
                            token);
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException(
                                $"The server no longer accepts RepoPatch progress (HTTP {(int)response.StatusCode}).");
                    }

                    return await _repoPatchApply.ExecuteAsync(
                        command.LocalRoot, command.ProjectId ?? Guid.Empty, payload, ct, ReportPatchProgressAsync);
                }
                if (kind == WorkstationCommandKind.ChatEnsureSession || kind == WorkstationCommandKind.ChatPrompt)
                {
                    var resolved = WorkspacePath.ResolveInRoot(command.LocalRoot, DaemonPayload.ReadPath(payload), relativeOnly: true);
                    if (!resolved.Success)
                        return (false, null, resolved.Error);
                    if (kind == WorkstationCommandKind.ChatEnsureSession)
                        return await _chat.EnsureAsync(resolved.Value!, payload, ct);

                    AgentHarnessAuthorization? harnessAuthorization = null;
                    if (_gate.Runtime is IBeaconAgentRuntime)
                    {
                        if (_http.BaseAddress is null)
                            return (false, null, "The daemon API base URL is not configured.");

                        Guid? requestedProjectId = null;
                        Guid? requestedTaskId = null;
                        Guid? subtaskId = null;
                        using (var promptDoc = JsonDocument.Parse(payload))
                        {
                            if (promptDoc.RootElement.TryGetProperty("projectId", out var rawProject)
                                && rawProject.ValueKind == JsonValueKind.String
                                && Guid.TryParse(rawProject.GetString(), out var parsedProject)
                                && parsedProject != Guid.Empty)
                                requestedProjectId = parsedProject;
                            if (promptDoc.RootElement.TryGetProperty("taskId", out var rawTask)
                                && rawTask.ValueKind == JsonValueKind.String
                                && Guid.TryParse(rawTask.GetString(), out var parsedTask)
                                && parsedTask != Guid.Empty)
                                requestedTaskId = parsedTask;
                            if (promptDoc.RootElement.TryGetProperty("subtaskId", out var rawSubtask)
                                && rawSubtask.ValueKind == JsonValueKind.String
                                && Guid.TryParse(rawSubtask.GetString(), out var parsedSubtask)
                                && parsedSubtask != Guid.Empty)
                                subtaskId = parsedSubtask;
                        }

                        using var tokenResponse = await _http.PostAsJsonAsync(
                            ApiRoutes.CommandHarnessToken(command.Id),
                            new HarnessTokenRequest(command.Generation),
                            ct);
                        if (!tokenResponse.IsSuccessStatusCode)
                            return (false, null, $"Could not issue the short-lived harness token (HTTP {(int)tokenResponse.StatusCode}).");
                        var token = await tokenResponse.Content.ReadFromJsonAsync<HarnessTokenDto>(ct);
                        if (token is null || string.IsNullOrWhiteSpace(token.Token)
                            || token.ProjectId == Guid.Empty
                            || (requestedProjectId is { } requested && token.ProjectId != requested)
                            || token.CommandId != command.Id
                            || token.Generation != command.Generation
                            || token.ExpiresAt <= _timing.TimeProvider.GetUtcNow().UtcDateTime
                            || token.TaskId != requestedTaskId)
                            return (false, null, "The API returned an invalid, mismatched, or expired harness token.");

                        // Task scope is derived by the API from ChatSession.TaskId, not trusted
                        // from the workstation command payload. The payload is only cross-checked.
                        var taskId = token.TaskId;
                        if (subtaskId is not null && taskId is null)
                            return (false, null, "A subtask-scoped prompt must include its parent task id.");

                        // The API derives project scope from the claimed database command; the client
                        // only cross-checks an optional project id carried in its payload.
                        // The current control plane URL, not the client's frozen BaseAddress:
                        // a connection change while the daemon runs must reach the spawned harness too.
                        harnessAuthorization = new AgentHarnessAuthorization(
                            _state.Snapshot.Url,
                            token.Token,
                            token.ProjectId,
                            taskId,
                            command.Id,
                            command.Generation,
                            resolved.Value!,
                            token.ExpiresAt,
                            subtaskId,
                            null,
                            token.AllowedMcpTools, token.McpServers,
                            AllowProjectMcpServers: _loadSettings().AllowProjectMcpServers,
                            McpServersWithheldSecrets: token.McpServersWithheldSecrets,
                            IsInteractiveChat: true);
                    }

                    return await _chat.PromptAsync(resolved.Value!, payload, harnessAuthorization, ct);
                }
                if (kind == WorkstationCommandKind.RunEvalTurn)
                    return await RunEvalTurnAsync(command, payload, ct);
                if (kind == WorkstationCommandKind.RunReviewCheck)
                {
                    var reviewSettings = _loadSettings();
                    if (WorkstationWorkspaceMode.UsesTaskBranches(reviewSettings.WorkspaceMode))
                    {
                        if (command.ProjectId is not { } reviewProjectId || reviewProjectId == Guid.Empty)
                            return (false, null, "Review proof requires a project-scoped command.");
                        var reviewAction = await WorkstationEval.RunReviewCheckAsync(
                            command.LocalRoot, payload, reviewProjectId, reviewSettings.WorktreeRoot, ct);
                        if (!reviewAction.Success)
                            return (false, null, reviewAction.Error);
                        return (true, reviewAction.Value, null);
                    }

                    // Snapshot remains the default until phase 5. Keep existing review checks
                    // usable there, but this legacy result intentionally contains no checked
                    // task-branch SHA/tree and therefore cannot authorize a landing.
                    var snapshotReview = WorkstationEval.RunReviewCheck(command.LocalRoot, payload, ct);
                    if (!snapshotReview.Success)
                        return (false, null, snapshotReview.Error);
                    return (true, snapshotReview.Value, null);
                }
                if (kind == WorkstationCommandKind.ReleasePrepare)
                {
                    var releaseResult = await ReleasePrepareExecutor.ExecuteAsync(
                        command.LocalRoot, command.ProjectId ?? Guid.Empty, payload, ct);
                    return releaseResult.Ok
                        ? (true, releaseResult.Result, null)
                        : (false, releaseResult.Result, releaseResult.Error);
                }
                if (kind == WorkstationCommandKind.PublishRelease)
                {
                    var publication = await ReleasePublishExecutor.ExecuteAsync(
                        command.LocalRoot, command.ProjectId ?? Guid.Empty, payload, ct);
                    return publication.Ok
                        ? (true, publication.Result, null)
                        : (false, publication.Result, publication.Error);
                }
                if (kind == WorkstationCommandKind.GitLand)
                {
                    var landingSettings = _loadSettings();
                    var landing = await GitLandExecutor.ExecuteAsync(
                        command.LocalRoot,
                        command.ProjectId ?? Guid.Empty,
                        payload,
                        landingSettings,
                        ct);
                    return landing.Ok
                        ? (true, landing.Result, null)
                        : (false, landing.Result, landing.Error);
                }
                if (kind == WorkstationCommandKind.RunPipelineSession)
                    return await RunPipelineSessionAsync(command, payload, ct);

                var projectAction = kind switch
                {
                    WorkstationCommandKind.InitProject => WorkstationSetup.InitProject(command.LocalRoot, payload),
                    _ => null
                };
                if (projectAction is not null)
                    return projectAction.Success ? (true, projectAction.Value, null) : (false, null, projectAction.Error);
            }
            if (kind == WorkstationCommandKind.ChatAbort)
                return await _chat.AbortAsync(payload, ct);
            if (kind == WorkstationCommandKind.ChatSwitchAgent)
                return await _chat.SwitchAgentAsync(payload, ct);
            if (kind == WorkstationCommandKind.ChatReplyForm)
                return await _chat.ReplyFormAsync(payload, ct);
            if (kind == WorkstationCommandKind.ReloadProxy)
            {
                await _modelSync.RunLockedAsync(() => _modelRuntime.ReloadAsync(ct), ct);
                return (true, JsonSerializer.Serialize(_modelRuntime.StatusWire()), null);
            }
            if (kind == WorkstationCommandKind.UnloadProxy)
            {
                await _modelSync.RunLockedAsync(() => _modelRuntime.UnloadAsync(ct), ct);
                return (true, JsonSerializer.Serialize(_modelRuntime.StatusWire()), null);
            }
            if (kind == WorkstationCommandKind.SwapModel)
            {
                var name = DaemonPayload.ExtractSwapName(DaemonPayload.ReadModelName(payload));
                await _modelSync.RunLockedAsync(() => _modelRuntime.EnsureModelReadyAsync(name, ct), ct);
                return (true, JsonSerializer.Serialize(_modelRuntime.StatusWire()), null);
            }
            if (kind == WorkstationCommandKind.ReconcileDesired)
                return await ReconcileDesiredAsync(payload, ct);
            if (kind == WorkstationCommandKind.ProviderReadinessProbe)
            {
                var probeResult = await WorkstationReadinessProbe.ProbeAsync(_http, payload, ct);
                return (true, probeResult, null);
            }
            if (kind == WorkstationCommandKind.DiscoverModels)
            {
                var discovered = await WorkstationModelDiscovery.DiscoverAsync(_http, payload, ct);
                return (true, discovered, null);
            }
            var settings = _loadSettings();
            var sandboxed = kind switch
            {
                WorkstationCommandKind.ListDir => WorkstationBrowse.ListDir(DaemonPayload.BrowseRoot(settings, payload), DaemonPayload.ReadPath(payload)),
                WorkstationCommandKind.ScanGguf => WorkstationBrowse.ScanGguf(settings.ModelsRoot ?? "", DaemonPayload.ReadPath(payload)),
                _ => null
            };
            if (sandboxed is not null)
            {
                if (!sandboxed.Success)
                    return (false, null, sandboxed.Error);
                return (true, sandboxed.Value, null);
            }

            string result = kind switch
            {
                WorkstationCommandKind.Probe => WorkstationProbe.ProbeJson(_modelRuntime.StatusWire()),
                WorkstationCommandKind.SaveWorkstation => WorkstationSetup.SaveWorkstation(payload),
                WorkstationCommandKind.Install => WorkstationSetup.Install(payload),
                _ => throw new InvalidOperationException($"Unknown command {kind}.")
            };
            return (true, result, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }


    private async Task<(bool Ok, string? Result, string? Error)> RunEvalTurnAsync(
        WorkstationDaemon.CommandWire command,
        string payload,
        CancellationToken ct)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var requestedRuntime = root.TryGetProperty("runtime", out var runtimeElement)
            && runtimeElement.ValueKind == JsonValueKind.String
                ? runtimeElement.GetString()?.Trim().ToLowerInvariant()
                : "native";
        if (requestedRuntime is not ("native" or "maf"))
            return (false, null, "Eval requires the Native or MAF workstation runtime.");
        if (string.IsNullOrWhiteSpace(command.LocalRoot))
            return (false, null, CommandSandbox.RuntimeRequired);
        if (_gate.Runtime is not IBeaconAgentRuntime runtime)
            return (false, null, "The selected workstation runtime does not support Beacon harness execution.");
        if (!string.Equals(runtime.RuntimeId, requestedRuntime, StringComparison.Ordinal))
            return (false, null,
                $"Eval is pinned to '{requestedRuntime}', but the active workstation runtime is '{runtime.RuntimeId}'. Restart the workstation client after changing its runtime.");
        if (_http.BaseAddress is null)
            return (false, null, "The daemon API base URL is not configured.");

        var taskId = ReadGuid(root, "taskId");
        var evalRunId = ReadGuid(root, "evalRunId");
        if (taskId == Guid.Empty || evalRunId == Guid.Empty)
            return (false, null, "Eval requires taskId and evalRunId.");

        using var tokenResponse = await _http.PostAsJsonAsync(
            ApiRoutes.CommandHarnessToken(command.Id),
            new HarnessTokenRequest(command.Generation),
            ct);
        if (!tokenResponse.IsSuccessStatusCode)
            return (false, null, $"Could not issue the short-lived eval harness token (HTTP {(int)tokenResponse.StatusCode}).");
        var token = await tokenResponse.Content.ReadFromJsonAsync<HarnessTokenDto>(ct);
        if (token is null
            || string.IsNullOrWhiteSpace(token.Token)
            || token.ProjectId == Guid.Empty
            || token.CommandId != command.Id
            || token.Generation != command.Generation
            || token.ExpiresAt <= _timing.TimeProvider.GetUtcNow().UtcDateTime)
            return (false, null, "The API returned an invalid or expired eval harness token.");

        var authorization = new AgentHarnessAuthorization(
            _state.Snapshot.Url,
            token.Token,
            token.ProjectId,
            taskId,
            command.Id,
            command.Generation,
            Path.GetFullPath(command.LocalRoot),
            token.ExpiresAt,
            null,
            "Eval",
            token.AllowedMcpTools,
            token.McpServers);

        var evalAction = await WorkstationEval.RunEvalTurnAsync(
            command.LocalRoot,
            payload,
            runtime,
            _timing.ChatPollInterval,
            _timing.ChatIdleTimeout,
            _timing.ChatMaxDuration,
            ct,
            authorization);
        if (!evalAction.Success)
            return (false, null, evalAction.Error);
        return (true, evalAction.Value, null);
    }

    private async Task<(bool Ok, string? Result, string? Error)> RunPipelineSessionAsync(
        WorkstationDaemon.CommandWire command,
        string payload,
        CancellationToken ct)
    {
        if (_gate.Runtime is not IBeaconAgentRuntime runtime)
            return (false, null, "The selected workstation runtime does not support pipeline execution.");

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var projectId = ReadGuid(root, "projectId");
        var taskId = ReadGuid(root, "taskId");
        var pipelineRole = root.TryGetProperty("role", out var roleValue) && roleValue.ValueKind == JsonValueKind.String
            ? roleValue.GetString()?.Trim().ToLowerInvariant() switch
            {
                "planner" => "Planner",
                "actor" => "Actor",
                "review" => "Review",
                _ => null
            }
            : null;
        var rawSubtaskId = ReadGuid(root, "subtaskId");
        Guid? subtaskId = rawSubtaskId == Guid.Empty ? null : rawSubtaskId;
        var pipelineSessionId = ReadGuid(root, "sessionId");
        var prompt = root.TryGetProperty("prompt", out var promptValue) ? promptValue.GetString() : null;
        var model = root.TryGetProperty("model", out var modelValue) ? modelValue.GetString() : null;
        var title = root.TryGetProperty("title", out var titleValue) ? titleValue.GetString() : "ProjectBeacon pipeline";
        var reasoningEffort = root.TryGetProperty("reasoningEffort", out var effortValue)
            && effortValue.ValueKind == JsonValueKind.String
                ? BuiltInAgentProfiles.ResolveApiReasoningEffort(effortValue.GetString())
                : null;
        var agentMode = root.TryGetProperty("agentMode", out var modeValue)
            && modeValue.ValueKind == JsonValueKind.String
            && string.Equals(modeValue.GetString(), "plan", StringComparison.OrdinalIgnoreCase)
                ? "plan" : "build";
        var commandsEnabled = !root.TryGetProperty("commandsEnabled", out var commandsValue)
            || commandsValue.ValueKind != JsonValueKind.False;
        var reportsDiff = !root.TryGetProperty("reportsDiff", out var reportsDiffValue)
            || reportsDiffValue.ValueKind != JsonValueKind.False;
        var contextLimit = root.TryGetProperty("contextLimit", out var limitValue)
            && limitValue.ValueKind == JsonValueKind.Number
            && limitValue.TryGetInt32(out var parsedLimit)
            && parsedLimit > 0
                ? parsedLimit
                : (int?)null;

        if (projectId == Guid.Empty || taskId == Guid.Empty || pipelineSessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(prompt) || string.IsNullOrWhiteSpace(model))
            return (false, null, "Pipeline command requires projectId, taskId, sessionId, model, and prompt.");
        if (pipelineRole is null)
            return (false, null, "Pipeline command requires role Planner, Actor, or Review.");
        if (string.Equals(pipelineRole, "Actor", StringComparison.Ordinal) && subtaskId is null)
            return (false, null, "Actor pipeline sessions require subtaskId.");
        if (!string.Equals(pipelineRole, "Actor", StringComparison.Ordinal) && subtaskId is not null)
            return (false, null, "Only Actor pipeline sessions may include subtaskId.");
        if (subtaskId is not null && taskId == Guid.Empty)
            return (false, null, "A subtask-scoped pipeline session must include its parent task id.");
        if (_http.BaseAddress is null)
            return (false, null, "The daemon API base URL is not configured.");
        if (string.IsNullOrWhiteSpace(command.LocalRoot))
            return (false, null, CommandSandbox.RuntimeRequired);

        if (!WorkstationCommandPayloads.TryReadPipelineSession(payload, out var pinnedScope))
            return (false, null, "Pipeline command has an invalid or unsupported runtime pin.");

        if (!string.Equals(runtime.RuntimeId, pinnedScope.Runtime, StringComparison.Ordinal))
            return (false, null,
                $"Pipeline is pinned to '{pinnedScope.Runtime}', but the active workstation runtime is '{runtime.RuntimeId}'. Restart the workstation client after changing its runtime.");

        var readiness = await runtime.EnsureReadyAsync(command.LocalRoot, ct);
        if (!readiness.Ready)
            return (false, null, readiness.Error ?? "The selected agent runtime is not ready.");

        var originalProjectRoot = readiness.WorkingDirectory ?? Path.GetFullPath(command.LocalRoot);
        var workstationSettings = _loadSettings();
        if (model.StartsWith("beacon-local/", StringComparison.OrdinalIgnoreCase))
        {
            // A heartbeat sync can be deferred while another generation owns the model runtime.
            // Pipeline roles wait for that generation and verify the exact engine-qualified key
            // before creating a worktree or asking the control plane for a harness token.
            var runtimeKey = model["beacon-local/".Length..];
            _state.Log($"pipeline local model runtime sync requested for {runtimeKey}");
            if (!await _modelSync.SyncAndVerifyLocalModelAsync(workstationSettings, runtimeKey, ct))
                return (false, null,
                    $"The selected local model '{runtimeKey}' is not available in the synchronized workstation runtime. Check the backend configuration and retry.");
        }

        IAgentSessionWorktree sessionWorktree;
        if (WorkstationWorkspaceMode.UsesTaskBranches(workstationSettings.WorkspaceMode))
        {
            using var bootstrapResponse = await _http.GetAsync(
                $"v1/devices/me/tasks/{taskId:D}/workspace-bootstrap", ct);
            if (!bootstrapResponse.IsSuccessStatusCode)
                return (false, null,
                    $"Beacon refused to authorize the task workspace base (HTTP {(int)bootstrapResponse.StatusCode}).");
            var bootstrap = await bootstrapResponse.Content.ReadFromJsonAsync<DeviceTaskWorkspaceBootstrapDto>(ct);
            if (bootstrap is null || bootstrap.ProjectId != projectId || bootstrap.TaskId != taskId)
                return (false, null, "Beacon returned an invalid task workspace bootstrap response.");
            if (bootstrap.IsHotfix
                && (bootstrap.SourceReleaseId is null
                    || string.IsNullOrWhiteSpace(bootstrap.BaseBranch)
                    || string.IsNullOrWhiteSpace(bootstrap.BaseSha)))
                return (false, null, "Beacon returned incomplete Hotfix base evidence; refusing to use the local checkout.");
            if (!bootstrap.IsHotfix
                && (bootstrap.SourceReleaseId is not null || bootstrap.BaseBranch is not null || bootstrap.BaseSha is not null))
                return (false, null, "Beacon returned unexpected base overrides for an ordinary task.");

            var createdTaskWorktree = await AgentTaskWorktree.CreateAsync(
                originalProjectRoot, projectId, taskId, workstationSettings.WorktreeRoot, ct,
                bootstrap.BaseBranch, bootstrap.BaseSha);
            if (createdTaskWorktree.Worktree is null)
                return (false, null, createdTaskWorktree.Error ?? "Could not create the persistent task worktree.");
            sessionWorktree = createdTaskWorktree.Worktree;
            if (!string.IsNullOrWhiteSpace(createdTaskWorktree.Warning))
                _state.Log("task branch workspace warning: " + createdTaskWorktree.Warning);
        }
        else
        {
            var createdSnapshot = await AgentSessionWorktree.CreateAsync(originalProjectRoot, pipelineSessionId, ct);
            if (createdSnapshot.Workspace is null)
                return (false, null, createdSnapshot.Error ?? "Could not create an isolated agent worktree.");
            sessionWorktree = createdSnapshot.Workspace;
        }
        await using var worktreeLifetime = sessionWorktree;

        using var tokenResponse = await _http.PostAsJsonAsync(
            ApiRoutes.CommandHarnessToken(command.Id),
            new HarnessTokenRequest(command.Generation),
            ct);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            var detail = await ReadResponseDetailAsync(tokenResponse, ct);
            return (false, null,
                $"Could not issue the short-lived harness token (HTTP {(int)tokenResponse.StatusCode}){FormatResponseDetail(detail)}.");
        }
        var token = await tokenResponse.Content.ReadFromJsonAsync<HarnessTokenDto>(ct);
        if (token is null || string.IsNullOrWhiteSpace(token.Token)
            || token.ProjectId != projectId
            || token.CommandId != command.Id
            || token.Generation != command.Generation
            || token.ExpiresAt <= _timing.TimeProvider.GetUtcNow().UtcDateTime)
            return (false, null, "The API returned an invalid or expired harness token.");

        var authorization = new AgentHarnessAuthorization(
            _state.Snapshot.Url,
            token.Token,
            token.ProjectId,
            taskId,
            command.Id,
            command.Generation,
            sessionWorktree.WorkingDirectory,
            token.ExpiresAt,
            subtaskId,
            pipelineRole,
            token.AllowedMcpTools, token.McpServers,
            sessionWorktree.ProjectRoot,
            IsolatedWorkspace: true,
            CommandsEnabled: commandsEnabled,
            RepositoryBaseSynced: sessionWorktree is AgentSessionWorktree snapshotWorkspace
                ? snapshotWorkspace.AdvanceSnapshotBaseline
                : null,
            GitWorkspace: sessionWorktree is AgentTaskWorktree branchWorkspace
                ? new AgentGitWorkspaceAuthorization(
                    branchWorkspace.RepositoryRoot,
                    branchWorkspace.RecoveryPath,
                    branchWorkspace.BranchName,
                    branchWorkspace.BaseBranch,
                    branchWorkspace.BaseSha)
                : null,
            AllowProjectMcpServers: workstationSettings.AllowProjectMcpServers,
            McpServersWithheldSecrets: token.McpServersWithheldSecrets);
        var externalSessionId = await runtime.CreateSessionAsync(title ?? "ProjectBeacon pipeline", ct);
        await runtime.SwitchAgentAsync(externalSessionId, agentMode, ct);
        var pipelineMaxMinutes = Math.Clamp(workstationSettings.PipelineTurnTimeoutMinutes, 15, 60);
        var pipelineIdleMinutes = Math.Clamp(workstationSettings.PipelineIdleTimeoutMinutes, 1, Math.Min(30, pipelineMaxMinutes - 1));
        var pipelineIdleTimeout = TimeSpan.FromMinutes(pipelineIdleMinutes);
        var lastProgressAt = _timing.TimeProvider.GetUtcNow().UtcDateTime;
        string? lastProgressSignature = null;
        string? timeoutReason = null;
        var awaitingUser = false;
        string? branchCommitSha = null;

        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turnCts.CancelAfter(TimeSpan.FromMinutes(pipelineMaxMinutes));

        async Task<bool> PublishActivityAsync(
            string state,
            AgentTurnStatus? turnStatus,
            CancellationToken tokenCt,
            bool terminal = false)
        {
            var collected = new List<AgentMessagePart>();
            await foreach (var part in runtime.StreamPartsAsync(externalSessionId, tokenCt))
            {
                // Publish the same reasoning, tool and text events used by the chat transcript.
                // Clip each entry and keep the snapshot bounded to stay below the progress API limit.
                if (string.Equals(part.Role, "user", StringComparison.OrdinalIgnoreCase))
                    continue;
                collected.Add(part with
                {
                    Body = ClipActivityText(part.Body, 2000)!,
                    ToolInput = ClipActivityText(part.ToolInput, 1000),
                    ToolResult = ClipActivityText(part.ToolResult, 1500)
                });
            }
            var parts = collected.TakeLast(20).Select(part => new
            {
                role = part.Role,
                kind = part.Kind,
                body = part.Body,
                externalId = part.ExternalId,
                tool = part.Tool,
                toolStatus = part.ToolStatus,
                toolInput = part.ToolInput,
                toolResult = part.ToolResult,
                durationMs = part.DurationMs,
                complete = part.Complete
            }).ToArray();

            IReadOnlyList<AgentRuntimeForm> forms = _gate.Runtime is IAgentRuntimeCapabilities capabilities && capabilities.SupportsForms
                ? await capabilities.ListPendingFormsAsync(externalSessionId, tokenCt)
                : Array.Empty<AgentRuntimeForm>();
            var formItems = forms.Select(form =>
            {
                JsonNode? fields = null;
                try { fields = JsonNode.Parse(form.FieldsJson); } catch (JsonException) { }
                return new
                {
                    id = form.Id,
                    title = form.Title,
                    metadata = form.Metadata,
                    fields = fields ?? new JsonArray()
                };
            }).ToArray();

            // Runtime telemetry (context compaction, overflow recovery) is bounded, clipped, and
            // deliberately excluded from the progress signature: it explains the turn, it is not
            // proof that the turn is alive.
            IReadOnlyList<AgentHarnessTelemetryEvent> harnessEvents =
                _gate.Runtime is IAgentHarnessTelemetry telemetry
                    ? await telemetry.ReadHarnessEventsAsync(externalSessionId, tokenCt)
                    : Array.Empty<AgentHarnessTelemetryEvent>();
            var harnessEventItems = harnessEvents.TakeLast(8).Select(entry => new
            {
                kind = entry.Kind,
                message = ClipActivityText(entry.Message, 300),
                recordedAt = entry.RecordedAt
            }).ToArray();

            ProjectBeacon.Domain.Common.PipelineActivityUsageV1? usageSnapshot = null;
            try
            {
                var usage = await runtime.ReadUsageAsync(externalSessionId, tokenCt);
                if (usage.PromptTokens > 0 || usage.CompletionTokens > 0)
                {
                    usageSnapshot = new ProjectBeacon.Domain.Common.PipelineActivityUsageV1(
                        Math.Max(0, usage.PromptTokens),
                        Math.Max(0, usage.CompletionTokens),
                        Math.Max(0, usage.AssistantMessages),
                        double.IsFinite(usage.GenerationSeconds) ? Math.Max(0, usage.GenerationSeconds) : 0);
                }
            }
            catch (OperationCanceledException) when (tokenCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _state.Log($"pipeline usage sample unavailable ({exception.GetType().Name})");
            }

            // A human question is a durable pause, not an idle agent. Suspend both idle and
            // absolute turn timeouts while the form remains pending; resume the cap after reply.
            if (forms.Count > 0)
            {
                lastProgressAt = _timing.TimeProvider.GetUtcNow().UtcDateTime;
                if (!awaitingUser)
                {
                    awaitingUser = true;
                    turnCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
            else if (awaitingUser)
            {
                awaitingUser = false;
                lastProgressAt = _timing.TimeProvider.GetUtcNow().UtcDateTime;
                turnCts.CancelAfter(TimeSpan.FromMinutes(pipelineMaxMinutes));
            }

            // Ignore elapsed-duration counters: only transcript/tool/form changes count
            // as progress, so a stuck tool cannot keep the turn alive indefinitely.
            var progressSignature = JsonSerializer.Serialize(new
            {
                parts = collected.Select(part => new
                {
                    part.Role,
                    part.Kind,
                    BodyLength = part.Body?.Length,
                    BodyTail = part.Body is { Length: > 256 } body ? body[^256..] : part.Body,
                    part.ExternalId,
                    part.Tool,
                    part.ToolStatus,
                    ToolInputLength = part.ToolInput?.Length,
                    ToolInputTail = part.ToolInput is { Length: > 128 } input ? input[^128..] : part.ToolInput,
                    ToolResultLength = part.ToolResult?.Length,
                    ToolResultTail = part.ToolResult is { Length: > 128 } result ? result[^128..] : part.ToolResult,
                    part.Complete
                }),
                forms = formItems
            });
            var madeProgress = !string.Equals(progressSignature, lastProgressSignature, StringComparison.Ordinal);
            if (madeProgress)
            {
                lastProgressSignature = progressSignature;
                lastProgressAt = _timing.TimeProvider.GetUtcNow().UtcDateTime;
            }

            var latest = collected.LastOrDefault();
            var activity = state == "conflict"
                ? "Patch conflict: agent changes could not be applied to the current project. The isolated worktree was preserved for recovery."
                : forms.Count > 0
                    ? "Waiting for your answer"
                : latest?.Kind == "reasoning" && !string.IsNullOrWhiteSpace(latest.Body)
                    ? $"Thinking: {ClipActivityText(latest.Body, 280)}"
                    : latest?.Kind == "tool"
                        ? $"Using {latest.Tool ?? "a tool"}"
                        : latest?.Kind == "text" && !string.IsNullOrWhiteSpace(latest.Body)
                            ? ClipActivityText(latest.Body, 280)
                            : state == "completed" ? "Stage completed"
                            : state == "failed" ? "Stage failed"
                            : "Agent is working";

            var snapshot = JsonSerializer.Serialize(new
            {
                sessionId = pipelineSessionId,
                externalSessionId,
                state = forms.Count > 0 ? "waiting-for-user" : state,
                activity,
                finish = turnStatus?.Finish,
                error = turnStatus?.Error,
                updatedAt = _timing.TimeProvider.GetUtcNow(),
                parts,
                forms = formItems,
                harnessEvents = harnessEventItems,
                usage = usageSnapshot
            }, DaemonJson.Camel);

            try
            {
                using var response = await _http.PostAsJsonAsync(
                    ApiRoutes.CommandProgress(command.Id),
                    new CommandProgressRequest(command.Generation, snapshot),
                    tokenCt);
                if (!response.IsSuccessStatusCode)
                {
                    var detail = await ReadResponseDetailAsync(response, tokenCt);
                    var responseDetail = FormatResponseDetail(detail);
                    _state.Log($"pipeline activity report returned HTTP {(int)response.StatusCode}{responseDetail}");
                    // A terminal snapshot is best-effort: the API may already have closed
                    // the pipeline session (for example, after an Actor reports its result or
                    // an operator cancels it). Never replace the actual agent outcome with a
                    // secondary failure to publish that final snapshot.
                    if (!terminal && (response.StatusCode is System.Net.HttpStatusCode.Conflict
                        or System.Net.HttpStatusCode.NotFound
                        or System.Net.HttpStatusCode.Unauthorized
                        or System.Net.HttpStatusCode.Forbidden))
                    {
                        timeoutReason = $"The server no longer accepts progress for this pipeline command (HTTP {(int)response.StatusCode}){responseDetail}; its session was cancelled or is no longer authorized.";
                        turnCts.Cancel();
                        tokenCt.ThrowIfCancellationRequested();
                    }
                }
            }
            catch (HttpRequestException ex) when (!tokenCt.IsCancellationRequested)
            {
                // Activity snapshots are telemetry, not the result channel. A brief control-plane
                // network interruption must not abort the local agent turn; the next poll retries
                // the snapshot, and final command completion remains authoritative.
                _state.Log($"pipeline activity report could not reach Beacon ({ex.GetType().Name}): {ex.Message}; continuing the agent turn");
            }
            catch (OperationCanceledException ex) when (!tokenCt.IsCancellationRequested)
            {
                // HttpClient timeouts surface as OperationCanceledException even though the
                // pipeline command itself is still active. Do not confuse that request timeout
                // with cancellation of the agent turn (which cancels tokenCt).
                _state.Log($"pipeline activity report timed out ({ex.GetType().Name}); continuing the agent turn");
            }
            return madeProgress;
        }

        async Task<(bool Success, string? Error, string? DiffArtifactError)> ApplyWorktreeChangesAsync(CancellationToken applyCt)
        {
            string? diffArtifact = null;
            string? diffArtifactError = null;
            if (subtaskId is not null && reportsDiff)
            {
                try
                {
                    diffArtifact = await sessionWorktree.BuildDiffArtifactAsync(applyCt);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    diffArtifactError = $"diff generation failed ({ex.GetType().Name})";
                    _state.Log($"pipeline diff artifact could not be generated: {ex.Message}");
                }
            }

            (bool Success, string? Error) applied;
            try
            {
                var commitMessage = subtaskId is { } commitSubtaskId
                    ? $"ProjectBeacon: complete task {taskId:N} subtask {commitSubtaskId:N}"
                    : $"ProjectBeacon: complete task {taskId:N} {pipelineRole.ToLowerInvariant()}";
                var completion = await sessionWorktree.CompleteChangesAsync(commitMessage, applyCt);
                applied = (completion.Success, completion.Error);
                branchCommitSha = completion.CommitSha;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sessionWorktree.Preserve();
                var error = $"Could not apply the isolated worktree patch ({ex.GetType().Name}): {ex.Message}";
                try
                {
                    var currentStatus = await runtime.GetTurnStatusAsync(externalSessionId, CancellationToken.None);
                    await PublishActivityAsync("conflict", currentStatus, CancellationToken.None, terminal: true);
                }
                catch { }
                return (false, error, null);
            }
            if (!applied.Success)
            {
                sessionWorktree.Preserve();
                try
                {
                    var currentStatus = await runtime.GetTurnStatusAsync(externalSessionId, CancellationToken.None);
                    await PublishActivityAsync("conflict", currentStatus, CancellationToken.None, terminal: true);
                }
                catch { }
                return (false, applied.Error ?? "Could not apply isolated agent changes.", null);
            }

            if (subtaskId is not null && reportsDiff && !string.IsNullOrWhiteSpace(diffArtifact)
                && !diffArtifact.Contains("(No text changes.)", StringComparison.Ordinal))
            {
                try
                {
                    var stored = await StoreSubtaskDiffArtifactAsync(
                        taskId, subtaskId.Value, diffArtifact, token.Token, applyCt);
                    if (!stored.Success)
                        diffArtifactError = stored.Error;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    diffArtifactError = $"workspace write failed ({ex.GetType().Name})";
                }
                if (diffArtifactError is not null)
                    _state.Log("pipeline diff artifact was not stored: " + diffArtifactError);
            }

            return (true, null, diffArtifactError);
        }

        async Task<(bool Done, bool Applied, string? Error, string? DiffArtifactError)> RecoverReportedDoneAfterFailureAsync()
        {
            if (!string.Equals(pipelineRole, "Actor", StringComparison.Ordinal)
                || subtaskId is not { } completedSubtaskId
                || !await IsSubtaskReportedDoneAsync(taskId, completedSubtaskId, token.Token, CancellationToken.None))
                return (false, false, null, null);

            try
            {
                var apply = await ApplyWorktreeChangesAsync(CancellationToken.None);
                return (true, apply.Success, apply.Error, apply.DiffArtifactError);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sessionWorktree.Preserve();
                return (true, false, $"The Actor reported Done, but worktree recovery failed ({ex.GetType().Name}): {ex.Message}", null);
            }
        }

        async Task<(bool Success, string? Result, string? Error, bool Done)> CompleteRecoveredActorAsync()
        {
            var recovered = await RecoverReportedDoneAfterFailureAsync();
            if (!recovered.Done)
                return (false, null, null, false);
            if (!recovered.Applied)
                return (false, null, (recovered.Error ?? "The Actor reported Done, but its worktree could not be applied.")
                    + $" Agent worktree preserved at {sessionWorktree.RecoveryPath}.", true);

            AgentTurnStatus? recoveredStatus = null;
            AgentSessionUsage? recoveredUsage = null;
            try { recoveredStatus = await runtime.GetTurnStatusAsync(externalSessionId, CancellationToken.None); } catch { }
            try { recoveredUsage = await runtime.ReadUsageAsync(externalSessionId, CancellationToken.None); } catch { }

            return (true, JsonSerializer.Serialize(new
            {
                pipelineSessionId,
                externalSessionId,
                finish = recoveredStatus?.Finish ?? "reported_done",
                serverReportedDone = true,
                recoveredAfterTurnError = true,
                diffRef = reportsDiff ? $"diff/{subtaskId!.Value:N}" : null,
                commitSha = branchCommitSha,
                recovered.DiffArtifactError,
                PromptTokens = recoveredUsage?.PromptTokens ?? 0,
                CompletionTokens = recoveredUsage?.CompletionTokens ?? 0,
                AssistantMessages = recoveredUsage?.AssistantMessages ?? 0
            }), null, true);
        }

        var abortAttempted = false;
        try
        {
            await runtime.SendPromptAsync(
                externalSessionId,
                prompt,
                model,
                turnCts.Token,
                new AgentPromptControls(null, reasoningEffort, null)
                {
                    ContextLimit = contextLimit,
                    HarnessAuthorization = authorization,
                    SystemPromptAddition = sessionWorktree.BuildEnvironmentContract()
                });

            AgentTurnStatus? status;
            do
            {
                await PublishActivityAsync("running", null, turnCts.Token);
                if (!awaitingUser && _timing.TimeProvider.GetUtcNow().UtcDateTime - lastProgressAt >= pipelineIdleTimeout)
                {
                    timeoutReason = $"The pipeline agent turn made no progress for {pipelineIdleMinutes} minutes.";
                    turnCts.Cancel();
                    turnCts.Token.ThrowIfCancellationRequested();
                }

                await _timing.DelayAsync(_timing.ChatPollInterval, turnCts.Token);
                status = await runtime.GetTurnStatusAsync(externalSessionId, turnCts.Token);
            }
            while (status is null || !status.Ended);

            var usage = await runtime.ReadUsageAsync(externalSessionId, ct);
            var failed = !string.IsNullOrWhiteSpace(status.Error)
                || string.Equals(status.Finish, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status.Finish, "aborted", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(status.Finish);

            var serverReportedDone = string.Equals(pipelineRole, "Actor", StringComparison.Ordinal)
                && subtaskId is { } completedSubtaskId
                && await IsSubtaskReportedDoneAsync(taskId, completedSubtaskId, token.Token, ct);
            await PublishActivityAsync(failed && !serverReportedDone ? "failed" : "completed",
                status, ct, terminal: true);

            // The result tool commits Done before the provider response has necessarily ended.
            // Server-side Done is authoritative, so a later empty/error final response must not
            // discard the Actor's worktree.
            if (failed && !serverReportedDone)
            {
                var failure = status.Error
                    ?? (string.Equals(status.Finish, "aborted", StringComparison.OrdinalIgnoreCase)
                        ? "The pipeline agent turn was aborted."
                        : "The pipeline agent turn failed.");
                sessionWorktree.Preserve();
                return (false, null, failure + $" Agent worktree preserved at {sessionWorktree.RecoveryPath}.");
            }

            var apply = await ApplyWorktreeChangesAsync(ct);
            if (!apply.Success)
                return (false, null, (apply.Error ?? "Could not apply isolated agent changes.")
                    + $" Agent worktree preserved at {sessionWorktree.RecoveryPath}.");

            return (true, JsonSerializer.Serialize(new
            {
                pipelineSessionId,
                externalSessionId,
                finish = status.Finish,
                serverReportedDone,
                diffRef = subtaskId is not null && reportsDiff ? $"diff/{subtaskId.Value:N}" : null,
                commitSha = branchCommitSha,
                diffArtifactError = apply.DiffArtifactError,
                usage.PromptTokens,
                usage.CompletionTokens,
                usage.AssistantMessages
            }), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            abortAttempted = true;
            await runtime.AbortAsync(externalSessionId, CancellationToken.None);
            try { await PublishActivityAsync("failed", null, CancellationToken.None, terminal: true); } catch { }
            var recovered = await CompleteRecoveredActorAsync();
            if (recovered.Success)
                return (true, recovered.Result, null);
            if (recovered.Done)
                return (false, null, recovered.Error);
            sessionWorktree.Preserve();
            return (false, null, (timeoutReason
                ?? $"The pipeline agent turn exceeded the {pipelineMaxMinutes}-minute workstation limit.")
                + $" Agent worktree preserved at {sessionWorktree.RecoveryPath}.");
        }
        catch (OperationCanceledException)
        {
            abortAttempted = true;
            await runtime.AbortAsync(externalSessionId, CancellationToken.None);
            try { await PublishActivityAsync("failed", null, CancellationToken.None, terminal: true); } catch { }
            var recovered = await CompleteRecoveredActorAsync();
            if (recovered.Success)
                return (true, recovered.Result, null);
            if (recovered.Done)
                return (false, null, recovered.Error);
            sessionWorktree.Preserve();
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            abortAttempted = true;
            await runtime.AbortAsync(externalSessionId, CancellationToken.None);
            try { await PublishActivityAsync("failed", null, CancellationToken.None, terminal: true); } catch { }
            var recovered = await CompleteRecoveredActorAsync();
            if (recovered.Success)
                return (true, recovered.Result, null);
            if (recovered.Done)
                return (false, null, recovered.Error);
            sessionWorktree.Preserve();
            return (false, null, $"Pipeline agent failed ({ex.GetType().Name}). Agent worktree preserved at {sessionWorktree.RecoveryPath}.");
        }
        finally
        {
            // AbortAsync already performs and verifies service shutdown after a cancelled
            // turn. Do not retry on disposed process handles and overwrite its confirmation.
            if (!abortAttempted)
            {
                try
                {
                    await runtime.StopServicesAsync(externalSessionId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    sessionWorktree.Preserve();
                    throw new InvalidOperationException(
                        "The Pipeline session cannot be acknowledged because managed service shutdown was not confirmed.",
                        ex);
                }
            }
        }
    }

    private async Task<bool> IsSubtaskReportedDoneAsync(
        Guid taskId, Guid subtaskId, string bearerToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/tasks/{taskId:D}/pipeline");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return false;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!TryGetProperty(document.RootElement, "subtasks", out var subtasks)
                || subtasks.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var item in subtasks.EnumerateArray())
            {
                if (TryGetProperty(item, "id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && Guid.TryParse(id.GetString(), out var candidate)
                    && candidate == subtaskId
                    && TryGetProperty(item, "status", out var state)
                    && state.ValueKind == JsonValueKind.String
                    && string.Equals(state.GetString(), "Done", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            _state.Log("could not confirm Actor subtask result before worktree apply: " + ex.GetType().Name);
        }
        return false;
    }

    private async Task<(bool Success, string? Error)> StoreSubtaskDiffArtifactAsync(
        Guid taskId, Guid subtaskId, string content, string bearerToken, CancellationToken ct)
    {
        var key = $"diff/{subtaskId:N}";
        async Task<HttpResponseMessage> SendAsync(string mode)
        {
            var body = new
            {
                taskId,
                key,
                title = $"Subtask diff {subtaskId.ToString("N")[..8]}",
                @abstract = "Workstation-generated git diff --stat and bounded patch excerpt.",
                content,
                mode
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/tasks/{taskId:D}/workspace")
            {
                Content = System.Net.Http.Json.JsonContent.Create(body)
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
            return await _http.SendAsync(request, ct);
        }

        using var create = await SendAsync("create");
        if (create.IsSuccessStatusCode)
            return (true, null);
        if (create.StatusCode != System.Net.HttpStatusCode.Conflict)
            return (false, $"workspace write returned HTTP {(int)create.StatusCode}");

        using var append = await SendAsync("append");
        return append.IsSuccessStatusCode
            ? (true, null)
            : (false, $"workspace append returned HTTP {(int)append.StatusCode}");
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? ClipActivityText(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        var text = value.Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + "…";
    }

    private static Guid ReadGuid(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var parsed)
            ? parsed
            : Guid.Empty;

    private static async Task<string?> ReadResponseDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "detail", "message", "error", "title" })
                {
                    if (document.RootElement.TryGetProperty(name, out var value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                        return ClipActivityText(value.GetString(), 400);
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to a bounded plain-text excerpt for non-ProblemDetails responses.
        }

        return ClipActivityText(string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 400);
    }

    private static string FormatResponseDetail(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? string.Empty : $"; server: {detail}";

    private async Task<(bool Ok, string? Result, string? Error)> ReconcileDesiredAsync(string payload, CancellationToken ct)
    {
        await _modelSync.SyncAsync(_loadSettings(), ct);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
        if (doc.RootElement.TryGetProperty("workstation", out var workstation)
            && workstation.ValueKind == JsonValueKind.Object)
            WorkstationSetup.SaveWorkstation(workstation.GetRawText());
        var revision = doc.RootElement.TryGetProperty("revision", out var rev) && rev.TryGetInt64(out var value)
            ? value
            : 0;
        return (true, JsonSerializer.Serialize(new { revision }), null);
    }

}
