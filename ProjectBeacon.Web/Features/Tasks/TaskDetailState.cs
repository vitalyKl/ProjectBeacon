using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Context;
using ProjectBeacon.Application.Devices;
using ProjectBeacon.Application.Milestones;
using ProjectBeacon.Application.Proposals;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Shared;
using ProjectBeacon.Web.Theme;

namespace ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Circuit-scoped state of the task detail page: the task itself, caller identity,
/// permission flags, pipeline state with its background poll, repository-sync command
/// tracking, and the checklist/phases shown outside the tabs. Tab-local state lives in
/// the per-tab state services (TaskWorkspaceState, TaskReviewersState,
/// TaskProposalsState, TaskContentHistoryState); the page wires those services in and
/// renders from this state. Scoped lifetime mirrors BeaconThemeState: one instance per
/// circuit, re-initialised on every page init because a circuit can navigate between
/// task pages without disposing the scope.
/// </summary>
/// <remarks>
/// Internal: the injected <c>IStringLocalizer</c> marker type (Web resources) is itself
/// internal, and nothing outside the Web assembly consumes this service.
/// </remarks>
internal sealed class TaskDetailState : IDisposable
{
    private readonly GetTaskHandler GetTask;
    private readonly GetProjectVersionPolicyHandler GetVersionPolicy;
    private readonly GetTaskVersionImpactHandler GetTaskVersionImpact;
    private readonly ListLabelsHandler ListLabels;
    private readonly ListProjectMilestonesHandler ListMilestones;
    private readonly GetPipelineHandler GetPipeline;
    private readonly RequestLandingHandler RequestLanding;
    private readonly ExecuteLandingHandler ExecuteLanding;
    private readonly RevertLandingHandler RevertLanding;
    private readonly EnqueueProjectGitSyncHandler EnqueueGitSync;
    private readonly GetProjectGitSyncCommandHandler GetGitSyncCommand;
    private readonly CancelPendingProjectGitSyncCommandHandler CancelGitSync;
    private readonly ListProposalsHandler ListProposals;
    private readonly ListContentVersionsHandler ListContentVersions;
    private readonly RestoreContentVersionHandler RestoreContentVersion;
    private readonly WorkspaceIndexHandler WorkspaceIndex;
    private readonly WorkspaceReadHandler WorkspaceRead;
    private readonly WorkspaceWriteHandler WorkspaceWrite;
    private readonly StartPipelineHandler StartPipeline;
    private readonly StartActorSessionHandler StartActorSession;
    private readonly LaunchSessionHandler LaunchSession;
    private readonly RetryPipelineSessionHandler RetrySession;
    private readonly CancelPipelineSessionHandler CancelPipelineSession;
    private readonly CancelSubtaskHandler CancelSubtask;
    private readonly CancelPipelineHandler CancelPipeline;
    private readonly RestartPipelineHandler RestartPipeline;
    private readonly DeleteTaskHandler DeleteTask;
    private readonly GetTaskDetailPermissionsHandler GetTaskPermissions;
    private readonly ListTaskReviewerAssignmentsHandler ListReviewers;
    private readonly AssignTaskReviewerHandler AssignReviewer;
    private readonly RevokeTaskReviewerHandler RevokeReviewer;
    private readonly GetProjectMembersHandler ListProjectMembers;
    private readonly StartReviewHandler StartReview;
    private readonly ListTaskStepsHandler ListSteps;
    private readonly ListTaskPhasesHandler ListPhases;
    private readonly AddTaskStepHandler AddStep;
    private readonly ToggleTaskStepHandler ToggleStep;
    private readonly DeleteTaskStepHandler DeleteStep;
    private readonly ChangeTaskStatusHandler ChangeStatus;
    private readonly AuthenticationStateProvider Auth;
    private readonly IStringLocalizer<ProjectBeacon.Web.Resources.Web> L;
    private readonly ILogger<TaskDetailState> Logger;
    private readonly IDialogService Dialogs;
    private readonly NavigationManager Navigation;
    private readonly IUiNotificationService Notifications;

    public TaskDetailState(
        GetTaskHandler getTask,
        GetProjectVersionPolicyHandler getVersionPolicy,
        GetTaskVersionImpactHandler getTaskVersionImpact,
        ListLabelsHandler listLabels,
        ListProjectMilestonesHandler listMilestones,
        GetPipelineHandler getPipeline,
        RequestLandingHandler requestLanding,
        ExecuteLandingHandler executeLanding,
        RevertLandingHandler revertLanding,
        EnqueueProjectGitSyncHandler enqueueGitSync,
        GetProjectGitSyncCommandHandler getGitSyncCommand,
        CancelPendingProjectGitSyncCommandHandler cancelGitSync,
        ListProposalsHandler listProposals,
        ListContentVersionsHandler listContentVersions,
        RestoreContentVersionHandler restoreContentVersion,
        WorkspaceIndexHandler workspaceIndex,
        WorkspaceReadHandler workspaceRead,
        WorkspaceWriteHandler workspaceWrite,
        StartPipelineHandler startPipeline,
        StartActorSessionHandler startActorSession,
        LaunchSessionHandler launchSession,
        RetryPipelineSessionHandler retrySession,
        CancelPipelineSessionHandler cancelPipelineSession,
        CancelSubtaskHandler cancelSubtask,
        CancelPipelineHandler cancelPipeline,
        RestartPipelineHandler restartPipeline,
        DeleteTaskHandler deleteTask,
        GetTaskDetailPermissionsHandler getTaskPermissions,
        ListTaskReviewerAssignmentsHandler listReviewers,
        AssignTaskReviewerHandler assignReviewer,
        RevokeTaskReviewerHandler revokeReviewer,
        GetProjectMembersHandler listProjectMembers,
        StartReviewHandler startReview,
        ListTaskStepsHandler listSteps,
        ListTaskPhasesHandler listPhases,
        AddTaskStepHandler addStep,
        ToggleTaskStepHandler toggleStep,
        DeleteTaskStepHandler deleteStep,
        ChangeTaskStatusHandler changeStatus,
        AuthenticationStateProvider auth,
        IStringLocalizer<ProjectBeacon.Web.Resources.Web> l,
        ILogger<TaskDetailState> logger,
        IDialogService dialogs,
        NavigationManager navigation,
        IUiNotificationService notifications)
    {
        GetTask = getTask;
        GetVersionPolicy = getVersionPolicy;
        GetTaskVersionImpact = getTaskVersionImpact;
        ListLabels = listLabels;
        ListMilestones = listMilestones;
        GetPipeline = getPipeline;
        RequestLanding = requestLanding;
        ExecuteLanding = executeLanding;
        RevertLanding = revertLanding;
        EnqueueGitSync = enqueueGitSync;
        GetGitSyncCommand = getGitSyncCommand;
        CancelGitSync = cancelGitSync;
        ListProposals = listProposals;
        ListContentVersions = listContentVersions;
        RestoreContentVersion = restoreContentVersion;
        WorkspaceIndex = workspaceIndex;
        WorkspaceRead = workspaceRead;
        WorkspaceWrite = workspaceWrite;
        StartPipeline = startPipeline;
        StartActorSession = startActorSession;
        LaunchSession = launchSession;
        RetrySession = retrySession;
        CancelPipelineSession = cancelPipelineSession;
        CancelSubtask = cancelSubtask;
        CancelPipeline = cancelPipeline;
        RestartPipeline = restartPipeline;
        DeleteTask = deleteTask;
        GetTaskPermissions = getTaskPermissions;
        ListReviewers = listReviewers;
        AssignReviewer = assignReviewer;
        RevokeReviewer = revokeReviewer;
        ListProjectMembers = listProjectMembers;
        StartReview = startReview;
        ListSteps = listSteps;
        ListPhases = listPhases;
        AddStep = addStep;
        ToggleStep = toggleStep;
        DeleteStep = deleteStep;
        ChangeStatus = changeStatus;
        Auth = auth;
        L = l;
        Logger = logger;
        Dialogs = dialogs;
        Navigation = navigation;
        Notifications = notifications;
    }

    /// <summary>Set by the page so the background pipeline poll can await a render exactly
    /// like the old in-component InvokeAsync(StateHasChanged) calls did.</summary>
    public Func<Task>? RenderHook { get; set; }

    public Guid TaskId { get; set; }

    public TaskItemDto? Task => _task;
    public TaskVersionImpactDto? VersionImpact => _versionImpact;
    public bool ReleaseManagementEnabled => _releaseManagementEnabled;
    public string? TaskLoadErrorMessage => _taskLoadErrorMessage;
    public TaskItemStatus Status => _status;
    public bool Loading => _loading;
    public bool Busy => _busy;
    public PipelineStateDto? Pipeline => _pipeline;
    public Guid? SelectedPipelineDeviceId => _selectedPipelineDeviceId;
    public string? PipelineRefreshErrorMessage => _pipelineRefreshErrorMessage;
    public bool GitSyncBusy => _gitSyncBusy;
    public bool CanManageRepositorySync => _canManageRepositorySync;
    public bool CanDeleteTask => _canDeleteTask;
    public bool CanSubmitReviewVerdict => _canSubmitReviewVerdict;
    public bool CanManageTaskSteps => _canManageTaskSteps;
    public bool GitSyncCommandPending => _gitSyncCommandPending;
    public bool GitSyncCommandCancellable => _gitSyncCommandCancellable;
    public Guid? GitSyncCommandId => _gitSyncCommandId;
    public string? GitSyncRestoreErrorMessage => _gitSyncRestoreErrorMessage;
    public bool IsAdmin => _isAdmin;
    public List<TaskStepDto> Steps => _steps;
    public List<TaskPhaseDto> Phases => _phases;
    public Guid? OpenPhaseId => _openPhaseId;

