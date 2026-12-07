namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Devices;
using Application.Audit;
using Application.Entitlements;
using Application.Common;
using Application.Releases;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Creates a project in an org and seeds the starter labels. The caller becomes owner.
/// The caller must be an org Owner/Admin or a system admin. The rights check and the
/// inserts run on a separate tenant instance keyed by the target org and the new project
/// id, so the flow works for callers that hold no tenant without ever mutating the
/// circuit's scoped tenant (concurrent operations on the same circuit are unaffected).
/// </summary>
public class CreateProjectHandler : ICommandHandler<CreateProjectCommand, Result<ProjectDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService? _auth;
    private readonly ITenantContext _tenant;
    private readonly ContentWriter _contentWriter;
    private readonly IEntitlementEvaluator? _entitlements;
    private readonly IAuditWriter? _auditWriter;

    public CreateProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService? auth, ITenantContext tenant)
        : this(dbFactory, auth, tenant, new ContentWriter(), null, null)
    {
    }

    public CreateProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? auth,
        ITenantContext tenant,
        IEntitlementEvaluator? entitlements)
        : this(dbFactory, auth, tenant, new ContentWriter(), entitlements, null)
    {
    }

    public CreateProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? auth,
        ITenantContext tenant,
        IAuditWriter auditWriter)
        : this(dbFactory, auth, tenant, new ContentWriter(), null, auditWriter)
    {
    }

    public CreateProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? auth,
        ITenantContext tenant,
        ContentWriter contentWriter)
        : this(dbFactory, auth, tenant, contentWriter, null, null)
    {
    }

    public CreateProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? auth,
        ITenantContext tenant,
        ContentWriter contentWriter,
        IEntitlementEvaluator? entitlements,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _tenant = tenant;
        _contentWriter = contentWriter;
        _entitlements = entitlements;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ProjectDto>> HandleAsync(CreateProjectCommand command, CancellationToken ct = default)
    {
        var orgId = command.Request.OrgId;

        await using var db = _dbFactory.CreateDbContext();
        var orgExists = await db.Orgs.AnyAsync(o => o.Id == orgId, ct);
        if (!orgExists)
            return Result.Failure<ProjectDto>("Org not found.");

        if (command.Actor.UserId is { } userId
            && !await db.Users.AnyAsync(u => u.Id == userId, ct))
            return Result.Failure<ProjectDto>("User not found.");

        var window = new TenantContext();
        window.Assign(_tenant.ProjectId, orgId, _tenant.Unscoped);
        await using var authDb = _dbFactory.CreateDbContext(window);
        if (!await CanCreateInOrgAsync(authDb, command.Actor, orgId, ct))
            return Result.Forbidden<ProjectDto>("You need Owner or Admin rights in this org to create a project.");

        var supportsOrganizationAdvisoryLocks = string.Equals(
            authDb.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);
        await using var capacityTransaction = _entitlements is null || !supportsOrganizationAdvisoryLocks
            ? null
            : await authDb.Database.BeginTransactionAsync(ct);
        if (capacityTransaction is not null)
            await EntitlementCapacityLock.AcquireOrganizationAsync(
                authDb.Database, capacityTransaction, orgId, ct);

        if (_entitlements is not null)
        {
            var currentUsage = await authDb.Projects.IgnoreQueryFilters()
                .LongCountAsync(item => item.OrgId == orgId, ct);
            var quota = await _entitlements.EvaluateAsync(
                orgId,
                new EntitlementRequirement(
                    EntitlementFeatureKeys.Core,
                    EntitlementLimitKeys.Projects,
                    CurrentUsage: currentUsage),
                ct);
            if (!quota.Success)
                return Result.Failure<ProjectDto>(
                    quota.Error ?? "Organization project capacity could not be verified.",
                    quota.ErrorCode ?? ErrorCodes.Unavailable,
                    quota.Kind == ErrorKind.None ? ErrorKind.Unavailable : quota.Kind);

            var decision = quota.Value;
            if (decision is null)
                return Result.Failure<ProjectDto>(
                    "Organization project capacity could not be verified.",
                    ErrorCodes.Unavailable,
                    ErrorKind.Unavailable);
            if (!decision.Allowed)
            {
                if (decision.ReasonCode == "limit_exceeded")
                    return Result.Failure<ProjectDto>(
                        "The organization project limit has been reached.",
                        "entitlement_limit_exceeded",
                        ErrorKind.Conflict);
                return Result.Failure<ProjectDto>(
                    "The organization is not entitled to create projects.",
                    "entitlement_feature_required",
                    ErrorKind.Forbidden);
            }
        }

        var project = Domain.Entities.Projects.Project.Create(command.Request.Name, command.Request.Description, orgId);

        window.Assign(project.Id, orgId, _tenant.Unscoped);
        await using var writeDb = _dbFactory.CreateDbContext(window);
        writeDb.Projects.Add(project);
        if (command.Actor.UserId is { } ownerId)
            writeDb.ProjectMembers.Add(ProjectMember.Create(project.Id, ownerId, MemberRole.Owner));
        SeedStarterLabels(writeDb, project.Id);
        _auditWriter?.Stage(writeDb, AuditEventFactory.ForActor(
            command.Actor,
            "project.created",
            "Project",
            project.Id.ToString(),
            orgId,
            project.Id,
            detailsJson: """{"newState":"Active"}"""));
        var saved = await _contentWriter.SaveAsync(
            writeDb,
            project,
            command.Actor.UserId is null ? null : "Human",
            command.Actor.UserId?.ToString(),
            ct);
        if (!saved.Success)
            return Result.Failure<ProjectDto>(saved.Error ?? "Project description version could not be saved.", ErrorKind.Conflict);

        if (capacityTransaction is not null)
            await capacityTransaction.CommitAsync(ct);

        return Result.Ok(MapToDto(project));
    }

    // The membership rows are tenant-scoped, so the check must run inside the RLS window
    // for the target org. Delegates to IAuthorizationService when one was injected; a
    // direct construction without it (e.g. tests) applies the same rule: org Owner/Admin
    // or system admin.
    private async Task<bool> CanCreateInOrgAsync(IBeaconDb db, ActorContext actor, Guid orgId, CancellationToken ct)
    {
        if (actor.UserId is not { } userId)
            return false;

        if (_auth is not null)
            return (await _auth.CanAsync(db, actor, ResourceType.Org, AuthAction.Administer, orgId: orgId, ct: ct)).Success;

        if (await db.OrgMembers.IgnoreQueryFilters()
                .AnyAsync(m => m.OrgId == orgId && m.UserId == userId
                    && (m.Role == MemberRole.Owner || m.Role == MemberRole.Admin), ct))
            return true;
        return await db.Users.IgnoreQueryFilters()
            .AnyAsync(u => u.Id == userId && u.IsAdmin, ct);
    }

    private static ProjectDto MapToDto(Domain.Entities.Projects.Project project) =>
        new(project.Id, project.Name, project.Description, project.OrgId, project.CreatedAt, project.UpdatedAt, project.ReviewCheckCommand, project.Revision);

    private static void SeedStarterLabels(IBeaconDb db, Guid projectId)
    {
        (string Name, string Color, string Prefix)[] catalog =
        [
            ("API", "#3f3f46", "ProjectBeacon.API"),
            ("Web", "#52525b", "ProjectBeacon.Web"),
            ("CLI", "#71717a", "ProjectBeacon.Cli"),
            ("Visual", "#27272a", "ProjectBeacon.Web/wwwroot"),
            ("UX", "#18181b", "ProjectBeacon.Web/Pages")
        ];

        foreach (var (name, color, prefix) in catalog)
            db.Labels.Add(Label.Create(name, color, projectId, prefix));
    }
}
/// <summary>
/// Renames a project. Requires project administer. An empty name fails.
/// </summary>
public class UpdateProjectHandler : ICommandHandler<UpdateProjectCommand, Result<ProjectDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly ContentWriter _contentWriter;
    private readonly IAuditWriter? _auditWriter;

    public UpdateProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
        : this(dbFactory, auth, new ContentWriter(), null)
    {
    }

    public UpdateProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth, IAuditWriter auditWriter)
        : this(dbFactory, auth, new ContentWriter(), auditWriter)
    {
    }

    public UpdateProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth, ContentWriter contentWriter)
        : this(dbFactory, auth, contentWriter, null)
    {
    }

    public UpdateProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        ContentWriter contentWriter,
        IAuditWriter? auditWriter)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _contentWriter = contentWriter;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ProjectDto>> HandleAsync(UpdateProjectCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForProjectAsync(
            _dbFactory,
            command.Request.ProjectId,
            [],
            async (db, token) =>
            {
                var check = await _auth.CanAsync(
                    db, command.Actor, ResourceType.Project, AuthAction.Administer,
                    projectId: command.Request.ProjectId, ct: token);
                if (!check.Success)
                    return Result.Forbidden<ProjectDto>();

                var project = await db.Projects.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(item => item.Id == command.Request.ProjectId, token);
                if (project is null)
                    return Result.Failure<ProjectDto>("Project not found.");

                var name = command.Request.Name;
                if (name is not null)
                {
                    name = name.Trim();
                    if (name.Length == 0)
                        return Result.Failure<ProjectDto>("Project name is required.");
                }

                var nameChanged = name is not null
                    && !string.Equals(project.Name, name, StringComparison.Ordinal);
                if (nameChanged
                    && await db.Releases.AnyAsync(release => release.ProjectId == project.Id
                        && release.PreparationStatus != ReleasePreparationStatus.NotStarted
                        && !(release.Status == ReleaseStatus.Cancelled
                            && release.PreparationStatus == ReleasePreparationStatus.Failed), token))
                    return Result.Failure<ProjectDto>(
                        "Project name is part of the immutable Candidate snapshot and cannot change after ReleasePrepare starts.",
                        ErrorKind.Conflict);

                var descriptionChanged = command.Request.Description is not null
                    && !string.Equals(project.Description, command.Request.Description, StringComparison.Ordinal);
                if (descriptionChanged && command.Request.ExpectedRevision != project.Revision)
                    return Result.Failure<ProjectDto>(
                        "Project description changed since it was loaded. Refresh the project and retry.",
                        ErrorKind.Conflict);

                project.Update(name, command.Request.Description, command.Request.ReviewCheckCommand);
                _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                    command.Actor,
                    "project.updated",
                    "Project",
                    project.Id.ToString(),
                    project.OrgId,
                    project.Id,
                    detailsJson: """{"newState":"Updated"}"""));
                if (descriptionChanged)
                {
                    var saved = await _contentWriter.SaveAsync(
                        db, project, "Human", command.Actor.UserId?.ToString(), token);
                    if (!saved.Success)
                        return Result.Failure<ProjectDto>(
                            saved.Error ?? "Project description conflict.", ErrorKind.Conflict);
                }
                else
                {
                    await db.SaveChangesAsync(token);
                }

                return Result.Ok(MapToDto(project));
            },
            ct);
    }

    private static ProjectDto MapToDto(Domain.Entities.Projects.Project project) =>
        new(project.Id, project.Name, project.Description, project.OrgId, project.CreatedAt, project.UpdatedAt, project.ReviewCheckCommand, project.Revision);
}
/// <summary>
/// Loads one project in the current tenant.
/// </summary>
public class GetProjectHandler : ICommandHandler<GetProjectCommand, Result<ProjectDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetProjectHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new AuthorizationService())
    {
    }

    public GetProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<ProjectDto>> HandleAsync(GetProjectCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var project = await db.Projects.FindAsync([command.Request.ProjectId], ct);
        if (project is null)
            return Result.Failure<ProjectDto>("Project not found.");

        // ReviewCheckCommand is a trusted shell command. Project members may read
        // metadata, but only project/org administrators may read this configuration.
        var administer = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Project, AuthAction.Administer,
            projectId: project.Id, ct: ct);

        return Result.Ok(MapToDto(project, includeTrustedReviewCommand: administer.Success));
    }

    private static ProjectDto MapToDto(
        Domain.Entities.Projects.Project project,
        bool includeTrustedReviewCommand) =>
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
/// Lists projects in the current tenant, optionally for one org.
/// </summary>
public class ListProjectsHandler : ICommandHandler<ListProjectsCommand, Result<IList<ProjectDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListProjectsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<ProjectDto>>> HandleAsync(ListProjectsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var actor = command.Actor;
        if (!actor.IsHuman || actor.UserId is not { } userId || userId == Guid.Empty)
            return Result.Forbidden<IList<ProjectDto>>();

        IQueryable<Domain.Entities.Projects.Project> query;
        if (actor.IsAdmin)
        {
            query = db.Projects.IgnoreQueryFilters();
        }
        else
        {
            // Organization membership is not blanket project membership. Only explicit
            // project members see a project; organization Owners/Admins inherit visibility
            // within their organization, matching the central authorization policy.
            var memberProjectIds = db.ProjectMembers.IgnoreQueryFilters()
                .Where(member => member.UserId == userId)
                .Select(member => member.ProjectId);
            var managedOrgIds = db.OrgMembers.IgnoreQueryFilters()
                .Where(member => member.UserId == userId
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
                .Select(member => member.OrgId);
            query = db.Projects.Where(project =>
                memberProjectIds.Contains(project.Id) || managedOrgIds.Contains(project.OrgId));
        }

        if (command.Request.OrgId is { } orgId)
            query = query.Where(project => project.OrgId == orgId);

        var projects = await query
            .OrderByDescending(project => project.CreatedAt)
            .Select(project => new ProjectDto(
                project.Id, project.Name, project.Description, project.OrgId,
                project.CreatedAt, project.UpdatedAt, null, project.Revision))
            .ToListAsync(ct);

        return Result.Ok((IList<ProjectDto>)projects);
    }
}
/// <summary>
/// Legacy physical-delete path. Restricted to the owning organization Owner or system admin,
/// and refused while any project workstation command or agent session is pending/running.
/// The intended reversible 30-day Project lifecycle is a separate, not-yet-implemented change.
/// </summary>
public class DeleteProjectHandler : ICommandHandler<DeleteProjectCommand, Result<bool>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly IAuditWriter? _auditWriter;

    public DeleteProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
        : this(dbFactory, auth, null)
    {
    }

    public DeleteProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth, IAuditWriter? auditWriter)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _auditWriter = auditWriter;
    }

    public async Task<Result<bool>> HandleAsync(DeleteProjectCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForProjectAsync(
            _dbFactory,
            command.ProjectId,
            [],
            async (db, token) =>
            {
                var check = await _auth.CanAsync(
                    db, command.Actor, ResourceType.Project, AuthAction.Administer,
                    projectId: command.ProjectId, ct: token);
                if (!check.Success)
                    return Result.Forbidden<bool>();

                var project = await db.Projects.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(item => item.Id == command.ProjectId, token);
                if (project is null)
                    return Result.Failure<bool>("Project not found.", ErrorKind.NotFound);

                // Physical deletion is stricter than ordinary project administration:
                // only the owning Org Owner or a system administrator may invoke it.
                var isOrgOwner = command.Actor.UserId is { } actorUserId
                    && await db.OrgMembers.AsNoTracking().AnyAsync(member =>
                        member.OrgId == project.OrgId
                        && member.UserId == actorUserId
                        && member.Role == MemberRole.Owner, token);
                if (!command.Actor.IsAdmin && !isOrgOwner)
                    return Result.Forbidden<bool>(
                        "Only the organization Owner or a system administrator can delete a project.");

                // A Blazor circuit can be bound to a different active project while the
                // Project Settings list allows deleting another project in the same Org.
                // Rebind the project RLS GUC for the rest of this transaction; otherwise
                // project-scoped commands/sessions belonging to the target may be hidden by
                // the circuit's previous project scope. Org scope remains unchanged.
                var previousProjectScope = db.FilterProjectId;
                var rebindProjectScope = db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL"
                    && previousProjectScope != project.Id;
                if (rebindProjectScope)
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT set_config('app.tenant_project_id', {project.Id.ToString("D")}, false)", token);

                try
                {
                    using var targetProjectScope = rebindProjectScope
                        ? db.EnterProjectScope(project.Id)
                        : null;

                    // The project row lock above serializes this check with runtime command
                    // enqueue and membership revocation. Ignore EF's stale circuit filter but
                    // keep the exact ProjectId predicate; PostgreSQL RLS is rebound above.
                    var hasQueuedOrRunningCommands = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                        .AnyAsync(workstationCommand =>
                            workstationCommand.ProjectId == project.Id
                            && (workstationCommand.Status == WorkstationCommandStatus.Pending
                                || workstationCommand.Status == WorkstationCommandStatus.Running), token);
                    var hasActiveWork = await ProjectRuntimeMutationGate.HasActiveRepositoryOperationAsync(
                        db, project.Id, token);
                    if (hasQueuedOrRunningCommands || hasActiveWork)
                        return Result.Failure<bool>(
                            "Project has queued or active workstation work. Let it finish before deleting the project.",
                            ErrorKind.Conflict);

                    // A project is the immutable parent of all release candidates and their
                    // audit history. Do not cascade-delete it while any Release record remains.
                    var hasReleaseHistory = await db.Releases.IgnoreQueryFilters()
                        .AnyAsync(release => release.ProjectId == command.ProjectId, token);
                    if (hasReleaseHistory)
                        return Result.Failure<bool>(
                            "This project contains release history and cannot be permanently deleted.",
                            ErrorKind.Conflict);

                    // A project may also be used as the repository target of Context
                    // sections owned by other projects. Deletion must not null RepoId and leave
                    // Repo/Path scopes with an invalid locator.
                    var isReferencedAsRepository = await db.ContextSections.IgnoreQueryFilters()
                        .AnyAsync(section => section.RepoId == command.ProjectId
                            && section.ProjectId != command.ProjectId, token);
                    if (isReferencedAsRepository)
                        return Result.Failure<bool>(
                            "This project is referenced as a repository by another project's context. Re-scope or remove those context sections before deleting it.",
                            ErrorKind.Conflict);

                    var taskIds = db.Tasks.IgnoreQueryFilters()
                        .Where(task => task.ProjectId == command.ProjectId)
                        .Select(task => task.Id);
                    await db.TaskDependencies.IgnoreQueryFilters()
                        .Where(dependency => taskIds.Contains(dependency.TaskId)
                            || taskIds.Contains(dependency.DependentTaskId))
                        .ExecuteDeleteAsync(token);

                    await db.Decisions.IgnoreQueryFilters()
                        .Where(decision => decision.ProjectId == command.ProjectId)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(decision => decision.SupersededById, (Guid?)null), token);
                    await db.Decisions.IgnoreQueryFilters()
                        .Where(decision => decision.ProjectId == command.ProjectId)
                        .ExecuteDeleteAsync(token);

                    await db.ContextSections.IgnoreQueryFilters()
                        .Where(section => section.ProjectId == command.ProjectId)
                        .ExecuteDeleteAsync(token);
                    await db.Constraints.IgnoreQueryFilters()
                        .Where(constraint => constraint.ProjectId == command.ProjectId)
                        .ExecuteDeleteAsync(token);

                    _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                        command.Actor,
                        "project.deleted",
                        "Project",
                        project.Id.ToString(),
                        project.OrgId,
                        project.Id,
                        detailsJson: """{"previousState":"Active","newState":"Deleted"}"""));
                    db.Projects.Remove(project);
                    try
                    {
                        await db.SaveChangesAsync(token);
                    }
                    catch (DbUpdateException)
                    {
                        return Result.Failure<bool>("Project could not be deleted.");
                    }

                    return Result.Ok(true);
                }
                finally
                {
                    if (rebindProjectScope)
                        await db.Database.ExecuteSqlInterpolatedAsync(
                            $"SELECT set_config('app.tenant_project_id', {previousProjectScope?.ToString("D") ?? string.Empty}, false)", token);
                }
            },
            ct);
    }
}
