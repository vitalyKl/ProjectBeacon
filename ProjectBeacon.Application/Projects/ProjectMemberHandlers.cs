namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Audit;
using Application.Common;
using Domain.Entities.Projects;
using Application.Persistence;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
/// <summary>
/// Adds a project member. Fails when the user is already a member or the caller cannot administer.
/// </summary>
public class AddProjectMemberHandler : ICommandHandler<AddProjectMemberCommand, Result<ProjectMemberDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly IAuditWriter? _auditWriter;

    public AddProjectMemberHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ProjectMemberDto>> HandleAsync(AddProjectMemberCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var auth = await _auth.CanAddMemberAsync(
            db, command.Actor, command.Request.ProjectId,
            command.Request.UserId, command.Request.Role, ct);
        if (!auth.Success)
            return Result.Failure<ProjectMemberDto>(auth);

        var alreadyMember = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == command.Request.ProjectId && m.UserId == command.Request.UserId, ct);
        if (alreadyMember)
            return Result.Failure<ProjectMemberDto>("User is already a member of this project.");

        var project = await db.Projects
            .FirstOrDefaultAsync(p => p.Id == command.Request.ProjectId, ct);
        if (project is null)
            return Result.Failure<ProjectMemberDto>("Project not found.");

        var member = ProjectMember.Create(command.Request.ProjectId, command.Request.UserId, command.Request.Role);

        db.ProjectMembers.Add(member);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "project.member.added",
            "ProjectMember",
            member.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"newState":"Member"}"""));
        await db.SaveChangesAsync(ct);

        return Result.Ok(MapToDto(member));
    }

    private static ProjectMemberDto MapToDto(ProjectMember member) =>
        new(member.Id, member.UserId, member.Role, member.JoinedAt);
}
/// <summary>
/// Serializes project membership ownership changes against the project row. PostgreSQL uses
/// a row lock; SQLite keeps the same transaction boundary for local tests.
/// </summary>
internal static class ProjectMembershipLock
{
    public static async Task<bool> LockProjectAsync(
        IBeaconDb db,
        IDbContextTransaction transaction,
        Guid projectId,
        CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        var isPostgres = string.Equals(
            db.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);
        command.CommandText = isPostgres
            ? """SELECT "Id" FROM "Projects" WHERE "Id" = @project_id FOR UPDATE"""
            : """SELECT "Id" FROM "Projects" WHERE "Id" = @project_id""";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@project_id";
        parameter.DbType = DbType.Guid;
        parameter.Value = projectId;
        command.Parameters.Add(parameter);
        var result = await command.ExecuteScalarAsync(ct);
        return result is not null && result is not DBNull;
    }

    public static Task<int> CountOtherOwnersAsync(
        IBeaconDb db,
        Guid projectId,
        Guid excludedUserId,
        CancellationToken ct) =>
        db.ProjectMembers.IgnoreQueryFilters()
            .CountAsync(member => member.ProjectId == projectId
                && member.UserId != excludedUserId
                && member.Role == MemberRole.Owner, ct);
}

/// <summary>
/// Changes an existing project membership role. Ordinary Project/Organization Admins can
/// move Member and Admin roles; changes to or from Owner are reserved to an Owner.
/// The project row lock serializes owner transfer/demotion and last-owner protection.
/// </summary>
public sealed class ChangeProjectMemberRoleHandler
    : ICommandHandler<ChangeProjectMemberRoleCommand, Result<ProjectMemberDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public ChangeProjectMemberRoleHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ProjectMemberDto>> HandleAsync(
        ChangeProjectMemberRoleCommand command,
        CancellationToken ct = default)
    {
        var request = command.Request;
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<ProjectMemberDto>();
        if (request.ProjectId == Guid.Empty || request.UserId == Guid.Empty || !Enum.IsDefined(request.Role))
            return Result.Failure<ProjectMemberDto>(
                "Project, user and a valid member role are required.",
                ErrorKind.Validation);

        await using var db = _dbFactory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ProjectMembershipLock.LockProjectAsync(db, transaction, request.ProjectId, ct))
            return Result.Failure<ProjectMemberDto>("Project not found.", ErrorKind.NotFound);

        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.ProjectMember, AuthAction.Update,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<ProjectMemberDto>(permission);

        var member = await db.ProjectMembers
            .Include(item => item.User)
            .FirstOrDefaultAsync(
                item => item.ProjectId == request.ProjectId && item.UserId == request.UserId,
                ct);
        if (member is null)
            return Result.Failure<ProjectMemberDto>("Project member not found.", ErrorKind.NotFound);

        if (member.User.IsAdmin || !string.IsNullOrWhiteSpace(member.User.OperatorRole))
            return Result.Failure<ProjectMemberDto>(
                "Platform operator accounts cannot be managed as customer project members.",
                ErrorKind.Conflict);

        if (member.Role == request.Role)
        {
            await transaction.CommitAsync(ct);
            return Result.Ok(Map(member));
        }

        // Owner assignment, transfer and demotion are ownership actions, not ordinary
        // Project/Administer permissions. Inherited Organization Owner authority is respected.
        if (member.Role == MemberRole.Owner || request.Role == MemberRole.Owner)
        {
            var ownerPermission = await _authorization.CanAddMemberAsync(
                db, command.Actor, request.ProjectId, MemberRole.Owner, ct);
            if (!ownerPermission.Success)
                return Result.Failure<ProjectMemberDto>(ownerPermission);
        }

        if (request.Role == MemberRole.Owner && member.User.DisabledAt is not null)
            return Result.Failure<ProjectMemberDto>(
                "A disabled account cannot become a project owner.",
                ErrorKind.Conflict);

        var previousRole = member.Role;
        if (previousRole == MemberRole.Owner && request.Role != MemberRole.Owner
            && await ProjectMembershipLock.CountOtherOwnersAsync(
                db, request.ProjectId, request.UserId, ct) == 0)
        {
            return Result.Failure<ProjectMemberDto>(
                "The last project owner cannot be demoted. Assign another owner first.",
                ErrorKind.Conflict);
        }

        var project = await db.Projects
            .FirstOrDefaultAsync(item => item.Id == request.ProjectId, ct);
        if (project is null)
            return Result.Failure<ProjectMemberDto>("Project not found.", ErrorKind.NotFound);

        member.ChangeRole(request.Role);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "project.member.role_changed",
            "ProjectMember",
            member.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: System.Text.Json.JsonSerializer.Serialize(new { previousRole = previousRole.ToString(), newRole = request.Role.ToString() })));

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result.Ok(Map(member));
    }

    private static ProjectMemberDto Map(ProjectMember member) =>
        new(
            member.Id,
            member.UserId,
            member.Role,
            member.JoinedAt,
            member.User.Login,
            member.User.Email);
}

/// <summary>
/// Removes a project member when the caller is allowed to. A missing member fails.
/// </summary>
public class RemoveProjectMemberHandler : ICommandHandler<RemoveProjectMemberCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly IAuditWriter? _auditWriter;

    public RemoveProjectMemberHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _auditWriter = auditWriter;
    }

    public async Task<Result> HandleAsync(RemoveProjectMemberCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ProjectMembershipLock.LockProjectAsync(
            db, transaction, command.Request.ProjectId, ct))
            return Result.Failure("Project not found.", ErrorKind.NotFound);

        var auth = await _auth.CanRemoveMemberAsync(
            db, command.Actor, command.Request.ProjectId,
            command.Request.UserId, ct);
        if (!auth.Success)
            return Result.Failure(auth);

        // CanRemoveMemberAsync has already authorized this exact ProjectId/UserId pair.
        // Ignore the caller's row filter only for this exact target membership lookup.
        var member = await db.ProjectMembers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.ProjectId == command.Request.ProjectId
                && m.UserId == command.Request.UserId, ct);
        if (member is null)
            return Result.Failure("Project member not found.");

        // The project row was locked and the exact operation was authorized above.
        // Resolve only that row independently of the caller's tenant query filter.
        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == command.Request.ProjectId, ct);
        if (project is null)
            return Result.Failure("Project not found.");

        db.ProjectMembers.Remove(member);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "project.member.removed",
            "ProjectMember",
            member.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"previousState":"Member"}"""));

        // Persist the membership change inside the transaction before checking the
        // target user's remaining access. Organization Owner/Admin membership may
        // still grant ProjectRuntime/Read after the direct ProjectMember row is gone.
        await db.SaveChangesAsync(ct);

        var targetUser = await db.Users.IgnoreQueryFilters()
            .Where(user => user.Id == command.Request.UserId)
            .Select(user => new { user.IsAdmin, user.DisabledAt })
            .FirstOrDefaultAsync(ct);
        var targetActor = new ActorContext(
            ActorType.Human,
            command.Request.UserId,
            targetUser is { IsAdmin: true, DisabledAt: null },
            null,
            null,
            project.Id,
            project.OrgId,
            ApiTokenCapability.None);
        var remainingAccess = targetUser is null || targetUser.DisabledAt is not null
            ? Result.Forbidden()
            : await _auth.CanAsync(
                db, targetActor, ResourceType.ProjectRuntime, AuthAction.Read,
                projectId: project.Id, ct: ct);

        if (!remainingAccess.Success)
        {
            var deviceIds = await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.UserId == command.Request.UserId)
                .Select(device => device.Id)
                .ToListAsync(ct);

            if (deviceIds.Count > 0)
            {
                var runtimes = await db.ProjectRuntimes.IgnoreQueryFilters()
                    .Where(runtime => runtime.ProjectId == project.Id
                        && deviceIds.Contains(runtime.DeviceId))
                    .ToListAsync(ct);

                var pendingCommands = await db.WorkstationCommands.IgnoreQueryFilters()
                    .Where(workstationCommand => workstationCommand.ProjectId == project.Id
                        && deviceIds.Contains(workstationCommand.DeviceId)
                        && workstationCommand.Status == WorkstationCommandStatus.Pending)
                    .ToListAsync(ct);

                var runningCommandCount = await db.WorkstationCommands.IgnoreQueryFilters()
                    .CountAsync(workstationCommand => workstationCommand.ProjectId == project.Id
                        && deviceIds.Contains(workstationCommand.DeviceId)
                        && workstationCommand.Status == WorkstationCommandStatus.Running, ct);

                foreach (var pendingCommand in pendingCommands)
                    pendingCommand.Cancel();

                db.ProjectRuntimes.RemoveRange(runtimes);

                if (runtimes.Count > 0 || pendingCommands.Count > 0 || runningCommandCount > 0)
                {
                    _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                        command.Actor,
                        "project.runtime.access_revoked",
                        "ProjectRuntimeAccess",
                        command.Request.UserId.ToString("D"),
                        project.OrgId,
                        project.Id,
                        detailsJson: System.Text.Json.JsonSerializer.Serialize(new
                        {
                            detachedRuntimeCount = runtimes.Count,
                            cancelledPendingCommandCount = pendingCommands.Count,
                            runningCommandsLeftUnchanged = runningCommandCount,
                            reason = "ProjectMembershipRemoved"
                        })));
                }
            }
        }

        // Running commands are deliberately not marked Cancelled: changing the
        // database status does not stop a process already executing on a workstation.
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return Result.Ok();
    }
}
/// <summary>
/// Lists members of a project.
/// </summary>
public class GetProjectMembersHandler : ICommandHandler<GetProjectMembersCommand, Result<IList<ProjectMemberDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;

    public GetProjectMembersHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
    {
        _dbFactory = dbFactory;
        _auth = auth;
    }

    public async Task<Result<IList<ProjectMemberDto>>> HandleAsync(GetProjectMembersCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _auth.CanAsync(
            db, command.Actor, ResourceType.ProjectMember, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<ProjectMemberDto>>(permission);

        var members = await db.ProjectMembers
            .Where(m => m.ProjectId == command.Request.ProjectId)
            .OrderByDescending(m => m.JoinedAt)
            .ToListAsync(ct);
        var userIds = members.Select(m => m.UserId).ToList();
        var users = await db.Users.Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);
        IList<ProjectMemberDto> dtos = members.Select(m =>
        {
            users.TryGetValue(m.UserId, out var user);
            return new ProjectMemberDto(m.Id, m.UserId, m.Role, m.JoinedAt, user?.Login, user?.Email);
        }).ToList();

        return Result.Ok(dtos);
    }
}
