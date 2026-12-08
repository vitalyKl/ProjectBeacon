namespace ProjectBeacon.Application.Projects;

using Application.Audit;
using Application.Authorization;
using Application.Devices;
using Application.Entitlements;
using Application.Identity;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Projects;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>One project retained in the 30-calendar-day recovery window.</summary>
public sealed record DeletedProjectDto(
    Guid Id,
    string Name,
    string OrganizationName,
    Guid OrgId,
    DateTime DeletedAtUtc,
    DateTime PurgeAtUtc);

public sealed record RestoreProjectCommand(Guid ProjectId, ActorContext Actor)
    : ICommand<Result<bool>>;

public sealed record ListDeletedProjectsCommand(Guid? OrgId, ActorContext Actor)
    : ICommand<Result<IReadOnlyList<DeletedProjectDto>>>;

/// <summary>
/// Project lifecycle authorization is deliberately narrower than Project/Administer:
/// only the owning Organization Owner or a System Admin can delete/restore a project.
/// </summary>
internal static class ProjectLifecycleAuthorization
{
    public static async Task<bool> IsAuthorizedAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid orgId,
        CancellationToken ct)
    {
        if (!actor.IsHuman)
            return false;
        if (actor.IsAdmin)
            return true;
        if (actor.UserId is not { } userId || userId == Guid.Empty)
            return false;

        // Lifecycle is a separate break-glass boundary. Do not route it through
        // Project/Administer, which intentionally rejects access to suspended/closed
        // organizations before recognizing a System Admin.
        return await db.OrgMembers.IgnoreQueryFilters().AnyAsync(member =>
            member.OrgId == orgId
            && member.UserId == userId
            && member.Role == MemberRole.Owner, ct);
    }
}

/// <summary>
/// Runs a lifecycle mutation in an explicit unscoped context with an exact ProjectId
/// predicate, the same project-row lock used by task/release/runtime mutations, and
/// an in-handler owner/System Admin authorization check.
/// </summary>
internal static class ProjectLifecycleMutation
{
    public static async Task<Result<T>> ExecuteAsync<T>(
        IBeaconDbFactory dbFactory,
        Guid projectId,
        ActorContext actor,
        Func<IBeaconDb, Project, CancellationToken, Task<Result<T>>> mutation,
        CancellationToken ct)
    {
        if (projectId == Guid.Empty)
            return Result.Failure<T>("Project id is required.", ErrorKind.Validation);
        if (!actor.IsHuman || (actor.UserId is null && !actor.IsAdmin))
            return Result.Forbidden<T>();

        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = dbFactory.CreateDbContext(tenant);
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var expectedOrgId = await db.Projects.IgnoreQueryFilters()
                .Where(item => item.Id == projectId)
                .Select(item => (Guid?)item.OrgId)
                .FirstOrDefaultAsync(ct);
            if (expectedOrgId is null)
                return Result.Failure<T>("Project not found.", ErrorKind.NotFound);

            // Match membership/invite writers' lock ordering: workspace capacity first,
            // then exact Project row. This serializes soft-delete/restore with seat changes.
            await EntitlementCapacityLock.AcquireOrganizationAsync(
                db.Database, transaction, expectedOrgId.Value, ct);
            if (!await ProjectRuntimeMutationGate.TryLockProjectLifecycleAsync(db, projectId, ct))
                return Result.Failure<T>("Project not found.", ErrorKind.NotFound);

            var project = await db.Projects.IgnoreQueryFilters()
                .FirstOrDefaultAsync(item => item.Id == projectId && item.OrgId == expectedOrgId.Value, ct);
            if (project is null)
                return Result.Failure<T>("Project not found.", ErrorKind.NotFound);

            if (!await ProjectLifecycleAuthorization.IsAuthorizedAsync(
                    db, actor, project.OrgId, ct))
                return Result.Forbidden<T>();

            var result = await mutation(db, project, ct);
            if (!result.Success)
                return result;

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });
    }
}

