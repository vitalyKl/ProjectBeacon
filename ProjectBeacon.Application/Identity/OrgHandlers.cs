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

        // Keep the caller's bound tenant for member queries so PostgreSQL RLS receives
        // the same organization scope as the request. Only a verified system admin uses
        // the explicit unscoped operator path.
        IBeaconDb db;
        if (command.Actor.IsAdmin)
        {
            var tenant = new TenantContext();
            tenant.Assign(null, null, unscoped: true);
            db = _dbFactory.CreateDbContext(tenant);
        }
        else
        {
            db = _dbFactory.CreateDbContext();
        }
        await using var dbScope = db;

        var query = db.Orgs.Where(org => org.LifecycleStatus == OrganizationLifecycleStatus.Active);
        if (!command.Actor.IsAdmin)
        {
            query = query.Where(org => db.OrgMembers.IgnoreQueryFilters().Any(member =>
                member.OrgId == org.Id && member.UserId == userId));
        }

        var orgs = await query
            .OrderByDescending(org => org.CreatedAt)
            .Select(org => new OrgDto(org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt))
            .ToListAsync(ct);

        return Result.Ok((IList<OrgDto>)orgs);
    }
}

/// <summary>
/// Lists active organizations that the Human caller can administer.
/// Ordinary Org Members are intentionally excluded.
/// </summary>
public sealed class ListManagedOrganizationsHandler
    : ICommandHandler<ListManagedOrganizationsCommand, Result<IReadOnlyList<OrgDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListManagedOrganizationsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<OrgDto>>> HandleAsync(
        ListManagedOrganizationsCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman
            || command.Actor.UserId is not { } userId
            || userId == Guid.Empty)
            return Result.Forbidden<IReadOnlyList<OrgDto>>();

        // Bind a fresh, narrowly-scoped context rather than inheriting the caller's
        // selected Org. The only cross-Org visibility is the exact Human's SELECT-only
        // OrgMember policy; this is not an unscoped database session.
        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: false);
        tenant.SetMembershipUserId(userId);
        await using var db = _dbFactory.CreateDbContext(tenant);

        if (command.Actor.IsAdmin)
        {
            var operatorOrganizations = await db.Orgs.AsNoTracking()
                .Where(org => org.LifecycleStatus == OrganizationLifecycleStatus.Active)
                .OrderBy(org => org.Name)
                .Select(org => new OrgDto(
                    org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt))
                .ToListAsync(ct);
            return Result.Ok<IReadOnlyList<OrgDto>>(operatorOrganizations);
        }

        // OrgMembers is protected by FORCE RLS. The separate SELECT-only self-read
        // policy exposes only rows for this exact Human UserId across organizations;
        // it does not grant INSERT/UPDATE/DELETE or expose other members.
        var managedOrgIds = await db.OrgMembers.IgnoreQueryFilters().AsNoTracking()
            .Where(member => member.UserId == userId
                && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
            .Select(member => member.OrgId)
            .Distinct()
            .ToListAsync(ct);

        if (managedOrgIds.Count == 0)
            return Result.Ok<IReadOnlyList<OrgDto>>([]);

        var organizations = await db.Orgs.AsNoTracking()
            .Where(org => managedOrgIds.Contains(org.Id)
                && org.LifecycleStatus == OrganizationLifecycleStatus.Active)
            .OrderBy(org => org.Name)
            .Select(org => new OrgDto(
                org.Id, org.Name, org.Description, org.CreatedAt, org.UpdatedAt))
            .ToListAsync(ct);

        return Result.Ok<IReadOnlyList<OrgDto>>(organizations);
    }
}
