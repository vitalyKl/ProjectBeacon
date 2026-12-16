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

            // Customer attention retention (notifications contract 2026-12-16, §10.5): a
            // pointer leaves the active feed when its source resolves, expires, is
            // soft-deleted or the recipient loses access; the purge clock starts at that
            // moment (or at dismissal) and the row is deleted 30 days later. Hiding is
            // lazy (the feed hides on the next list), so the purge also deletes inert
            // pointers whose source is no longer actionable 30 days after staging.
            var attentionCutoff = now.AddDays(-30);
            var staleAttention = await db.CustomerAttentionItems
                .Where(item => (item.HiddenAt != null && item.HiddenAt < attentionCutoff)
                    || (item.DismissedAt != null && item.DismissedAt < attentionCutoff)
                    || (item.CreatedAt < attentionCutoff && !(
                        (item.SourceKind == Domain.Enums.AttentionSourceKind.Proposal
                            && db.Proposals.Any(proposal => proposal.Id == item.SourceId
                                && (proposal.Status == Domain.Enums.ProposalStatus.Pending
                                    || proposal.Status == Domain.Enums.ProposalStatus.Conflicted)
                                && proposal.ExpiresAt > now))
                        || (item.SourceKind == Domain.Enums.AttentionSourceKind.ContextSection
                            && db.ContextSections.Any(section => section.Id == item.SourceId
                                && section.ReviewState == Domain.Enums.ContextReviewState.NeedsReview))
                        || (item.SourceKind == Domain.Enums.AttentionSourceKind.Decision
                            && db.Decisions.Any(decision => decision.Id == item.SourceId
                                && decision.Status == Domain.Enums.DecisionStatus.Proposed))
                        || (item.SourceKind == Domain.Enums.AttentionSourceKind.Constraint
                            && db.Constraints.Any(constraint => constraint.Id == item.SourceId
                                && constraint.Status == Domain.Enums.ConstraintStatus.Proposed))
                        || (item.SourceKind == Domain.Enums.AttentionSourceKind.PipelineSession
                            && db.PipelineSessions.Any(session => session.Id == item.SourceId
                                && session.Status == Domain.Enums.SessionStatus.WaitingForUser)))))
                .ToListAsync(ct);
            if (staleAttention.Count > 0)
            {
                db.CustomerAttentionItems.RemoveRange(staleAttention);
                total += staleAttention.Count;
                _logger.LogInformation(
                    "Purged {Count} customer attention pointers past their 30-day retention window",
                    staleAttention.Count);
            }

            await db.SaveChangesAsync(ct);
            var purgedProjects = await PurgeExpiredProjectsAsync(db, now, ct);
            total += purgedProjects;
            if (purgedProjects > 0)
                _logger.LogInformation("Permanently purged {Count} projects after their 30-day recovery window", purgedProjects);
        }

        return total;
    }

    private async Task<int> PurgeExpiredProjectsAsync(
        BeaconDbContext db,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var candidates = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.DeletedAtUtc != null && project.PurgeAtUtc <= nowUtc)
            .OrderBy(project => project.PurgeAtUtc)
            .Select(project => project.Id)
            .Take(50)
            .ToListAsync(ct);

        var purged = 0;
        var strategy = db.Database.CreateExecutionStrategy();
        foreach (var projectId in candidates)
        {
            var didPurge = await strategy.ExecuteAsync(async () =>
            {
                // A retry starts from a clean tracker and rechecks the exact retained row.
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                // A no-op guarded update obtains the Project row lock shared with lifecycle
                // mutations. Multiple Worker replicas therefore cannot purge the same project.
                var locked = await db.Projects.IgnoreQueryFilters()
                    .Where(project => project.Id == projectId
                        && project.DeletedAtUtc != null
                        && project.PurgeAtUtc <= nowUtc)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(project => project.Revision, project => project.Revision), ct);
                if (locked != 1)
                    return false;

                // A command may have been recovered/requeued after the original deletion
                // request. Never cascade-delete project data while the workstation still owns
                // a pending or running command for this project.
                var hasActiveCommands = await db.WorkstationCommands.IgnoreQueryFilters()
                    .AnyAsync(command => command.ProjectId == projectId
                        && (command.Status == WorkstationCommandStatus.Pending
                            || command.Status == WorkstationCommandStatus.Running), ct);
                if (hasActiveCommands)
                    return false;

                var hasLivePipelineSession = await db.PipelineSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == projectId
                        && (session.Status == SessionStatus.Ready
                            || session.Status == SessionStatus.Active
                            || session.Status == SessionStatus.WaitingForUser), ct);
                if (hasLivePipelineSession)
                    return false;

                var hasStreamingChat = await db.ChatSessions.IgnoreQueryFilters()
                    .AnyAsync(session => session.ProjectId == projectId
                        && session.ArchivedAt == null
                        && session.Status == ChatSessionStatus.Streaming, ct);
                if (hasStreamingChat)
                    return false;

                // Repo/Path Context in other projects is content owned by those projects.
                // Never silently clear RepoId: doing so loses the repository binding, and
                // Path sections would retain a path with no repository. Defer this purge
                // until a human explicitly reassigns or deletes every external reference.
                var hasExternalContextReferences = await db.ContextSections.IgnoreQueryFilters()
                    .AnyAsync(section => section.RepoId == projectId && section.ProjectId != projectId, ct);
                if (hasExternalContextReferences)
                {
                    _logger.LogWarning(
                        "Deferred permanent purge of project {ProjectId}: Repo/Path Context sections in other projects still reference it. Reassign or delete those sections before the project can be purged.",
                        projectId);
                    return false;
                }

                var taskIds = db.Tasks.IgnoreQueryFilters()
                    .Where(task => task.ProjectId == projectId)
                    .Select(task => task.Id);
                await db.TaskDependencies.IgnoreQueryFilters()
                    .Where(dependency => taskIds.Contains(dependency.TaskId)
                        || taskIds.Contains(dependency.DependentTaskId))
                    .ExecuteDeleteAsync(ct);

                // Several project relationships deliberately use RESTRICT to protect
                // immutable Release/Task history. Delete those edges in dependency order
                // only after the recovery deadline has elapsed.
                await db.RemoteLandingProofs.IgnoreQueryFilters()
                    .Where(proof => proof.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);
                await db.ReleaseCandidateSnapshots.IgnoreQueryFilters()
                    .Where(snapshot => snapshot.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);
                await db.Milestones.IgnoreQueryFilters()
                    .Where(milestone => milestone.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // SupersededById is a restrictive self-reference. Clear any surviving
                // project decision pointer, including a defensive cross-project reference.
                var projectDecisionIds = db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.ProjectId == projectId)
                    .Select(decision => decision.Id);
                await db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.SupersededById != null
                        && projectDecisionIds.Contains(decision.SupersededById.Value))
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(decision => decision.SupersededById, (Guid?)null), ct);
                await db.Decisions.IgnoreQueryFilters()
                    .Where(decision => decision.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                await db.ContextSections.IgnoreQueryFilters()
                    .Where(section => section.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);
                await db.Constraints.IgnoreQueryFilters()
                    .Where(constraint => constraint.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // API tokens can reference workstation commands with ON DELETE RESTRICT.
                // Delete tokens before their device-owned command rows.
                await db.ApiTokens.IgnoreQueryFilters()
                    .Where(apiToken => apiToken.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // Tasks can reference Releases and other Tasks with ON DELETE RESTRICT.
                // Clear those nullable lineage references, then remove task rows (and their
                // attachment/chat/comment/phase children) before deleting the Release graph.
                await db.Tasks.IgnoreQueryFilters()
                    .Where(task => task.ProjectId == projectId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(task => task.HotfixSourceReleaseId, (Guid?)null)
                        .SetProperty(task => task.ForwardPortOfTaskId, (Guid?)null), ct);
                await db.Tasks.IgnoreQueryFilters()
                    .Where(task => task.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                await db.Releases.IgnoreQueryFilters()
                    .Where(release => release.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                // Workstation commands are device-owned rows rather than Project FK children;
                // remove retained payload/results only after active generations drain and
                // command-linked project API tokens have been deleted.
                await db.WorkstationCommands.IgnoreQueryFilters()
                    .Where(command => command.ProjectId == projectId)
                    .ExecuteDeleteAsync(ct);

                var project = await db.Projects.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(item => item.Id == projectId, ct);
                if (project is null)
                    return false;

                // Cascade removes Beacon-held runtime bindings, releases, snapshots, task data,
                // attachments and project membership. It does not issue workstation filesystem
                // commands and never deletes LocalRoot directories or Git worktrees.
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
