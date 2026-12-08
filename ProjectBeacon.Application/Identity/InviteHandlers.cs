namespace ProjectBeacon.Application.Identity;

using Application.Auth;
using Application.Audit;
using Application.Authorization;
using Application.Entitlements;
using Application.Common;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Application.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
/// <summary>
/// Creates a pending org invite and returns the raw token once. A second pending invite for the same email fails. The caller must be allowed to invite.
/// </summary>
public class CreateOrgInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IEmailSender _email;
    private readonly IAuthorizationService _auth;
    private readonly IConfiguration? _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter? _auditWriter;
    private readonly IEntitlementEvaluator? _entitlements;

    public CreateOrgInviteHandler(
        IBeaconDbFactory dbFactory,
        IEmailSender email,
        IAuthorizationService auth,
        IConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        IAuditWriter? auditWriter = null,
        IEntitlementEvaluator? entitlements = null)
    {
        _dbFactory = dbFactory;
        _email = email;
        _auth = auth;
        _configuration = configuration;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _auditWriter = auditWriter;
        _entitlements = entitlements;
    }

    public async Task<Result<InviteCreatedDto>> HandleAsync(CreateOrgInviteRequest request, CancellationToken ct = default)
    {
        var email = OrgInvite.NormalizeEmail(request.Email);
        if (email.Length == 0)
            return Result.Failure<InviteCreatedDto>("Email is required.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateDbContext();
        var check = await _auth.CanAddOrgMemberAsync(
            db, request.Actor, request.OrgId, request.Role, ct);
        if (!check.Success)
            return Result.Failure<InviteCreatedDto>(check);

        var org = await db.Orgs.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == request.OrgId, ct);
        if (org is null)
            return Result.Failure<InviteCreatedDto>("Org not found.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EntitlementCapacityLock.AcquireOrganizationAsync(
            db.Database, transaction, request.OrgId, ct);

        var pending = await db.OrgInvites.IgnoreQueryFilters()
            .Where(i => i.OrgId == request.OrgId && i.Email == email && i.Status == InviteStatus.Pending)
            .ToListAsync(ct);
        foreach (var existing in pending)
        {
            if (existing.ExpiredAt < now)
            {
                existing.Expire();
                _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                    request.Actor,
                    "org.invite.expired",
                    "OrgInvite",
                    existing.Id.ToString(),
                    org.Id,
                    null,
                    detailsJson: """{"previousState":"Pending","newState":"Expired"}"""));
            }
            else
                return Result.Failure<InviteCreatedDto>("Invite already pending.");
        }

        var capacity = await OrgMemberCapacity.CheckReservationAsync(
            _dbFactory, _entitlements, request.OrgId, email, now, reservationToConsume: null, ct);
        if (!capacity.Success)
            return Result.Failure<InviteCreatedDto>(capacity);

        var raw = OpaqueToken.Generate(OpaqueToken.InvitePrefix);
        var invite = OrgInvite.Create(request.OrgId, email, request.Role, request.Actor.UserId!.Value, OpaqueToken.Hash(raw), now);
        db.OrgInvites.Add(invite);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            request.Actor,
            "org.invite.created",
            "OrgInvite",
            invite.Id.ToString(),
            org.Id,
            null,
            detailsJson: """{"newState":"Pending"}"""));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var url = InviteMail.Link(_configuration, raw);
        await InviteMail.TrySendAsync(_email, email, org.Name, url, ct);
        return Result.Ok(new InviteCreatedDto(invite.Id, invite.Email, invite.Role, invite.ExpiredAt, raw, url));
    }
}
/// <summary>
/// Creates a pending project invite and returns the raw token once. A second pending invite for the same email fails.
/// </summary>
public class CreateProjectInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IEmailSender _email;
    private readonly IAuthorizationService _auth;
    private readonly IConfiguration? _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter? _auditWriter;
    private readonly IEntitlementEvaluator? _entitlements;

    public CreateProjectInviteHandler(
        IBeaconDbFactory dbFactory,
        IEmailSender email,
        IAuthorizationService auth,
        IConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        IAuditWriter? auditWriter = null,
        IEntitlementEvaluator? entitlements = null)
    {
        _dbFactory = dbFactory;
        _email = email;
        _auth = auth;
        _configuration = configuration;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _auditWriter = auditWriter;
        _entitlements = entitlements;
    }

    public async Task<Result<InviteCreatedDto>> HandleAsync(CreateProjectInviteRequest request, CancellationToken ct = default)
    {
        var email = ProjectInvite.NormalizeEmail(request.Email);
        if (email.Length == 0)
            return Result.Failure<InviteCreatedDto>("Email is required.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateDbContext();
        var check = await _auth.CanAddMemberAsync(
            db, request.Actor, request.ProjectId, request.Role, ct);
        if (!check.Success)
            return Result.Failure<InviteCreatedDto>(check);

        var project = await db.Projects.IgnoreQueryFilters()
            .Where(item => item.Id == request.ProjectId)
            .Select(item => new { item.Id, item.OrgId, item.Name })
            .FirstOrDefaultAsync(ct);
        if (project is null)
            return Result.Failure<InviteCreatedDto>("Project not found.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EntitlementCapacityLock.AcquireOrganizationAsync(
            db.Database, transaction, project.OrgId, ct);

        // Serialize invitation creation against soft-delete/restore. The Org lock
        // protects workspace seat accounting; this exact Project row lock protects
        // the project's active lifecycle state.
        if (!await Application.Devices.ProjectRuntimeMutationGate.TryLockProjectAsync(
                db, request.ProjectId, ct))
            return Result.Failure<InviteCreatedDto>("Project not found.");

        // Re-read the project after acquiring both locks before creating a reservation.
        project = await db.Projects.IgnoreQueryFilters()
            .Where(item => item.Id == request.ProjectId)
            .Select(item => new { item.Id, item.OrgId, item.Name })
            .FirstOrDefaultAsync(ct);
        if (project is null)
            return Result.Failure<InviteCreatedDto>("Project not found.");

        var pending = await db.ProjectInvites.IgnoreQueryFilters()
            .Where(i => i.ProjectId == request.ProjectId && i.Email == email && i.Status == InviteStatus.Pending)
            .ToListAsync(ct);
        foreach (var existing in pending)
        {
            if (existing.ExpiredAt < now)
            {
                existing.Expire();
                _auditWriter?.Stage(db, AuditEventFactory.ForActor(
                    request.Actor,
                    "project.invite.expired",
                    "ProjectInvite",
                    existing.Id.ToString(),
                    project.OrgId,
                    project.Id,
                    detailsJson: """{"previousState":"Pending","newState":"Expired"}"""));
            }
            else
                return Result.Failure<InviteCreatedDto>("Invite already pending.");
        }

        var capacity = await OrgMemberCapacity.CheckReservationAsync(
            _dbFactory, _entitlements, project.OrgId, email, now, reservationToConsume: null, ct);
        if (!capacity.Success)
            return Result.Failure<InviteCreatedDto>(capacity);

        var raw = OpaqueToken.Generate(OpaqueToken.InvitePrefix);
        var invite = ProjectInvite.Create(request.ProjectId, email, request.Role, request.Actor.UserId!.Value, OpaqueToken.Hash(raw), now);
        db.ProjectInvites.Add(invite);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            request.Actor,
            "project.invite.created",
            "ProjectInvite",
            invite.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"newState":"Pending"}"""));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var url = InviteMail.Link(_configuration, raw);
        await InviteMail.TrySendAsync(_email, email, project.Name, url, ct);
        return Result.Ok(new InviteCreatedDto(invite.Id, invite.Email, invite.Role, invite.ExpiredAt, raw, url));
    }
}
/// <summary>
/// Previews an invite by its raw token. The lookup ignores tenant filters because the caller is not a member yet.
/// </summary>
public class GetInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly TimeProvider _timeProvider;

    public GetInviteHandler(IBeaconDbFactory dbFactory, TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<Result<InvitePreviewDto>> HandleAsync(string token, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var found = await InviteLookup.FindAsync(db, token, now, ct);
        if (found is null)
            return Result.Failure<InvitePreviewDto>("Invite not found.");
        return Result.Ok(found);
    }
}
/// <summary>
/// Accepts an invite when the signed-in user's email matches and the invite is still pending.
/// </summary>
public class AcceptInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter? _auditWriter;
    private readonly IEntitlementEvaluator? _entitlements;
    private readonly IAuthorizationService _authorization;

    public AcceptInviteHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        TimeProvider? timeProvider = null,
        IAuditWriter? auditWriter = null,
        IEntitlementEvaluator? entitlements = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _auditWriter = auditWriter;
        _entitlements = entitlements;
    }

    public async Task<Result> HandleAsync(AcceptInviteRequest request, CancellationToken ct = default)
    {
        if (request.Actor.UserId is not { } actorUserId)
            return Result.Failure("Authentication is required.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Users are global identities, so resolve the signed-in user in the caller's
        // normal context. Only the invite/target-scope lookup below needs to cross tenants.
        await using var userDb = _dbFactory.CreateDbContext();
        var user = await userDb.Users
            .AsNoTracking()
            .Where(u => u.Id == actorUserId)
            .Select(u => new { u.Id, u.Email })
            .FirstOrDefaultAsync(ct);
        if (user is null)
            return Result.Failure("User not found.");

        // The opaque invite token is the authorization proof for locating the target tenant.
        // Re-read the invite in a fresh tenant-bound context before changing any state.
        var lookupTenant = new TenantContext();
        lookupTenant.Assign(null, null, unscoped: true);
        await using var lookupDb = _dbFactory.CreateDbContext(lookupTenant);

        var hash = OpaqueToken.Hash(request.Token.Trim());
        var orgInviteSnapshot = await lookupDb.OrgInvites.IgnoreQueryFilters()
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct);

        if (orgInviteSnapshot is not null)
        {
            if (!string.Equals(orgInviteSnapshot.Email, user.Email, StringComparison.Ordinal))
                return Result.Failure("Email does not match invite.", ErrorCodes.InviteEmailMismatch, ErrorKind.Forbidden);

            var tenant = new TenantContext();
            tenant.Assign(null, orgInviteSnapshot.OrgId, unscoped: false);
            await using var writeDb = _dbFactory.CreateDbContext(tenant);
            await using var transaction = await writeDb.Database.BeginTransactionAsync(ct);
            await EntitlementCapacityLock.AcquireOrganizationAsync(
                writeDb.Database, transaction, orgInviteSnapshot.OrgId, ct);

            var invite = await writeDb.OrgInvites.IgnoreQueryFilters()
                .FirstOrDefaultAsync(i => i.Id == orgInviteSnapshot.Id, ct);
            if (invite is null || invite.Status != InviteStatus.Pending || invite.ExpiredAt < now)
                return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

            var orgLifecycleStatus = await writeDb.Orgs.IgnoreQueryFilters()
                .Where(org => org.Id == invite.OrgId)
                .Select(org => (OrganizationLifecycleStatus?)org.LifecycleStatus)
                .FirstOrDefaultAsync(ct);
            if (orgLifecycleStatus != OrganizationLifecycleStatus.Active)
                return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

            if (invite.Role == MemberRole.Owner)
            {
                var inviterId = invite.InvitedByUserId;
                var inviter = await writeDb.Users.IgnoreQueryFilters()
                    .Where(candidate => candidate.Id == inviterId)
                    .Select(candidate => new { candidate.Id, candidate.IsAdmin, candidate.DisabledAt })
                    .FirstOrDefaultAsync(ct);
                if (inviter is null || inviter.DisabledAt is not null)
                    return Result.Failure(
                        "Invite is no longer valid.",
                        ErrorCodes.InviteInvalidOrExpired,
                        ErrorKind.Validation);

                var inviterActor = new ActorContext(
                    ActorType.Human,
                    inviter.Id,
                    inviter.IsAdmin,
                    null,
                    null,
                    null,
                    invite.OrgId,
                    ApiTokenCapability.None);
                var grant = await _authorization.CanAddOrgMemberAsync(
                    writeDb, inviterActor, invite.OrgId, MemberRole.Owner, ct);
                if (!grant.Success)
                    return Result.Failure(
                        "Invite is no longer valid.",
                        ErrorCodes.InviteInvalidOrExpired,
                        ErrorKind.Validation);
            }

            var alreadyOrgMember = await writeDb.OrgMembers.IgnoreQueryFilters()
                .AnyAsync(m => m.OrgId == invite.OrgId && m.UserId == user.Id, ct);
            if (!alreadyOrgMember)
            {
                var capacity = await OrgMemberCapacity.CheckReservationAsync(
                    _dbFactory, _entitlements, invite.OrgId, user.Email, now, invite.Id, ct);
                if (!capacity.Success)
                    return capacity;
            }

            if (!invite.TryAccept(now))
                return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

            if (!alreadyOrgMember)
                writeDb.OrgMembers.Add(OrgMember.Create(invite.OrgId, user.Id, invite.Role));

            _auditWriter?.Stage(writeDb, AuditEventFactory.ForActor(
                request.Actor,
                "org.invite.accepted",
                "OrgInvite",
                invite.Id.ToString(),
                invite.OrgId,
                null,
                detailsJson: """{"newState":"Accepted"}"""));
            await writeDb.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok();
        }

        var projectInviteSnapshot = await lookupDb.ProjectInvites.IgnoreQueryFilters()
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        if (projectInviteSnapshot is null)
            return Result.Failure("Invite not found.");
        if (!string.Equals(projectInviteSnapshot.Email, user.Email, StringComparison.Ordinal))
            return Result.Failure("Email does not match invite.", ErrorCodes.InviteEmailMismatch, ErrorKind.Forbidden);

        var projectSnapshot = await lookupDb.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == projectInviteSnapshot.ProjectId, ct);
        if (projectSnapshot is null)
            return Result.Failure("Project not found.");

        var projectTenant = new TenantContext();
        projectTenant.Assign(projectSnapshot.Id, projectSnapshot.OrgId, unscoped: false);
        await using var projectWriteDb = _dbFactory.CreateDbContext(projectTenant);
        await using var projectTransaction = await projectWriteDb.Database.BeginTransactionAsync(ct);
        await EntitlementCapacityLock.AcquireOrganizationAsync(
            projectWriteDb.Database, projectTransaction, projectSnapshot.OrgId, ct);

        if (!await Application.Devices.ProjectRuntimeMutationGate.TryLockProjectAsync(
                projectWriteDb, projectSnapshot.Id, ct))
            return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

        var projectInvite = await projectWriteDb.ProjectInvites.IgnoreQueryFilters()
            .FirstOrDefaultAsync(i => i.Id == projectInviteSnapshot.Id, ct);
        if (projectInvite is null
            || projectInvite.Status != InviteStatus.Pending
            || projectInvite.ExpiredAt < now)
            return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

        var project = await projectWriteDb.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == projectInvite.ProjectId, ct);
        if (project is null)
            return Result.Failure("Project not found.");

        if (projectInvite.Role == MemberRole.Owner)
        {
            var inviterId = projectInvite.InvitedByUserId;
            var inviter = inviterId is { } id
                ? await projectWriteDb.Users.IgnoreQueryFilters()
                    .Where(candidate => candidate.Id == id)
                    .Select(candidate => new { candidate.Id, candidate.IsAdmin, candidate.DisabledAt })
                    .FirstOrDefaultAsync(ct)
                : null;
            if (inviter is null || inviter.DisabledAt is not null)
                return Result.Failure(
                    "Invite is no longer valid.",
                    ErrorCodes.InviteInvalidOrExpired,
                    ErrorKind.Validation);

            var inviterActor = new ActorContext(
                ActorType.Human,
                inviter.Id,
                inviter.IsAdmin,
                null,
                null,
                null,
                project.OrgId,
                ApiTokenCapability.None);
            var grant = await _authorization.CanAddMemberAsync(
                projectWriteDb, inviterActor, project.Id, MemberRole.Owner, ct);
            if (!grant.Success)
                return Result.Failure(
                    "Invite is no longer valid.",
                    ErrorCodes.InviteInvalidOrExpired,
                    ErrorKind.Validation);
        }

        var projectOrgLifecycle = await projectWriteDb.Orgs.IgnoreQueryFilters()
            .Where(org => org.Id == project.OrgId)
            .Select(org => (OrganizationLifecycleStatus?)org.LifecycleStatus)
            .FirstOrDefaultAsync(ct);
        if (projectOrgLifecycle != OrganizationLifecycleStatus.Active)
            return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

        var alreadyProjectMember = await projectWriteDb.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(member => member.ProjectId == project.Id && member.UserId == user.Id, ct);
        if (!alreadyProjectMember)
        {
            var capacity = await OrgMemberCapacity.CheckReservationAsync(
                _dbFactory, _entitlements, project.OrgId, user.Email, now, projectInvite.Id, ct);
            if (!capacity.Success)
                return capacity;
        }

        if (!projectInvite.TryAccept(now))
            return Result.Failure("Invite is no longer valid.", ErrorCodes.InviteInvalidOrExpired, ErrorKind.Validation);

        if (!alreadyProjectMember)
            projectWriteDb.ProjectMembers.Add(ProjectMember.Create(projectInvite.ProjectId, user.Id, projectInvite.Role));

        _auditWriter?.Stage(projectWriteDb, AuditEventFactory.ForActor(
            request.Actor,
            "project.invite.accepted",
            "ProjectInvite",
            projectInvite.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"newState":"Accepted"}"""));
        await projectWriteDb.SaveChangesAsync(ct);
        await projectTransaction.CommitAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Lists org invites. Forbidden when the caller cannot administer the org.