/// <summary>
/// Removes a project from active workspace access while retaining every Beacon-held
/// project row for 30 calendar days. No workstation filesystem operation is issued.
/// </summary>
public sealed class DeleteProjectHandler : ICommandHandler<DeleteProjectCommand, Result<bool>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter? _auditWriter;

    public DeleteProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        ArgumentNullException.ThrowIfNull(auth);
        _auditWriter = auditWriter;
    }

    public Task<Result<bool>> HandleAsync(DeleteProjectCommand command, CancellationToken ct = default)
        => ProjectLifecycleMutation.ExecuteAsync(
            _dbFactory, command.ProjectId, command.Actor,
            async (db, project, token) =>
            {
                if (project.DeletedAtUtc is not null)
                    return Result.Failure<bool>("Project is already in the recovery window.", ErrorKind.Conflict);

                // Do not hide a project while a workstation still has queued or executing
                // work. This avoids turning a live process into an unacknowledged terminal row.
                var hasActiveCommands = await db.WorkstationCommands.IgnoreQueryFilters()
                    .AnyAsync(workstationCommand =>
                        workstationCommand.ProjectId == project.Id
                        && (workstationCommand.Status == WorkstationCommandStatus.Pending
                            || workstationCommand.Status == WorkstationCommandStatus.Running), token);
                if (hasActiveCommands)
                    return Result.Failure<bool>(
                        "The project has pending or running workstation commands. Stop or wait for them to finish before deleting the project.",
                        ErrorKind.Conflict);

                // A pipeline can be between workstation commands while its durable session
                // remains Ready/Active/WaitingForUser. Do not orphan that workflow by hiding
                // the project in this short inter-command window.
                var hasLivePipelineSession = await db.PipelineSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == project.Id
                        && (session.Status == SessionStatus.Ready
                            || session.Status == SessionStatus.Active
                            || session.Status == SessionStatus.WaitingForUser), token);
                if (hasLivePipelineSession)
                    return Result.Failure<bool>(
                        "The project has a pipeline session that is still active or awaiting input. Complete or stop it before deleting the project.",
                        ErrorKind.Conflict);

                var hasStreamingChat = await db.ChatSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == project.Id
                        && session.ArchivedAt == null
                        && session.Status == ChatSessionStatus.Streaming, token);
                if (hasStreamingChat)
                    return Result.Failure<bool>(
                        "The project has a chat session that is still streaming. Wait for it to finish before deleting the project.",
                        ErrorKind.Conflict);

                var now = DateTime.UtcNow;
                var activeTokens = await db.ApiTokens.IgnoreQueryFilters()
                    .Where(apiToken => apiToken.ProjectId == project.Id && apiToken.RevokedAt == null)
                    .ToListAsync(token);
                foreach (var apiToken in activeTokens)
                    apiToken.Revoke();

                // Invitations are deliberately not reactivated by Restore. A fresh explicit
                // invitation is required after the project returns from Trash.
                var pendingInvites = await db.ProjectInvites.IgnoreQueryFilters()
                    .Where(invite => invite.ProjectId == project.Id && invite.Status == InviteStatus.Pending)
                    .ToListAsync(token);
                foreach (var invite in pendingInvites)
                    invite.Expire();

                project.SoftDelete(now);
                _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                    command.Actor,
                    "project.deleted",
                    "Project",
                    project.Id.ToString(),
                    project.OrgId,
                    project.Id,
                    detailsJson: """{"previousState":"Active","newState":"Deleted","recoveryWindowDays":30,"credentialsRestored":false}"""));

                return Result.Ok(true);
            },
            ct);
}

