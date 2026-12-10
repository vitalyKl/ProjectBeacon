namespace ProjectBeacon.Application.Identity;

using Application.Common;
using Application.Audit;
using Application.Auth;
using Application.Authorization;
using Domain.Entities.Identity;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
/// <summary>
/// Creates an org and adds the caller as owner. The org-scoped member insert runs on a
/// separate tenant instance keyed by the new org id so it succeeds for callers that hold
/// no tenant (fresh registrant, bootstrap admin). The circuit's scoped tenant is never
/// mutated, so concurrent operations on the same circuit keep their own tenant.
/// </summary>
public class CreateOrgHandler : ICommandHandler<CreateOrgCommand, Result<OrgDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ITenantContext _tenant;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly IAuditWriter? _auditWriter;

    public CreateOrgHandler(
        IBeaconDbFactory dbFactory,
        ITenantContext tenant,
        IConfiguration configuration,
        IHostEnvironment environment,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _configuration = configuration;
        _environment = environment;
        _auditWriter = auditWriter;
    }

    public async Task<Result<OrgDto>> HandleAsync(CreateOrgCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } actorUserId || actorUserId == Guid.Empty)
            return Result.Forbidden<OrgDto>();

        if (LocalAuthOptions.InviteOnly(_configuration, _environment.EnvironmentName))
            return Result.Failure<OrgDto>(
                "Organizations are provisioned by the ProjectBeacon platform operator during the SaaS alpha. Contact support to request an organization.",
                ErrorKind.Forbidden);

        await using var db = _dbFactory.CreateDbContext();
        if (!await db.Users.AnyAsync(u => u.Id == actorUserId, ct))
            return Result.Failure<OrgDto>("User not found.");

        var org = Org.Create(command.Request.Name, command.Request.Description);

        var window = new TenantContext();
        // An organization-level write must not inherit the previously selected project.
        window.Assign(null, org.Id, _tenant.Unscoped);
        await using var writeDb = _dbFactory.CreateDbContext(window);
        writeDb.Orgs.Add(org);
        writeDb.OrgMembers.Add(OrgMember.Create(org.Id, actorUserId, MemberRole.Owner));
        if (command.Actor.UserId is not null)
            _auditWriter?.Stage(writeDb, AuditEventFactory.ForActor(
                command.Actor, "org.created", "Org", org.Id.ToString(), org.Id, null,
                detailsJson: """{"newState":"Created"}"""));
        await writeDb.SaveChangesAsync(ct);

        return Result.Ok(MapToDto(org));
    }

    private static OrgDto MapToDto(Org org) =>
        new(org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt);
}
/// <summary>
/// Renames an org or changes its description.
/// </summary>
public class UpdateOrgHandler : ICommandHandler<UpdateOrgCommand, Result<OrgDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public UpdateOrgHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result<OrgDto>> HandleAsync(UpdateOrgCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<OrgDto>();

        // Rebind to the requested organization only; a previously selected project must
        // never widen or redirect an organization-level mutation.
        var tenant = new TenantContext();
        tenant.Assign(null, command.Request.OrgId, unscoped: false);
        await using var db = _dbFactory.CreateDbContext(tenant);

        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Org, AuthAction.Administer,
            orgId: command.Request.OrgId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<OrgDto>();

        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == command.Request.OrgId, ct);
        if (org is null)
            return Result.Failure<OrgDto>("Org not found.");

        org.Update(command.Request.Name, command.Request.Description);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor, "org.updated", "Org", org.Id.ToString(), org.Id, null,
            detailsJson: """{"newState":"Updated"}"""));
        await db.SaveChangesAsync(ct);

        return Result.Ok(MapToDto(org));
    }

    private static OrgDto MapToDto(Org org) =>
        new(org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt);
}
/// <summary>
/// Loads one org.
/// </summary>
public class GetOrgHandler : ICommandHandler<GetOrgCommand, Result<OrgDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetOrgHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<OrgDto>> HandleAsync(GetOrgCommand command, CancellationToken ct = default)
    {
        var tenant = new TenantContext();
        tenant.Assign(null, command.Request.OrgId, unscoped: false);
        await using var db = _dbFactory.CreateDbContext(tenant);

        // Preserve the public 404 contract for an absent organization before checking
        // membership. Existing organizations remain protected by the role check below.
        var exists = await db.Orgs.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == command.Request.OrgId, ct);
        if (!exists)
            return Result.Failure<OrgDto>("Org not found.", ErrorKind.NotFound);

        var access = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Org, AuthAction.Read,
            orgId: command.Request.OrgId, ct: ct);
        if (!access.Success)
            return Result.Forbidden<OrgDto>();

        var org = await db.Orgs.FirstOrDefaultAsync(item => item.Id == command.Request.OrgId, ct);
        if (org is null)
            return Result.Failure<OrgDto>("Org not found.", ErrorKind.NotFound);

        return Result.Ok(MapToDto(org));
    }

    private static OrgDto MapToDto(Org org) =>
        new(org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt);
}
/// <summary>
/// Lists orgs the caller can see.
/// </summary>
public class ListOrgsHandler : ICommandHandler<ListOrgsCommand, Result<IList<OrgDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListOrgsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<OrgDto>>> HandleAsync(ListOrgsCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } userId || userId == Guid.Empty)
            return Result.Forbidden<IList<OrgDto>>();

        // Organization discovery must also work for an Org Member who has no
        // ProjectMember row and therefore has no ambient project/org tenant binding.
        // This is a deliberately narrow unscoped read: membership ids are derived only
        // from the authenticated UserId, then only those active Org rows are returned.
        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = _dbFactory.CreateDbContext(tenant);

        var query = db.Orgs.IgnoreQueryFilters()
            .Where(org => org.LifecycleStatus == OrganizationLifecycleStatus.Active);
        if (!command.Actor.IsAdmin)
        {
            var memberOrgIds = await db.OrgMembers.IgnoreQueryFilters()
                .Where(member => member.UserId == userId)
                .Select(member => member.OrgId)
                .Distinct()
                .ToListAsync(ct);
            if (memberOrgIds.Count == 0)
                return Result.Ok<IList<OrgDto>>([]);
            query = query.Where(org => memberOrgIds.Contains(org.Id));
        }

        var orgs = await query
            .OrderByDescending(org => org.CreatedAt)
            .Select(org => new OrgDto(org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt))
            .ToListAsync(ct);

        return Result.Ok((IList<OrgDto>)orgs);
    }
}

