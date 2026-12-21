using Microsoft.Extensions.Localization;
using ProjectBeacon.Application.Proposals;
using ProjectBeacon.Web.Shared;

namespace ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Circuit-scoped state of the task detail page's Proposals tab. Reset on every page init
/// because a circuit can navigate between task pages without disposing the scope.
/// </summary>
internal sealed class TaskProposalsState
{
    private readonly TaskDetailState Detail;
    private readonly ListProposalsHandler ListProposals;
    private readonly IStringLocalizer<ProjectBeacon.Web.Resources.Web> L;
    private readonly IUiNotificationService Notifications;

    public TaskProposalsState(
        TaskDetailState detail,
        ListProposalsHandler listProposals,
        IStringLocalizer<ProjectBeacon.Web.Resources.Web> l,
        IUiNotificationService notifications)
    {
        Detail = detail;
        ListProposals = listProposals;
        L = l;
        Notifications = notifications;
    }

    public List<ProposalDto> TaskProposals => _taskProposals;

    private List<ProposalDto> _taskProposals = [];

    public async Task ReloadTaskProposals()
    {
        if (Detail.Task is null || !Detail.ActorContext.IsHuman)
        {
            _taskProposals = [];
            return;
        }

        var generation = Detail.CurrentGeneration;
        var proposals = await ListProposals.HandleAsync(
            new ListProposalsQuery(Detail.Task.ProjectId, TaskId: Detail.TaskId, Limit: 100),
            Detail.ActorContext);
        if (Detail.CurrentGeneration != generation)
            return;
        if (proposals.Success)
        {
            _taskProposals = proposals.Value!.ToList();
            Detail.IncrementRenderVersion();
        }
        else
            Notifications.Warning(Notifications.FormatFailure(proposals, L["Tasks"].Value, L["Load"].Value,
                new { TaskId = Detail.TaskId, Resource = "proposals" }));
    }

    internal void Reset()
    {
        _taskProposals = [];
    }
}