namespace ProjectBeacon.Application.Identity;

using System.Data;
using Application.Audit;
using Application.Authorization;
using Application.Devices;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Identity;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// Lists organization members. Organization Owner/Admin is required because the result
/// includes account login and email addresses.
/// </summary>
public sealed class ListOrgMembersHandler : ICommandHandler<ListOrgMembersCommand, Result<IList<OrgMemberDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListOrgMembersHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<IList<OrgMemberDto>>> HandleAsync(
        ListOrgMembersCommand command,
        CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.OrgMember, AuthAction.Read,
            orgId: command.Request.OrgId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<OrgMemberDto>>(permission);

        var members = await db.OrgMembers
            .Where(member => member.OrgId == command.Request.OrgId)
            .OrderBy(member => member.JoinedAt)
            .Select(member => new OrgMemberDto(
                member.Id,
                member.UserId,
                member.Role,
                member.JoinedAt,
                member.User.Login,
                member.User.Email))
            .ToListAsync(ct);

        return Result.Ok((IList<OrgMemberDto>)members);
    }
}

/// <summary>
/// Changes an organization role. Owner grants and changes to/from Owner are reserved
/// for an organization Owner; an active organization must retain at least one active Owner.
/// The organization row lock serializes concurrent owner transfers/demotions.
/// </summary>
public sealed class ChangeOrgMemberRoleHandler
    : ICommandHandler<ChangeOrgMemberRoleCommand, Result<OrgMemberDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public ChangeOrgMemberRoleHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result<OrgMemberDto>> HandleAsync(
        ChangeOrgMemberRoleCommand command,
        CancellationToken ct = default)
    {
        var request = command.Request;
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<OrgMemberDto>();
        if (request.OrgId == Guid.Empty || request.UserId == Guid.Empty || !Enum.IsDefined(request.Role))
            return Result.Failure<OrgMemberDto>("Organization, user and a valid member role are required.", ErrorKind.Validation);

        await using var db = _dbFactory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(db, transaction, request.OrgId, ct))
            return Result.Failure<OrgMemberDto>("Organization not found.", ErrorKind.NotFound);

        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.OrgMember, AuthAction.Update,
            orgId: request.OrgId, ct: ct);
        if (!permission.Success)
            return Result.Failure<OrgMemberDto>(permission);

        var member = await db.OrgMembers
            .Include(item => item.User)
            .FirstOrDefaultAsync(
                item => item.OrgId == request.OrgId && item.UserId == request.UserId,
                ct);
        if (member is null)
            return Result.Failure<OrgMemberDto>("Organization member not found.", ErrorKind.NotFound);

        if (member.User.IsAdmin || !string.IsNullOrWhiteSpace(member.User.OperatorRole))
            return Result.Failure<OrgMemberDto>(
                "Platform operator accounts cannot be managed as customer organization members.",
                ErrorKind.Conflict);

        if (member.Role == request.Role)
        {
            await transaction.CommitAsync(ct);
            return Result.Ok(Map(member));
        }

        // Owner transfer is an ownership action, not an ordinary Admin permission.
        if (member.Role == MemberRole.Owner || request.Role == MemberRole.Owner)
        {
            var ownerPermission = await _authorization.CanAddOrgMemberAsync(
                db, command.Actor, request.OrgId, MemberRole.Owner, ct);
            if (!ownerPermission.Success)
                return Result.Failure<OrgMemberDto>(ownerPermission);
        }

        if (request.Role == MemberRole.Owner && member.User.DisabledAt is not null)
            return Result.Failure<OrgMemberDto>(
                "A disabled account cannot become an organization owner.",
                ErrorKind.Conflict);

        var previousRole = member.Role;
        if (previousRole == MemberRole.Owner && request.Role != MemberRole.Owner
            && member.User.DisabledAt is null
            && await CountOtherActiveOwnersAsync(db, request.OrgId, request.UserId, ct) == 0)
        {
            return Result.Failure<OrgMemberDto>(
                "The last active organization owner cannot be demoted. Assign another active owner first.",
                ErrorKind.Conflict);
        }

        member.ChangeRole(request.Role);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "org.member.role_changed",
            "OrgMember",
            member.Id.ToString(),
            request.OrgId,
            null,
            detailsJson: System.Text.Json.JsonSerializer.Serialize(new { previousRole = previousRole.ToString(), newRole = request.Role.ToString() })));

        await db.SaveChangesAsync(ct);

        if (previousRole is MemberRole.Owner or MemberRole.Admin
            && request.Role is not (MemberRole.Owner or MemberRole.Admin))
        {
            var projectIds = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.OrgId == request.OrgId)
                .OrderBy(project => project.Id)
                .Select(project => project.Id)
                .ToListAsync(ct);
            foreach (var projectId in projectIds)
            {
                // A direct ProjectMember row still grants access. Only runtimes whose
                // owner lost both direct and inherited rights are detached.
                await ProjectRuntimeAccessRevocation.RevokeIfNoEffectiveAccessAsync(
                    db, projectId, request.UserId, _auditWriter, command.Actor,
                    "organization-admin-role-revoked", ct);
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result.Ok(Map(member));
    }

    internal static async Task<int> CountOtherActiveOwnersAsync(
        IBeaconDb db,
        Guid orgId,
        Guid excludedUserId,
        CancellationToken ct) =>
        await (
            from member in db.OrgMembers.IgnoreQueryFilters()
            join user in db.Users.IgnoreQueryFilters() on member.UserId equals user.Id
            where member.OrgId == orgId
                && member.UserId != excludedUserId
                && member.Role == MemberRole.Owner
                && user.DisabledAt == null
            select member.Id)
            .CountAsync(ct);

    internal static async Task<bool> LockOrganizationAsync(
        IBeaconDb db,
        IDbContextTransaction transaction,
        Guid orgId,
        CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        var isPostgres = string.Equals(
            db.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);
        command.CommandText = isPostgres
            ? """SELECT "Id" FROM "Orgs" WHERE "Id" = @org_id FOR UPDATE"""
            : """SELECT "Id" FROM "Orgs" WHERE "Id" = @org_id""";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@org_id";
        parameter.DbType = DbType.Guid;
        parameter.Value = orgId;
        command.Parameters.Add(parameter);
        var result = await command.ExecuteScalarAsync(ct);
        return result is not null && result is not DBNull;
    }

    private static OrgMemberDto Map(OrgMember member) =>
        new(
            member.Id,
            member.UserId,
            member.Role,
            member.JoinedAt,
            member.User.Login,
            member.User.Email);
}

