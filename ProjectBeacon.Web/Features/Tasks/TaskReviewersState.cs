using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Web.Shared;

namespace ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Circuit-scoped state of the task detail page's Reviewers tab: the assignment list,
/// the assign/revoke controls' busy surface, and the project-member candidates behind
/// the assign dropdown. Reset on every page init because a circuit can navigate between
/// task pages without disposing the scope.
/// </summary>
internal sealed class TaskReviewersState
{
    private readonly TaskDetailState Detail;
    private readonly ListTaskReviewerAssignmentsHandler ListReviewers;
    private readonly AssignTaskReviewerHandler AssignReviewer;
    private readonly RevokeTaskReviewerHandler RevokeReviewer;
    private readonly GetProjectMembersHandler ListProjectMembers;
    private readonly ILogger<TaskDetail> Logger;
    private readonly IStringLocalizer<ProjectBeacon.Web.Resources.Web> L;
    private readonly IUiNotificationService Notifications;

    public TaskReviewersState(
        TaskDetailState detail,
        ListTaskReviewerAssignmentsHandler listReviewers,
        AssignTaskReviewerHandler assignReviewer,
        RevokeTaskReviewerHandler revokeReviewer,
        GetProjectMembersHandler listProjectMembers,
        ILogger<TaskDetail> logger,
        IStringLocalizer<ProjectBeacon.Web.Resources.Web> l,
        IUiNotificationService notifications)
    {
        Detail = detail;
        ListReviewers = listReviewers;
        AssignReviewer = assignReviewer;
        RevokeReviewer = revokeReviewer;
        ListProjectMembers = listProjectMembers;
        Logger = logger;
        L = l;
        Notifications = notifications;
    }

    public IReadOnlyList<TaskReviewerAssignmentDto>? Reviewers => _reviewers;
    public bool ReviewersLoadFailed => _reviewersLoadFailed;
    public bool MembersLoadFailed => _membersLoadFailed;
    public Guid? AssigneeUserId => _assigneeUserId;

    private IReadOnlyList<TaskReviewerAssignmentDto>? _reviewers;
    private bool _reviewersLoadFailed;
    private bool _membersLoadFailed;
    private IReadOnlyList<ProjectMemberDto> _allMembers = [];
    private Guid? _assigneeUserId;

    /// <summary>
    /// Reviewer assignment surface (notifications/readiness contract §10.8): the assigned
    /// reviewer list is visible to every project reader; the assign/revoke controls only to
    /// Owner/Admin holders. The handler re-checks both rules server-side.
    /// </summary>
    public async Task ReloadReviewersAsync()
    {
        if (Detail.Task is null)
            return;
        var generation = Detail.CurrentGeneration;

        // Keep the last known list and the admin's in-progress selection across reloads:
        // unrelated mutations must not wipe the assign dropdown, and a transient query
        // failure must not blank the panel. A failed fetch retries once, then degrades
        // to the previous list (or an empty one on first load) with a warning logged.
        IReadOnlyList<TaskReviewerAssignmentDto>? reviewers;
        var fetchFailed = false;
        try
        {
            reviewers = await ListReviewers.HandleAsync(
                new ListTaskReviewerAssignmentsQuery(Detail.ActorContext, Detail.Task.Id));
        }
        catch (Exception exception)
        {
            if (Detail.CurrentGeneration != generation)
                return;
            Logger.LogWarning(
                exception, "Reviewer assignment list failed for task {TaskId}; retrying once.", Detail.TaskId);
            try
            {
                reviewers = await ListReviewers.HandleAsync(
                    new ListTaskReviewerAssignmentsQuery(Detail.ActorContext, Detail.Task.Id));
            }
            catch (Exception retryException)
            {
                if (Detail.CurrentGeneration != generation)
                    return;
                Logger.LogWarning(
                    retryException, "Reviewer assignment list retry failed for task {TaskId}.", Detail.TaskId);
                fetchFailed = true;
                reviewers = _reviewers ?? [];
            }
        }

        if (Detail.CurrentGeneration != generation)
            return;
        _reviewersLoadFailed = fetchFailed;
        _reviewers = reviewers;
        Detail.IncrementRenderVersion();
        if (!Detail.IsAdmin)
            return;

        // The member list only feeds the assign dropdown; a fault there must not escape
        // into the circuit (the same raw-query exposure exists on every sibling load).
        try
        {
            var members = await ListProjectMembers.HandleAsync(
                new GetProjectMembersCommand(
                    new GetProjectMembersRequest(Detail.Task.ProjectId), Detail.ActorContext));
            if (Detail.CurrentGeneration != generation)
                return;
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
                    "Project member list denied for task {TaskId}: {Error}", Detail.TaskId, members.Error);
            }
        }
        catch (Exception exception)
        {
            if (Detail.CurrentGeneration != generation)
                return;
            Logger.LogWarning(
                exception, "Project member list failed for task {TaskId}; assign candidates stay empty.", Detail.TaskId);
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

    public void OnAssigneeChanged(Guid? userId)
    {
        _assigneeUserId = userId;
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    public async Task OnRetryReviewers()
    {
        if (Detail.Busy)
            return;
        var generation = Detail.CurrentGeneration;

        Detail.Busy = true;
        try
        {
            await ReloadReviewersAsync();
            if (Detail.CurrentGeneration != generation)
                return;
        }
        finally
        {
            if (Detail.CurrentGeneration == generation)
                Detail.Busy = false;
        }
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    public async Task OnAssignReviewer()
    {
        if (Detail.Busy || Detail.Task is null || _assigneeUserId is not { } reviewerUserId)
            return;
        var generation = Detail.CurrentGeneration;

        Detail.Busy = true;
        try
        {
            var result = await AssignReviewer.HandleAsync(
                new AssignTaskReviewerCommand(
                    new AssignTaskReviewerRequest(Detail.Task.Id, reviewerUserId), Detail.ActorContext));
            if (Detail.CurrentGeneration != generation)
                return;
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
            if (Detail.CurrentGeneration == generation)
                Detail.Busy = false;
        }
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    public async Task OnRevokeReviewer(Guid reviewerUserId)
    {
        if (Detail.Busy || Detail.Task is null)
            return;
        var generation = Detail.CurrentGeneration;

        // Audit PB-12: revoking removes the reviewer's access; confirm first.
        if (!await Detail.ConfirmActionAsync(L["Revoke"].Value, L["RevokeReviewerConfirm"].Value, destructive: true))
            return;
        if (Detail.CurrentGeneration != generation)
            return;

        Detail.Busy = true;
        try
        {
            var result = await RevokeReviewer.HandleAsync(
                new RevokeTaskReviewerCommand(
                    new RevokeTaskReviewerRequest(Detail.Task.Id, reviewerUserId), Detail.ActorContext));
            if (Detail.CurrentGeneration != generation)
                return;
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
            if (Detail.CurrentGeneration == generation)
                Detail.Busy = false;
        }
        Detail.IncrementRenderVersion();
        Detail.NotifyPageChanged();
    }

    internal void Reset()
    {
        _reviewers = null;
        _reviewersLoadFailed = false;
        _membersLoadFailed = false;
        _allMembers = [];
        _assigneeUserId = null;
    }
}