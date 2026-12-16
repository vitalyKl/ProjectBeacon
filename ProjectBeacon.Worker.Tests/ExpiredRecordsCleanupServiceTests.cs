namespace ProjectBeacon.Worker.Tests;

using Domain.Common;
using Domain.Entities.Attention;
using Domain.Entities.Chat;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ProjectBeacon.Worker.Services;

public class ExpiredRecordsCleanupServiceTests : IDisposable
{
    private const string PurgeBaseHash =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ExpiredRecordsCleanupServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(_connection).Options;
        _db = new BeaconDbContext(options);
        _unscoped = TenantScope.EnterUnscoped();
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        _unscoped.Dispose();
    }

    private static ExpiredRecordsCleanupService CreateService(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(connection).Options;
        var factory = new BeaconDbFactory(options, null);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<BeaconDbContext>>(factory);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        return new ExpiredRecordsCleanupService(scopeFactory, NullLogger<ExpiredRecordsCleanupService>.Instance);
    }

    [Fact]
    public async Task NoExpiredRecords_ReturnsZero()
    {
        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, result);
    }

    [Fact]
    public async Task ExpiredUserSession_Deactivated()
    {
        var user = User.Create("user1", "user1@test.com", "hash");
        _db.Users.Add(user);
        var session = UserSession.Create(user.Id, "127.0.0.1", null, TimeSpan.FromHours(-1));
        _db.Sessions.Add(session);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.Sessions.AsNoTracking().FirstAsync(s => s.Id == session.Id, TestContext.Current.CancellationToken);
        Assert.False(reloaded.IsActive);
    }

    [Fact]
    public async Task ActiveUserSession_Untouched()
    {
        var user = User.Create("user2", "user2@test.com", "hash");
        _db.Users.Add(user);
        var session = UserSession.Create(user.Id, "127.0.0.1");
        _db.Sessions.Add(session);
        _db.SaveChanges();

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.Sessions.AsNoTracking().FirstAsync(s => s.Id == session.Id, TestContext.Current.CancellationToken);
        Assert.True(reloaded.IsActive);
    }

    [Fact]
    public async Task ExpiredApiToken_Deleted()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var project = Project.Create("Test Project", null, org.Id);
        _db.Projects.Add(project);
        var token = ApiToken.Create("test", "hash123", "abc", project.Id, ApiTokenCapability.TaskRead, DateTime.UtcNow.AddHours(-1), null);
        _db.ApiTokens.Add(token);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var remaining = await _db.ApiTokens.AsNoTracking().AnyAsync(t => t.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.False(remaining);
    }

    [Fact]
    public async Task ExpiredPasswordResetToken_Deleted()
    {
        var user = User.Create("user3", "user3@test.com", "hash");
        _db.Users.Add(user);
        var token = PasswordResetToken.Create(user.Id, "hash123", TimeSpan.FromHours(-1));
        _db.PasswordResetTokens.Add(token);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var remaining = await _db.PasswordResetTokens.AsNoTracking().AnyAsync(t => t.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.False(remaining);
    }

    [Fact]
    public async Task ExpiredOrgInvite_StatusSetToExpired()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var user = User.Create("user4", "user4@test.com", "hash");
        _db.Users.Add(user);
        var invite = OrgInvite.Create(org.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.OrgInvites.Add(invite);
        _db.SaveChanges();

        await _db.OrgInvites
            .Where(i => i.Id == invite.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiredAt, DateTime.UtcNow.AddHours(-1)), TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.OrgInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Expired, reloaded.Status);
    }

    [Fact]
    public async Task PendingOrgInvite_NotYetExpired_Untouched()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var user = User.Create("user5", "user5@test.com", "hash");
        _db.Users.Add(user);
        var invite = OrgInvite.Create(org.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.OrgInvites.Add(invite);
        _db.SaveChanges();

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.OrgInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Pending, reloaded.Status);
    }

    [Fact]
    public async Task ExpiredProjectInvite_StatusSetToExpired()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var project = Project.Create("Test Project", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("user6", "user6@test.com", "hash");
        _db.Users.Add(user);
        var invite = ProjectInvite.Create(project.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.ProjectInvites.Add(invite);
        _db.SaveChanges();

        await _db.ProjectInvites
            .Where(i => i.Id == invite.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiredAt, DateTime.UtcNow.AddHours(-1)), TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.ProjectInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Expired, reloaded.Status);
    }

    [Fact]
    public async Task ExpiredProject_IsPurgedWithRestrictedReleaseTaskAndDeviceRelations()
    {
        var user = User.Create("purge-history-owner", "purge-history@example.test", "hash");
        var org = Org.Create("Purge history org");
        var project = Project.Create("Expired project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 1));

        var device = DaemonDevice.Create(
            "purge-history-workstation",
            user.Id,
            "purge-history-fingerprint",
            "purge-history-device-token",
            "purge-history-prefix");
        var runtime = ProjectRuntime.Create(project.Id, device.Id, Path.Combine(Path.GetTempPath(), "beacon-purge-retained-local-root"));
        var completedCommand = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.InitProject, "{}", project.Id, user.Id);
        completedCommand.Succeed("{}");

        var release = Release.Create("1.0", null, project.Id, "1.0.0", "main", 1);
        var candidate = ReleaseCandidateSnapshot.Create(
            project.Id,
            release.Id,
            Guid.NewGuid(),
            device.Id,
            "1.0.0",
            "v1.0.0",
            "main",
            new string('a', 40),
            new string('b', 40),
            new string('c', 40),
            new string('d', 40),
            versionPolicyRevision: 1,
            releaseRevision: 1,
            manifestSha256: new string('e', 64),
            snapshotJson: "{}",
            preparedAtUtc: DateTime.UtcNow);
        var milestone = Milestone.Create("Archived milestone", null, project.Id, 1);
        milestone.AssignRelease(release.Id);

        var hotfixTask = TaskItem.Create("Retained hotfix lineage", project.Id);
        hotfixTask.SetHotfixOrigin(release.Id, new string('f', 40), "main", Guid.NewGuid());
        var forwardPortTask = TaskItem.Create("Retained forward-port lineage", project.Id);
        forwardPortTask.SetForwardPortOfTask(hotfixTask.Id);

        var remoteProof = RemoteLandingProof.Create(
            project.Id,
            hotfixTask.Id,
            device.Id,
            Guid.NewGuid(),
            "owner/repository",
            42,
            "https://github.com/owner/repository/pull/42",
            $"beacon/task/{hotfixTask.Id:N}",
            "main",
            new string('1', 40),
            new string('2', 40),
            new string('3', 40),
            DateTime.UtcNow.AddMinutes(-2),
            DateTime.UtcNow);

        var apiToken = ApiToken.Create(
            "Command-linked harness token",
            "purge-token-hash",
            "bcn_purge",
            project.Id,
            ApiTokenCapability.TaskRead,
            null,
            user.Id,
            ApiTokenClientKind.Harness,
            device.Id,
            completedCommand.Id);

        _db.AddRange(
            user, org, project, device, runtime, completedCommand,
            release, candidate, milestone,
            hotfixTask, forwardPortTask, remoteProof, apiToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var purged = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(purged >= 1);
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.Releases.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == release.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.ReleaseCandidateSnapshots.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == candidate.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.Milestones.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == milestone.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.Tasks.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == hotfixTask.Id || item.Id == forwardPortTask.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.RemoteLandingProofs.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == remoteProof.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.ApiTokens.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == apiToken.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.WorkstationCommands.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == completedCommand.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectRuntimes.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == runtime.Id, TestContext.Current.CancellationToken));

        // Project purge removes only Beacon's (ProjectId, DeviceId, LocalRoot) binding.
        // The user-owned workstation and its credential remain intact.
        Assert.True(await _db.DaemonDevices.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == device.Id, TestContext.Current.CancellationToken));
    }


    [Fact]
    public async Task ExpiredProject_WithExternalRepoPathContextReferences_IsNotPurgedUntilReferencesAreRemoved()
    {
        var org = Org.Create("Repo context purge org");
        var repositoryProject = Project.Create("Expired repository project", null, org.Id);
        repositoryProject.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 1));
        var contextProject = Project.Create("Active context project", null, org.Id);
        var repoSection = ContextSection.Create(
            "architecture",
            "Repository architecture",
            "Repository-scoped guidance must retain its repository identity.",
            contextProject.Id,
            ContextScopeType.Repo,
            repoId: repositoryProject.Id);
        var pathSection = ContextSection.Create(
            "conventions",
            "Source conventions",
            "Path-scoped guidance must retain its repository and path.",
            contextProject.Id,
            ContextScopeType.Path,
            repoId: repositoryProject.Id,
            path: "src/api");
        _db.AddRange(org, repositoryProject, contextProject, repoSection, pathSection);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var deferred = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, deferred);
        _db.ChangeTracker.Clear();
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == repositoryProject.Id, TestContext.Current.CancellationToken));

        var retainedRepo = await _db.ContextSections.IgnoreQueryFilters()
            .SingleAsync(section => section.Id == repoSection.Id, TestContext.Current.CancellationToken);
        var retainedPath = await _db.ContextSections.IgnoreQueryFilters()
            .SingleAsync(section => section.Id == pathSection.Id, TestContext.Current.CancellationToken);
        Assert.Equal(repositoryProject.Id, retainedRepo.RepoId);
        Assert.Equal(ContextScopeType.Repo, retainedRepo.ScopeType);
        Assert.Equal(repositoryProject.Id, retainedPath.RepoId);
        Assert.Equal(ContextScopeType.Path, retainedPath.ScopeType);
        Assert.Equal("src/api", retainedPath.Path);

        // A human must explicitly release or reassign the external Context references.
        await _db.ContextSections.IgnoreQueryFilters()
            .Where(section => section.ProjectId == contextProject.Id)
            .ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        var purged = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(purged >= 1);
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == repositoryProject.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExpiredProject_WithLivePipelineSession_IsNotPurged()
    {
        var org = Org.Create("Pipeline retention org");
        var project = Project.Create("Pipeline project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 2));
        var task = TaskItem.Create("Still active", project.Id);
        var session = PipelineSession.Create(task.Id, project.Id, PipelineRole.Actor, "active pipeline");
        session.Launch();
        _db.AddRange(org, project, task, session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.PipelineSessions.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == session.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExpiredProject_WithStreamingChatSession_IsNotPurged()
    {
        var user = User.Create("chat-retention-owner", "chat-retention@example.test", "hash");
        var org = Org.Create("Chat retention org");
        var project = Project.Create("Chat project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 2));
        var device = DaemonDevice.Create(
            "chat-retention-workstation",
            user.Id,
            "chat-retention-fingerprint",
            "chat-retention-token-hash",
            "chat-retention-token-prefix");
        var chat = ChatSession.Create(project.Id, device.Id, "Streaming retained chat", Path.GetTempPath());
        chat.SetStreaming();
        _db.AddRange(user, org, project, device, chat);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.ChatSessions.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == chat.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProjectInsideRecoveryWindow_IsNotPurged()
    {
        var org = Org.Create("Retained project org");
        var project = Project.Create("Still recoverable", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays + 1));
        _db.AddRange(org, project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(retained.DeletedAtUtc);
        Assert.True(retained.PurgeAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task ExpiredProject_WithRequeuedActiveCommand_IsNotPurgedUntilCommandDrains()
    {
        var user = User.Create("purge-owner", "purge-owner@example.test", "hash");
        var org = Org.Create("Command retention org");
        var project = Project.Create("Command project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 2));
        var device = DaemonDevice.Create(
            "purge-workstation",
            user.Id,
            "purge-fingerprint",
            "purge-token-hash",
            "purge-token-prefix");
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.InitProject,
            "{}",
            project.Id,
            user.Id);
        command.Claim(TimeSpan.FromMinutes(5), "purge-recovery-test");
        command.Requeue();
        _db.AddRange(user, org, project, device, command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.Equal(WorkstationCommandStatus.Pending, (await _db.WorkstationCommands.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == command.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AttentionPointers_PurgedThirtyDaysAfterTheyLeaveTheActiveFeed()
    {
        var user = User.Create("purge-attention", "purge-attention@example.test", "hash");
        var org = Org.Create("Attention retention org");
        var project = Project.Create("Attention project", null, org.Id);
        _db.AddRange(user, org, project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var now = DateTime.UtcNow;
        var staleHidden = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.Proposal, Guid.NewGuid(),
            AttentionEventKind.ProposalAwaitingReview, 1, user.Id, now.AddDays(-40));
        staleHidden.Hide(now.AddDays(-31));
        var freshHidden = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.Proposal, Guid.NewGuid(),
            AttentionEventKind.ProposalAwaitingReview, 1, user.Id, now.AddDays(-10));
        freshHidden.Hide(now.AddDays(-29));
        var staleDismissed = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.ContextSection, Guid.NewGuid(),
            AttentionEventKind.ContextDraftNeedsReview, 1, user.Id, now.AddDays(-40));
        staleDismissed.Dismiss(now.AddDays(-31));
        var freshDismissed = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.ContextSection, Guid.NewGuid(),
            AttentionEventKind.ContextDraftNeedsReview, 1, user.Id, now.AddDays(-10));
        freshDismissed.Dismiss(now.AddDays(-29));
        var pendingProposal = Proposal.Create(
            project.Id, null, null, null, ContentTargetKind.ProjectDescription, project.Id,
            ProposalOperation.Update, 1, PurgeBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, user.Id, null, null, null,
            "purge-attention-pending", now);
        var acceptedProposal = Proposal.Create(
            project.Id, null, null, null, ContentTargetKind.ProjectDescription, project.Id,
            ProposalOperation.Update, 1, PurgeBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, user.Id, null, null, null,
            "purge-attention-accepted", now.AddDays(-40));
        acceptedProposal.Accept(user.Id, 2, "{}", now.AddDays(-35));
        var active = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.Proposal, pendingProposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, user.Id, now.AddDays(-40));
        var resolved = CustomerAttentionItem.Create(
            org.Id, project.Id, AttentionSourceKind.Proposal, acceptedProposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, user.Id, now.AddDays(-40));
        _db.AddRange(pendingProposal, acceptedProposal);
        _db.CustomerAttentionItems.AddRange(
            staleHidden, freshHidden, staleDismissed, freshDismissed, active, resolved);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var removed = await service.RunCleanupAsync(TestContext.Current.CancellationToken);
        Assert.True(removed >= 2);

        _db.ChangeTracker.Clear();
        var remaining = await _db.CustomerAttentionItems.AsNoTracking()
            .Select(item => item.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Contains(freshHidden.Id, remaining);
        Assert.Contains(freshDismissed.Id, remaining);
        Assert.Contains(active.Id, remaining);
        Assert.DoesNotContain(staleHidden.Id, remaining);
        Assert.DoesNotContain(staleDismissed.Id, remaining);

        // A pointer whose source resolved but whose recipient never listed again is
        // inert; 30 days after staging the purge deletes it even though HiddenAt is null.
        Assert.DoesNotContain(resolved.Id, remaining);
    }

}
