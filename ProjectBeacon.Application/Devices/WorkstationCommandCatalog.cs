namespace ProjectBeacon.Application.Devices;

using Domain.Enums;
using ProjectBeacon.Application.Common;

/// <summary>Execution context required to handle a workstation command.</summary>
public enum WorkstationCommandScope
{
    Device,
    ProjectRuntime
}

/// <summary>The daemon queue used to execute a workstation command.</summary>
public enum WorkstationCommandLane
{
    Main,
    Control
}

/// <summary>
/// Static metadata for a workstation command. Execution and authorization remain in their
/// dedicated handlers; this catalog centralizes command context, retry, and contract metadata.
/// </summary>
public sealed record WorkstationCommandDescriptor(
    WorkstationCommandKind Kind,
    string OperationId,
    string Summary,
    int Version,
    WorkstationCommandScope Scope,
    OperationRetrySemantics RetrySemantics,
    string PayloadContract,
    string SecurityPolicy,
    WorkstationCommandLane Lane,
    bool StartsControlLane,
    TimeSpan LeaseDuration,
    bool ReconcileBacked,
    bool Enabled = true);

/// <summary>
/// Authoritative metadata catalog for every persisted workstation command kind.
/// Keeping coverage explicit makes newly added enum values fail closed until classified.
/// </summary>
public static class WorkstationCommandCatalog
{
    private static readonly IReadOnlyDictionary<WorkstationCommandKind, WorkstationCommandDescriptor> ByKind = Build();

    public static IReadOnlyCollection<WorkstationCommandDescriptor> All => ByKind.Values.ToArray();

