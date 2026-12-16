namespace ProjectBeacon.Application.Tests;

using Domain.Common;
using Domain.Entities.Audit;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

public sealed class TenantFilterTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public TenantFilterTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task NoScope_ProjectScopedQuery_ReturnsEmpty()
    {
        var org = Org.Create("Org");
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var project = Project.Create("P", null, org.Id);
        _db.Projects.Add(project);
        var task = TaskItem.Create("secret", project.Id);
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await _db.Tasks.Select(t => t.Id).ToListAsync(TestContext.Current.CancellationToken));
        using (TenantScope.EnterProjectScope(project.Id))
            Assert.Contains(task.Id, await _db.Tasks.Select(t => t.Id).ToListAsync(TestContext.Current.CancellationToken));
        using (TenantScope.EnterUnscoped())
            Assert.Contains(task.Id, await _db.Tasks.Select(t => t.Id).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Model_QueryFilters_AreAppliedExactlyToScopedEntities()
    {
        var scoped = new List<string>();
        foreach (var entityType in _db.Model.GetEntityTypes())
        {
            var clr = entityType.ClrType;
            var isScoped = typeof(IProjectScoped).IsAssignableFrom(clr)
                || typeof(IOrgScoped).IsAssignableFrom(clr);
            var isSpecialTenantFiltered = clr == typeof(AuditEvent)
                || clr == typeof(Org)
                || clr == typeof(Domain.Entities.Billing.BillingPlan)
                || clr == typeof(Domain.Entities.Email.PlatformEmailSettings)
                || clr == typeof(Domain.Entities.Email.EmailDeliveryLog);
            var hasFilter = entityType.FindDeclaredQueryFilter(null) is not null;
            var expectsFilter = isScoped || isSpecialTenantFiltered;
            Assert.True(expectsFilter == hasFilter,
                $"{clr.FullName}: expected query filter={expectsFilter} but hasFilter={hasFilter}");
            if (isScoped || isSpecialTenantFiltered)
                scoped.Add(clr.Name);
        }

        // The project-scoped baseline includes Release and ReleaseCandidateSnapshot; BillingPlan
        // is a platform catalog that is deliberately visible only in an explicit unscoped context.
        Assert.Contains(nameof(Domain.Entities.Content.ContentVersion), scoped);
        Assert.Contains(nameof(Domain.Entities.Roadmap.Release), scoped);
        Assert.Contains(nameof(Domain.Entities.Roadmap.ReleaseCandidateSnapshot), scoped);
        Assert.Contains(nameof(RemoteLandingProof), scoped);
        Assert.Contains(nameof(Domain.Entities.Billing.BillingPlan), scoped);
        Assert.Contains(nameof(Org), scoped);
        Assert.Contains(nameof(Domain.Entities.Attention.CustomerAttentionItem), scoped);
        Assert.Contains(nameof(Domain.Entities.Tasks.TaskReviewerAssignment), scoped);
        Assert.Equal(42, scoped.Count);
    }
}