/// <summary>Restores a project only while its fixed recovery deadline is still in the future.</summary>
public sealed class RestoreProjectHandler : ICommandHandler<RestoreProjectCommand, Result<bool>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter? _auditWriter;
    private readonly IEntitlementEvaluator? _entitlements;

    public RestoreProjectHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null,
        IEntitlementEvaluator? entitlements = null)
    {
        _dbFactory = dbFactory;
        ArgumentNullException.ThrowIfNull(auth);
        _auditWriter = auditWriter;
        _entitlements = entitlements;
    }

    public Task<Result<bool>> HandleAsync(RestoreProjectCommand command, CancellationToken ct = default)
        => ProjectLifecycleMutation.ExecuteAsync(
            _dbFactory, command.ProjectId, command.Actor,
            (db, project, token) =>
            {
                if (project.DeletedAtUtc is null)
                    return Task.FromResult(Result.Failure<bool>(
                        "Project is not in the recovery window.", ErrorKind.Conflict));

                return RestoreWithEntitlementCheckAsync(db, project, command.Actor, token);
            },
            ct);

    private async Task<Result<bool>> RestoreWithEntitlementCheckAsync(
        IBeaconDb db,
        Project project,
        ActorContext actor,
        CancellationToken ct)
    {
        if (_entitlements is not null)
        {
            var activeProjectCount = await db.Projects.IgnoreQueryFilters()
                .LongCountAsync(item => item.OrgId == project.OrgId && item.DeletedAtUtc == null, ct);
            var projectQuota = await _entitlements.EvaluateAsync(
                project.OrgId,
                new EntitlementRequirement(
                    EntitlementFeatureKeys.Core,
                    EntitlementLimitKeys.Projects,
                    RequestedUnits: 1,
                    CurrentUsage: activeProjectCount),
                ct);
            if (!projectQuota.Success)
                return Result.Failure<bool>(
                    projectQuota.Error ?? "Organization project capacity could not be verified.",
                    projectQuota.ErrorCode ?? ErrorCodes.Unavailable,
                    projectQuota.Kind == ErrorKind.None ? ErrorKind.Unavailable : projectQuota.Kind);
            if (projectQuota.Value is null)
                return Result.Failure<bool>(
                    "Organization project capacity could not be verified.",
                    ErrorCodes.Unavailable,
                    ErrorKind.Unavailable);
            if (!projectQuota.Value.Allowed)
            {
                if (projectQuota.Value.ReasonCode == "limit_exceeded")
                    return Result.Failure<bool>(
                        "The organization project limit has been reached.",
                        "entitlement_limit_exceeded",
                        ErrorKind.Conflict);
                return Result.Failure<bool>(
                    "The organization is not entitled to restore projects.",
                    "entitlement_feature_required",
                    ErrorKind.Forbidden);
            }

            var memberCapacity = await OrgMemberCapacity.CheckProjectRestoreAsync(
                db, _entitlements, project.OrgId, project.Id, ct);
            if (!memberCapacity.Success)
                return Result.Failure<bool>(memberCapacity);
        }

        try
        {
            project.Restore(DateTime.UtcNow);
        }
        catch (InvalidOperationException exception)
        {
            return Result.Failure<bool>(exception.Message, ErrorKind.Conflict);
        }

        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            actor,
            "project.restored",
            "Project",
            project.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"previousState":"Deleted","newState":"Active","tokensRemainRevoked":true,"projectInvitesRemainExpired":true}"""));
        return Result.Ok(true);
    }
}

/// <summary>Lists deleted projects across the caller's owned organizations or globally for System Admin; regular project members cannot view Trash.</summary>
public sealed class ListDeletedProjectsHandler
    : ICommandHandler<ListDeletedProjectsCommand, Result<IReadOnlyList<DeletedProjectDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListDeletedProjectsHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
    {
        _dbFactory = dbFactory;
        ArgumentNullException.ThrowIfNull(auth);
    }

    public async Task<Result<IReadOnlyList<DeletedProjectDto>>> HandleAsync(
        ListDeletedProjectsCommand command,
        CancellationToken ct = default)
    {
        if (command.OrgId == Guid.Empty)
            return Result.Failure<IReadOnlyList<DeletedProjectDto>>(
                "Organization id is required.", ErrorKind.Validation);
        if (!command.Actor.IsHuman || (command.Actor.UserId is null && !command.Actor.IsAdmin))
            return Result.Forbidden<IReadOnlyList<DeletedProjectDto>>();
        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = _dbFactory.CreateDbContext(tenant);

        if (command.OrgId is { } targetOrgId)
        {
            var orgExists = await db.Orgs.IgnoreQueryFilters()
                .AnyAsync(org => org.Id == targetOrgId, ct);
            if (!orgExists)
                return Result.Failure<IReadOnlyList<DeletedProjectDto>>("Organization not found.", ErrorKind.NotFound);
        }

        List<Guid>? ownedOrgIds = null;
        if (!command.Actor.IsAdmin)
        {
            if (command.Actor.UserId is not { } userId)
                return Result.Forbidden<IReadOnlyList<DeletedProjectDto>>();

            ownedOrgIds = await db.OrgMembers.IgnoreQueryFilters()
                .Where(member => member.UserId == userId && member.Role == MemberRole.Owner)
                .Select(member => member.OrgId)
                .Distinct()
                .ToListAsync(ct);
            if (ownedOrgIds.Count == 0)
                return Result.Forbidden<IReadOnlyList<DeletedProjectDto>>();

            if (command.OrgId is { } requestedOrgId)
            {
                if (!ownedOrgIds.Contains(requestedOrgId))
                    return Result.Forbidden<IReadOnlyList<DeletedProjectDto>>();

                // The exact OrgMember.Owner row is the lifecycle grant. Do not use
                // Org/Administer here because that policy also enforces active lifecycle.
            }
        }

        var now = DateTime.UtcNow;
        var projectsQuery = db.Projects.IgnoreQueryFilters()
            .Where(project => project.DeletedAtUtc != null && project.PurgeAtUtc > now);
        if (command.OrgId is { } scopedOrgId)
            projectsQuery = projectsQuery.Where(project => project.OrgId == scopedOrgId);
        else if (ownedOrgIds is not null)
            projectsQuery = projectsQuery.Where(project => ownedOrgIds.Contains(project.OrgId));

        var projects = await projectsQuery
            .OrderBy(project => project.PurgeAtUtc)
            .Select(project => new DeletedProjectDto(
                project.Id,
                project.Name,
                project.Org.Name,
                project.OrgId,
                project.DeletedAtUtc!.Value,
                project.PurgeAtUtc!.Value))
            .Take(100)
            .ToListAsync(ct);

        return Result.Ok<IReadOnlyList<DeletedProjectDto>>(projects);
    }
}
