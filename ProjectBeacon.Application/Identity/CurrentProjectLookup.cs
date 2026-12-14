namespace ProjectBeacon.Application.Identity;

using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Domain.Enums;

/// <summary>
/// Picks the user's current project and org from active organizations only. A System Admin may
/// select any non-deleted project in an active organization; organization Owner/Admin roles
/// inherit project scope, while ordinary organization Members still need direct ProjectMember access.
/// </summary>
public static class CurrentProjectLookup
{
    public static async Task<(Guid? ProjectId, Guid? OrgId)> ForUserAsync(
        IBeaconDb db, Guid userId, bool isAdmin, Guid? preferredProjectId = null,
        CancellationToken ct = default, Guid? preferredOrgId = null)
    {
        if (preferredProjectId is { } preferred)
        {
            Guid? orgId = null;
            if (isAdmin)
            {
                orgId = await db.Projects.IgnoreQueryFilters()
                    .Where(p => p.Id == preferred
                        && p.DeletedAtUtc == null
                        && p.Org.LifecycleStatus == OrganizationLifecycleStatus.Active)
                    .Select(p => (Guid?)p.OrgId)
                    .FirstOrDefaultAsync(ct);
            }
            else
            {
                orgId = await db.ProjectMembers.IgnoreQueryFilters()
                    .Where(m => m.UserId == userId
                        && m.ProjectId == preferred
                        && m.Project.DeletedAtUtc == null
                        && m.Project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active)
                    .Select(m => (Guid?)m.Project.OrgId)
                    .FirstOrDefaultAsync(ct);

                orgId ??= await GetManagedProjectOrgIdAsync(db, userId, preferred, ct);
            }

            if (orgId is { } claimedOrg
                && (preferredOrgId is null || preferredOrgId == claimedOrg))
                return (preferred, claimedOrg);
        }

        var member = await db.ProjectMembers.IgnoreQueryFilters()
            .Include(member => member.Project)
                .ThenInclude(project => project.Org)
            .Where(member => member.UserId == userId
                && member.Project.DeletedAtUtc == null
                && member.Project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                && (preferredOrgId == null || member.Project.OrgId == preferredOrgId))
            .OrderBy(member => member.JoinedAt)
            .FirstOrDefaultAsync(ct);
        if (member is not null)
            return (member.ProjectId, member.Project.OrgId);

        if (!isAdmin)
        {
            var managed = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.DeletedAtUtc == null
                    && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                    && (preferredOrgId == null || project.OrgId == preferredOrgId)
                    && db.OrgMembers.IgnoreQueryFilters().Any(orgMember =>
                    orgMember.OrgId == project.OrgId
                    && orgMember.UserId == userId
                    && (orgMember.Role == MemberRole.Owner || orgMember.Role == MemberRole.Admin)))
                .OrderBy(project => project.CreatedAt)
                .Select(project => new { project.Id, project.OrgId })
                .FirstOrDefaultAsync(ct);
            if (managed is not null)
                return (managed.Id, managed.OrgId);

            // An invited organization Owner/Admin may enter the organization scope before
            // the first project exists. Ordinary organization Members still need project
            // membership to obtain a tenant scope.
            var organizationId = await db.OrgMembers.IgnoreQueryFilters()
                .Include(member => member.Org)
                .Where(member => member.UserId == userId
                    && member.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                    && (preferredOrgId == null || member.OrgId == preferredOrgId)
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
                .OrderBy(member => member.JoinedAt)
                .Select(member => (Guid?)member.OrgId)
                .FirstOrDefaultAsync(ct);
            return (null, organizationId);
        }

        var projects = db.Projects.IgnoreQueryFilters()
            .Where(project => project.DeletedAtUtc == null
                && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active)
            .AsQueryable();
        if (preferredOrgId is { } selectedOrgId)
            projects = projects.Where(project => project.OrgId == selectedOrgId);

        var project = await projects
            .OrderBy(project => project.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return (project?.Id, project?.OrgId);
    }

    private static Task<Guid?> GetManagedProjectOrgIdAsync(
        IBeaconDb db,
        Guid userId,
        Guid projectId,
        CancellationToken ct) =>
        db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId
                && project.DeletedAtUtc == null
                && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active
                && db.OrgMembers.IgnoreQueryFilters().Any(member =>
                    member.OrgId == project.OrgId
                    && member.UserId == userId
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin)))
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
}