/// <summary>
/// Lists active organizations where the caller is an exact Org Owner/Admin.
/// SystemAdministrators may target any active organization. The unscoped read is
/// bounded by the authenticated UserId and the two role keys; it never exposes
/// ordinary member-only organizations.
/// </summary>
public sealed class ListAdministrableOrgsHandler
    : ICommandHandler<ListAdministrableOrgsCommand, Result<IReadOnlyList<OrgDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListAdministrableOrgsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<OrgDto>>> HandleAsync(
        ListAdministrableOrgsCommand command,
        CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman
            || command.Actor.UserId is not { } userId
            || userId == Guid.Empty)
            return Result.Forbidden<IReadOnlyList<OrgDto>>();

        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        await using var db = _dbFactory.CreateDbContext(tenant);

        var query = db.Orgs.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(org => org.LifecycleStatus == OrganizationLifecycleStatus.Active);

        if (!command.Actor.IsAdmin)
        {
            // Read the caller's exact administrative memberships first, then use that
            // bounded id set to select organizations. Besides making the authorization
            // predicate explicit, this avoids a correlated cross-table EXISTS under
            // PostgreSQL FORCE RLS, where the subquery can be filtered independently
            // from the organization query.
            var administrableOrgIds = await db.OrgMembers.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(member => member.UserId == userId
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
                .Select(member => member.OrgId)
                .Distinct()
                .ToListAsync(ct);

            if (administrableOrgIds.Count == 0)
                return Result.Ok<IReadOnlyList<OrgDto>>([]);

            query = query.Where(org => administrableOrgIds.Contains(org.Id));
        }

        var organizations = await query
            .OrderBy(org => org.Name)
            .Select(org => new OrgDto(
                org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt))
            .ToListAsync(ct);

        return Result.Ok<IReadOnlyList<OrgDto>>(organizations);
    }
}
