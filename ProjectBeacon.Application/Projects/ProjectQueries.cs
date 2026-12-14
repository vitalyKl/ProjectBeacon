namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Common;
using Application.Identity;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Asks for the caller's current project. The result is null when none is selected.
/// </summary>
public record GetCurrentProjectQuery : IQuery<Result<ProjectDto?>>;
/// <summary>
/// Returns the caller's current project, or null when none is selected.
/// </summary>
public class GetCurrentProjectHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetCurrentProjectHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new AuthorizationService())
    {
    }

    public GetCurrentProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public Task<Result<ProjectDto?>> HandleAsync(CancellationToken ct = default)
        => HandleCoreAsync(userId: null, isAdmin: false, preferredProjectId: null, actor: null, ct);

    public Task<Result<ProjectDto?>> HandleAsync(ActorContext actor, CancellationToken ct = default)
        => HandleCoreAsync(actor.UserId, actor.IsAdmin, actor.ProjectId, actor, ct);

    public Task<Result<ProjectDto?>> HandleAsync(
        Guid? userId, bool isAdmin, Guid? preferredProjectId = null, CancellationToken ct = default)
        => HandleCoreAsync(userId, isAdmin, preferredProjectId, actor: null, ct);

    private async Task<Result<ProjectDto?>> HandleCoreAsync(
        Guid? userId,
        bool isAdmin,
        Guid? preferredProjectId,
        ActorContext? actor,
        CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (userId is { } uid)
        {
            var (projectId, _) = await CurrentProjectLookup.ForUserAsync(db, uid, isAdmin, preferredProjectId, ct);
            if (projectId is null)
                return Result.Ok<ProjectDto?>(null);

            var found = await db.Projects.IgnoreQueryFilters()
                .FirstOrDefaultAsync(p => p.Id == projectId.Value && p.DeletedAtUtc == null, ct);
            if (found is null)
                return Result.Ok<ProjectDto?>(null);

            var includeTrustedReviewCommand = false;
            if (actor is { } caller)
            {
                var administer = await _authorization.CanAsync(
                    db, caller, ResourceType.Project, AuthAction.Administer,
                    projectId: found.Id, ct: ct);
                includeTrustedReviewCommand = administer.Success;
            }

            return Result.Ok<ProjectDto?>(MapToDto(found, includeTrustedReviewCommand));
        }

        var project = await db.Projects.OrderBy(p => p.CreatedAt).FirstOrDefaultAsync(ct);
        if (project is null)
            return Result.Ok<ProjectDto?>(null);

        // Calls without a verified actor are informational and never expose the
        // trusted shell command.
        return Result.Ok<ProjectDto?>(MapToDto(project, includeTrustedReviewCommand: false));
    }

    private static ProjectDto MapToDto(Project project, bool includeTrustedReviewCommand) =>
        new(
            project.Id,
            project.Name,
            project.Description,
            project.OrgId,
            project.CreatedAt,
            project.UpdatedAt,
            includeTrustedReviewCommand ? project.ReviewCheckCommand : null,
            project.Revision);
}
/// <summary>
/// Counts for the dashboard: projects, tasks, in progress, and done.
/// </summary>
public record DashboardCountsDto(int Projects, int Tasks, int InProgress, int Done);
/// <summary>
/// Counts tasks on the current project for the dashboard.
/// </summary>
public class GetDashboardCountsHandler
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetDashboardCountsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<DashboardCountsDto>> HandleAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var projects = await db.Projects.CountAsync(ct);
        var tasks = await db.Tasks.Select(t => t.Status).ToListAsync(ct);
        return Result.Ok(new DashboardCountsDto(
            projects,
            tasks.Count,
            tasks.Count(s => s == TaskItemStatus.InProgress),
            tasks.Count(s => s == TaskItemStatus.Done)));
    }
}
/// <summary>
/// One of the caller's projects with task counts and last activity.
/// </summary>
public record ProjectSummaryDto(
    Guid Id,
    string Name,
    string? Description,
    Guid OrgId,
    int TotalTasks,
    int Todo,
    int InProgress,
    int Done,
    DateTime LastActivity);
/// <summary>
/// A task row for the recent-activity list.
/// </summary>
public record RecentTaskDto(
    Guid Id,
    string Title,
    TaskItemStatus Status,
    Guid ProjectId,
    string ProjectName,
    DateTime ActivityAt,
    bool IsCompletionTimestamp);
/// <summary>
/// The caller's projects, totals, and recent tasks.
/// </summary>
public record ListMyProjectsDto(
    int TotalProjects,
    int TotalTasks,
    int InProgress,
    int Done,
    IReadOnlyList<ProjectSummaryDto> Projects,
    IReadOnlyList<RecentTaskDto> RecentTasks);
/// <summary>
/// Lists non-deleted projects in active organizations that the caller can access through direct
/// project membership or inherited organization Owner/Admin rights, with task counts.
/// System Admin does not bypass organization lifecycle in this customer read model.
/// </summary>
public class ListMyProjectsHandler
{
    private const int RecentLimit = 10;

    private readonly IBeaconDbFactory _dbFactory;

