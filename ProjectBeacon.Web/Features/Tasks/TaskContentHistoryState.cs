using Microsoft.Extensions.Localization;
using MudBlazor;
using ProjectBeacon.Application.Context;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Shared;

namespace ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Circuit-scoped state of the task detail page's Content history tab: the version list,
/// its visibility flag, and the in-flight load/restore busy surface. Reset on every page
/// init because a circuit can navigate between task pages without disposing the scope.
/// </summary>
internal sealed class TaskContentHistoryState
{
    private readonly TaskDetailState Detail;
    private readonly ListContentVersionsHandler ListContentVersions;
    private readonly RestoreContentVersionHandler RestoreContentVersion;
    private readonly IStringLocalizer<ProjectBeacon.Web.Resources.Web> L;
    private readonly IUiNotificationService Notifications;

    public TaskContentHistoryState(
        TaskDetailState detail,
        ListContentVersionsHandler listContentVersions,
        RestoreContentVersionHandler restoreContentVersion,
        IStringLocalizer<ProjectBeacon.Web.Resources.Web> l,
        IUiNotificationService notifications)
    {
        Detail = detail;
        ListContentVersions = listContentVersions;
        RestoreContentVersion = restoreContentVersion;
        L = l;
        Notifications = notifications;
    }

    public List<ContentVersionDto> TaskContentHistory => _taskContentHistory;
    public bool ShowTaskContentHistory => _showTaskContentHistory;
    public bool TaskHistoryLoading => _taskHistoryLoading;

    private List<ContentVersionDto> _taskContentHistory = [];
    private bool _showTaskContentHistory;
    private bool _taskHistoryLoading;

    public async Task LoadTaskContentHistory()
    {
        if (Detail.Task is null || _taskHistoryLoading)
            return;
        var generation = Detail.CurrentGeneration;

        _showTaskContentHistory = true;
        _taskHistoryLoading = true;
        try
        {
            var result = await ListContentVersions.HandleAsync(
                Detail.Task.ProjectId,
                ContentTargetKind.TaskDescription,
                Detail.Task.Id,
                Detail.ActorContext,
                limit: 50);
            if (Detail.CurrentGeneration != generation)
                return;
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
            if (Detail.CurrentGeneration == generation)
                _taskHistoryLoading = false;
        }
        Detail.IncrementRenderVersion();
    }

    public async Task RestoreTaskContentVersion(ContentVersionDto version)
    {
        if (Detail.Task is null || Detail.Busy || version.TargetKind != ContentTargetKind.TaskDescription
            || version.TargetId != Detail.Task.Id || version.Revision >= Detail.Task.ContentRevision)
            return;
        var generation = Detail.CurrentGeneration;

        Detail.Busy = true;
        try
        {
            var restored = await RestoreContentVersion.HandleAsync(new RestoreContentVersionCommand(
                Detail.Task.ProjectId,
                version.Id,
                Detail.Task.ContentRevision,
                Detail.ActorContext,
                ContentTargetKind.TaskDescription,
                Detail.Task.Id));
            if (Detail.CurrentGeneration != generation)
                return;
            if (!restored.Success)
            {
                Notifications.Failure(restored, L["Tasks"].Value, L["Restore"].Value);
                return;
            }

            await Detail.Reload();
            if (Detail.CurrentGeneration != generation)
                return;
            await LoadTaskContentHistory();
            if (Detail.CurrentGeneration != generation)
                return;
            Notifications.Add(L["RestoredRevision"].Value, Severity.Success);
        }
        finally
        {
            if (Detail.CurrentGeneration == generation)
                Detail.Busy = false;
        }
        Detail.IncrementRenderVersion();
    }

    internal void Reset()
    {
        _taskContentHistory = [];
        _showTaskContentHistory = false;
        _taskHistoryLoading = false;
    }
}