/// </summary>
public class ListOrgInvitesHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;

    public ListOrgInvitesHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
    {
        _dbFactory = dbFactory;
        _auth = auth;
    }

    public async Task<Result<IList<InviteListDto>>> HandleAsync(ListInvitesRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var check = await _auth.CanAsync(db, request.Actor, ResourceType.Org, AuthAction.Administer, orgId: request.TargetId, ct: ct);
        if (!check.Success)
            return Result.Forbidden<IList<InviteListDto>>();

        var items = await db.OrgInvites.IgnoreQueryFilters()
            .Where(i => i.OrgId == request.TargetId)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new InviteListDto(i.Id, i.Email, i.Role, i.Status.ToString(), i.ExpiredAt, i.CreatedAt))
            .ToListAsync(ct);
        return Result.Ok((IList<InviteListDto>)items);
    }
}
/// <summary>
/// Lists project invites. Forbidden when the caller cannot administer the project.
/// </summary>
public class ListProjectInvitesHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;

    public ListProjectInvitesHandler(IBeaconDbFactory dbFactory, IAuthorizationService auth)
    {
        _dbFactory = dbFactory;
        _auth = auth;
    }

    public async Task<Result<IList<InviteListDto>>> HandleAsync(ListInvitesRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var check = await _auth.CanAsync(db, request.Actor, ResourceType.Project, AuthAction.Administer, projectId: request.TargetId, ct: ct);
        if (!check.Success)
            return Result.Forbidden<IList<InviteListDto>>();

        var items = await db.ProjectInvites.IgnoreQueryFilters()
            .Where(i => i.ProjectId == request.TargetId)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new InviteListDto(i.Id, i.Email, i.Role, i.Status.ToString(), i.ExpiredAt, i.CreatedAt))
            .ToListAsync(ct);
        return Result.Ok((IList<InviteListDto>)items);
    }
}
/// <summary>
/// Revokes a pending org invite.
/// </summary>
public class RevokeOrgInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly IAuditWriter? _auditWriter;

    public RevokeOrgInviteHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _auditWriter = auditWriter;
    }

    public async Task<Result> HandleAsync(RevokeInviteRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var invite = await db.OrgInvites.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == request.InviteId, ct);
        if (invite is null)
            return Result.Failure("Invite not found.");
        var check = await _auth.CanAsync(db, request.Actor, ResourceType.Org, AuthAction.Administer, orgId: invite.OrgId, ct: ct);
        if (!check.Success)
            return Result.Forbidden();
        invite.Revoke();
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            request.Actor,
            "org.invite.revoked",
            "OrgInvite",
            invite.Id.ToString(),
            invite.OrgId,
            null,
            detailsJson: """{"previousState":"Pending","newState":"Revoked"}"""));
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Revokes a pending project invite.
/// </summary>
public class RevokeProjectInviteHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _auth;
    private readonly IAuditWriter? _auditWriter;

    public RevokeProjectInviteHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService auth,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _auth = auth;
        _auditWriter = auditWriter;
    }

    public async Task<Result> HandleAsync(RevokeInviteRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var invite = await db.ProjectInvites.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == request.InviteId, ct);
        if (invite is null)
            return Result.Failure("Invite not found.");
        var check = await _auth.CanAsync(db, request.Actor, ResourceType.Project, AuthAction.Administer, projectId: invite.ProjectId, ct: ct);
        if (!check.Success)
            return Result.Forbidden();
        var project = await db.Projects
            .FirstOrDefaultAsync(p => p.Id == invite.ProjectId, ct);
        if (project is null)
            return Result.Failure("Project not found.");

        invite.Revoke();
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            request.Actor,
            "project.invite.revoked",
            "ProjectInvite",
            invite.Id.ToString(),
            project.OrgId,
            project.Id,
            detailsJson: """{"previousState":"Pending","newState":"Revoked"}"""));
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}

