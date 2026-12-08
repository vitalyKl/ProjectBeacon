namespace ProjectBeacon.Worker.Services;

using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
/// <summary>
/// Every 30 minutes, unscoped, deactivates expired sessions and removes or expires API tokens, password-reset tokens, and pending invites.
/// </summary>
public sealed class ExpiredRecordsCleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ExpiredRecordsCleanupService> _logger;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    public ExpiredRecordsCleanupService(IServiceScopeFactory scopeFactory, ILogger<ExpiredRecordsCleanupService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunCleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cleanup tick failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<int> RunCleanupAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<BeaconDbContext>>();
        var total = 0;

        await using var db = dbFactory.CreateDbContext();
        using (TenantScope.EnterUnscoped())
        {
            await TenantRlsSession.ApplyAsync(db, null, null, unscoped: true);
            var now = DateTime.UtcNow;

            var expiredSessions = await db.Sessions
                .Where(s => s.IsActive && s.ExpiresAt != null && s.ExpiresAt < now)
                .ToListAsync(ct);
            foreach (var s in expiredSessions)
                s.Deactivate();
            total += expiredSessions.Count;
            if (expiredSessions.Count > 0)
                _logger.LogInformation("Deactivated {Count} expired user sessions", expiredSessions.Count);

            var expiredTokens = await db.ApiTokens
                .Where(t => t.ExpiresAt != null && t.ExpiresAt < now)
                .ToListAsync(ct);
            if (expiredTokens.Count > 0)
            {
                db.ApiTokens.RemoveRange(expiredTokens);
                total += expiredTokens.Count;
                _logger.LogInformation("Deleted {Count} expired API tokens", expiredTokens.Count);
            }

            var expiredResets = await db.PasswordResetTokens
                .Where(t => t.ExpiresAt < now)
                .ToListAsync(ct);
            if (expiredResets.Count > 0)
            {
                db.PasswordResetTokens.RemoveRange(expiredResets);
                total += expiredResets.Count;
                _logger.LogInformation("Deleted {Count} expired password-reset tokens", expiredResets.Count);
            }

            var expiredOrgInvites = await db.OrgInvites
                .Where(i => i.Status == InviteStatus.Pending && i.ExpiredAt < now)
                .ToListAsync(ct);
            foreach (var i in expiredOrgInvites)
                i.Expire();
            total += expiredOrgInvites.Count;
            if (expiredOrgInvites.Count > 0)
                _logger.LogInformation("Expired {Count} org invites", expiredOrgInvites.Count);

            var expiredProjectInvites = await db.ProjectInvites
                .Where(i => i.Status == InviteStatus.Pending && i.ExpiredAt < now)
                .ToListAsync(ct);
            foreach (var i in expiredProjectInvites)
                i.Expire();
            total += expiredProjectInvites.Count;
            if (expiredProjectInvites.Count > 0)
                _logger.LogInformation("Expired {Count} project invites", expiredProjectInvites.Count);

            await db.SaveChangesAsync(ct);
            var purgedProjects = await PurgeExpiredProjectsAsync(db, now, ct);
            total += purgedProjects;
            if (purgedProjects > 0)
                _logger.LogInformation("Permanently purged {Count} projects after the recovery window", purgedProjects);
        }

        return total;
    }

    private const int ProjectPurgeBatchSize = 25;

    private static async Task<int> PurgeExpiredProjectsAsync(
        BeaconDbContext db, DateTime now, CancellationToken ct)
    {
        var dueProjectIds = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.DeletedAt != null && project.PurgeAfter <= now)
            .OrderBy(project => project.PurgeAfter)
            .Select(project => project.Id)
            .Take(ProjectPurgeBatchSize)
            .ToListAsync(ct);

        var purged = 0;
        foreach (var projectId in dueProjectIds)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var didPurge = await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                // This no-op revision update serializes purge against project/runtime mutation.
                var locked = await db.Projects.IgnoreQueryFilters()
                    .Where(project => project.Id == projectId
                        && project.DeletedAt != null
                        && project.PurgeAfter <= now)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(project => project.Revision, project => project.Revision), ct);
                if (locked != 1)
                    return false;

                var hasActiveWorkstationCommand = await db.WorkstationCommands.IgnoreQueryFilters()
                    .AnyAsync(command => command.ProjectId == projectId
                        && (command.Status == WorkstationCommandStatus.Pending
                            || command.Status == WorkstationCommandStatus.Running), ct);
                var hasActivePipelineSession = await db.PipelineSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == projectId
                        && (session.Status == SessionStatus.Ready
                            || session.Status == SessionStatus.Active
                            || session.Status == SessionStatus.WaitingForUser), ct);
                var hasStreamingChat = await db.ChatSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == projectId
                        && session.Status == ChatSessionStatus.Streaming, ct);
                if (hasActiveWorkstationCommand || hasActivePipelineSession || hasStreamingChat)
                    return false;

                var projectCommandIds = await db.WorkstationCommands.IgnoreQueryFilters()
                    .Where(command => command.ProjectId == projectId)
                    .Select(command => command.Id)
                    .ToArrayAsync(ct);
                if (projectCommandIds.Length > 0)
                {
                    await db.ApiTokens.IgnoreQueryFilters()
                        .Where(token => token.CommandId.HasValue
                            && projectCommandIds.Contains(token.CommandId.Value))
                        .ExecuteDeleteAsync(ct);
                }
                await db.WorkstationCommands.IgnoreQueryFilters()
                    .Where(command => command.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // Candidate snapshots have a restrictive FK to Projects and Releases.
                // Keep them during the recovery window; delete them only at final purge.
                await db.Set<ReleaseCandidateSnapshot>().IgnoreQueryFilters()
                    .Where(snapshot => snapshot.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // Break same-project task/release and task/task references before cascades.
                await db.Tasks.IgnoreQueryFilters()
                    .Where(task => task.ProjectId == projectId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(task => task.HotfixSourceReleaseId, (Guid?)null)
                        .SetProperty(task => task.ForwardPortOfTaskId, (Guid?)null), ct);

                var taskIds = db.Tasks.IgnoreQueryFilters()
                    .Where(task => task.ProjectId == projectId)
                    .Select(task => task.Id);
                await db.TaskDependencies.IgnoreQueryFilters()
                    .Where(dependency => taskIds.Contains(dependency.TaskId)
                        || taskIds.Contains(dependency.DependentTaskId))
                    .ExecuteDeleteAsync(ct);

                var deletedDecisionIds = db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.ProjectId == projectId)
                    .Select(decision => decision.Id);
                await db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.SupersededById.HasValue
                        && deletedDecisionIds.Contains(decision.SupersededById.Value))
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(decision => decision.SupersededById, (Guid?)null), ct);
                await db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // Context sections in other projects may reference this project's repository id.
                await db.ContextSections.IgnoreQueryFilters()
                    .Where(section => section.RepoId == projectId && section.ProjectId != projectId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(section => section.RepoId, (Guid?)null), ct);
                await db.ContextSections.IgnoreQueryFilters()
                    .Where(section => section.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);
                await db.Constraints.IgnoreQueryFilters()
                    .Where(constraint => constraint.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                var project = await db.Projects.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(item => item.Id == projectId, ct);
                if (project is null)
                    return false;

                // Hard deletion is server-side only. Cascade removes hosted Beacon rows;
                // it never asks a workstation to remove local folders, repositories or worktrees.
                db.Projects.Remove(project);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return true;
            });

            if (didPurge)
                purged++;
        }

        return purged;
    }
}
