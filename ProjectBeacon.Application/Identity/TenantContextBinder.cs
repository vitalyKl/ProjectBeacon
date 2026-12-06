namespace ProjectBeacon.Application.Identity;

using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Domain.Enums;
/// <summary>
/// Sets the request tenant from the actor's current project. Does nothing when a project is already bound or the scope is unscoped.
/// </summary>
public sealed class TenantContextBinder
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ITenantContext _tenant;

    public TenantContextBinder(IBeaconDbFactory dbFactory, ITenantContext tenant)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
    }

    public async Task BindUserAsync(ActorContext actor, CancellationToken ct = default)
    {
        _tenant.SetMembershipUserId(actor is { IsHuman: true, UserId: { } humanUserId } ? humanUserId : null);
        if (_tenant.ProjectId is not null || _tenant.Unscoped)
            return;
        if (actor.UserId is null)
            return;

        await using var db = _dbFactory.CreateDbContext();
        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            db, actor.UserId.Value, actor.IsAdmin, actor.ProjectId, ct, actor.OrgId);
        _tenant.Assign(projectId, orgId, unscoped: false);

        OrganizationLifecycleStatus? lifecycleStatus = null;
        if (orgId is { } resolvedOrgId && resolvedOrgId != Guid.Empty)
        {
            lifecycleStatus = await db.Orgs.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(org => org.Id == resolvedOrgId)
                .Select(org => (OrganizationLifecycleStatus?)org.LifecycleStatus)
                .FirstOrDefaultAsync(ct);
        }

        _tenant.SetLifecycleStatus(
            lifecycleStatus,
            enforced: orgId is { } lifecycleOrgId && lifecycleOrgId != Guid.Empty);
    }
}
