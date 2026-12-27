namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// Command a workstation client executes. JSON uses these identifier names, not snake_case.
/// Only the enrolled device runs them. The Web host does not.
/// </summary>
public enum WorkstationCommandKind
{
    Probe,
    ListDir,
    Install,
    InitProject,
    RetiredAgentConfigApply,
    ScanGguf,
    ReloadProxy,
    UnloadProxy,
    SwapModel,
    SaveWorkstation,
    ChatEnsureSession,
    ChatPrompt,
    ChatAbort,
    ChatSwitchAgent,
    ChatReplyForm,
    RetiredProviderSync,
    RunEvalTurn,
    ReconcileDesired,
    RunReviewCheck,
    RunPipelineSession,
    CheckClientUpdate,
    UpdateClient,
    GitSync,
    ApplyProposalPatch,
    GitLand,
    ReleasePrepare,
    PublishRelease,
    CancelRunningCommand,
    ProviderReadinessProbe,
    DiscoverModels
}
