namespace ProjectBeacon.Infrastructure.Data;

using Domain.Common;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using System.Reflection;
/// <summary>
/// Async-local tenant for queries and RLS. EnterUnscoped is the only bypass. A null filter id matches nothing.
/// </summary>
public static class TenantScope
{
    private static readonly AsyncLocal<Guid?> _currentOrgId = new();
    private static readonly AsyncLocal<Guid?> _currentProjectId = new();
    private static readonly AsyncLocal<bool> _unscoped = new();
    private static readonly AsyncLocal<Guid?> _membershipUserId = new();

    public static Guid? CurrentOrgId
    {
        get => _currentOrgId.Value;
        internal set => _currentOrgId.Value = value;
    }

    public static Guid? CurrentProjectId
    {
        get => _currentProjectId.Value;
        internal set => _currentProjectId.Value = value;
    }

    /// <summary>
    /// Exact authenticated Human identity used only for the SELECT-only OrgMember self-read RLS policy.
    /// It does not grant writes or expose other members' rows.
    /// </summary>
    public static Guid? MembershipUserId => _membershipUserId.Value;

    public static bool IsUnscoped => _unscoped.Value;

    public static IDisposable EnterMembershipUserScope(Guid userId)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("A non-empty user id is required.", nameof(userId));
        var previous = _membershipUserId.Value;
        _membershipUserId.Value = userId;
        return new ScopeReset(() => _membershipUserId.Value = previous);
    }

    // Null FilterProjectId is fail-closed. This flag is the only bypass (bootstrap, tests, migrations).
    public static IDisposable EnterUnscoped()
    {
        var previous = _unscoped.Value;
        _unscoped.Value = true;
        return new ScopeReset(() => _unscoped.Value = previous);
    }

    public static IDisposable EnterOrgScope(Guid orgId)
    {
        var previousId = _currentOrgId.Value;
        var previousUnscoped = _unscoped.Value;
        _currentOrgId.Value = orgId;
        _unscoped.Value = false;
        return new ScopeReset(() =>
        {
            _currentOrgId.Value = previousId;
            _unscoped.Value = previousUnscoped;
        });
    }

    public static IDisposable EnterProjectScope(Guid projectId)
    {
        var previousId = _currentProjectId.Value;
        var previousUnscoped = _unscoped.Value;
        _currentProjectId.Value = projectId;
        _unscoped.Value = false;
        return new ScopeReset(() =>
        {
            _currentProjectId.Value = previousId;
            _unscoped.Value = previousUnscoped;
        });
    }

    public static IDisposable EnterScope(Guid tenantId) => EnterProjectScope(tenantId);

    private sealed class ScopeReset : IDisposable
    {
        private readonly Action _restore;
        public ScopeReset(Action restore) => _restore = restore;
        public void Dispose() => _restore();
    }
}

internal static class TenantScopedQueryFilterConvention
{
    public static void Apply(ModelBuilder modelBuilder, BeaconDbContext context)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var clr = entityType.ClrType;
            if (clr is null)
                continue;

            if (typeof(IProjectScoped).IsAssignableFrom(clr))
            {
                var method = typeof(TenantScopedQueryFilterConvention)
                    .GetMethod(nameof(SetProjectFilter), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(clr);
                method.Invoke(null, [modelBuilder, context]);
            }
            else if (typeof(IOrgScoped).IsAssignableFrom(clr))
            {
                var method = typeof(TenantScopedQueryFilterConvention)
                    .GetMethod(nameof(SetOrgFilter), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(clr);
                method.Invoke(null, [modelBuilder, context]);
            }
        }
    }

    private static void SetProjectFilter<T>(ModelBuilder modelBuilder, BeaconDbContext context)
        where T : class, IProjectScoped
    {
        modelBuilder.Entity<T>().HasQueryFilter(e =>
            context.FilterUnscoped
            || (context.FilterProjectId != null
                && e.ProjectId == context.FilterProjectId
                && context.FilterOrganizationLifecycleAllowsAccess));
    }

    private static void SetOrgFilter<T>(ModelBuilder modelBuilder, BeaconDbContext context)
        where T : class, IOrgScoped
    {
        modelBuilder.Entity<T>().HasQueryFilter(e =>
            context.FilterUnscoped
            || (context.FilterOrgId != null
                && e.OrgId == context.FilterOrgId
                && context.FilterOrganizationLifecycleAllowsAccess));
    }
}