    public string StepTitle
    {
        get => _stepTitle;
        set => _stepTitle = value;
    }

    public IReadOnlyList<TaskReviewerAssignmentDto>? Reviewers => _reviewers;
    public bool ReviewersLoadFailed => _reviewersLoadFailed;
    public bool MembersLoadFailed => _membersLoadFailed;
    public Guid? AssigneeUserId => _assigneeUserId;
    public List<ProposalDto> TaskProposals => _taskProposals;
    public List<ContentVersionDto> TaskContentHistory => _taskContentHistory;
    public bool ShowTaskContentHistory => _showTaskContentHistory;
    public bool TaskHistoryLoading => _taskHistoryLoading;
    public List<TaskWorkspaceSectionSummaryDto> WorkspaceSections => _workspaceSections;
    public TaskWorkspaceSectionDto? SelectedWorkspace => _selectedWorkspace;

    public string WorkspaceKey
    {
        get => _workspaceKey;
        set => _workspaceKey = value;
    }

    public string WorkspaceTitle
    {
        get => _workspaceTitle;
        set => _workspaceTitle = value;
    }

    public string WorkspaceAbstract
    {
        get => _workspaceAbstract;
        set => _workspaceAbstract = value;
    }

    public string WorkspaceContent
    {
        get => _workspaceContent;
        set => _workspaceContent = value;
    }

    private TaskItemDto? _task;
    private TaskVersionImpactDto? _versionImpact;
    private bool _releaseManagementEnabled;
    private string? _taskLoadErrorMessage;
    private UiBackgroundFailureTracker _taskLoadFailures = new();
    private TaskItemStatus _status = TaskItemStatus.Todo;
    private bool _loading = true;
    private CancellationTokenSource? _pipelinePoll;
    private PipelineStateDto? _pipeline;
    private bool _busy;
    private bool _gitSyncBusy;
    private bool _canManageRepositorySync;
    private bool _canDeleteTask;
    private bool _canSubmitReviewVerdict;
    private bool _canManageTaskSteps;
    private IReadOnlyList<TaskReviewerAssignmentDto>? _reviewers;
    private bool _reviewersLoadFailed;
    private bool _membersLoadFailed;
    private IReadOnlyList<ProjectMemberDto> _allMembers = [];
    private Guid? _assigneeUserId;
    private bool _gitSyncCommandPending;
    private bool _gitSyncCommandCancellable;
    private string? _pipelineRefreshErrorMessage;
    private string? _gitSyncRestoreErrorMessage;
    private UiBackgroundFailureTracker _pipelineRefreshFailures = new();
    private UiBackgroundFailureTracker _gitSyncRestoreFailures = new();
    private Guid? _gitSyncCommandId;
    private Guid? _gitSyncProjectId;
    private Guid? _gitSyncTargetDeviceId;
    private WorkstationCommandDto? _gitSyncTerminalCommandAwaitingPipelineRefresh;
    private bool _isAdmin;
    private ActorContext _actorContext = ActorContext.Anonymous;
    private List<ProposalDto> _taskProposals = [];
    private List<ContentVersionDto> _taskContentHistory = [];
    private bool _showTaskContentHistory;
    private bool _taskHistoryLoading;
    private List<TaskWorkspaceSectionSummaryDto> _workspaceSections = [];
    private TaskWorkspaceSectionDto? _selectedWorkspace;
    private string _workspaceKey = "notes/human-input";
    private string _workspaceTitle = string.Empty;
    private string _workspaceAbstract = string.Empty;
    private string _workspaceContent = string.Empty;
    private Guid? _selectedPipelineDeviceId;
    private string? _userId;
    private List<LabelDto> _labels = [];
    private List<MilestoneDto> _milestones = [];
    private List<TaskStepDto> _steps = [];
    private List<TaskPhaseDto> _phases = [];
    private Guid? _openPhaseId;
    private string _stepTitle = string.Empty;

    public bool CanChoosePipelineDevice
    {
        get
        {
            var preflight = _pipeline?.Preflight;
            var available = preflight?.AvailableWorkstations;
            return preflight is { IsWorkstationFixed: false }
                && available is { Count: > 1 }
                && available.Count(item => item.IsOnline) > 1;
        }
    }

    public bool CanStartPlanner => _pipeline?.CanStart == true
        && _pipeline.Preflight?.RepositorySyncInProgress != true
        && (!CanChoosePipelineDevice || _selectedPipelineDeviceId is not null);

    public bool CanStartReview => _pipeline?.Preflight is
    {
        HasOnlineSupportedWorkstation: true,
        ReviewModelConfigured: true,
        PipelineWorkstationBlockedReason: null
    };

    public string ReviewPreflightMessage =>
        !string.IsNullOrWhiteSpace(_pipeline?.Preflight?.PipelineWorkstationBlockedReason)
            ? L[_pipeline!.Preflight!.PipelineWorkstationBlockedReason!].Value
            : _pipeline?.Preflight?.HasSupportedWorkstation != true
                ? L["PipelinePreflightNoSupportedWorkstation"].Value
                : _pipeline.Preflight.HasOnlineSupportedWorkstation != true
                    ? L["PipelineWorkstationOffline"].Value
                    : L["PipelinePreflightNoRoleModel"].Value;

    public string PlannerPreflightMessage =>
        !string.IsNullOrWhiteSpace(_pipeline?.StartBlockedReason)
            ? L[_pipeline!.StartBlockedReason!].Value
            : !string.IsNullOrWhiteSpace(_pipeline?.Preflight?.PipelineWorkstationBlockedReason)
                ? L[_pipeline!.Preflight!.PipelineWorkstationBlockedReason!].Value
                : L["PipelinePreflightNoPlannerModel"].Value;

    public bool CanManageLanding => _actorContext.IsHuman && _actorContext.UserId is not null;

    private bool HasStaleActiveSession => _pipeline?.Sessions.Any(session =>
        session.Status == SessionStatus.Active
        && (session.LastActivityAt is not { } lastActivity || DateTime.UtcNow - lastActivity > TimeSpan.FromSeconds(30))) == true;

    public string HeroStateClass => _pipeline?.Sessions.Any(x => x.Status == SessionStatus.WaitingForUser) == true || HasStaleActiveSession
        ? "is-warning"
        : _pipeline?.Stage switch
    {
        TaskPipelineStage.Reviewing or TaskPipelineStage.ReopenedForRevision => "is-warning",
        TaskPipelineStage.Approved or TaskPipelineStage.Closed => "is-success",
        TaskPipelineStage.Executing or TaskPipelineStage.Planning => "is-info",
        _ => _task?.Status switch
        {
            "Done" => "is-success",
            "InProgress" => "is-info",
            _ => ""
        }
    };

    public string HeroStateLabel
    {
        get
        {
            if (_pipeline?.Sessions.Any(s => s.Status == SessionStatus.WaitingForUser) == true)
                return L["WaitingForUser"].Value;

            var current = _pipeline?.Sessions
                .Where(s => s.Status is SessionStatus.Active or SessionStatus.Ready or SessionStatus.Failed)
                .OrderByDescending(s => s.LastActivityAt ?? s.LaunchedAt)
                .FirstOrDefault();
            if (current is not null)
            {
                var role = SessionRoleLabel(current.Role);
                if (current.Status == SessionStatus.Ready)
                    return $"{role} · {L["PipelineActivityReady"].Value}";
                if (current.Status == SessionStatus.Failed)
                    return $"{role} · {L["PipelineActivityFailed"].Value}";
                if (current.LastActivityAt is not { } lastActivity || DateTime.UtcNow - lastActivity > TimeSpan.FromSeconds(30))
                    return $"{role} · {L["PipelineNoRecentSignal"].Value}";

                var age = DateTime.UtcNow - lastActivity;
                var updated = age < TimeSpan.FromMinutes(1)
                    ? string.Format(L["PipelineUpdatedSecondsAgo"].Value, Math.Max(0, (int)age.TotalSeconds))
                    : string.Format(L["PipelineUpdatedMinutesAgo"].Value, Math.Max(1, (int)age.TotalMinutes));
                return $"{role} · {updated}";
            }

            return _pipeline?.Stage is { } stage && stage != TaskPipelineStage.None
                ? PipelineStageLabel(stage)
                : _task is null ? string.Empty : ChromeLabels.Status(L, _task.Status);
        }
    }

    private string SessionRoleLabel(PipelineRole role) => role switch
    {
        PipelineRole.Planner => L["RoleBindingPlanner"].Value,
        PipelineRole.Actor => L["RoleBindingActor"].Value,
        PipelineRole.Review => L["Review"].Value,
        _ => role.ToString()
    };

