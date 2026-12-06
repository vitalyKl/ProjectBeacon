namespace ProjectBeacon.Application.Identity;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// A safe organization choice for creating a project. No roster or invitation data is returned.
/// </summary>
/// <summary>Role is null only when a system administrator is selecting the active organization without OrgMember membership.</summary>
public sealed record ManagedOrganizationOptionDto(Guid Id, string Name, MemberRole? Role);

/// <summary>Lists active organizations the current human can administer.</summary>
public sealed record ListManagedOrganizationsForProjectCommand(ActorContext Actor)
    : ICommand<Result<IReadOnlyList<ManagedOrganizationOptionDto>>>;

/// <summary>
/// Uses a user-bound RLS scope that can SELECT only the caller's own OrgMembers rows.
/// It deliberately does not use tenant_unscoped and does not expose ordinary Member organizations.
/// </summary>
public sealed class ListManagedOrganizationsForProjectHandler
    : ICommandHandler<ListManagedOrganizationsForProjectCommand, Result<IReadOnlyList<ManagedOrganizationOptionDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListManagedOrganizationsForProjectHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<ManagedOrganizationOptionDto>>> HandleAsync(
        ListManagedOrganizationsForProjectCommand command,
        CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman
            || command.Actor.UserId is not { } userId
            || userId == Guid.Empty)
            return Result.Forbidden<IReadOnlyList<ManagedOrganizationOptionDto>>();

        var userReadScope = new TenantContext();
        // Guid.Empty is the fail-closed sentinel: null would fall back to the circuit's
        // AsyncLocal tenant in BeaconDbContext's project/org filters.
        userReadScope.Assign(projectId: Guid.Empty, orgId: Guid.Empty, unscoped: false, userId: userId);
        await using var db = _dbFactory.CreateDbContext(userReadScope);

        var options = await db.OrgMembers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(member => member.UserId == userId
                && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
            .Join(
                db.Orgs.AsNoTracking().Where(org => org.LifecycleStatus == OrganizationLifecycleStatus.Active),
                member => member.OrgId,
                org => org.Id,
                (member, org) => new ManagedOrganizationOptionDto(org.Id, org.Name, member.Role))
            .ToListAsync(ct);

        // Preserve the previous active-Org create path for system administrators who
        // have no explicit OrgMember row. Do not enumerate every organization here:
        // the customer project-creation page only needs the current Org selection.
        if (command.Actor.IsAdmin && command.Actor.OrgId is { } currentOrgId && currentOrgId != Guid.Empty)
        {
            var currentOrganization = await db.Orgs.AsNoTracking()
                .Where(org => org.Id == currentOrgId
                    && org.LifecycleStatus == OrganizationLifecycleStatus.Active)
                .Select(org => new ManagedOrganizationOptionDto(org.Id, org.Name, null))
                .SingleOrDefaultAsync(ct);
            if (currentOrganization is not null
                && options.All(option => option.Id != currentOrganization.Id))
                options.Add(currentOrganization);
        }

        options = options
            .OrderBy(option => option.Name)
            .ThenBy(option => option.Id)
            .ToList();

        return Result.Ok<IReadOnlyList<ManagedOrganizationOptionDto>>(options);
    }
}