internal static class InviteLookup
{
    public static async Task<InvitePreviewDto?> FindAsync(IBeaconDb db, string token, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        var hash = OpaqueToken.Hash(token.Trim());
        var orgInvite = await db.OrgInvites.IgnoreQueryFilters()
            .Include(i => i.Org)
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        if (orgInvite is not null)
        {
            if (orgInvite.Status != InviteStatus.Pending
                || orgInvite.ExpiredAt < now
                || orgInvite.Org.LifecycleStatus != OrganizationLifecycleStatus.Active)
                return null;
            return new InvitePreviewDto("org", orgInvite.OrgId, orgInvite.Org.Name, orgInvite.Email, orgInvite.Role, orgInvite.ExpiredAt);
        }

        var projectInvite = await db.ProjectInvites.IgnoreQueryFilters()
            .Include(i => i.Project)
                .ThenInclude(project => project.Org)
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        if (projectInvite is null)
            return null;
        if (projectInvite.Status != InviteStatus.Pending
            || projectInvite.ExpiredAt < now
            || projectInvite.Project.Org.LifecycleStatus != OrganizationLifecycleStatus.Active)
            return null;
        return new InvitePreviewDto(
            "project", projectInvite.ProjectId, projectInvite.Project.Name,
            projectInvite.Email, projectInvite.Role, projectInvite.ExpiredAt);
    }
}

