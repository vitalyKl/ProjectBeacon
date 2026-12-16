namespace ProjectBeacon.Application.Attention;

using Application.Authorization;
using Application.Persistence;
using Application.Proposals;
using Domain.Entities.Attention;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Stages customer attention pointers in the same unit of work as the source transition
/// (notifications contract 2026-12-16, §4 invariant 2). The caller owns SaveChanges: the
/// pointer and the source mutation commit or roll back together. Delivery is idempotent by
/// the unique (source kind, source id, event kind, source revision, recipient) key, so a
/// retried transition collapses instead of duplicating rows.
/// </summary>
public static class CustomerAttentionStager
{
    public static async Task StageAsync(
        IBeaconDb db,
        Guid orgId,
        Guid projectId,
        AttentionSourceKind sourceKind,
        Guid sourceId,
        AttentionEventKind eventKind,
        int sourceRevision,
        IReadOnlyCollection<Guid> recipientUserIds,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (recipientUserIds.Count == 0 || sourceId == Guid.Empty || orgId == Guid.Empty
            || projectId == Guid.Empty || sourceRevision < 1)
            return;

        var existing = await db.CustomerAttentionItems
            .AsNoTracking()
            .Where(item => item.SourceKind == sourceKind
                && item.SourceId == sourceId
                && item.EventKind == eventKind
                && item.SourceRevision == sourceRevision
                && recipientUserIds.Contains(item.RecipientUserId))
            .Select(item => item.RecipientUserId)
            .ToListAsync(ct);

        foreach (var recipient in recipientUserIds.Except(existing))
        {
            db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
                orgId, projectId, sourceKind, sourceId, eventKind, sourceRevision,
                recipient, nowUtc));
        }
    }

    /// <summary>
    /// Stages the attention pointer for a proposal transition: awaiting review while the
    /// proposal is pending, conflicted once it is marked conflicted. The audience follows
    /// the proposal's own review authorization (governance targets manager-only).
    /// </summary>
    public static async Task StageProposalTransitionAsync(
        IBeaconDb db,
        Proposal proposal,
        Guid orgId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        AttentionEventKind? eventKind = proposal.Status switch
        {
            ProposalStatus.Pending => AttentionEventKind.ProposalAwaitingReview,
            ProposalStatus.Conflicted => AttentionEventKind.ProposalConflicted,
            _ => null
        };
        if (eventKind is null)
            return;

        var requiresAdministration = ProposalReviewPolicy.RequiresProjectAdministration(
            proposal.TargetKind, proposal.Operation);
        var recipients = await CustomerAttentionRecipients.ResolveAsync(
            db, proposal.ProjectId, requiresAdministration, ct);
        await StageAsync(
            db, orgId, proposal.ProjectId, AttentionSourceKind.Proposal, proposal.Id,
            eventKind.Value, proposal.StateRevision, recipients, nowUtc, ct);
    }

    /// <summary>
    /// Stages the attention pointer for a context draft that entered or remained NeedsReview;
    /// the audience is the Inbox review gate holders of the owning project.
    /// </summary>
    public static async Task StageContextDraftNeedsReviewAsync(
        IBeaconDb db,
        ContextSection section,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (section.ReviewState != ContextReviewState.NeedsReview)
            return;

        var orgId = await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == section.ProjectId)
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
        if (orgId is null)
            return;

        var recipients = await CustomerAttentionRecipients.ResolveReviewGateHoldersAsync(
            db, section.ProjectId, ct);
        await StageAsync(
            db, orgId.Value, section.ProjectId, AttentionSourceKind.ContextSection, section.Id,
            AttentionEventKind.ContextDraftNeedsReview, section.Revision, recipients, nowUtc, ct);
    }

    /// <summary>
    /// Stages the family-2 attention pointer for a pipeline session that entered WaitingForUser
    /// with an unanswered form; the audience is the form-pinned device owner who may answer it
    /// (contract §10.1 family 2). The source revision is a per-session waiting-cycle counter —
    /// the highest existing revision for this session plus one — not the snapshot's form count:
    /// <see cref="Domain.Common.PipelineActivityV1.PreserveAnsweredForms"/> carries only answered
    /// forms, so the total form count can shrink when an unanswered form is dropped from a later
    /// snapshot, and a subsequent waiting cycle could then recompute an already-used revision and
    /// collide with the unique key. The counter is monotonic by construction, and the caller's
    /// session row lock serializes concurrent staging for the same session. Sequential repeated
    /// delivery of one waiting cycle is prevented by the caller's transition guard; a concurrent
    /// same-generation race can still stage an extra row, which the feed suppresses (newest
    /// revision per source wins) as one dead invisible pointer.
    /// </summary>
    public static async Task StagePipelineFormAwaitingAnswerAsync(
        IBeaconDb db,
        Domain.Entities.Tasks.PipelineSession session,
        Domain.Common.PipelineActivityV1? activity,
        Guid orgId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (!PipelineFormAttention.HasUnansweredForm(activity)
            || !PipelineFormAttention.TryGetFormDeviceId(activity, out var deviceId))
            return;

        var authorization = new AuthorizationService();
        var recipients = await PipelineFormAttention.ResolveRecipientsAsync(
            db, authorization, session.ProjectId, deviceId, ct);
        if (recipients.Count == 0)
            return;

        var sourceRevision = await db.CustomerAttentionItems
            .Where(item => item.SourceKind == AttentionSourceKind.PipelineSession
                && item.SourceId == session.Id
                && item.EventKind == AttentionEventKind.PipelineFormAwaitingAnswer)
            .Select(item => (int?)item.SourceRevision)
            .MaxAsync(ct) is { } highestRevision
                ? highestRevision + 1
                : 1;

        await StageAsync(
            db, orgId, session.ProjectId,
            Domain.Enums.AttentionSourceKind.PipelineSession, session.Id,
            Domain.Enums.AttentionEventKind.PipelineFormAwaitingAnswer,
            sourceRevision, recipients, nowUtc, ct);
    }

    /// <summary>
    /// Stages the attention pointer for a Decision or Constraint entity created in the
    /// Proposed state; governance sources are manager-only per the contract §10.1.
    /// </summary>
    public static async Task StageGovernedEntityProposedAsync(
        IBeaconDb db,
        Guid projectId,
        AttentionSourceKind sourceKind,
        Guid entityId,
        int sourceRevision,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var eventKind = sourceKind switch
        {
            AttentionSourceKind.Decision => AttentionEventKind.ProposedDecision,
            AttentionSourceKind.Constraint => AttentionEventKind.ProposedConstraint,
            _ => (AttentionEventKind?)null
        };
        if (eventKind is null)
            return;

        var orgId = await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
        if (orgId is null)
            return;

        var recipients = await CustomerAttentionRecipients.ResolveManagerHoldersAsync(
            db, projectId, ct);
        await StageAsync(
            db, orgId.Value, projectId, sourceKind, entityId,
            eventKind.Value, sourceRevision, recipients, nowUtc, ct);
    }
}