    public async Task InitializeAsync()
    {
        // A circuit can navigate between task pages without disposing the scope, so the
        // state is reset to the field-initializer values a fresh page component would have.
        Reset();

        var auth = await Auth.GetAuthenticationStateAsync();
        _userId = auth.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        _actorContext = ActorContextFactory.FromPrincipal(auth.User);
        _isAdmin = bool.TryParse(auth.User.FindFirst("isAdmin")?.Value, out var adminFlag) && adminFlag;
        await Reload();
        _loading = false;
        if (_task is not null)
        {
            await ReloadPipeline();
            await ReloadSteps();
            await ReloadWorkspace();
            await RestorePendingGitSyncCommandAsync();
        }
        _pipelinePoll = new CancellationTokenSource();
        _ = PollPipelineAsync(_pipelinePoll.Token);
    }

    private async Task PollPipelineAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(4), ct);

                if (_task is null && _taskLoadErrorMessage is not null)
                {
                    await TryRecoverTaskLoadAsync();
                    if (_task is not null)
                    {
                        await ReloadPipeline(ct, isBackground: true);
                        await ReloadSteps();
                        await ReloadWorkspace();
                        await RestorePendingGitSyncCommandAsync();
                    }

                    await RequestRenderAsync();
                    continue;
                }

                var repositorySyncPending = _pipeline?.Preflight?.RepositorySyncInProgress == true
                    || _gitSyncCommandPending
                    || _gitSyncTerminalCommandAwaitingPipelineRefresh is not null
                    || _pipelineRefreshErrorMessage is not null;
                if ((_pipeline?.Stage is null or TaskPipelineStage.None or TaskPipelineStage.Closed or TaskPipelineStage.Cancelled)
                    && !repositorySyncPending)
                    continue;

                try
                {
                    if (!await ReloadPipeline(ct, isBackground: true))
                    {
                        await RequestRenderAsync();
                        continue;
                    }

                    // A terminal result is not reported until a fresh preflight confirms
                    // which workstation is currently selected for this task.
                    if (_gitSyncTerminalCommandAwaitingPipelineRefresh is { } terminalAwaitingRefresh)
                    {
                        _gitSyncTerminalCommandAwaitingPipelineRefresh = null;
                        ReportGitSyncTerminalCommand(terminalAwaitingRefresh);
                    }

                    // Recover the command reference if the initial restore or a transient
                    // status lookup failed. Preflight is durable and project-scoped, so the
                    // UI can safely reattach to the selected target without enqueueing again.
                    if (_canManageRepositorySync
                        && _gitSyncCommandId is null
                        && _pipeline?.Preflight?.RepositorySyncInProgress == true)
                        await RestorePendingGitSyncCommandAsync();

                    if (!_gitSyncBusy
                        && _gitSyncCommandId is { } commandId
                        && _gitSyncProjectId is { } projectId)
                    {
                        var current = await GetGitSyncCommand.HandleAsync(
                            projectId, commandId, _actorContext, ct);
                        if (current.Success)
                        {
                            _gitSyncRestoreFailures.RecordSuccess();
                            _gitSyncRestoreErrorMessage = null;
                        }

                        if (current.Success && current.Value is { Status:
                            WorkstationCommandStatus.Succeeded or WorkstationCommandStatus.Failed or WorkstationCommandStatus.Cancelled } terminal)
                        {
                            _gitSyncCommandId = null;
                            _gitSyncProjectId = null;
                            _gitSyncCommandPending = false;
                            _gitSyncCommandCancellable = false;
                            await HandleGitSyncTerminalCommandAsync(terminal, ct);
                        }
                        else if (current.Success && current.Value is { } activeCommand)
                        {
                            _gitSyncCommandCancellable = activeCommand.Status == WorkstationCommandStatus.Pending;
                        }
                        else if (!current.Success)
                        {
                            if (current.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
                            {
                                _gitSyncRestoreFailures.RecordSuccess();
                                _gitSyncRestoreErrorMessage = Notifications.FormatFailure(
                                    current,
                                    L["Tasks"].Value,
                                    L["Read"].Value,
                                    new { TaskId, ProjectId = projectId, CommandId = commandId });
                            }
                            else if (_gitSyncRestoreFailures.RecordFailure())
                            {
                                _gitSyncRestoreErrorMessage = Notifications.FormatFailure(
                                    current,
                                    L["Tasks"].Value,
                                    L["Read"].Value,
                                    new { TaskId, ProjectId = projectId, CommandId = commandId });
                            }
                            else
                                Logger.LogWarning(
                                    "Transient GitSync command status read failure. TaskId={TaskId}, ProjectId={ProjectId}, CommandId={CommandId}, ErrorCode={ErrorCode}, Detail={Detail}",
                                    TaskId, projectId, commandId, current.ErrorCode ?? ErrorCodes.For(current.Kind), current.Error);
                            if (current.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
                            {
                                _gitSyncCommandId = null;
                                _gitSyncProjectId = null;
                                _gitSyncTargetDeviceId = null;
                                _gitSyncCommandPending = false;
                                _gitSyncCommandCancellable = false;
                                if (current.Kind == ErrorKind.Forbidden)
                                    _canManageRepositorySync = false;
                            }
                        }
                    }
                    else if (_gitSyncCommandPending
                        && _pipeline?.Preflight?.RepositorySyncInProgress != true)
                    {
                        _gitSyncCommandPending = false;
                        _gitSyncCommandCancellable = false;
                        _gitSyncTargetDeviceId = null;
                    }

                    await RequestRenderAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // Keep polling after transient failures, but surface one diagnostic when the
                    // failure persists instead of silently leaving stale pipeline state on screen.
                    if (_pipelineRefreshFailures.RecordFailure())
                    {
                        var diagnosticId = Notifications.LogException(
                            exception,
                            "refresh task pipeline and repository status",
                            new { TaskId });
                        _pipelineRefreshErrorMessage = Notifications.FormatDiagnosticMessage(
                            "TaskPipelineRefreshUnavailable", diagnosticId);
                        await RequestRenderAsync();
                    }
                    else
                        Logger.LogWarning(exception, "Transient task pipeline refresh failure; will retry. TaskId={TaskId}", TaskId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private Task RequestRenderAsync()
    {
        if (RenderHook is { } renderHook)
            return renderHook();
        return System.Threading.Tasks.Task.CompletedTask;
    }

    public void StopPolling()
    {
        _pipelinePoll?.Cancel();
        _pipelinePoll?.Dispose();
        _pipelinePoll = null;
    }

    public void Dispose() => StopPolling();

    private async Task TryRecoverTaskLoadAsync()
    {
        Result<TaskItemDto> result;
        try
        {
            result = await GetTask.HandleAsync(new GetTaskCommand(new GetTaskRequest(TaskId), _actorContext));
        }
        catch (Exception exception)
        {
            if (_taskLoadFailures.RecordFailure())
            {
                var diagnosticId = Notifications.LogException(
                    exception, "load task details", new { TaskId });
                _taskLoadErrorMessage = Notifications.FormatDiagnosticMessage(
                    "TaskLoadUnavailable", diagnosticId);
            }
            else
                Logger.LogWarning(exception, "Transient task detail recovery exception. TaskId={TaskId}", TaskId);
            return;
        }

        if (!result.Success)
        {
            var errorCode = result.ErrorCode ?? ErrorCodes.For(result.Kind);
            var isPermanentFailure = errorCode is ErrorCodes.Unauthorized or ErrorCodes.Forbidden
                or ErrorCodes.NotFound or ErrorCodes.Conflict;
            if (isPermanentFailure || _taskLoadFailures.RecordFailure())
            {
                if (isPermanentFailure)
                    _taskLoadFailures.RecordSuccess();
                _taskLoadErrorMessage = Notifications.FormatFailure(
                    result, L["Tasks"].Value, L["Load"].Value, new { TaskId });
            }
            else
                Logger.LogWarning(
                    "Transient task detail recovery failed. TaskId={TaskId}, ErrorCode={ErrorCode}, Detail={Detail}",
                    TaskId, errorCode, result.Error);
            return;
        }

        _taskLoadFailures.RecordSuccess();
        _taskLoadErrorMessage = null;
        _task = result.Value;
        await ReloadTaskPermissionsAsync();
        _status = Enum.TryParse<TaskItemStatus>(_task?.Status, out var parsedStatus)
            ? parsedStatus
            : TaskItemStatus.Todo;

        if (_task is null)
            return;

        _canManageRepositorySync = await GetGitSyncCommand.CanAdministerAsync(_task.ProjectId, _actorContext);
        await ReloadReviewersAsync();
        var labels = await ListLabels.HandleAsync(new ListLabelsRequest(_task.ProjectId));
        if (labels.Success)
            _labels = labels.Value!.ToList();
        else
            Notifications.Warning(Notifications.FormatFailure(
                labels, L["Tasks"].Value, L["Load"].Value, new { TaskId, Resource = "labels" }));

        var milestones = await ListMilestones.HandleAsync(
            new ListProjectMilestonesCommand(new ListProjectMilestonesRequest(_task.ProjectId), _actorContext));
        if (milestones.Success)
            _milestones = milestones.Value!.ToList();
        else
            Notifications.Warning(Notifications.FormatFailure(
                milestones, L["Tasks"].Value, L["Load"].Value, new { TaskId, Resource = "milestones" }));

        await ReloadTaskProposals();
    }

    public async Task Reload()
    {
        Result<TaskItemDto> result;
        try
        {
            result = await GetTask.HandleAsync(new GetTaskCommand(new GetTaskRequest(TaskId), _actorContext));
        }
        catch (Exception exception)
        {
            var diagnosticId = Notifications.LogException(
                exception, "load task details", new { TaskId });
            _taskLoadErrorMessage = Notifications.FormatDiagnosticMessage("TaskLoadUnavailable", diagnosticId);
            return;
        }
        if (!result.Success)
        {
            _taskLoadErrorMessage = Notifications.FormatFailure(
                result, L["Tasks"].Value, L["Load"].Value, new { TaskId });
            return;
        }

        _taskLoadFailures.RecordSuccess();
        _taskLoadErrorMessage = null;
        _task = result.Value;
        await ReloadTaskPermissionsAsync();
        await ReloadReviewersAsync();
        _status = Enum.TryParse<TaskItemStatus>(_task?.Status, out var parsedStatus) ? parsedStatus : TaskItemStatus.Todo;
        if (_task is not null)
        {
            _canManageRepositorySync = await GetGitSyncCommand.CanAdministerAsync(
                _task.ProjectId, _actorContext);
            await ReloadVersionImpactAsync();

            var labels = await ListLabels.HandleAsync(new ListLabelsRequest(_task.ProjectId));
            if (labels.Success)
                _labels = labels.Value!.ToList();
            else
                Notifications.Warning(Notifications.FormatFailure(labels, L["Tasks"].Value, L["Load"].Value,
                    new { TaskId, Resource = "labels" }));

            var milestones = await ListMilestones.HandleAsync(new ListProjectMilestonesCommand(new ListProjectMilestonesRequest(_task.ProjectId), _actorContext));
            if (milestones.Success)
                _milestones = milestones.Value!.ToList();
            else
                Notifications.Warning(Notifications.FormatFailure(milestones, L["Tasks"].Value, L["Load"].Value,
                    new { TaskId, Resource = "milestones" }));

            await ReloadTaskProposals();
        }
    }

    private async Task ReloadTaskPermissionsAsync()
    {
        _canDeleteTask = false;
        _canSubmitReviewVerdict = false;
        _canManageTaskSteps = false;
        if (_task is null)
            return;

        var result = await GetTaskPermissions.HandleAsync(
            new GetTaskDetailPermissionsQuery(_task.ProjectId, _actorContext, TaskId));
        if (!result.Success || result.Value is null)
            return;

        _canDeleteTask = result.Value.CanDeleteTask;
        _canSubmitReviewVerdict = result.Value.CanSubmitReviewVerdict;
        _canManageTaskSteps = result.Value.CanManageTaskSteps;
    }

    /// <summary>
    /// Reviewer assignment surface (notifications/readiness contract §10.8): the assigned
    /// reviewer list is visible to every project reader; the assign/revoke controls only to
    /// Owner/Admin holders. The handler re-checks both rules server-side.
    /// </summary>
    public async Task ReloadReviewersAsync()
    {
        if (_task is null)
            return;

        // Keep the last known list and the admin's in-progress selection across reloads:
        // unrelated mutations must not wipe the assign dropdown, and a transient query
        // failure must not blank the panel. A failed fetch retries once, then degrades
        // to the previous list (or an empty one on first load) with a warning logged.
        IReadOnlyList<TaskReviewerAssignmentDto>? reviewers;
        var fetchFailed = false;
        try
        {
            reviewers = await ListReviewers.HandleAsync(
                new ListTaskReviewerAssignmentsQuery(_actorContext, _task.Id));
        }
        catch (Exception exception)
        {
            Logger.LogWarning(
                exception, "Reviewer assignment list failed for task {TaskId}; retrying once.", TaskId);
            try
            {
                reviewers = await ListReviewers.HandleAsync(
                    new ListTaskReviewerAssignmentsQuery(_actorContext, _task.Id));
            }
            catch (Exception retryException)
            {
                Logger.LogWarning(
                    retryException, "Reviewer assignment list retry failed for task {TaskId}.", TaskId);
                fetchFailed = true;
                reviewers = _reviewers ?? [];
            }
        }

        _reviewersLoadFailed = fetchFailed;
        _reviewers = reviewers;
        if (!_isAdmin)
            return;

        // The member list only feeds the assign dropdown; a fault there must not escape
        // into the circuit (the same raw-query exposure exists on every sibling load).
        try
        {
            var members = await ListProjectMembers.HandleAsync(
                new GetProjectMembersCommand(
                    new GetProjectMembersRequest(_task.ProjectId), _actorContext));
            if (members.Success && members.Value is not null)
            {
                _allMembers = members.Value.ToList();
                _membersLoadFailed = false;
            }
            else
            {
                // Application-level denial (soft-deleted project, suspended/closed org)
                // arrives as a failure Result, not an exception; surface it the same way.
                _membersLoadFailed = true;
                Logger.LogWarning(
                    "Project member list denied for task {TaskId}: {Error}", TaskId, members.Error);
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(
                exception, "Project member list failed for task {TaskId}; assign candidates stay empty.", TaskId);
            _membersLoadFailed = true;
        }
    }

    public IReadOnlyList<ProjectMemberDto> MemberCandidates()
    {
        var assigned = (_reviewers ?? [])
            .Where(row => row.RevokedAt is null)
            .Select(row => row.ReviewerUserId)
            .ToHashSet();
        return _allMembers.Where(member => !assigned.Contains(member.UserId)).ToList();
    }

    public string ReviewerLogin(TaskReviewerAssignmentDto row) =>
        row.ReviewerLogin
        ?? _allMembers.FirstOrDefault(member => member.UserId == row.ReviewerUserId)?.Login
        ?? _allMembers.FirstOrDefault(member => member.UserId == row.ReviewerUserId)?.Email
        ?? row.ReviewerUserId.ToString("D");

    public void OnAssigneeChanged(Guid? userId) => _assigneeUserId = userId;

    public async Task OnRetryReviewers()
    {
        if (_busy)
            return;

        _busy = true;
        try
        {
            await ReloadReviewersAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnAssignReviewer()
    {
        if (_busy || _task is null || _assigneeUserId is not { } reviewerUserId)
            return;

        _busy = true;
        try
        {
            var result = await AssignReviewer.HandleAsync(
                new AssignTaskReviewerCommand(
                    new AssignTaskReviewerRequest(_task.Id, reviewerUserId), _actorContext));
            if (result.Success)
            {
                _assigneeUserId = null;
                Notifications.Info(L["ReviewerAssigned"].Value);
                await ReloadReviewersAsync();
            }
            else
            {
                Notifications.Failure(
                    result, L["Tasks"].Value, L["AssignReviewer"].Value);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnRevokeReviewer(Guid reviewerUserId)
    {
        if (_busy || _task is null)
            return;

        // Audit PB-12: revoking removes the reviewer's access; confirm first.
        if (!await ConfirmActionAsync(L["Revoke"].Value, L["RevokeReviewerConfirm"].Value, destructive: true))
            return;

        _busy = true;
        try
        {
            var result = await RevokeReviewer.HandleAsync(
                new RevokeTaskReviewerCommand(
                    new RevokeTaskReviewerRequest(_task.Id, reviewerUserId), _actorContext));
            if (result.Success)
            {
                Notifications.Info(L["ReviewerRevoked"].Value);
                await ReloadReviewersAsync();
            }
            else
            {
                Notifications.Failure(
                    result, L["Tasks"].Value, L["Revoke"].Value);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ReloadVersionImpactAsync()
    {
        _versionImpact = null;
        _releaseManagementEnabled = false;
        if (_task is null)
            return;

        var policy = await GetVersionPolicy.HandleAsync(_task.ProjectId, _actorContext);
        if (!policy.Success || policy.Value is null)
        {
            Logger.LogWarning(
                "Could not load project version policy for task {TaskId}: {Error}",
                _task.Id, policy.Error);
            return;
        }
        _releaseManagementEnabled = policy.Value.ReleaseManagementEnabled;
        if (!_releaseManagementEnabled)
            return;

        var impact = await GetTaskVersionImpact.HandleAsync(_task.Id, _actorContext);
        if (!impact.Success)
        {
            Logger.LogWarning(
                "Could not load version impact for task {TaskId}: {Error}",
                _task.Id, impact.Error);
            return;
        }
        _versionImpact = impact.Value;
    }

    public string VersionImpactLabel(string impact) => impact switch
    {
        "none" => L["TaskVersionImpactNone"].Value,
        "patch" => L["TaskVersionImpactPatch"].Value,
        "minor" => L["TaskVersionImpactMinor"].Value,
        "major" => L["TaskVersionImpactMajor"].Value,
        _ => impact
    };

    public static Color VersionImpactColor(string impact) => impact switch
    {
        "none" => Color.Default,
        "patch" => Color.Info,
        "minor" => Color.Warning,
        "major" => Color.Error,
        _ => Color.Default
    };

    public string VersionImpactReviewLabel(string? status) => status switch
    {
        "Confirmed" => L["TaskVersionImpactConfirmed"].Value,
        "Challenged" => L["TaskVersionImpactChallenged"].Value,
        _ => L["TaskVersionImpactPending"].Value
    };

    public static Color VersionImpactReviewColor(string? status) => status switch
    {
        "Confirmed" => Color.Success,
        "Challenged" => Color.Error,
        _ => Color.Warning
    };

    public async Task ReloadTaskProposals()
    {
        if (_task is null || !_actorContext.IsHuman)
        {
            _taskProposals = [];
            return;
        }

        var proposals = await ListProposals.HandleAsync(
            new ListProposalsQuery(_task.ProjectId, TaskId: TaskId, Limit: 100),
            _actorContext);
        if (proposals.Success)
            _taskProposals = proposals.Value!.ToList();
        else
            Notifications.Warning(Notifications.FormatFailure(proposals, L["Tasks"].Value, L["Load"].Value,
                new { TaskId, Resource = "proposals" }));
    }

    public async Task LoadTaskContentHistory()
    {
        if (_task is null || _taskHistoryLoading)
            return;

        _showTaskContentHistory = true;
        _taskHistoryLoading = true;
        try
        {
            var result = await ListContentVersions.HandleAsync(
                _task.ProjectId,
                ContentTargetKind.TaskDescription,
                _task.Id,
                _actorContext,
                limit: 50);
            if (!result.Success)
            {
                Notifications.Add(Notifications.FormatFailure(result, L["Tasks"].Value, L["Load"].Value), Severity.Warning);
                _taskContentHistory = [];
                return;
            }

            _taskContentHistory = result.Value!.ToList();
        }
        finally
        {
            _taskHistoryLoading = false;
        }
    }

    public async Task RestoreTaskContentVersion(ContentVersionDto version)
    {
        if (_task is null || _busy || version.TargetKind != ContentTargetKind.TaskDescription
            || version.TargetId != _task.Id || version.Revision >= _task.ContentRevision)
            return;

        _busy = true;
        try
        {
            var restored = await RestoreContentVersion.HandleAsync(new RestoreContentVersionCommand(
                _task.ProjectId,
                version.Id,
                _task.ContentRevision,
                _actorContext,
                ContentTargetKind.TaskDescription,
                _task.Id));
            if (!restored.Success)
            {
                Notifications.Failure(restored, L["Tasks"].Value, L["Restore"].Value);
                return;
            }

            await Reload();
            await LoadTaskContentHistory();
            Notifications.Add(L["RestoredRevision"].Value, Severity.Success);
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnStatusChanged(TaskItemStatus status)
    {
        if (_task is null || _busy) return;
        var previous = _status;
        _status = status;
        _busy = true;
        try
        {
            var result = await ChangeStatus.HandleAsync(new ChangeTaskStatusCommand(
                new ChangeTaskStatusRequest(_task.Id, status, _task.ProjectId), _actorContext));
            if (!result.Success)
            {
                _status = previous;
                Notifications.Failure(result.Error ?? L["StatusChangeFailed"].Value, L["Tasks"].Value, result.ErrorCode, L["ChangeStatus"].Value);
                return;
            }
            await Reload();
            Notifications.Add(string.Format(L["TaskMoved"].Value, ChromeLabels.Status(L, status)), Severity.Info);
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task EditTask()
    {
        if (_task is null) return;
        var parameters = new DialogParameters
        {
            { nameof(TaskDialog.ProjectId), _task.ProjectId },
            { nameof(TaskDialog.Task), _task },
            { nameof(TaskDialog.Labels), _labels },
            { nameof(TaskDialog.Milestones), _milestones }
        };
        var reference = await Dialogs.ShowAsync(typeof(TaskDialog), L["EditTask"].Value, parameters,
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true, BackdropClick = false });
        var result = await reference.Result;
        if (result?.Data is TaskItemDto)
        {
            Notifications.Add(L["Saved"].Value, Severity.Success);
            await Reload();
        }
    }

    private async Task RestorePendingGitSyncCommandAsync()
    {
        if (!_canManageRepositorySync
            || _task is not { } task
            || _pipeline?.Preflight is not { } preflight
            || (preflight.PipelineDeviceId is null && !preflight.RepositorySyncInProgress))
            return;

        try
        {
            var pending = await GetGitSyncCommand.GetPendingAsync(
                task.ProjectId,
                _actorContext,
                targetDeviceId: preflight.PipelineDeviceId);
            if (pending.Success)
            {
                _gitSyncRestoreFailures.RecordSuccess();
                _gitSyncRestoreErrorMessage = null;
            }

            if (pending.Success && pending.Value is { } command
                && command.DeviceId == preflight.PipelineDeviceId)
            {
                _gitSyncCommandId = command.Id;
                _gitSyncProjectId = task.ProjectId;
                _gitSyncTargetDeviceId = command.DeviceId;
                _gitSyncCommandPending = true;
                _gitSyncCommandCancellable = command.Status == WorkstationCommandStatus.Pending;
                _gitSyncRestoreErrorMessage = null;
            }
            else if (pending.Success)
            {
                // A successful query with no pending command does not prove that a previously
                // reported command lookup failure has recovered while preflight still says Sync is active.
                if (pending.Value is not null)
                    _gitSyncRestoreErrorMessage = null;
            }
            else if (!pending.Success)
            {
                if (pending.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
                {
                    _gitSyncRestoreFailures.RecordSuccess();
                    _gitSyncRestoreErrorMessage = Notifications.FormatFailure(
                        pending,
                        L["Tasks"].Value,
                        L["Read"].Value,
                        new { TaskId, ProjectId = task.ProjectId });
                }
                else if (_gitSyncRestoreFailures.RecordFailure())
                {
                    _gitSyncRestoreErrorMessage = Notifications.FormatFailure(
                        pending,
                        L["Tasks"].Value,
                        L["Read"].Value,
                        new { TaskId, ProjectId = task.ProjectId });
                }
                else
                    Logger.LogWarning(
                        "Transient pending GitSync command restore result failure. TaskId={TaskId}, ProjectId={ProjectId}, ErrorCode={ErrorCode}, Detail={Detail}",
                        TaskId, task.ProjectId, pending.ErrorCode ?? ErrorCodes.For(pending.Kind), pending.Error);
                if (pending.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
                {
                    _canManageRepositorySync = pending.Kind != ErrorKind.Forbidden && _canManageRepositorySync;
                    _gitSyncCommandId = null;
                    _gitSyncProjectId = null;
                    _gitSyncTargetDeviceId = null;
                    _gitSyncCommandPending = false;
                    _gitSyncCommandCancellable = false;
                }
            }
        }
        catch (Exception exception)
        {
            if (_gitSyncRestoreFailures.RecordFailure())
            {
                var diagnosticId = Notifications.LogException(
                    exception,
                    "restore pending repository synchronization command",
                    new { TaskId, ProjectId = task.ProjectId, DeviceId = preflight.PipelineDeviceId });
                _gitSyncRestoreErrorMessage = Notifications.FormatDiagnosticMessage(
                    "GitSyncCommandRestoreFailed", diagnosticId);
            }
            else
                Logger.LogWarning(exception, "Transient pending GitSync command restore failure. TaskId={TaskId}, ProjectId={ProjectId}", TaskId, task.ProjectId);
        }
    }

    private async Task<bool> ReloadPipeline(CancellationToken ct = default, bool isBackground = false)
    {
        try
        {
            var result = await GetPipeline.HandleAsync(new GetPipelineCommand(new GetPipelineRequest(TaskId, _selectedPipelineDeviceId), _actorContext), ct);
            if (!result.Success)
            {
                var errorCode = result.ErrorCode ?? ErrorCodes.For(result.Kind);
                var isPermanentFailure = errorCode is ErrorCodes.Unauthorized or ErrorCodes.Forbidden
                    or ErrorCodes.NotFound or ErrorCodes.Conflict;
                if (!isBackground || isPermanentFailure || _pipelineRefreshFailures.RecordFailure())
                {
                    if (!isBackground || isPermanentFailure)
                        _pipelineRefreshFailures.RecordSuccess();
                    _pipelineRefreshErrorMessage = Notifications.FormatFailure(
                        result,
                        L["Tasks"].Value,
                        L["Load"].Value,
                        new { TaskId });
                }
                else
                    Logger.LogWarning(
                        "Transient task pipeline read failure. TaskId={TaskId}, ErrorCode={ErrorCode}, Detail={Detail}",
                        TaskId, errorCode, result.Error);
                return false;
            }

            var nextPipeline = result.Value!;
            var preflight = nextPipeline.Preflight;
            if (preflight?.IsWorkstationFixed == true)
                _selectedPipelineDeviceId = preflight.PipelineDeviceId;
            else if (_selectedPipelineDeviceId is { } selectedDeviceId
                && preflight?.AvailableWorkstations?.Any(item => item.DeviceId == selectedDeviceId && item.IsOnline) != true)
                _selectedPipelineDeviceId = null;
            else if (_selectedPipelineDeviceId is null && preflight?.PipelineDeviceId is { } resolvedDeviceId)
                _selectedPipelineDeviceId = resolvedDeviceId;

            _pipeline = nextPipeline;
            _pipelineRefreshFailures.RecordSuccess();
            _pipelineRefreshErrorMessage = null;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (!isBackground || _pipelineRefreshFailures.RecordFailure())
            {
                var diagnosticId = Notifications.LogException(
                    exception,
                    "refresh task pipeline",
                    new { TaskId });
                _pipelineRefreshErrorMessage = Notifications.FormatDiagnosticMessage(
                    "TaskPipelineRefreshUnavailable", diagnosticId);
            }
            else
            {
                Logger.LogWarning(
                    exception,
                    "Transient task pipeline read exception. TaskId={TaskId}; will retry.",
                    TaskId);
            }

            return false;
        }
    }

    public async Task ReloadWorkspace()
    {
        if (_task is null)
            return;
        var result = await WorkspaceIndex.HandleAsync(new WorkspaceIndexQuery(
            new WorkspaceIndexRequest(TaskId, Limit: 100), _actorContext));
        if (!result.Success)
        {
            Notifications.Warning(Notifications.FormatFailure(
                result, L["Tasks"].Value, L["Load"].Value, new { TaskId, Resource = "workspace" }));
            return;
        }

        _workspaceSections = result.Value!.ToList();
        if (_selectedWorkspace is not null
            && _workspaceSections.Any(section => section.Key == _selectedWorkspace.Key))
            await OnReadWorkspaceSection(_selectedWorkspace.Key);
        else if (_selectedWorkspace is not null)
            _selectedWorkspace = null;

        if (_workspaceKey == "notes/human-input"
            && _workspaceSections.Any(section => section.Key == _workspaceKey))
            SetNextHumanWorkspaceKey();
    }

    private void SetNextHumanWorkspaceKey()
    {
        var noteNumber = 0;
        var key = "notes/human-input";
        while (_workspaceSections.Any(section => section.Key == key))
        {
            noteNumber++;
            key = $"notes/human-input-{noteNumber}";
        }
        _workspaceKey = key;
    }

    public async Task OnReadWorkspaceSection(string key)
    {
        var result = await WorkspaceRead.HandleAsync(new WorkspaceReadQuery(
            new WorkspaceReadRequest(TaskId, key, Offset: 0, Limit: 8000), _actorContext));
        if (!result.Success)
        {
            Notifications.Failure(result, L["Tasks"].Value, L["Load"].Value);
            return;
        }
        _selectedWorkspace = result.Value;
    }

    public async Task OnCreateWorkspaceNote()
    {
        if (_busy || _task is null)
            return;
        if (_actorContext.UserId is null || !_actorContext.IsHuman)
        {
            Notifications.Failure(L["WorkspaceHumanIdentityRequired"].Value, L["Tasks"].Value, ErrorCodes.ValidationFailed, L["Add"].Value);
            return;
        }

        _busy = true;
        try
        {
            var result = await WorkspaceWrite.HandleAsync(new WorkspaceWriteCommand(
                new WorkspaceWriteRequest(TaskId, _workspaceKey, _workspaceTitle,
                    _workspaceAbstract, _workspaceContent, "create"), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Create"].Value);
                return;
            }
            _workspaceTitle = string.Empty;
            _workspaceAbstract = string.Empty;
            _workspaceContent = string.Empty;
            await ReloadWorkspace();
            SetNextHumanWorkspaceKey();
            await OnReadWorkspaceSection(result.Value!.Key);
            Notifications.Add(L["WorkspaceNoteCreated"].Value, Severity.Success);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ReloadSteps()
    {
        var result = await ListSteps.HandleAsync(new ListTaskStepsCommand(new ListTaskStepsRequest(TaskId), _actorContext));
        if (result.Success)
            _steps = result.Value!.ToList();
        else
            Notifications.Warning(Notifications.FormatFailure(
                result, L["Tasks"].Value, L["Load"].Value, new { TaskId, Resource = "checklist" }));

        var phases = await ListPhases.HandleAsync(new ListTaskPhasesCommand(TaskId));
        if (phases.Success)
        {
            _phases = phases.Value!.ToList();
            if (_openPhaseId is not { } selectedPhaseId || _phases.All(phase => phase.Id != selectedPhaseId))
                _openPhaseId = _phases.FirstOrDefault(phase => phase.Status == TaskPhaseStatus.Active)?.Id
                    ?? _phases.FirstOrDefault()?.Id;
        }
        else
            Notifications.Warning(Notifications.FormatFailure(
                phases, L["Tasks"].Value, L["Load"].Value, new { TaskId, Resource = "phases" }));
    }

    public void TogglePhase(Guid id) => _openPhaseId = _openPhaseId == id ? null : id;

    public async Task OnAddStep()
    {
        if (_busy || string.IsNullOrWhiteSpace(_stepTitle))
            return;
        _busy = true;
        try
        {
            var result = await AddStep.HandleAsync(new AddTaskStepCommand(new AddTaskStepRequest(TaskId, _stepTitle), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Add"].Value);
                return;
            }
            _stepTitle = string.Empty;
            await ReloadSteps();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnToggleStep(TaskStepDto step, bool done)
    {
        if (!_canManageTaskSteps)
            return;

        var result = await ToggleStep.HandleAsync(new ToggleTaskStepCommand(new ToggleTaskStepRequest(step.Id, done), _actorContext));
        if (!result.Success)
        {
            Notifications.Failure(result, L["Tasks"].Value, L["Update"].Value);
            return;
        }
        await ReloadSteps();
    }

    public async Task OnDeleteStep(TaskStepDto step)
    {
        if (!_canManageTaskSteps)
            return;

        // Audit PB-12: destructive operations must confirm before acting.
        if (!await ConfirmActionAsync(L["Delete"].Value, L["DeleteTaskStepConfirm"].Value, destructive: true))
            return;

        var result = await DeleteStep.HandleAsync(new DeleteTaskStepCommand(new DeleteTaskStepRequest(step.Id), _actorContext));
        if (!result.Success)
        {
            Notifications.Failure(result, L["Tasks"].Value, L["Delete"].Value);
            return;
        }
        await ReloadSteps();
    }

    private async Task<bool> ConfirmActionAsync(string title, string message, bool destructive = false)
    {
        var parameters = new DialogParameters
        {
            { nameof(TaskActionConfirmDialog.Message), message },
            { nameof(TaskActionConfirmDialog.ConfirmText), destructive ? L["Delete"].Value : L["Confirm"].Value },
            { nameof(TaskActionConfirmDialog.CancelText), L["Cancel"].Value },
            { nameof(TaskActionConfirmDialog.Destructive), destructive }
        };
        var reference = await Dialogs.ShowAsync(typeof(TaskActionConfirmDialog), title, parameters,
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        var result = await reference.Result;
        return result?.Data is true;
    }

    public async Task OnCancelPipeline()
    {
        if (_busy || _pipeline is null) return;
        if (!await ConfirmActionAsync(L["CancelPipeline"].Value, L["CancelPipelineConfirm"].Value))
            return;

        _busy = true;
        try
        {
            var result = await CancelPipeline.HandleAsync(
                new CancelPipelineCommand(new CancelPipelineRequest(TaskId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Cancel"].Value);
                return;
            }
            Notifications.Add(L["PipelineCancelled"].Value, Severity.Info);
            await Reload();
            await ReloadPipeline();
            await ReloadSteps();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnRestartPipeline()
    {
        if (_busy || _pipeline is null) return;
        if (!await ConfirmActionAsync(L["RestartPipeline"].Value, L["RestartPipelineConfirm"].Value))
            return;

        _busy = true;
        try
        {
            var result = await RestartPipeline.HandleAsync(
                new RestartPipelineCommand(new RestartPipelineRequest(TaskId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Restart"].Value);
                return;
            }
            Notifications.Add(L["PipelineRestarted"].Value, Severity.Success);
            await Reload();
            await ReloadPipeline();
            await ReloadSteps();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnCancelPipelineSession(PipelineSessionDto session)
    {
        if (_busy) return;
        if (!await ConfirmActionAsync(L["CancelWork"].Value, L["CancelWorkConfirm"].Value))
            return;

        _busy = true;
        try
        {
            var result = await CancelPipelineSession.HandleAsync(
                new CancelPipelineSessionCommand(new CancelPipelineSessionRequest(TaskId, session.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Cancel"].Value);
                return;
            }
            Notifications.Add(L["WorkCancellationRequested"].Value, Severity.Info);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnCancelSubtask(SubtaskDto subtask)
    {
        if (_busy) return;
        if (!await ConfirmActionAsync(L["CancelWork"].Value, L["CancelWorkConfirm"].Value))
            return;

        _busy = true;
        try
        {
            var result = await CancelSubtask.HandleAsync(
                new CancelSubtaskCommand(new CancelSubtaskRequest(TaskId, subtask.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Cancel"].Value);
                return;
            }
            Notifications.Add(L["WorkCancellationRequested"].Value, Severity.Info);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnDeleteTask()
    {
        if (_busy || !_canDeleteTask) return;
        if (!await ConfirmActionAsync(L["DeleteTask"].Value, L["DeleteTaskConfirm"].Value, destructive: true))
            return;

        _busy = true;
        try
        {
            var result = await DeleteTask.HandleAsync(
                new DeleteTaskCommand(new DeleteTaskRequest(TaskId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Delete"].Value);
                return;
            }
            Navigation.NavigateTo("/");
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnStartPipeline()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (!CanStartPlanner)
            {
                Notifications.Add(PlannerPreflightMessage, Severity.Warning);
                return;
            }
            var requestedDeviceId = _selectedPipelineDeviceId ?? _pipeline?.Preflight?.PipelineDeviceId;
            var result = await StartPipeline.HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(TaskId, requestedDeviceId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Start"].Value);
                await ReloadPipeline();
                return;
            }
            var launch = await LaunchSession.HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(result.Value!.Id, _selectedPipelineDeviceId), _actorContext));
            if (!launch.Success)
                Notifications.Failure(launch, L["Tasks"].Value, L["Start"].Value);
            else
                Notifications.Add(L["PipelineStarted"].Value, Severity.Success);
            await Reload();
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnPipelineDeviceChanged(Guid? deviceId)
    {
        if (_busy)
            return;

        _selectedPipelineDeviceId = deviceId;
        await ReloadPipeline();
    }

    public async Task OnSynchronizeRepository()
    {
        if (!_canManageRepositorySync || _busy || _gitSyncBusy || _gitSyncCommandPending
            || _gitSyncTerminalCommandAwaitingPipelineRefresh is not null || _task is null
            || _pipeline?.Preflight is not { PipelineGitSyncSupported: true, PipelineDeviceId: { } deviceId })
            return;

        var ct = _pipelinePoll?.Token ?? CancellationToken.None;
        _gitSyncBusy = true;
        try
        {
            var queued = await EnqueueGitSync.HandleAsync(
                _task.ProjectId,
                _actorContext,
                GitSyncMode.PullFastForward,
                ct,
                targetDeviceId: deviceId);
            if (!queued.Success || queued.Value is null)
            {
                Notifications.Failure(
                    queued.Error,
                    L["Tasks"].Value,
                    queued.Success ? ErrorCodes.Unclassified : queued.ErrorCode,
                    L["SynchronizeRepository"].Value,
                    new { TaskId, ProjectId = _task.ProjectId, DeviceId = deviceId });
                await ReloadPipeline(ct);
                return;
            }

            _gitSyncCommandId = queued.Value.Id;
            _gitSyncProjectId = _task.ProjectId;
            _gitSyncTargetDeviceId = deviceId;
            _gitSyncCommandPending = true;
            _gitSyncCommandCancellable = queued.Value.Status == WorkstationCommandStatus.Pending;
            var deadline = DateTime.UtcNow.AddSeconds(65);
            while (DateTime.UtcNow < deadline)
            {
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(1), ct);
                var current = await GetGitSyncCommand.HandleAsync(
                    _task.ProjectId, queued.Value.Id, _actorContext, ct);
                if (!current.Success || current.Value is null)
                {
                    Notifications.Failure(
                        current.Error,
                        L["Tasks"].Value,
                        current.ErrorCode,
                        L["Read"].Value,
                        new { TaskId, ProjectId = _task.ProjectId, CommandId = queued.Value.Id });
                    await ReloadPipeline(ct);
                    return;
                }

                _gitSyncCommandCancellable = current.Value.Status == WorkstationCommandStatus.Pending;
                if (current.Value.Status is WorkstationCommandStatus.Succeeded
                    or WorkstationCommandStatus.Failed or WorkstationCommandStatus.Cancelled)
                {
                    _gitSyncCommandId = null;
                    _gitSyncProjectId = null;
                    _gitSyncCommandPending = false;
                    _gitSyncCommandCancellable = false;
                    await HandleGitSyncTerminalCommandAsync(current.Value, ct);
                    return;
                }
            }

            _gitSyncCommandPending = true;
            Notifications.Add(L["GitSyncStillRunning"].Value, Severity.Info);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page is being disposed; the command remains durable and preflight polling resumes on return.
        }
        catch (Exception exception)
        {
            var operationContext = new { TaskId, ProjectId = _task?.ProjectId, DeviceId = deviceId };

            _gitSyncCommandPending = _gitSyncCommandId is not null;
            try
            {
                await ReloadPipeline(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The component is being disposed; the queued command remains durable.
            }
            catch (Exception refreshException)
            {
                Logger.LogWarning(refreshException,
                    "Could not refresh repository preflight after sync exception. TaskId={TaskId}", TaskId);
            }

            Notifications.ReportException(exception, "GitSyncStartFailed", "start repository synchronization", operationContext);
        }
        finally
        {
            _gitSyncBusy = false;
        }
    }

    public async Task OnCancelGitSync()
    {
        if (!_canManageRepositorySync || _gitSyncBusy || !_gitSyncCommandCancellable
            || _gitSyncCommandId is not { } commandId
            || _gitSyncProjectId is not { } projectId)
            return;

        if (!await ConfirmActionAsync(L["Cancel"].Value, L["GitSyncCancelPendingConfirm"].Value))
            return;

        _gitSyncBusy = true;
        var ct = _pipelinePoll?.Token ?? CancellationToken.None;
        try
        {
            var result = await CancelGitSync.HandleAsync(projectId, commandId, _actorContext, ct);
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Cancel"].Value);
                await ReloadPipeline(ct);
                return;
            }

            _gitSyncCommandId = null;
            _gitSyncProjectId = null;
            _gitSyncTargetDeviceId = null;
            _gitSyncCommandPending = false;
            _gitSyncCommandCancellable = false;
            Notifications.Info(L["GitSyncCancelledBeforeStart"].Value);
            await ReloadPipeline(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page is being disposed; the server-side cancellation request may already have completed.
        }
        catch (Exception exception)
        {
            Notifications.ReportException(
                exception,
                "GitSyncCancelFailed",
                "cancel queued repository synchronization",
                new { TaskId, ProjectId = projectId, CommandId = commandId });
        }
        finally
        {
            _gitSyncBusy = false;
        }
    }

    private async Task HandleGitSyncTerminalCommandAsync(
        WorkstationCommandDto command,
        CancellationToken ct)
    {
        // The selected native workstation may change while GitSync is running. Re-read
        // preflight before reporting success: only a result for both the originally queued
        // target and the currently selected pipeline target can unblock this task.
        if (!await ReloadPipeline(ct))
        {
            _gitSyncTerminalCommandAwaitingPipelineRefresh = command;
            return;
        }

        ReportGitSyncTerminalCommand(command);
    }

    private void ReportGitSyncTerminalCommand(WorkstationCommandDto command)
    {
        var currentTargetDeviceId = _pipeline?.Preflight?.PipelineDeviceId;
        if (_gitSyncTargetDeviceId is not { } targetDeviceId
            || targetDeviceId != command.DeviceId
            || currentTargetDeviceId != command.DeviceId)
        {
            Logger.LogInformation(
                "GitSync command {CommandId} completed on workstation {CommandDeviceId}; queued target {QueuedTargetDeviceId}, current pipeline target {CurrentTargetDeviceId}, task {TaskId}",
                command.Id, command.DeviceId, _gitSyncTargetDeviceId, currentTargetDeviceId, TaskId);
            _gitSyncTargetDeviceId = null;
            Notifications.Add(L["GitSyncOtherWorkstationFinished"].Value, Severity.Info);
            return;
        }

        if (command.Status == WorkstationCommandStatus.Failed)
        {
            Notifications.Failure(
                command.Error,
                L["Tasks"].Value,
                ErrorCodes.InternalError,
                L["SynchronizeRepository"].Value,
                new { TaskId, ProjectId = _task?.ProjectId, DeviceId = command.DeviceId, CommandId = command.Id });
        }
        else if (command.Status == WorkstationCommandStatus.Cancelled)
        {
            switch (command.Error)
            {
                case "GitSyncPendingExpired":
                    Notifications.Warning(L["GitSyncPendingExpired"].Value);
                    break;
                case "GitSyncCancelledByUser":
                    Notifications.Info(L["GitSyncCancelledBeforeStart"].Value);
                    break;
                default:
                    Notifications.Warning(L["CommandCancelled"].Value);
                    break;
            }
        }
        else if (command.Status == WorkstationCommandStatus.Succeeded)
        {
            GitSyncResultDto? result = null;
            string? resultDiagnosticId = null;
            if (!string.IsNullOrWhiteSpace(command.ResultJson))
            {
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                options.Converters.Add(new JsonStringEnumConverter());
                try
                {
                    result = JsonSerializer.Deserialize<GitSyncResultDto>(command.ResultJson, options);
                }
                catch (JsonException exception)
                {
                    resultDiagnosticId = Notifications.LogException(
                        exception,
                        "parse repository synchronization result",
                        new { TaskId, ProjectId = _task?.ProjectId, DeviceId = command.DeviceId, CommandId = command.Id });
                }
            }

            if (result is null)
            {
                var message = resultDiagnosticId is not null
                    ? Notifications.FormatDiagnosticMessage("GitSyncResultUnavailable", resultDiagnosticId)
                    : Notifications.FormatUnknownReasonCode(
                        "MissingResultPayload",
                        "GitSyncResultUnavailable",
                        "read repository synchronization result",
                        new { TaskId, ProjectId = _task?.ProjectId, DeviceId = command.DeviceId, CommandId = command.Id });
                Notifications.Error(message);
            }
            else if (IsVerifiedFastForward(result))
            {
                Notifications.Add(L["GitSyncOutcomeFastForwarded"].Value, Severity.Success);
            }
            else if (IsVerifiedUpToDate(result))
            {
                Notifications.Add(L["GitSyncOutcomeUpToDate"].Value, Severity.Success);
            }
            else if (result.ReasonCode is { } reason)
            {
                Notifications.Warning(GitSyncReasonText(reason, result.Stderr, command.Id));
            }
            else
            {
                Notifications.Warning(Notifications.FormatUnknownReasonCode(
                    "MissingReasonCode",
                    "GitSyncReasonUnknown",
                    "report repository synchronization result",
                    new { TaskId, ProjectId = _task?.ProjectId, DeviceId = command.DeviceId, CommandId = command.Id, result.Stderr }));
            }
        }

        _gitSyncTargetDeviceId = null;
    }

    public string GitSyncReasonText(GitSyncRefusalCode reason, string? stderr = null, Guid? commandId = null)
    {
        var localized = L["GitSyncReason" + reason];
        if (localized.ResourceNotFound)
        {
            return Notifications.FormatUnknownReasonCode(
                reason.ToString(),
                "GitSyncReasonUnknown",
                "read repository synchronization status",
                new { TaskId, ProjectId = _task?.ProjectId, CommandId = commandId, Stderr = stderr });
        }

        return localized.Value;
    }

    private static bool IsVerifiedFastForward(GitSyncResultDto result) =>
        result.Outcome == GitSyncOutcome.FastForwarded
        && result.Behind == 0
        && result.Clean
        && result.HasUpstream
        && !result.Detached
        && !result.Diverged
        && result.ReasonCode is null
        && HasValidGitCommit(result.HeadBefore)
        && HasValidGitCommit(result.HeadAfter)
        && !string.Equals(result.HeadBefore, result.HeadAfter, StringComparison.OrdinalIgnoreCase);

    private static bool IsVerifiedUpToDate(GitSyncResultDto result) =>
        result.Outcome == GitSyncOutcome.UpToDate
        && result.Behind == 0
        && result.HasUpstream
        && !result.Detached
        && !result.Diverged
        && result.ReasonCode is null
        && HasValidGitCommit(result.HeadBefore)
        && string.Equals(result.HeadBefore, result.HeadAfter, StringComparison.OrdinalIgnoreCase);

    private static bool HasValidGitCommit(string? value) =>
        value is { Length: 40 or 64 }
        && value.All(character => character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');

    public async Task OnRequestLanding(string rationale)
    {
        if (_busy || _task is null || !CanManageLanding)
            return;
        _busy = true;
        try
        {
            var result = await RequestLanding.HandleAsync(new RequestLandingCommand(
                new RequestLandingRequest(TaskId, rationale), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Request"].Value);
                return;
            }
            Notifications.Add(L["LandingPreviewQueued"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnExecuteLanding(LandingAttemptDto attempt)
    {
        if (_busy || !CanManageLanding)
            return;
        _busy = true;
        try
        {
            var result = await ExecuteLanding.HandleAsync(new ExecuteLandingCommand(
                new ExecuteLandingRequest(TaskId, attempt.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Execute"].Value);
                return;
            }
            Notifications.Add(L["LandingExecuteQueued"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnRevertLanding(LandingAttemptDto attempt)
    {
        if (_busy || !CanManageLanding)
            return;
        var confirmed = await Dialogs.ShowMessageBoxAsync(
            L["RevertLanding"].Value,
            L["RevertLandingConfirm"].Value,
            yesText: L["RevertLanding"].Value,
            cancelText: L["Cancel"].Value);
        if (confirmed != true)
            return;

        _busy = true;
        try
        {
            var result = await RevertLanding.HandleAsync(new RevertLandingCommand(
                new RevertLandingRequest(TaskId, attempt.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Revert"].Value);
                return;
            }
            Notifications.Add(L["LandingRevertQueued"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnStartActorSession(SubtaskDto subtask)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var result = await StartActorSession.HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(TaskId, subtask.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Start"].Value);
                return;
            }
            var launch = await LaunchSession.HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(result.Value!.Id), _actorContext));
            if (!launch.Success)
                Notifications.Failure(launch, L["Tasks"].Value, L["Start"].Value);
            else
                Notifications.Add(L["SessionLaunched"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnLaunchSession(PipelineSessionDto session)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var result = await LaunchSession.HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(session.Id, _selectedPipelineDeviceId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Start"].Value);
                return;
            }
            Notifications.Add(L["SessionLaunched"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnRetrySession(PipelineSessionDto previous)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var result = await RetrySession.HandleAsync(
                new RetryPipelineSessionCommand(new RetryPipelineSessionRequest(previous.Id), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Restart"].Value);
                return;
            }

            var launch = await LaunchSession.HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(result.Value!.Id), _actorContext));
            if (!launch.Success)
                Notifications.Failure(launch, L["Tasks"].Value, L["Start"].Value);
            else
                Notifications.Add(L["SessionLaunched"].Value, Severity.Success);
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task OnStartReview()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (_pipeline?.Preflight is not
                {
                    HasOnlineSupportedWorkstation: true,
                    ReviewModelConfigured: true,
                    PipelineWorkstationBlockedReason: null
                })
            {
                Notifications.Add(ReviewPreflightMessage, Severity.Warning);
                return;
            }
            var result = await StartReview.HandleAsync(new StartReviewCommand(new StartReviewRequest(TaskId), _actorContext));
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Start"].Value);
                return;
            }
            var launch = await LaunchSession.HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(result.Value!.Id), _actorContext));
            if (!launch.Success)
                Notifications.Failure(launch, L["Tasks"].Value, L["Start"].Value);
            else
                Notifications.Add(L["ReviewStarted"].Value, Severity.Success);
            await Reload();
            await ReloadPipeline();
        }
        finally
        {
            _busy = false;
        }
    }

    private IReadOnlyList<SubtaskDto> ReopenableSubtasks =>
        _pipeline?.Subtasks.Where(s => s.Status is SubtaskStatus.Done or SubtaskStatus.Failed).ToList()
        ?? new List<SubtaskDto>();

    public async Task OpenPipelineDialog(PipelineDialogMode mode, SubtaskDto? subtask = null)
    {
        if (_busy) return;
        if ((mode is PipelineDialogMode.ReviewApprove or PipelineDialogMode.ReviewReopen)
            && !_canSubmitReviewVerdict)
            return;
        _busy = true;
        try
        {
            var parameters = new DialogParameters
            {
                { nameof(PipelineDialog.Params), new PipelineDialogParams(mode, TaskId, _actorContext, subtask, ReopenableSubtasks) }
            };
            var reference = await Dialogs.ShowAsync(typeof(PipelineDialog), DialogTitle(mode), parameters, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true, BackdropClick = false });
            var result = await reference.Result;
            if (result?.Data is true)
            {
                await ReloadPipeline();
                await Reload();
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private string DialogTitle(PipelineDialogMode mode) => mode switch
    {
        PipelineDialogMode.CreateSubtask => L["CreateSubtask"].Value,
        PipelineDialogMode.ReportResult => L["ReportResult"].Value,
        PipelineDialogMode.FailSubtask => L["FailSubtask"].Value,
        PipelineDialogMode.ReviewApprove => L["Approve"].Value,
        PipelineDialogMode.ReviewReopen => L["ReopenSubtask"].Value,
        PipelineDialogMode.ConfirmClose => L["ConfirmClose"].Value,
        PipelineDialogMode.ForceClose => L["ForceClose"].Value,
        _ => L["Pipeline"].Value
    };

    private string SubtaskStatusLabel(SubtaskStatus status) => status == SubtaskStatus.Done
        ? L["SubtaskReported"].Value
        : L[status.ToString()].Value;

    private string PipelineStageLabel(TaskPipelineStage stage) => stage switch
    {
        TaskPipelineStage.Planning => L["StagePlanning"].Value,
        TaskPipelineStage.Executing => L["StageExecuting"].Value,
        TaskPipelineStage.ReopenedForRevision => L["StageReopenedForRevision"].Value,
        TaskPipelineStage.Reviewing => L["StageReviewing"].Value,
        TaskPipelineStage.Approved => L["StageApproved"].Value,
        TaskPipelineStage.Closed => L["Closed"].Value,
        TaskPipelineStage.Cancelled => L["StageCancelled"].Value,
        _ => L["PipelineNotStarted"].Value
    };

    private string RoleLabel(PipelineRole role) => role switch
    {
        PipelineRole.Planner => L["RoleBindingPlanner"].Value,
        PipelineRole.Actor => L["RoleBindingActor"].Value,
        PipelineRole.Review => L["Review"].Value,
        _ => role.ToString()
    };

    private void Reset()
    {
        _task = null;
        _versionImpact = null;
        _releaseManagementEnabled = false;
        _taskLoadErrorMessage = null;
        _taskLoadFailures = new();
        _status = TaskItemStatus.Todo;
        _loading = true;
        StopPolling();
        _pipeline = null;
        _busy = false;
        _gitSyncBusy = false;
        _canManageRepositorySync = false;
        _canDeleteTask = false;
        _canSubmitReviewVerdict = false;
        _canManageTaskSteps = false;
        _reviewers = null;
        _reviewersLoadFailed = false;
        _membersLoadFailed = false;
        _allMembers = [];
        _assigneeUserId = null;
        _gitSyncCommandPending = false;
        _gitSyncCommandCancellable = false;
        _pipelineRefreshErrorMessage = null;
        _gitSyncRestoreErrorMessage = null;
        _pipelineRefreshFailures = new();
        _gitSyncRestoreFailures = new();
        _gitSyncCommandId = null;
        _gitSyncProjectId = null;
        _gitSyncTargetDeviceId = null;
        _gitSyncTerminalCommandAwaitingPipelineRefresh = null;
        _isAdmin = false;
        _actorContext = ActorContext.Anonymous;
        _taskProposals = [];
        _taskContentHistory = [];
        _showTaskContentHistory = false;
        _taskHistoryLoading = false;
        _workspaceSections = [];
        _selectedWorkspace = null;
        _workspaceKey = "notes/human-input";
        _workspaceTitle = string.Empty;
        _workspaceAbstract = string.Empty;
        _workspaceContent = string.Empty;
        _selectedPipelineDeviceId = null;
        _userId = null;
        _labels = [];
        _milestones = [];
        _steps = [];
        _phases = [];
        _openPhaseId = null;
        _stepTitle = string.Empty;
    }
}