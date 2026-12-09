namespace ProjectBeacon.API.Tests;

using System.Text;
using Application.Authorization;
using Application.Persistence;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Attachments;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

[Collection("postgres-serial")]
public sealed class AttachmentAuthorizationConcurrencyPostgresTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public AttachmentAuthorizationConcurrencyPostgresTests(PostgresFixture postgres) => _postgres = postgres;

    private sealed class TenantAwareFactory(IBeaconDbFactory inner) : IBeaconDbFactory
    {
        public IBeaconDb CreateDbContext()
        {
            var db = inner.CreateDbContext();
            if (db is BeaconDbContext context)
                TenantRlsSession.Apply(
                    context,
                    TenantScope.CurrentProjectId,
                    TenantScope.CurrentOrgId,
                    TenantScope.IsUnscoped);
            return db;
        }

        public IBeaconDb CreateDbContext(ITenantContext tenant)
        {
            var db = inner.CreateDbContext(tenant);
            if (db is BeaconDbContext context)
                TenantRlsSession.Apply(context, tenant.ProjectId, tenant.OrgId, tenant.Unscoped);
            return db;
        }
    }

    [Fact]
    public async Task UploadWaitsForMembershipRevocationAndRechecksTaskUpdateAfterProjectLock()
    {
        _postgres.RequirePostgres();

        var ct = TestContext.Current.CancellationToken;
        Guid orgId;
        Guid projectId;
        Guid taskId;
        Guid memberId;

        await using (var seed = _postgres.CreateAdminContext())
        {
            using (TenantScope.EnterUnscoped())
            {
                var suffix = Guid.NewGuid().ToString("N");
                var org = Org.Create("Attachment authorization race " + suffix);
                var project = Project.Create("Attachment authorization race " + suffix, null, org.Id);
                var owner = User.Create("attachment-owner-" + suffix, $"attachment-owner-{suffix}@beacon.local", "hash");
                var member = User.Create("attachment-member-" + suffix, $"attachment-member-{suffix}@beacon.local", "hash");
                var task = TaskItem.Create("Attachment authorization race", project.Id);

                seed.Orgs.Add(org);
                seed.Projects.Add(project);
                seed.Users.AddRange(owner, member);
                seed.Tasks.Add(task);
                seed.ProjectMembers.AddRange(
                    ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
                    ProjectMember.Create(project.Id, member.Id, MemberRole.Member));
                await seed.SaveChangesAsync(ct);

                orgId = org.Id;
                projectId = project.Id;
                taskId = task.Id;
                memberId = member.Id;
            }
        }

        // Match RemoveProjectMemberHandler: the membership mutation is performed while
        // holding the exact Project row lock, and remains uncommitted while the upload starts.
        await using var revocationDb = _postgres.CreateAdminContext();
        await using var revocationTransaction = await revocationDb.Database.BeginTransactionAsync(ct);
        var lockedProjects = await revocationDb.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(project => project.Revision, project => project.Revision), ct);
        Assert.Equal(1, lockedProjects);

        var removedMembers = await revocationDb.ProjectMembers.IgnoreQueryFilters()
            .Where(member => member.ProjectId == projectId && member.UserId == memberId)
            .ExecuteDeleteAsync(ct);
        Assert.Equal(1, removedMembers);

        var actor = new ActorContext(
            ActorType.Human, memberId, false, null, null, projectId, orgId, ApiTokenCapability.None);
        var bytes = Encoding.UTF8.GetBytes("upload must lose to membership revocation");
        await using var stream = new MemoryStream(bytes);
        var service = new DatabaseAttachmentService(new TenantAwareFactory(_postgres.CreateFactory()));

        using (TenantScope.EnterOrgScope(orgId))
        using (TenantScope.EnterProjectScope(projectId))
        {
            // The preflight authorization still sees the uncommitted membership. After
            // reading the body, the service must wait on the Project row lock before its
            // authoritative in-transaction check.
            var uploadTask = service.UploadTaskAsync(
                projectId, taskId, actor, stream,
                "race.txt", "text/plain", bytes.Length, ct);

            var readDeadline = DateTime.UtcNow.AddSeconds(5);
            while (stream.Position < stream.Length && DateTime.UtcNow < readDeadline)
                await Task.Delay(10, ct);
            Assert.Equal(stream.Length, stream.Position);

            var completedBeforeRevocationCommitted =
                await Task.WhenAny(uploadTask, Task.Delay(TimeSpan.FromSeconds(2), ct)) == uploadTask;

            await revocationTransaction.CommitAsync(ct);
            var uploaded = await uploadTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.False(
                completedBeforeRevocationCommitted,
                "The upload completed while membership revocation held the Project row lock.");
            Assert.Null(uploaded);
        }

        await using var verify = _postgres.CreateAdminContext();
        using (TenantScope.EnterUnscoped())
        {
            Assert.Empty(await verify.TaskAttachments.IgnoreQueryFilters()
                .Where(item => item.ProjectId == projectId && item.TaskId == taskId)
                .ToListAsync(ct));
            Assert.Empty(await verify.TaskAttachmentContents.IgnoreQueryFilters()
                .Where(payload => payload.ProjectId == projectId)
                .ToListAsync(ct));
        }
    }
}
