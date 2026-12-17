namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Audit;
using Application.Entitlements;
using Application.Common;
using Application.Releases;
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
        // Project creation is a Human-only operation even when this handler is called
        // directly without the shared AuthorizationService. ApiToken UserId is creator
        // metadata, not human authorship or authority to create another project.
        if (!command.Actor.IsHuman
            || command.Actor.UserId is not { } actorUserId
            || actorUserId == Guid.Empty)
            return Result.Forbidden<ProjectDto>(
                "A verified Human actor is required to create a project.");

        var orgId = command.Request.OrgId;

        // Bind to the explicitly requested organization, not the circuit's current project.
        // This permits project creation in any organization the actor administers while
        // preserving the separate tenant context used by the rest of the circuit.
        var window = new TenantContext();
        window.Assign(null, orgId, unscoped: false);
        await using var authDb = _dbFactory.CreateDbContext(window);

        var orgExists = await authDb.Orgs.AnyAsync(org => org.Id == orgId, ct);
        if (!orgExists)
            return Result.Failure<ProjectDto>("Org not found.");

        if (command.Actor.UserId is { } userId
            && !await authDb.Users.AnyAsync(user => user.Id == userId, ct))
            return Result.Failure<ProjectDto>("User not found.");

        if (!await CanCreateInOrgAsync(authDb, command.Actor, orgId, ct))
            return Result.Forbidden<ProjectDto>("You need Owner or Admin rights in this org to create a project.");

        var supportsOrganizationAdvisoryLocks = string.Equals(
            authDb.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);

        // The capacity transaction and its advisory lock run inside the execution strategy:
        // the production Npgsql options register EnableRetryOnFailure, whose retrying strategy
        // rejects user-initiated transactions started outside it (the wrapping ClaimTaskHandler
        // and the Worker purge use). Without it, project creation fails on PostgreSQL.
        Result<ProjectDto>? capacityFailure = null;
        Domain.Entities.Projects.Project? created = null;
        // The project row commits on writeDb (a separate connection) before the capacity
        // transaction commits on authDb. A transient failure between the two commits would
        // otherwise re-enter the delegate and insert a second project; the flag makes the
        // insert at-most-once across strategy retries.
        Domain.Entities.Projects.Project? savedProject = null;
        var strategy = authDb.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            if (savedProject is not null)
            {
                // A previous attempt already committed the reservation; re-entering the
                // delegate must not mint a second project row.
                created = savedProject;
                return;
            }

            // A retried attempt must not reuse authDb's connection: the RLS connection
            // interceptor resets the tenant GUCs from the ambient scope when a dropped
            // connection reopens, and nothing re-applies the organization window outside
            // CreateDbContext — a re-entered count on the stale connection would read
            // zero under FORCE RLS and silently bypass the project limit. A fresh
            // capacity context per attempt keeps the count under the correct RLS scope.
            var capWindow = new TenantContext();
            capWindow.Assign(null, orgId, unscoped: false);
            await using var capDb = _dbFactory.CreateDbContext(capWindow);
            await using var capacityTransaction = _entitlements is null || !supportsOrganizationAdvisoryLocks
                ? null
                : await capDb.Database.BeginTransactionAsync(ct);
            if (capacityTransaction is not null)
                await EntitlementCapacityLock.AcquireOrganizationAsync(
                    capDb.Database, capacityTransaction, orgId, ct);

            if (_entitlements is not null)
            {
                // Projects in Trash do not consume active project capacity. The same
                // organization lock serializes this reservation with other capacity writers.
                var currentUsage = await capDb.Projects.IgnoreQueryFilters()
                    .LongCountAsync(item => item.OrgId == orgId && item.DeletedAtUtc == null, ct);
                var quota = await _entitlements.EvaluateAsync(
                    orgId,
                    new EntitlementRequirement(
                        EntitlementFeatureKeys.Core,
                        EntitlementLimitKeys.Projects,
                        CurrentUsage: currentUsage),
                    ct);
                if (!quota.Success)
                {
                    capacityFailure = Result.Failure<ProjectDto>(
                        quota.Error ?? "Organization project capacity could not be verified.",
                        quota.ErrorCode ?? ErrorCodes.Unavailable,
                        quota.Kind == ErrorKind.None ? ErrorKind.Unavailable : quota.Kind);
                    return;
                }

                var decision = quota.Value;
                if (decision is null)
                {
                    capacityFailure = Result.Failure<ProjectDto>(
                        "Organization project capacity could not be verified.",
                        ErrorCodes.Unavailable,
                        ErrorKind.Unavailable);
                    return;
                }
                if (!decision.Allowed)
                {
                    if (decision.ReasonCode == "limit_exceeded")
                        capacityFailure = Result.Failure<ProjectDto>(
                            "The organization project limit has been reached.",
                            "entitlement_limit_exceeded",
                            ErrorKind.Conflict);
                    else
                        capacityFailure = Result.Failure<ProjectDto>(
                            "The organization is not entitled to create projects.",
                            "entitlement_feature_required",
                            ErrorKind.Forbidden);
                    return;
                }
            }

            var project = Domain.Entities.Projects.Project.Create(
                command.Request.Name, command.Request.Description, orgId);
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
            {
                capacityFailure = Result.Failure<ProjectDto>(
                    saved.Error ?? "Project description version could not be saved.",
                    ErrorKind.Conflict);
                return;
            }

            savedProject = project;
            // The lock stays held until the reservation is committed.
            if (capacityTransaction is not null)
                await capacityTransaction.CommitAsync(ct);
            created = project;
        });
        if (capacityFailure is not null)
            return capacityFailure;

        return Result.Ok(MapToDto(created!));
    }

    private async Task<bool> CanCreateInOrgAsync(IBeaconDb db, ActorContext actor, Guid orgId, CancellationToken ct)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return false;

        // The handler supports direct Application construction as well as DI. A missing
        // injected service must not fall back to membership-only checks: those bypass the
        // Organization lifecycle gate and could create Projects in a suspended/closed Org.
        var authorization = _auth ?? new AuthorizationService();
        return (await authorization.CanAsync(
            db, actor, ResourceType.Org, AuthAction.Administer, orgId: orgId, ct: ct)).Success;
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
                    return Result.Failure<ProjectDto>("Project not found.", ErrorKind.NotFound);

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
        var canRead = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Project, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!canRead.Success)
            // Project detail intentionally hides non-members and cross-tenant ids as NotFound.
            // Keep the handler-level Project/Read check without changing the existing HTTP contract.
            return Result.Failure<ProjectDto>("Project not found.", ErrorKind.NotFound);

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
            // Platform operators may inspect archived projects through the dedicated
            // Trash handler, but the normal project inventory remains active-only.
            query = db.Projects.IgnoreQueryFilters()
                .Where(project => project.DeletedAtUtc == null
                    && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active);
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
                project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                && (memberProjectIds.Contains(project.Id) || managedOrgIds.Contains(project.OrgId)));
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
