namespace ProjectBeacon.Application.Projects;

using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Persistence;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

internal static class ProjectLifecycleAuthorization
{
    public static async Task<bool> IsOrganizationOwnerOrSystemAdminAsync(
        IBeaconDb db, ActorContext actor, Guid orgId, CancellationToken ct)
    {
        if (!actor.IsHuman || actor.UserId is not { } userId)
            return false;

        return actor.IsAdmin || await db.OrgMembers.IgnoreQueryFilters().AnyAsync(member =>
            member.OrgId == orgId
            && member.UserId == userId
            && member.Role == MemberRole.Owner, ct);
    }
}

/// <summary>Lists deleted projects that the caller may restore.</summary>
public sealed class ListDeletedProjectsHandler :
    ICommandHandler<ListDeletedProjectsCommand, Result<IReadOnlyList<DeletedProjectDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListDeletedProjectsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<DeletedProjectDto>>> HandleAsync(
        ListDeletedProjectsCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } userId)
            return Result.Forbidden<IReadOnlyList<DeletedProjectDto>>();

        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = _dbFactory.CreateDbContext(tenant);
        var now = DateTime.UtcNow;

        var query = db.Projects.IgnoreQueryFilters()
            .Where(project => project.DeletedAt != null && project.PurgeAfter > now);
        if (!command.Actor.IsAdmin)
        {
            query = query.Where(project => db.OrgMembers.IgnoreQueryFilters().Any(member =>
                member.OrgId == project.OrgId
                && member.UserId == userId
                && member.Role == MemberRole.Owner));
        }

        var projects = await query
            .OrderBy(project => project.PurgeAfter)
            .Select(project => new DeletedProjectDto(
                project.Id,
                project.Name,
                project.OrgId,
                project.DeletedAt!.Value,
                project.PurgeAfter!.Value))
            .ToListAsync(ct);
        return Result.Ok<IReadOnlyList<DeletedProjectDto>>(projects);
    }
}

/// <summary>Restores a project while its 30-day server-side recovery window remains open.</summary>
public sealed class RestoreProjectHandler :
    ICommandHandler<RestoreProjectCommand, Result<ProjectDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter? _auditWriter;

    public RestoreProjectHandler(IBeaconDbFactory dbFactory, IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ProjectDto>> HandleAsync(
        RestoreProjectCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<ProjectDto>();

        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = _dbFactory.CreateDbContext(tenant);
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, command.ProjectId, ct))
                return Result.Failure<ProjectDto>("Project not found.", ErrorKind.NotFound);

            var project = await db.Projects.IgnoreQueryFilters()
                .FirstOrDefaultAsync(item => item.Id == command.ProjectId, ct);
            if (project?.DeletedAt is null || project.PurgeAfter is null)
                return Result.Failure<ProjectDto>("Deleted project not found.", ErrorKind.NotFound);

            var allowed = await ProjectLifecycleAuthorization.IsOrganizationOwnerOrSystemAdminAsync(
                db, command.Actor, project.OrgId, ct);
            if (!allowed)
                return Result.Failure<ProjectDto>(
                    "Only the organization Owner or a system administrator can restore this project.",
                    ErrorKind.Forbidden);

            var now = DateTime.UtcNow;
            if (project.PurgeAfter <= now)
                return Result.Failure<ProjectDto>(
                    "The project's 30-day recovery period has expired.",
                    ErrorKind.Conflict);

            if (!command.Actor.IsAdmin)
            {
                var organizationIsActive = await db.Orgs.IgnoreQueryFilters()
                    .AnyAsync(org => org.Id == project.OrgId
                        && org.LifecycleStatus == OrganizationLifecycleStatus.Active, ct);
                if (!organizationIsActive)
                    return Result.Failure<ProjectDto>(
                        "The organization must be active before this project can be restored.",
                        ErrorKind.Forbidden);
            }

            if (!project.Restore(now))
                return Result.Failure<ProjectDto>(
                    "The project's 30-day recovery period has expired.",
                    ErrorKind.Conflict);

            _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                command.Actor,
                "project.restored",
                "Project",
                project.Id.ToString(),
                project.OrgId,
                project.Id,
                detailsJson: """{"previousState":"Deleted","newState":"Active","credentialsRestored":false,"runtimeBindingsRestored":false}"""));

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok(new ProjectDto(
                project.Id,
                project.Name,
                project.Description,
                project.OrgId,
                project.CreatedAt,
                project.UpdatedAt,
                null,
                project.Revision));
        });
    }
}