    public static WorkstationCommandDescriptor Get(WorkstationCommandKind kind) =>
        ByKind.TryGetValue(kind, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException($"Workstation command kind '{kind}' has no catalog entry.");

    private static IReadOnlyDictionary<WorkstationCommandKind, WorkstationCommandDescriptor> Build()
    {
        var descriptors = new[]
        {
            Device(WorkstationCommandKind.Probe, "device.probe", "Check workstation connectivity and environment.", OperationRetrySemantics.ReadOnly, "{}"),
            Device(WorkstationCommandKind.ListDir, "workspace.list-directory", "List one directory level inside a configured root, or unrooted (rootKind \"any\") for the model-add flow.", OperationRetrySemantics.ReadOnly, "{path:string,rootKind:string}"),
            Device(WorkstationCommandKind.Install, "device.install-tool", "Install a supported workstation tool.", OperationRetrySemantics.GuardedMutation, "{tool:string}"),
            Project(WorkstationCommandKind.InitProject, "workspace.initialize", "Initialize project-local development configuration.", OperationRetrySemantics.Idempotent, "{projectId:guid}"),
            Device(WorkstationCommandKind.RetiredAgentConfigApply, "legacy.agent-config.apply", "Retired legacy external-agent configuration command.", OperationRetrySemantics.Reconciliation, "{}", enabled: false),
            Device(WorkstationCommandKind.ScanGguf, "model.scan-local", "Discover local GGUF models.", OperationRetrySemantics.ReadOnly, "{}"),
            Project(WorkstationCommandKind.ReloadProxy, "model-proxy.reload", "Reload the model proxy on this project’s explicitly attached runtime.", OperationRetrySemantics.Reconciliation, "{}"),
            Project(WorkstationCommandKind.UnloadProxy, "model-proxy.unload", "Unload a model from this project’s explicitly attached runtime.", OperationRetrySemantics.Idempotent, "{}"),
            Device(WorkstationCommandKind.SwapModel, "model.swap", "Switch the active local model.", OperationRetrySemantics.GuardedMutation, "{model:string}"),
            Device(WorkstationCommandKind.SaveWorkstation, "device.save-config", "Persist workstation desired configuration.", OperationRetrySemantics.GuardedMutation, "{revision:integer,...}", reconcileBacked: true),
            Project(WorkstationCommandKind.ChatEnsureSession, "chat.ensure-session", "Ensure a chat runtime session exists.", OperationRetrySemantics.AtMostOnce, "{sessionId?:guid}"),
            Project(WorkstationCommandKind.ChatPrompt, "chat.prompt", "Submit one prompt to a chat session.", OperationRetrySemantics.AtMostOnce, "{sessionId:guid,prompt:string}", startsControlLane: true),
            Device(WorkstationCommandKind.ChatAbort, "chat.abort", "Abort a running chat operation.", OperationRetrySemantics.Idempotent, "{sessionId:guid}", lane: WorkstationCommandLane.Control),
            Device(WorkstationCommandKind.ChatSwitchAgent, "chat.switch-agent", "Switch the active agent for a chat session.", OperationRetrySemantics.AtMostOnce, "{externalSessionId:string,agent:string,chatSessionId?:guid,projectId?:guid}", lane: WorkstationCommandLane.Control),
            Project(WorkstationCommandKind.ChatReplyForm, "chat.reply-form", "Submit an answer only while the session workstation remains attached to its project runtime.", OperationRetrySemantics.AtMostOnce, "{externalSessionId:string,formId:string,answerJson:string}", lane: WorkstationCommandLane.Control),
            Device(WorkstationCommandKind.CancelRunningCommand, "device.cancel-running-command", "Request cancellation of one exact in-flight PipelineSession command generation.", OperationRetrySemantics.Idempotent, "{targetCommandId:guid,generation:integer}", lane: WorkstationCommandLane.Control),
            Device(WorkstationCommandKind.RetiredProviderSync, "legacy.provider.sync", "Retired legacy external-agent provider synchronization command.", OperationRetrySemantics.Reconciliation, "{}", enabled: false),
            Project(WorkstationCommandKind.RunEvalTurn, "eval.run-turn", "Run one evaluation turn.", OperationRetrySemantics.AtMostOnce, "{evalRunId:guid}"),
            Device(WorkstationCommandKind.ReconcileDesired, "device.reconcile", "Reconcile workstation desired state.", OperationRetrySemantics.Reconciliation, "{revision:integer,...}"),
            Project(WorkstationCommandKind.RunReviewCheck, "review.run-check", "Run the trusted project review check.", OperationRetrySemantics.AtMostOnce, "{reviewRunId:guid}"),
            Project(WorkstationCommandKind.RunPipelineSession, "pipeline.run-session", "Run one pipeline agent session on the workstation.", OperationRetrySemantics.AtMostOnce, "{projectId:guid,taskId:guid,subtaskId?:guid,sessionId:guid,role:string,title?:string,prompt:string,model:string,contextLimit?:integer,reasoningEffort?:string}", startsControlLane: true, leaseDuration: TimeSpan.FromMinutes(CommandLease.PipelineMinutes)),
            Device(WorkstationCommandKind.CheckClientUpdate, "device.check-client-update", "Check the latest signed-off workstation client release.", OperationRetrySemantics.ReadOnly, "{}"),
            Device(WorkstationCommandKind.UpdateClient, "device.update-client", "Download, verify, and install the latest workstation client release.", OperationRetrySemantics.AtMostOnce, "{}"),
            Project(WorkstationCommandKind.GitSync, "repository.git-sync", "Inspect or fast-forward the configured project repository.", OperationRetrySemantics.Idempotent, "{projectId:guid,mode:Status|PullFastForward}"),
            Project(WorkstationCommandKind.ApplyProposalPatch, "repository.apply-proposal-patch", "Apply an approved documentation-only proposal patch.", OperationRetrySemantics.Idempotent, "{projectId:guid,proposalId:guid,patch:string,files:array,allowedPaths:array}", leaseDuration: TimeSpan.FromMinutes(30)),
            Project(WorkstationCommandKind.GitLand, "repository.git-land", "Preview, execute, or revert a verified task branch landing. Retries reconcile attempt-scoped Git refs and compare-and-swap the target branch.", OperationRetrySemantics.Idempotent, "{projectId:guid,taskId:guid,landingAttemptId:guid,action:Preview|Execute|Revert,targetBranch:string,sourceSha:sha,reviewTreeSha:sha,checkCommandHash:sha256,targetHeadSha?:sha,targetTreeSha?:sha,mergeCommitSha?:sha}", leaseDuration: TimeSpan.FromMinutes(30)),
            Project(WorkstationCommandKind.ReleasePrepare, "repository.release-prepare", "Prepare or verify a Beacon release on the project's pinned release workstation. It may write only policy-configured version projections and .beacon/release.json; publication tags are never created by this command.", OperationRetrySemantics.Idempotent, "{action:Prepare|VerifyLanding,projectId:guid,releaseId:guid}", leaseDuration: TimeSpan.FromMinutes(30)),
            Project(WorkstationCommandKind.PublishRelease, "repository.release-publish", "Create the explicitly approved immutable release tag, observe the matching GitHub release workflow, and verify the configured production version/SHA endpoint. It never force-updates an existing tag.", OperationRetrySemantics.Idempotent, "{projectId:guid,releaseId:guid,candidateId:guid,candidateSha:sha,tagName:string}", leaseDuration: TimeSpan.FromMinutes(60)),
            Device(WorkstationCommandKind.ProviderReadinessProbe, "readiness.provider-probe", "Run one bounded outbound provider reachability and credential check on the credential-owning device (contract 10.6.1); only the sanitized outcome is reported.", OperationRetrySemantics.AtMostOnce, "{connectionId:guid,providerId:string,modelId:string,baseUrl:string,protocol:string}"),
            Device(WorkstationCommandKind.DiscoverModels, "model.discover", "List the model identifiers one provider connection exposes, using the device-owned credential; only sanitized model ids are reported.", OperationRetrySemantics.ReadOnly, "{connectionId:guid}")
        };

        var byKind = descriptors.ToDictionary(descriptor => descriptor.Kind);
        var missing = Enum.GetValues<WorkstationCommandKind>().Where(kind => !byKind.ContainsKey(kind)).ToArray();
        var extra = byKind.Keys.Where(kind => !Enum.IsDefined(kind)).ToArray();
        if (missing.Length > 0 || extra.Length > 0)
        {
            var details = new List<string>();
            if (missing.Length > 0)
                details.Add($"missing: {string.Join(", ", missing)}");
            if (extra.Length > 0)
                details.Add($"undefined: {string.Join(", ", extra)}");
            throw new InvalidOperationException($"Workstation command catalog is inconsistent ({string.Join("; ", details)}).");
        }

        return byKind;
    }

    private static WorkstationCommandDescriptor Device(
        WorkstationCommandKind kind,
        string id,
        string summary,
        OperationRetrySemantics retry,
        string payload,
        WorkstationCommandLane lane = WorkstationCommandLane.Main,
        bool startsControlLane = false,
        TimeSpan? leaseDuration = null,
        bool? reconcileBacked = null,
        bool enabled = true) =>
        new(kind, id, summary, 1, WorkstationCommandScope.Device, retry, payload,
            "Device ownership and command policy are enforced by the trusted Application boundary.",
            lane, startsControlLane, leaseDuration ?? TimeSpan.FromMinutes(CommandLease.Minutes),
            reconcileBacked ?? retry == OperationRetrySemantics.Reconciliation, enabled);

    private static WorkstationCommandDescriptor Project(
        WorkstationCommandKind kind,
        string id,
        string summary,
        OperationRetrySemantics retry,
        string payload,
        WorkstationCommandLane lane = WorkstationCommandLane.Main,
        bool startsControlLane = false,
        TimeSpan? leaseDuration = null,
        bool? reconcileBacked = null,
        bool enabled = true) =>
        new(kind, id, summary, 1, WorkstationCommandScope.ProjectRuntime, retry, payload,
            "Project membership, runtime binding, and payload sandboxing are enforced server-side.",
            lane, startsControlLane, leaseDuration ?? TimeSpan.FromMinutes(CommandLease.Minutes),
            reconcileBacked ?? retry == OperationRetrySemantics.Reconciliation, enabled);
}
