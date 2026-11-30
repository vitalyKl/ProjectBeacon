namespace ProjectBeacon.Infrastructure.Http;

using System.Security.Claims;
using Application.Authorization;
using Application.Persistence;
using Domain.Entities.Projects;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
/// <summary>
/// Resolves the caller's project and org, stores them on the tenant context, and applies both the EF filter and the Postgres RLS settings for the rest of the request.
/// </summary>
public sealed class TenantIsolationMiddleware
{
    private readonly RequestDelegate _next;

    public TenantIsolationMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext ctx, BeaconDbContext db)
    {
        Guid? projectId;
        Guid? orgId;
        OrganizationLifecycleStatus? lifecycleStatus = null;

        using (TenantScope.EnterUnscoped())
        {
            await TenantRlsSession.ApplyAsync(db, null, null, unscoped: true);
            (projectId, orgId) = await ResolveTenantScopeAsync(ctx, db);
            if (orgId is { } resolvedOrgId && resolvedOrgId != Guid.Empty)
            {
                lifecycleStatus = await db.Orgs.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(org => org.Id == resolvedOrgId)
                    .Select(org => (OrganizationLifecycleStatus?)org.LifecycleStatus)
                    .FirstOrDefaultAsync(ctx.RequestAborted);
            }
        }

        var tenantContext = ctx.RequestServices?.GetService<ITenantContext>();
        if (tenantContext is not null)
        {
            tenantContext.Assign(projectId, orgId, unscoped: false);
            tenantContext.SetLifecycleStatus(
                lifecycleStatus,
                enforced: orgId is { } tenantOrgId && tenantOrgId != Guid.Empty);
        }

        await TenantRlsSession.ApplyAsync(db, projectId, orgId, unscoped: false);

        IDisposable? projectScope = projectId is { } projectPid ? TenantScope.EnterProjectScope(projectPid) : null;
        IDisposable? orgScope = orgId is { } oid ? TenantScope.EnterOrgScope(oid) : null;
        try
        {
            await _next(ctx);
        }
        finally
        {
            projectScope?.Dispose();
            orgScope?.Dispose();
        }
    }

    private static async Task<(Guid? ProjectId, Guid? OrgId)> ResolveTenantScopeAsync(HttpContext ctx, BeaconDbContext db)
    {
        var fromRoute = FromRoute(ctx, "projectId");
        var fromHeader = FromHeader(ctx, "X-Project-Id");
        var fromOrgRoute = FromRoute(ctx, "orgId");
        var fromOrgHeader = FromHeader(ctx, "X-Org-Id");
        var projectId = fromRoute ?? fromHeader ?? FromClaim(ctx, "project_id");
        var orgId = fromOrgRoute ?? fromOrgHeader ?? FromClaim(ctx, "org_id");
        var isAdmin = IsAdmin(ctx);

        // A token is immutably bound to its project and the owning organization.
        // Neither route nor header values may broaden or redirect that scope.
        if (ctx.User.Identity?.AuthenticationType == ActorContextFactory.ApiTokenAuthType)
        {
            var bound = FromClaim(ctx, "project_id") ?? Guid.Empty;
            var overriddenProject = fromRoute ?? fromHeader;
            if (bound == Guid.Empty || (overriddenProject is { } requestedProject && requestedProject != bound))
                return (Guid.Empty, Guid.Empty);

            var boundOrg = await GetProjectOrgIdAsync(db, bound);
            if (boundOrg is null)
                return (Guid.Empty, Guid.Empty);

            var requestedOrg = fromOrgRoute ?? fromOrgHeader;
            if (requestedOrg is { } orgOverride && orgOverride != boundOrg)
                return (Guid.Empty, Guid.Empty);

            return (bound, boundOrg);
        }

        if (ctx.User.Identity?.IsAuthenticated == true && TryGetUserId(ctx, out var userId))
        {
            var members = await LoadMembershipsAsync(db, userId);
            var orgMembers = await LoadOrganizationMembershipsAsync(db, userId);
            (projectId, orgId) = await ResolveAuthenticatedAsync(
                db, members, orgMembers, userId, fromRoute, fromHeader, fromOrgRoute, fromOrgHeader,
                isAdmin, projectId, orgId);
        }

        // Derive org from a requested project unless the caller explicitly supplied one.
        if (fromOrgRoute is null && fromOrgHeader is null
            && (fromRoute is not null || fromHeader is not null)
            && projectId is { } requested && requested != Guid.Empty)
        {
            orgId = await GetProjectOrgIdAsync(db, requested) ?? orgId;
        }

        // A projectless organization scope is valid only when explicitly resolved for an
        // Owner/Admin. All other authenticated non-admins fail closed.
        if (ctx.User.Identity?.IsAuthenticated == true && !isAdmin
            && projectId is null && orgId is null)
            return (Guid.Empty, Guid.Empty);

        if (projectId is { } resolvedProject && resolvedProject != Guid.Empty && orgId is null)
            orgId = await GetProjectOrgIdAsync(db, resolvedProject);

        return (projectId, orgId);
    }

    private static async Task<(Guid? ProjectId, Guid? OrgId)> ResolveAuthenticatedAsync(
        BeaconDbContext db,
        List<ProjectMember> members,
        List<OrgMember> orgMembers,
        Guid userId,
        Guid? fromRoute,
        Guid? fromHeader,
        Guid? fromOrgRoute,
        Guid? fromOrgHeader,
        bool isAdmin,
        Guid? projectId,
        Guid? orgId)
    {
        var requested = fromRoute ?? fromHeader;
        var orgExplicit = fromOrgRoute is not null || fromOrgHeader is not null
            || (requested is null && orgId is not null);

        if (orgExplicit && !isAdmin)
        {
            var organizationId = orgId;
            var organizationMember = organizationId is { } explicitOrg
                ? orgMembers.FirstOrDefault(member => member.OrgId == explicitOrg)
                : null;
            var canUseOrganizationOnly = requested is null
                && organizationMember is not null
                && (organizationMember.Role == MemberRole.Owner || organizationMember.Role == MemberRole.Admin);
            var canUseOrganizationWithProject = requested is not null && organizationMember is not null;
            if (!canUseOrganizationOnly && !canUseOrganizationWithProject)
                return (Guid.Empty, Guid.Empty);
        }

        if (requested is { } requestedProject && !isAdmin)
        {
            var directMember = IsMemberOf(members, requestedProject);
            var inheritedOwner = await IsOrgOwnerOrAdminOfProjectAsync(db, userId, requestedProject);
            var requestedOrg = await GetProjectOrgIdAsync(db, requestedProject);
            if ((!directMember && !inheritedOwner)
                || (orgExplicit && requestedOrg != orgId))
                return (Guid.Empty, orgExplicit ? orgId : Guid.Empty);
        }

        if (fromRoute is null && fromHeader is null)
        {
            var claimed = projectId;
            var claimedMember = FindMembership(members, claimed);
            if (claimedMember is not null
                && (!orgExplicit || claimedMember.Project.OrgId == orgId))
                return (claimedMember.ProjectId, claimedMember.Project.OrgId);

            if (claimed is { } claimedProject
                && (!orgExplicit || await GetProjectOrgIdAsync(db, claimedProject) == orgId)
                && await IsOrgOwnerOrAdminOfProjectAsync(db, userId, claimedProject))
            {
                return (claimedProject, await GetProjectOrgIdAsync(db, claimedProject));
            }

            if (await ResolveAdminFallbackOrgAsync(db, isAdmin, claimed) is { } adminOrg
                && (!orgExplicit || adminOrg == orgId))
                return (claimed, adminOrg);

            var scopedMember = members.FirstOrDefault(member =>
                !orgExplicit || member.Project.OrgId == orgId);
            if (scopedMember is not null)
                return (scopedMember.ProjectId, scopedMember.Project.OrgId);

            if (!isAdmin)
            {
                var managedProject = await db.Projects.IgnoreQueryFilters()
                    .Where(project => (orgId == null || project.OrgId == orgId)
                        && db.OrgMembers.IgnoreQueryFilters().Any(member =>
                            member.OrgId == project.OrgId
                            && member.UserId == userId
                            && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin)))
                    .OrderBy(project => project.CreatedAt)
                    .Select(project => new { project.Id, project.OrgId })
                    .FirstOrDefaultAsync();
                if (managedProject is not null)
                    return (managedProject.Id, managedProject.OrgId);

                var organizationOnly = orgMembers.FirstOrDefault(member =>
                    (!orgExplicit || member.OrgId == orgId)
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin));
                if (organizationOnly is not null)
                    return (null, organizationOnly.OrgId);

                return (Guid.Empty, orgExplicit ? orgId ?? Guid.Empty : Guid.Empty);
            }

            var projects = db.Projects.IgnoreQueryFilters().AsQueryable();
            if (orgExplicit)
                projects = projects.Where(project => project.OrgId == orgId);
            var oldest = await projects
                .OrderBy(project => project.CreatedAt)
                .FirstOrDefaultAsync();
            return (oldest?.Id, oldest?.OrgId ?? (orgExplicit ? orgId : null));
        }

        return (projectId, orgId);
    }

    internal static bool IsAdmin(HttpContext ctx)
        => ActorContextFactory.FromPrincipal(ctx.User).IsAdmin;

    internal static bool TryGetUserId(HttpContext ctx, out Guid userId)
    {
        userId = ActorContextFactory.FromPrincipal(ctx.User).UserId ?? Guid.Empty;
        return !userId.Equals(Guid.Empty);
    }

    internal static Task<List<ProjectMember>> LoadMembershipsAsync(BeaconDbContext db, Guid userId)
        => db.ProjectMembers.IgnoreQueryFilters()
            .Include(member => member.Project)
                .ThenInclude(project => project.Org)
            .Where(member => member.UserId == userId)
            .OrderBy(member => member.Project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active ? 0 : 1)
            .ThenBy(member => member.JoinedAt)
            .ToListAsync();

    internal static Task<List<OrgMember>> LoadOrganizationMembershipsAsync(BeaconDbContext db, Guid userId)
        => db.OrgMembers.IgnoreQueryFilters()
            .Include(member => member.Org)
            .Where(member => member.UserId == userId)
            .OrderBy(member => member.Org.LifecycleStatus == OrganizationLifecycleStatus.Active ? 0 : 1)
            .ThenBy(member => member.JoinedAt)
            .ToListAsync();

    internal static bool IsMemberOf(IReadOnlyList<ProjectMember> members, Guid projectId)
        => members.Any(m => m.ProjectId == projectId);

    internal static ProjectMember? FindMembership(IReadOnlyList<ProjectMember> members, Guid? projectId)
        => projectId is { } pid ? members.FirstOrDefault(m => m.ProjectId == pid) : null;

    internal static Task<Guid?> ResolveAdminFallbackOrgAsync(BeaconDbContext db, bool isAdmin, Guid? claimed)
    {
        if (!isAdmin || claimed is not { } ac)
            return Task.FromResult<Guid?>(null);
        return db.Projects.IgnoreQueryFilters()
            .Where(p => p.Id == ac)
            .Select(p => (Guid?)p.OrgId)
            .FirstOrDefaultAsync();
    }

    private static async Task<bool> IsOrgOwnerOrAdminOfProjectAsync(
        BeaconDbContext db,
        Guid userId,
        Guid projectId)
    {
        var orgId = await GetProjectOrgIdAsync(db, projectId);
        if (orgId is null)
            return false;

        return await db.OrgMembers.IgnoreQueryFilters()
            .AnyAsync(member => member.OrgId == orgId.Value
                && member.UserId == userId
                && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin));
    }

    internal static Task<Guid?> GetProjectOrgIdAsync(BeaconDbContext db, Guid projectId)
        => db.Projects.IgnoreQueryFilters()
            .Where(p => p.Id == projectId)
            .Select(p => (Guid?)p.OrgId)
            .FirstOrDefaultAsync();

    internal static Guid? FromRoute(HttpContext ctx, string routeKey)
    {
        var route = ctx.GetRouteValue(routeKey) as string;
        return route is not null && Guid.TryParse(route, out var id) ? id : null;
    }

    internal static Guid? FromHeader(HttpContext ctx, string header)
    {
        var value = ctx.Request.Headers[header].ToString();
        return !string.IsNullOrEmpty(value) && Guid.TryParse(value, out var id) ? id : null;
    }

    internal static Guid? FromClaim(HttpContext ctx, string claimType)
    {
        var claim = ctx.User.FindFirst(claimType);
        return claim is not null && Guid.TryParse(claim.Value, out var id) ? id : null;
    }
}
