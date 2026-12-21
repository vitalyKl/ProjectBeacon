using Microsoft.Extensions.Localization;
using MudBlazor;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Web.Shared;

namespace ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Circuit-scoped state of the task detail page's workspace surfaces: the "Agent results"
/// and "Workspace" tabs share the section index, the selected section, and the human-note
/// form. Reset on every page init because a circuit can navigate between task pages
/// without disposing the scope.
/// </summary>
internal sealed class TaskWorkspaceState
{
    private readonly TaskDetailState Detail;
    private readonly WorkspaceIndexHandler WorkspaceIndex;
    private readonly WorkspaceReadHandler WorkspaceRead;
    private readonly WorkspaceWriteHandler WorkspaceWrite;
    private readonly IStringLocalizer<ProjectBeacon.Web.Resources.Web> L;
    private readonly IUiNotificationService Notifications;

    public TaskWorkspaceState(
        TaskDetailState detail,
        WorkspaceIndexHandler workspaceIndex,
        WorkspaceReadHandler workspaceRead,
        WorkspaceWriteHandler workspaceWrite,
        IStringLocalizer<ProjectBeacon.Web.Resources.Web> l,
        IUiNotificationService notifications)
    {
        Detail = detail;
        WorkspaceIndex = workspaceIndex;
        WorkspaceRead = workspaceRead;
        WorkspaceWrite = workspaceWrite;
        L = l;
        Notifications = notifications;
    }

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

    private List<TaskWorkspaceSectionSummaryDto> _workspaceSections = [];
    private TaskWorkspaceSectionDto? _selectedWorkspace;
    private string _workspaceKey = "notes/human-input";
    private string _workspaceTitle = string.Empty;
    private string _workspaceAbstract = string.Empty;
    private string _workspaceContent = string.Empty;

    public async Task ReloadWorkspace()
    {
        if (Detail.Task is null)
            return;
        var generation = Detail.CurrentGeneration;
        var result = await WorkspaceIndex.HandleAsync(new WorkspaceIndexQuery(
            new WorkspaceIndexRequest(Detail.TaskId, Limit: 100), Detail.ActorContext));
        if (Detail.CurrentGeneration != generation)
            return;
        if (!result.Success)
        {
            Notifications.Warning(Notifications.FormatFailure(
                result, L["Tasks"].Value, L["Load"].Value, new { TaskId = Detail.TaskId, Resource = "workspace" }));
            return;
        }

        _workspaceSections = result.Value!.ToList();
        if (_selectedWorkspace is not null
            && _workspaceSections.Any(section => section.Key == _selectedWorkspace.Key))
        {
            await OnReadWorkspaceSection(_selectedWorkspace.Key);
            if (Detail.CurrentGeneration != generation)
                return;
        }
        else if (_selectedWorkspace is not null)
            _selectedWorkspace = null;

        if (_workspaceKey == "notes/human-input"
            && _workspaceSections.Any(section => section.Key == _workspaceKey))
            SetNextHumanWorkspaceKey();

        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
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
        var generation = Detail.CurrentGeneration;
        var result = await WorkspaceRead.HandleAsync(new WorkspaceReadQuery(
            new WorkspaceReadRequest(Detail.TaskId, key, Offset: 0, Limit: 8000), Detail.ActorContext));
        if (Detail.CurrentGeneration != generation)
            return;
        if (!result.Success)
        {
            Notifications.Failure(result, L["Tasks"].Value, L["Load"].Value);
            return;
        }
        _selectedWorkspace = result.Value;
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    public async Task OnCreateWorkspaceNote()
    {
        if (Detail.Busy || Detail.Task is null)
            return;
        if (Detail.ActorContext.UserId is null || !Detail.ActorContext.IsHuman)
        {
            Notifications.Failure(L["WorkspaceHumanIdentityRequired"].Value, L["Tasks"].Value, ErrorCodes.ValidationFailed, L["Add"].Value);
            return;
        }
        var generation = Detail.CurrentGeneration;

        Detail.Busy = true;
        try
        {
            var result = await WorkspaceWrite.HandleAsync(new WorkspaceWriteCommand(
                new WorkspaceWriteRequest(Detail.TaskId, _workspaceKey, _workspaceTitle,
                    _workspaceAbstract, _workspaceContent, "create"), Detail.ActorContext));
            if (Detail.CurrentGeneration != generation)
                return;
            if (!result.Success)
            {
                Notifications.Failure(result, L["Tasks"].Value, L["Create"].Value);
                return;
            }
            _workspaceTitle = string.Empty;
            _workspaceAbstract = string.Empty;
            _workspaceContent = string.Empty;
            await ReloadWorkspace();
            if (Detail.CurrentGeneration != generation)
                return;
            SetNextHumanWorkspaceKey();
            await OnReadWorkspaceSection(result.Value!.Key);
            if (Detail.CurrentGeneration != generation)
                return;
            Notifications.Add(L["WorkspaceNoteCreated"].Value, Severity.Success);
        }
        finally
        {
            if (Detail.CurrentGeneration == generation)
                Detail.Busy = false;
        }
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    internal void Reset()
    {
        _workspaceSections = [];
        _selectedWorkspace = null;
        _workspaceKey = "notes/human-input";
        _workspaceTitle = string.Empty;
        _workspaceAbstract = string.Empty;
        _workspaceContent = string.Empty;
    }
}