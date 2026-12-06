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
        // Only a verified Human identity receives the SELECT-only OrgMember self-read
        // scope. API tokens and device credentials never inherit the issuer/owner user id.
        var requestActor = ActorContextFactory.FromPrincipal(ctx.User);
        var membershipUserId = requestActor is { IsHuman: true, UserId: { } humanUserId }
            ? humanUserId
            : (Guid?)null;
        using var membershipUserScope = membershipUserId is { } scopedUserId
            ? TenantScope.EnterMembershipUserScope(scopedUserId)
            : null;

        Guid? projectId;
        Guid? orgId;
        var tenantContext = ctx.RequestServices?.GetService<ITenantContext>();

        using (TenantScope.EnterUnscoped())
        {
            await TenantRlsSession.ApplyAsync(db, null, null, unscoped: true);
            (projectId, orgId) = await ResolveTenantScopeAsync(ctx, db);
            tenantContext?.Assign(projectId, orgId, unscoped: false);
            tenantContext?.SetMembershipUserId(membershipUserId);

            OrganizationLifecycleStatus? lifecycleStatus = null;
            if (orgId is { } resolvedOrgId && resolvedOrgId != Guid.Empty)
            {
                lifecycleStatus = await db.Orgs.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(org => org.Id == resolvedOrgId)
                    .Select(org => (OrganizationLifecycleStatus?)org.LifecycleStatus)
                    .FirstOrDefaultAsync(ctx.RequestAborted);
            }

            tenantContext?.SetLifecycleStatus(
                lifecycleStatus,
                enforced: orgId is { } lifecycleOrgId && lifecycleOrgId != Guid.Empty);
        }

        await TenantRlsSession.ApplyAsync(
            db, projectId, orgId, unscoped: false, membershipUserId);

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

        // A former project member may still need to remove their own legacy runtime
        // binding. Grant the exact project tenant only for this DELETE endpoint, after
        // verifying the authenticated human owns the device behind this exact runtime.
        // This does not grant access to runtime listing, diagnostics, or project content.
        if (ctx.User.Identity?.IsAuthenticated == true
            && ctx.Request.Method == HttpMethods.Delete
            && ctx.GetEndpoint() is RouteEndpoint detachEndpoint
            && string.Equals(
                detachEndpoint.RoutePattern.RawText,
                "/v1/projects/{projectId:guid}/runtimes/{id:guid}",
                StringComparison.Ordinal)
            && ActorContextFactory.FromPrincipal(ctx.User) is { IsHuman: true, UserId: { } detachUserId }
            && FromRoute(ctx, "projectId") is { } detachProjectId
            && detachProjectId != Guid.Empty
            && FromRoute(ctx, "id") is { } detachRuntimeId
            && detachRuntimeId != Guid.Empty)
        {
            var runtimeDeviceId = await db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
                .Where(runtime => runtime.Id == detachRuntimeId && runtime.ProjectId == detachProjectId)
                .Select(runtime => (Guid?)runtime.DeviceId)
                .FirstOrDefaultAsync(ctx.RequestAborted);
            if (runtimeDeviceId is { } deviceId)
            {
                var runtimeOwnerId = await db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
                    .Where(device => device.Id == deviceId)
                    .Select(device => (Guid?)device.UserId)
                    .FirstOrDefaultAsync(ctx.RequestAborted);
                var detachOrgId = await GetProjectOrgIdAsync(db, detachProjectId);
                if (runtimeOwnerId == detachUserId && detachOrgId is { } ownerOrgId)
                    return (detachProjectId, ownerOrgId);
            }
        }

        // API tokens are bound to a single project: the token's project claim
        // is the scope. Ignore any route/header project override and fail
        // closed if it disagrees with the binding.
        if (ctx.User.Identity?.AuthenticationType == ActorContextFactory.ApiTokenAuthType)
        {
            var bound = FromClaim(ctx, "project_id") ?? Guid.Empty;
            var overridden = fromRoute ?? fromHeader;
            if (bound == Guid.Empty || (overridden is { } requestedProject && requestedProject != bound))
                return (Guid.Empty, Guid.Empty);

            // API tokens are project-bound. An org header must not move their RLS scope
            // away from the organization that owns the token's bound project.
            var boundOrg = await GetProjectOrgIdAsync(db, bound);
            if (boundOrg is null)
                return (Guid.Empty, Guid.Empty);
            var requestedOrg = fromOrgRoute ?? fromOrgHeader;
            if (requestedOrg is { } orgOverride && orgOverride != boundOrg)
                return (Guid.Empty, Guid.Empty);

            return (bound, boundOrg);
        }

        // A former project member may clean up only the exact runtime binding owned
        // by their device. This narrowly scoped DELETE exception allows the handler
        // to see that one ProjectRuntime row under PostgreSQL RLS; it grants no read,
        // diagnostics, command, or project-content scope.
        if (await TryResolveOwnedRuntimeDetachScopeAsync(ctx, db) is { } detachScope)
            return detachScope;

        if (ctx.User.Identity?.IsAuthenticated == true && TryGetUserId(ctx, out var userId))
        {
            var members = await LoadMembershipsAsync(db, userId);
            var orgMembers = await LoadOrganizationMembershipsAsync(db, userId);
            (projectId, orgId) = await ResolveAuthenticatedAsync(
                db, members, orgMembers, userId, fromRoute, fromHeader, fromOrgRoute, fromOrgHeader, isAdmin, projectId, orgId);
        }

        // If a specific project was requested (route/header) but no explicit
        // org was given, derive the org from the project.  This prevents the
        // stale `org_id` claim in the JWT from pinning the scope to the
        // org the user was "on" at login time, which would mismatch the
        // explicitly requested project and cause "Project not found."
        if (fromOrgRoute is null && fromOrgHeader is null
            && (fromRoute is { } || fromHeader is { })
            && projectId is { } requested && requested != Guid.Empty)
        {
            orgId = await GetProjectOrgIdAsync(db, requested) ?? orgId;
        }

        // Single fail-closed exit: an authenticated non-admin never resolves to a null scope.
        if (ctx.User.Identity?.IsAuthenticated == true && !isAdmin
            && projectId is null && orgId is null)
        {
            projectId = Guid.Empty;
            orgId = Guid.Empty;
        }

        if (projectId is { } resolvedProject && resolvedProject != Guid.Empty && orgId is null)
        {
            orgId = await GetProjectOrgIdAsync(db, resolvedProject);
        }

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

        // An explicitly selected organization must belong to this caller. Organization-only
        // scope is valid, but never let a client-supplied org id broaden tenant access.
        if (orgExplicit && !isAdmin)
        {
            if (orgId is null || orgId == Guid.Empty
                || !orgMembers.Any(member => member.OrgId == orgId)
                || (!members.Any(member => member.Project.OrgId == orgId)
                    && !orgMembers.Any(member => member.OrgId == orgId
                        && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))))
                return (Guid.Empty, Guid.Empty);
        }

        // A project selector and an explicit organization selector must describe
        // the same tenant. Never let an owned organization header downgrade a
        // foreign project request into organization-wide scope.
        if (orgExplicit && requested is { } explicitProject)
        {
            var explicitProjectOrgId = await GetProjectOrgIdAsync(db, explicitProject);
            if (explicitProjectOrgId is null || explicitProjectOrgId != orgId)
                return (Guid.Empty, Guid.Empty);
        }

        // A specific project was requested (route/header). Direct project members
        // and inherited organization Owner/Admin roles may enter its tenant scope;
        // an organization Member without project membership remains fail-closed.
        if (requested is { } rid && !isAdmin && !IsMemberOf(members, rid)
            && !await IsOrgOwnerOrAdminOfProjectAsync(db, userId, rid))
        {
            return (Guid.Empty, orgExplicit ? orgId : Guid.Empty);
        }

        // No explicit project (route/header): resolve from the claimed project,
        // an existing membership, or the admin fallback.
        if (fromRoute is null && fromHeader is null)
        {
            var claimed = projectId;
            var claimedMember = FindMembership(members, claimed);
            if (claimedMember is not null
                && (!orgExplicit || claimedMember.Project.OrgId == orgId))
            {
                return (claimedMember.ProjectId, claimedMember.Project.OrgId);
            }

            if (claimed is { } claimedProject
                && (!orgExplicit || await GetProjectOrgIdAsync(db, claimedProject) == orgId)
                && await IsOrgOwnerOrAdminOfProjectAsync(db, userId, claimedProject))
            {
                var claimedOrg = await GetProjectOrgIdAsync(db, claimedProject);
                return (claimedProject, claimedOrg);
            }

            if (await ResolveAdminFallbackOrgAsync(db, isAdmin, claimed) is { } adminOrg
                && (!orgExplicit || adminOrg == orgId))
            {
                return (claimed, adminOrg);
            }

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
            }

            // Only organization Owner/Admin may enter organization-only scope before
            // the first project exists. Ordinary Org Members require direct ProjectMember
            // access so HTTP scope matches CurrentProjectLookup and circuit revalidation.
            if (orgId is { } selectedOrg
                && orgMembers.Any(member => member.OrgId == selectedOrg
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin)))
                return (null, selectedOrg);
            if (!orgExplicit && projectId is null)
            {
                var managedOrganization = orgMembers.FirstOrDefault(member =>
                    member.Role == MemberRole.Owner || member.Role == MemberRole.Admin);
                if (managedOrganization is not null)
                    return (null, managedOrganization.OrgId);
            }

            if (!isAdmin)
                return (Guid.Empty, orgId ?? Guid.Empty);

            var projects = db.Projects.IgnoreQueryFilters().AsQueryable();
            if (orgExplicit)
                projects = projects.Where(project => project.OrgId == orgId);
            var oldest = await projects
                .OrderBy(project => project.CreatedAt)
                .FirstOrDefaultAsync();
            return (oldest?.Id, oldest?.OrgId ?? orgId);
        }

        return (projectId, orgId);
    }

    private static async Task<(Guid? ProjectId, Guid? OrgId)?> TryResolveOwnedRuntimeDetachScopeAsync(
        HttpContext ctx,
        BeaconDbContext db)
    {
        if (!HttpMethods.IsDelete(ctx.Request.Method)
            || ctx.GetEndpoint() is not RouteEndpoint endpoint
            || !string.Equals(
                endpoint.RoutePattern.RawText,
                "/v1/projects/{projectId:guid}/runtimes/{id:guid}",
                StringComparison.Ordinal))
            return null;

        var actor = ActorContextFactory.FromPrincipal(ctx.User);
        if (!actor.IsHuman || actor.UserId is not { } userId || userId == Guid.Empty)
            return null;

        var projectId = FromRoute(ctx, "projectId");
        var runtimeId = FromRoute(ctx, "id");
        if (projectId is not { } pid || pid == Guid.Empty
            || runtimeId is not { } rid || rid == Guid.Empty)
            return null;

        var ownerMatch = await (
            from runtime in db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
            join device in db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
                on runtime.DeviceId equals device.Id
            join project in db.Projects.IgnoreQueryFilters().AsNoTracking()
                on runtime.ProjectId equals project.Id
            where runtime.Id == rid
                && runtime.ProjectId == pid
                && device.UserId == userId
                && device.RevokedAt == null
            select (Guid?)project.OrgId)
            .SingleOrDefaultAsync(ctx.RequestAborted);

        return ownerMatch is { } orgId && orgId != Guid.Empty
            ? (pid, orgId)
            : null;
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