/// <summary>
/// Removes an organization member or lets a member leave. Owner removal is reserved for
/// an organization Owner. A last active Owner cannot be removed; self-leave remains
/// available to any member when it does not orphan organization ownership.
/// </summary>
public sealed class RemoveOrgMemberHandler : ICommandHandler<RemoveOrgMemberCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public RemoveOrgMemberHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result> HandleAsync(RemoveOrgMemberCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } actorUserId || actorUserId == Guid.Empty)
            return Result.Forbidden();
        if (request.OrgId == Guid.Empty || request.UserId == Guid.Empty)
            return Result.Failure("Organization and user ids are required.", ErrorKind.Validation);

        var isSelfLeave = actorUserId == request.UserId;
        var tenant = new TenantContext();
        tenant.Assign(null, request.OrgId, unscoped: false);
        await using var db = _dbFactory.CreateDbContext(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ChangeOrgMemberRoleHandler.LockOrganizationAsync(db, transaction, request.OrgId, ct))
            return Result.Failure("Organization not found.", ErrorKind.NotFound);

        var permission = isSelfLeave
            ? await _authorization.CanAsync(
                db, command.Actor, ResourceType.Org, AuthAction.Read,
                orgId: request.OrgId, ct: ct)
            : await _authorization.CanAsync(
                db, command.Actor, ResourceType.OrgMember, AuthAction.Delete,
                orgId: request.OrgId, ct: ct);
        if (!permission.Success)
            return Result.Failure(permission);

        var member = await db.OrgMembers
            .Include(item => item.User)
            .FirstOrDefaultAsync(
                item => item.OrgId == request.OrgId && item.UserId == request.UserId,
                ct);
        if (member is null)
            return Result.Failure("Organization member not found.", ErrorKind.NotFound);

        if (member.User.IsAdmin || !string.IsNullOrWhiteSpace(member.User.OperatorRole))
            return Result.Failure(
                "Platform operator accounts cannot be removed from customer organization membership.",
                ErrorKind.Conflict);

        if (!isSelfLeave && member.Role == MemberRole.Owner)
        {
            var ownerPermission = await _authorization.CanAddOrgMemberAsync(
                db, command.Actor, request.OrgId, MemberRole.Owner, ct);
            if (!ownerPermission.Success)
                return Result.Failure(ownerPermission);
        }

        if (member.Role == MemberRole.Owner && member.User.DisabledAt is null
            && await ChangeOrgMemberRoleHandler.CountOtherActiveOwnersAsync(
                db, request.OrgId, request.UserId, ct) == 0)
        {
            return Result.Failure(
                "The last active organization owner cannot leave or be removed. Assign another active owner first.",
                ErrorKind.Conflict);
        }

        db.OrgMembers.Remove(member);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            isSelfLeave ? "org.member.left" : "org.member.removed",
            "OrgMember",
            member.Id.ToString(),
            request.OrgId,
            null,
            detailsJson: System.Text.Json.JsonSerializer.Serialize(new { previousRole = member.Role.ToString() })));

        await db.SaveChangesAsync(ct);

        var projectIds = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.OrgId == request.OrgId)
            .OrderBy(project => project.Id)
            .Select(project => project.Id)
            .ToListAsync(ct);
        foreach (var projectId in projectIds)
        {
            // Leaving an organization preserves any explicit ProjectMember relationships.
            // Every other project runtime owned by this user is revoked atomically.
            await ProjectRuntimeAccessRevocation.RevokeIfNoEffectiveAccessAsync(
                db, projectId, request.UserId, _auditWriter, command.Actor,
                "organization-membership-revoked", ct);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result.Ok();
    }
}