internal static class InviteMail
{
    public static string Link(IConfiguration? configuration, string token)
    {
        var baseUrl = LocalAuthOptions.PublicUrl(configuration);
        return string.IsNullOrEmpty(baseUrl) ? $"/invite?token={token}" : $"{baseUrl}/invite?token={token}";
    }

    public static async Task TrySendAsync(IEmailSender email, string to, string targetName, string url, CancellationToken ct)
    {
        try
        {
            await email.SendAsync(to, $"Invitation to {targetName}",
                $"You were invited to {targetName} on ProjectBeacon.\nOpen this link to accept:\n{url}\n", ct);
        }
        catch
        {
        }
    }
}


internal static class OrgMemberCapacity
{
    /// <summary>
    /// Checks the additional unique seats that become active when a retained project
    /// is restored. The caller must hold the organization capacity lock and pass an
    /// explicitly scoped/authorized context.
    /// </summary>
    public static async Task<Result> CheckProjectRestoreAsync(
        IBeaconDb db,
        IEntitlementEvaluator? entitlements,
        Guid orgId,
        Guid projectId,
        CancellationToken ct)
    {
        if (entitlements is null)
            return Result.Ok();

        var activeOrgUserIds = db.OrgMembers.IgnoreQueryFilters()
            .Where(member => member.OrgId == orgId)
            .Select(member => member.UserId);
        var activeProjectUserIds =
            from member in db.ProjectMembers.IgnoreQueryFilters()
            join project in db.Projects.IgnoreQueryFilters()
                on member.ProjectId equals project.Id
            where project.OrgId == orgId
                && project.DeletedAtUtc == null
                && project.Id != projectId
            select member.UserId;

        var activeUserIds = db.Users.IgnoreQueryFilters()
            .Where(user => user.DisabledAt == null
                && activeOrgUserIds.Union(activeProjectUserIds).Contains(user.Id))
            .Select(user => user.Id);
        var activeCount = await activeUserIds.LongCountAsync(ct);
        var activeEmailSet = (await db.Users.IgnoreQueryFilters()
                .Where(user => activeUserIds.Contains(user.Id))
                .Select(user => user.Email)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pendingOrgEmails = db.OrgInvites.IgnoreQueryFilters()
            .Where(invite => invite.OrgId == orgId
                && invite.Status == InviteStatus.Pending
                && invite.ExpiredAt >= DateTime.UtcNow)
            .Select(invite => invite.Email);
        var pendingProjectEmails =
            from invite in db.ProjectInvites.IgnoreQueryFilters()
            join project in db.Projects.IgnoreQueryFilters()
                on invite.ProjectId equals project.Id
            where project.OrgId == orgId
                && project.DeletedAtUtc == null
                && project.Id != projectId
                && invite.Status == InviteStatus.Pending
                && invite.ExpiredAt >= DateTime.UtcNow
            select invite.Email;

        var pendingEmailSet = (await pendingOrgEmails.Union(pendingProjectEmails)
                .Where(email => !activeEmailSet.Contains(email))
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingCount = (long)pendingEmailSet.Count;

        var restoredMemberEmails = await (
            from member in db.ProjectMembers.IgnoreQueryFilters()
            join user in db.Users.IgnoreQueryFilters() on member.UserId equals user.Id
            where member.ProjectId == projectId && user.DisabledAt == null
            select user.Email)
            .Distinct()
            .ToListAsync(ct);
        var additionalSeats = restoredMemberEmails
            .Where(email => !activeEmailSet.Contains(email) && !pendingEmailSet.Contains(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .LongCount();

        if (additionalSeats == 0)
            return Result.Ok();

        var quota = await entitlements.EvaluateAsync(
            orgId,
            new EntitlementRequirement(
                EntitlementFeatureKeys.Core,
                EntitlementLimitKeys.Members,
                RequestedUnits: additionalSeats,
                CurrentUsage: activeCount + pendingCount),
            ct);
        if (!quota.Success)
            return Result.Failure(
                quota.Error ?? "Organization member capacity could not be verified.",
                quota.ErrorCode ?? ErrorCodes.Unavailable,
                quota.Kind == ErrorKind.None ? ErrorKind.Unavailable : quota.Kind);

        var decision = quota.Value;
        if (decision is null)
            return Result.Failure(
                "Organization member capacity could not be verified.",
                ErrorCodes.Unavailable,
                ErrorKind.Unavailable);
        if (!decision.Allowed)
        {
            if (decision.ReasonCode == "limit_exceeded")
                return Result.Failure(
                    "The organization member limit has been reached.",
                    "entitlement_limit_exceeded",
                    ErrorKind.Conflict);
            return Result.Failure(
                "The organization is not entitled to restore these project members.",
                "entitlement_feature_required",
                ErrorKind.Forbidden);
        }

        return Result.Ok();
    }

    /// <summary>
    /// Ensures a new membership or invitation consumes a seat only when the email has
    /// neither effective workspace access nor an existing pending Org/Project reservation.
    /// The optional reservation id is excluded while converting that invitation to membership.
    /// </summary>
    public static async Task<Result> CheckReservationAsync(
        IBeaconDbFactory dbFactory,
        IEntitlementEvaluator? entitlements,
        Guid orgId,
        string email,
        DateTime now,
        Guid? reservationToConsume,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        if (entitlements is null)
            return Result.Ok();

        // PostgreSQL project-scoped RLS rows are visible only for one tenant_project_id.
        // Seat aggregation must span every Project in this exact Org, so run these narrow,
        // OrgId-filtered read-only queries through a separate unscoped context. The caller
        // has already authorized the mutation and holds the organization capacity lock;
        // the unscoped context is never returned and exposes only the boolean/count result.
        var aggregationTenant = new TenantContext();
        aggregationTenant.Assign(null, null, unscoped: true);
        await using var aggregationDb = dbFactory.CreateDbContext(aggregationTenant);

        var normalizedEmail = email.Trim().ToLowerInvariant();
        if (normalizedEmail.Length == 0)
            return Result.Failure("Email is required.", ErrorKind.Validation);

        var hasActiveSeat = await aggregationDb.Users.IgnoreQueryFilters()
            .AnyAsync(user => user.Email == normalizedEmail
                && user.DisabledAt == null
                && (aggregationDb.OrgMembers.IgnoreQueryFilters()
                        .Any(member => member.OrgId == orgId && member.UserId == user.Id)
                    || aggregationDb.ProjectMembers.IgnoreQueryFilters().Any(member =>
                        member.UserId == user.Id
                        && aggregationDb.Projects.IgnoreQueryFilters().Any(project =>
                            project.Id == member.ProjectId && project.OrgId == orgId && project.DeletedAtUtc == null))),
                ct);
        if (hasActiveSeat)
            return Result.Ok();

        var hasPendingOrgReservation = await aggregationDb.OrgInvites.IgnoreQueryFilters()
            .AnyAsync(invite => invite.OrgId == orgId
                && invite.Email == normalizedEmail
                && invite.Status == InviteStatus.Pending
                && invite.ExpiredAt >= now
                && (reservationToConsume == null || invite.Id != reservationToConsume.Value),
                ct);
        if (hasPendingOrgReservation)
            return Result.Ok();

        var hasPendingProjectReservation =
            await (from invite in aggregationDb.ProjectInvites.IgnoreQueryFilters()
                   join project in aggregationDb.Projects.IgnoreQueryFilters()
                       on invite.ProjectId equals project.Id
                   where project.OrgId == orgId
                       && project.DeletedAtUtc == null
                       && invite.Email == normalizedEmail
                       && invite.Status == InviteStatus.Pending
                       && invite.ExpiredAt >= now
                       && (reservationToConsume == null || invite.Id != reservationToConsume.Value)
                   select invite.Id)
                .AnyAsync(ct);
        if (hasPendingProjectReservation)
            return Result.Ok();

        return await CheckAsync(aggregationDb, entitlements, orgId, now, reservationToConsume, ct);
    }

    private static async Task<Result> CheckAsync(
        IBeaconDb db,
        IEntitlementEvaluator entitlements,
        Guid orgId,
        DateTime now,
        Guid? reservationToConsume,
        CancellationToken ct)
    {
        var orgMemberUserIds = db.OrgMembers.IgnoreQueryFilters()
            .Where(member => member.OrgId == orgId)
            .Select(member => member.UserId);
        var projectMemberUserIds =
            from member in db.ProjectMembers.IgnoreQueryFilters()
            join project in db.Projects.IgnoreQueryFilters()
                on member.ProjectId equals project.Id
            where project.OrgId == orgId && project.DeletedAtUtc == null
            select member.UserId;

        // Count each active human once even when they have several Project memberships
        // and/or an Org membership. Disabled accounts are not active workspace seats.
        var activeUserIds = db.Users.IgnoreQueryFilters()
            .Where(user => user.DisabledAt == null
                && orgMemberUserIds.Union(projectMemberUserIds).Contains(user.Id))
            .Select(user => user.Id);
        var activeCount = await activeUserIds.LongCountAsync(ct);
        var activeEmails = db.Users.IgnoreQueryFilters()
            .Where(user => activeUserIds.Contains(user.Id))
            .Select(user => user.Email);

        var pendingOrgEmails = db.OrgInvites.IgnoreQueryFilters()
            .Where(invite => invite.OrgId == orgId
                && invite.Status == InviteStatus.Pending
                && invite.ExpiredAt >= now
                && (reservationToConsume == null || invite.Id != reservationToConsume.Value))
            .Select(invite => invite.Email);
        var pendingProjectEmails =
            from invite in db.ProjectInvites.IgnoreQueryFilters()
            join project in db.Projects.IgnoreQueryFilters()
                on invite.ProjectId equals project.Id
            where project.OrgId == orgId
                && project.DeletedAtUtc == null
                && invite.Status == InviteStatus.Pending
                && invite.ExpiredAt >= now
                && (reservationToConsume == null || invite.Id != reservationToConsume.Value)
            select invite.Email;

        // A pending invite for an already active user, or the same email invited to
        // multiple projects/orgs in this workspace, reserves only one seat.
        var pendingSeatCount = await pendingOrgEmails
            .Union(pendingProjectEmails)
            .Where(email => !activeEmails.Contains(email))
            .Distinct()
            .LongCountAsync(ct);

        var currentUsage = activeCount + pendingSeatCount;
        var quota = await entitlements.EvaluateAsync(
            orgId,
            new EntitlementRequirement(
                EntitlementFeatureKeys.Core,
                EntitlementLimitKeys.Members,
                RequestedUnits: 1,
                CurrentUsage: currentUsage),
            ct);
        if (!quota.Success)
            return Result.Failure(
                quota.Error ?? "Organization member capacity could not be verified.",
                quota.ErrorCode ?? ErrorCodes.Unavailable,
                quota.Kind == ErrorKind.None ? ErrorKind.Unavailable : quota.Kind);

        var decision = quota.Value;
        if (decision is null)
            return Result.Failure(
                "Organization member capacity could not be verified.",
                ErrorCodes.Unavailable,
                ErrorKind.Unavailable);

        if (!decision.Allowed)
        {
            if (decision.ReasonCode == "limit_exceeded")
                return Result.Failure(
                    "The organization member limit has been reached.",
                    "entitlement_limit_exceeded",
                    ErrorKind.Conflict);
            return Result.Failure(
                "The organization is not entitled to add members.",
                "entitlement_feature_required",
                ErrorKind.Forbidden);
        }

        return Result.Ok();
    }
}