    public ListMyProjectsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<ListMyProjectsDto>> HandleAsync(
        Guid userId, bool isAdmin, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var projectIds = isAdmin
            ? await db.Projects.IgnoreQueryFilters()
                .Where(project => project.DeletedAtUtc == null
                    && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active)
                .Select(p => p.Id)
                .ToListAsync(ct)
            : await db.Projects.IgnoreQueryFilters()
                .Where(project => project.DeletedAtUtc == null
                    && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                    && (db.ProjectMembers.IgnoreQueryFilters().Any(member =>
                        member.UserId == userId && member.ProjectId == project.Id)
                    || db.OrgMembers.IgnoreQueryFilters().Any(member =>
                        member.UserId == userId
                        && member.OrgId == project.OrgId
                        && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))))
                .Select(project => project.Id)
                .Distinct()
                .ToListAsync(ct);

        if (projectIds.Count == 0)
            return Result.Ok(new ListMyProjectsDto(0, 0, 0, 0, [], []));

        var projects = await db.Projects.IgnoreQueryFilters()
            .Where(p => p.DeletedAtUtc == null
                && p.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                && projectIds.Contains(p.Id))
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(ct);

        var tasks = await db.Tasks.IgnoreQueryFilters()
            .Where(t => projectIds.Contains(t.ProjectId))
            .OrderBy(t => t.CreatedAt)
            .ToListAsync(ct);

        var names = projects.ToDictionary(p => p.Id, p => p.Name);
        var groups = tasks.GroupBy(t => t.ProjectId).ToDictionary(g => g.Key, g => g.ToList());

        var summaries = projects.Select(p =>
        {
            var list = groups.TryGetValue(p.Id, out var group) ? group : [];
            var lastActivity = list.Aggregate(p.CreatedAt, (acc, t) =>
            {
                var at = t.CompletedAt ?? t.CreatedAt;
                return at > acc ? at : acc;
            });
            return new ProjectSummaryDto(
                p.Id,
                p.Name,
                p.Description,
                p.OrgId,
                list.Count,
                list.Count(t => t.Status == TaskItemStatus.Todo),
                list.Count(t => t.Status == TaskItemStatus.InProgress),
                list.Count(t => t.Status == TaskItemStatus.Done),
                lastActivity);
        }).ToList();

        var recent = tasks
            .Select(t => new RecentTaskDto(
                t.Id,
                t.Title,
                t.Status,
                t.ProjectId,
                names.TryGetValue(t.ProjectId, out var name) ? name : string.Empty,
                t.CompletedAt ?? t.CreatedAt,
                t.CompletedAt.HasValue))
            .OrderByDescending(r => r.ActivityAt)
            .Take(RecentLimit)
            .ToList();

        return Result.Ok(new ListMyProjectsDto(
            projects.Count,
            tasks.Count,
            tasks.Count(t => t.Status == TaskItemStatus.InProgress),
            tasks.Count(t => t.Status == TaskItemStatus.Done),
            summaries,
            recent));
    }
}
/// <summary>
/// The open project's task counts, last activity, and recent tasks.
/// </summary>
public record ProjectOverviewDto(
    Guid Id,
    string Name,
    string? Description,
    int TotalTasks,
    int Todo,
    int InProgress,
    int Done,
    DateTime LastActivity,
    IReadOnlyList<RecentTaskDto> RecentTasks);
/// <summary>
/// Returns the open project's summary, or null when no project is current.
/// </summary>
public class GetProjectOverviewHandler
{
    private const int RecentLimit = 10;

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetProjectOverviewHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new AuthorizationService())
    {
    }

    public GetProjectOverviewHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<ProjectOverviewDto?>> HandleAsync(
        Guid userId, bool isAdmin, Guid projectId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var actor = new ActorContext(
            ActorType.Human,
            userId,
            isAdmin,
            null,
            null,
            projectId,
            null,
            ApiTokenCapability.None);
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Read,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Ok<ProjectOverviewDto?>(null);

        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == projectId
                && p.DeletedAtUtc == null
                && p.Org.LifecycleStatus == OrganizationLifecycleStatus.Active, ct);
        if (project is null)
            return Result.Ok<ProjectOverviewDto?>(null);

        var tasks = await db.Tasks.IgnoreQueryFilters()
            .Where(t => t.ProjectId == projectId)
            .ToListAsync(ct);

        var recent = tasks
            .Select(t => new RecentTaskDto(
                t.Id,
                t.Title,
                t.Status,
                t.ProjectId,
                project.Name,
                t.CompletedAt ?? t.CreatedAt,
                t.CompletedAt.HasValue))
            .OrderByDescending(t => t.ActivityAt)
            .Take(RecentLimit)
            .ToList();

        var lastActivity = tasks.Aggregate(project.CreatedAt, (acc, t) =>
        {
            var at = t.CompletedAt ?? t.CreatedAt;
            return at > acc ? at : acc;
        });

        return Result.Ok<ProjectOverviewDto?>(new ProjectOverviewDto(
            project.Id,
            project.Name,
            project.Description,
            tasks.Count,
            tasks.Count(t => t.Status == TaskItemStatus.Todo),
            tasks.Count(t => t.Status == TaskItemStatus.InProgress),
            tasks.Count(t => t.Status == TaskItemStatus.Done),
            lastActivity,
            recent));
    }
}

/// <summary>
/// A short section of the compiled brief shown on the overview.
/// </summary>
public record PulseBriefSectionDto(string SectionId, string Title, string BodyMarkdown);
/// <summary>
/// A task title, status, and priority on the overview.
/// </summary>
public record PulsePeekTaskDto(Guid Id, string Title, TaskItemStatus Status, TaskPriority Priority);
/// <summary>
/// Overview pulse: task counts, ready tasks, open milestones, active sessions, and brief sections.
/// </summary>
public record ProjectPulseDto(
    Guid ProjectId,
    string Name,
    string? Description,
    int Todo,
    int InProgress,
    int Done,
    IReadOnlyList<PulsePeekTaskDto> ReadyPeek,
    int OpenMilestones,
    int ActiveSessions,
    IReadOnlyList<PulseBriefSectionDto> BriefSections);
/// <summary>
/// Returns recent project activity, or null when no project is current.
/// </summary>
public class GetProjectPulseHandler
{
    private const int PeekLimit = 3;
    private static readonly string[] PulseSectionIds = ["goals", "definition_of_done"];

    private readonly IBeaconDbFactory _dbFactory;

    public GetProjectPulseHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<ProjectPulseDto?>> HandleAsync(
        Guid userId, bool isAdmin, Guid? preferredProjectId = null, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var (projectId, _) = await CurrentProjectLookup.ForUserAsync(db, userId, isAdmin, preferredProjectId, ct);
        if (projectId is null)
            return Result.Ok<ProjectPulseDto?>(null);

        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == projectId.Value && p.DeletedAtUtc == null, ct);
        if (project is null)
            return Result.Ok<ProjectPulseDto?>(null);

        var tasks = await db.Tasks.IgnoreQueryFilters()
            .Where(t => t.ProjectId == project.Id)
            .ToListAsync(ct);

        var openMilestones = await db.Milestones.IgnoreQueryFilters()
            .CountAsync(m => m.ProjectId == project.Id && m.ClosedAt == null, ct);

        var activeSessions = await db.PipelineSessions.IgnoreQueryFilters()
            .CountAsync(s => s.ProjectId == project.Id && s.Status == SessionStatus.Active, ct);

        var sections = await db.ContextSections.IgnoreQueryFilters()
            .Where(s => s.ProjectId == project.Id
                && s.ScopeType == ContextScopeType.Project
                && s.ReviewState == ContextReviewState.Reviewed
                && PulseSectionIds.Contains(s.SectionId))
            .ToListAsync(ct);

        var peek = tasks
            .Where(t => t.Status == TaskItemStatus.Todo)
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.CreatedAt)
            .Take(PeekLimit)
            .Select(t => new PulsePeekTaskDto(t.Id, t.Title, t.Status, t.Priority))
            .ToList();

        return Result.Ok<ProjectPulseDto?>(new ProjectPulseDto(
            project.Id,
            project.Name,
            project.Description,
            tasks.Count(t => t.Status == TaskItemStatus.Todo),
            tasks.Count(t => t.Status == TaskItemStatus.InProgress),
            tasks.Count(t => t.Status == TaskItemStatus.Done),
            peek,
            openMilestones,
            activeSessions,
            PickBrief(sections)));
    }

    internal static IReadOnlyList<PulseBriefSectionDto> PickBrief(IReadOnlyList<ContextSection> sections)
    {
        var result = new List<PulseBriefSectionDto>();
        foreach (var id in PulseSectionIds)
        {
            var picked = sections
                .Where(s => s.SectionId == id
                    && s.ScopeType == ContextScopeType.Project
                    && s.ReviewState == ContextReviewState.Reviewed
                    && !string.IsNullOrWhiteSpace(s.BodyMarkdown))
                .OrderByDescending(s => s.UpdatedAt)
                .FirstOrDefault();
            if (picked is not null)
                result.Add(new PulseBriefSectionDto(picked.SectionId, picked.Title, picked.BodyMarkdown.Trim()));
        }

        return result;
    }
}
/// <summary>
/// A project label: name, color, and path prefix.
/// </summary>
public record LabelDto(Guid Id, string Name, string Color, string PathPrefix, Guid ProjectId);
/// <summary>
/// Fields for list labels.
/// </summary>
public record ListLabelsRequest(Guid ProjectId);
/// <summary>
/// Lists labels on the current project.
/// </summary>
public class ListLabelsHandler
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListLabelsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<LabelDto>>> HandleAsync(ListLabelsRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var labels = await db.Labels
            .Where(l => l.ProjectId == request.ProjectId)
            .OrderBy(l => l.Name)
            .Select(l => new LabelDto(l.Id, l.Name, l.Color, l.PathPrefix, l.ProjectId))
            .ToListAsync(ct);
        return Result.Ok((IList<LabelDto>)labels);
    }
}
