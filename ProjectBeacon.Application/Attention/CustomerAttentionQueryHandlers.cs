namespace ProjectBeacon.Application.Attention;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Proposals;
using Domain.Entities.Attention;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Customer attention feed queries (notifications contract 2026-12-16, §4 and §5): the
/// recipient is always the authenticated actor, pointers collapse to the newest revision
/// per source, every returned item re-runs the source's own read/action authorization, and
/// stale pointers are hidden instead of disclosed. Reads are bounded and cursor-paginated;
/// nothing here mutates a source record.
/// </summary>
public static class CustomerAttentionQuery
{
    public const int MaxPageSize = 50;

    public static IQueryable<CustomerAttentionItem> LatestPerSource(
        IQueryable<CustomerAttentionItem> query, Guid recipientUserId) =>
        query
            .Where(item => item.RecipientUserId == recipientUserId
                && item.DismissedAt == null
                && item.HiddenAt == null)
            .Where(item => !query.Any(other => other.RecipientUserId == recipientUserId
                && other.SourceKind == item.SourceKind
                && other.SourceId == item.SourceId
                && (other.SourceRevision > item.SourceRevision
                    || (other.SourceRevision == item.SourceRevision && other.CreatedAt > item.CreatedAt))));

    public static string EncodeCursor(CustomerAttentionItem item) =>
        $"{item.CreatedAt:O}|{item.Id:D}";

    public static bool TryDecodeCursor(string? cursor, out DateTime createdAt, out Guid id)
    {
        createdAt = default;
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(cursor))
            return false;
        var parts = cursor.Split('|');
        if (parts.Length != 2
            || !DateTime.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out createdAt)
            || !Guid.TryParse(parts[1], out id))
            return false;
        return true;
    }

    public static async Task HideStaleAsync(
        IBeaconDb db,
        IReadOnlyList<CustomerAttentionItem> items,
        Func<CustomerAttentionItem, Task<bool>> isStillVisible,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var stale = new List<CustomerAttentionItem>();
        foreach (var item in items)
        {
            if (!await isStillVisible(item))
                stale.Add(item);
        }
        if (stale.Count == 0)
            return;
        foreach (var item in stale)
            item.Hide(nowUtc);
        await db.SaveChangesAsync(ct);
    }
}

public sealed record AttentionItemDto(
    Guid Id,
    AttentionSourceKind SourceKind,
    Guid SourceId,
    AttentionEventKind EventKind,
    int SourceRevision,
    DateTime CreatedAt,
    bool IsUnread,
    Guid? TaskId = null);

public sealed record ListCustomerAttentionItemsQuery(
    ActorContext Actor,
    Guid? ProjectId,
    string? Cursor,
    int PageSize) : IQuery<ListCustomerAttentionItemsResult>;

public sealed record ListCustomerAttentionItemsResult(
    IReadOnlyList<AttentionItemDto> Items,
    string? NextCursor);

public sealed class ListCustomerAttentionItemsHandler
    : IQueryHandler<ListCustomerAttentionItemsQuery, ListCustomerAttentionItemsResult>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListCustomerAttentionItemsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<ListCustomerAttentionItemsResult> HandleAsync(
        ListCustomerAttentionItemsQuery query, CancellationToken ct = default)
    {
        if (query.Actor.UserId is not { } recipientUserId)
            return new ListCustomerAttentionItemsResult([], null);

        var pageSize = Math.Clamp(query.PageSize, 1, CustomerAttentionQuery.MaxPageSize);
        await using var db = _dbFactory.CreateDbContext();

        var baseQuery = CustomerAttentionQuery.LatestPerSource(
            db.CustomerAttentionItems.AsNoTracking(), recipientUserId);
        if (query.ProjectId is { } projectId)
            baseQuery = baseQuery.Where(item => item.ProjectId == projectId);

        if (CustomerAttentionQuery.TryDecodeCursor(query.Cursor, out var cursorCreatedAt, out var cursorId))
        {
            baseQuery = baseQuery.Where(item => item.CreatedAt < cursorCreatedAt
                || (item.CreatedAt == cursorCreatedAt && item.Id < cursorId));
        }

        var page = await baseQuery
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(pageSize)
            .ToListAsync(ct);

        // Re-run each source's own read/action authorization before returning metadata
        // (§5); a pointer whose source resolved, expired, was soft-deleted or whose access
        // was removed becomes inert and hidden instead of disclosed.
        var visible = new List<CustomerAttentionItem>(page.Count);
        foreach (var item in page)
        {
            if (await IsSourceVisibleAndActionableAsync(db, item, query.Actor, ct))
                visible.Add(item);
        }

        if (visible.Count != page.Count)
        {
            // The page was read untracked; reload the stale pointers so the hide is
            // persisted instead of silently dropped.
            var hiddenIds = page.Except(visible).Select(item => item.Id).ToList();
            var stale = await db.CustomerAttentionItems
                .Where(item => hiddenIds.Contains(item.Id))
                .ToListAsync(ct);
            foreach (var item in stale)
                item.Hide(DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
        }

        // Pipeline pointers link into the task detail page, so resolve the session's task
        // id here; the source authorization above already proved the recipient may see it.
        var sessionIds = visible
            .Where(item => item.SourceKind == AttentionSourceKind.PipelineSession)
            .Select(item => item.SourceId)
            .ToList();
        var sessionTasks = sessionIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => sessionIds.Contains(session.Id))
                .Select(session => new { session.Id, session.TaskId })
                .ToDictionaryAsync(row => row.Id, row => row.TaskId, ct);

        var dtos = visible.Select(item => new AttentionItemDto(
            item.Id, item.SourceKind, item.SourceId, item.EventKind,
            item.SourceRevision, item.CreatedAt, item.ReadAt is null,
            item.SourceKind == AttentionSourceKind.PipelineSession
                && sessionTasks.TryGetValue(item.SourceId, out var sessionTaskId)
                    ? sessionTaskId
                    : null)).ToList();

        // A full page always yields a cursor, even when every item on it turned out stale
        // and hidden: the stale rows drop out of the next query through the HiddenAt filter,
        // and emitting no cursor would misreport the feed as exhausted while older
        // actionable pointers still exist (cold review finding, wave 1).
        var nextCursor = page.Count == pageSize
            ? CustomerAttentionQuery.EncodeCursor(page[^1])
            : null;
        return new ListCustomerAttentionItemsResult(dtos, nextCursor);
    }

    internal static async Task<bool> IsSourceVisibleAndActionableAsync(
        IBeaconDb db,
        CustomerAttentionItem item,
        ActorContext actor,
        CancellationToken ct)
    {
        var authorization = new AuthorizationService();
        switch (item.SourceKind)
        {
            case AttentionSourceKind.Proposal:
                var proposal = await db.Proposals.AsNoTracking().FirstOrDefaultAsync(
                    entity => entity.Id == item.SourceId && entity.ProjectId == item.ProjectId, ct);
                if (proposal is null)
                    return false;
                var governance = ProposalReviewPolicy.RequiresProjectAdministration(
                    proposal.TargetKind, proposal.Operation);
                var proposalPermission = governance
                    ? await authorization.CanAsync(db, actor, ResourceType.Project, AuthAction.Administer,
                        projectId: item.ProjectId, ct: ct)
                    : await authorization.CanAsync(db, actor, ResourceType.Project, AuthAction.Read,
                        projectId: item.ProjectId, ct: ct);
                return proposalPermission.Success
                    && proposal.Status is ProposalStatus.Pending or ProposalStatus.Conflicted
                    && proposal.ExpiresAt > DateTime.UtcNow;
            case AttentionSourceKind.ContextSection:
                var section = await db.ContextSections.AsNoTracking().FirstOrDefaultAsync(
                    entity => entity.Id == item.SourceId && entity.ProjectId == item.ProjectId, ct);
                if (section is null)
                    return false;
                var sectionPermission = await authorization.CanAsync(
                    db, actor, ResourceType.Project, AuthAction.Read, projectId: item.ProjectId, ct: ct);
                return sectionPermission.Success && section.ReviewState == ContextReviewState.NeedsReview;
            case AttentionSourceKind.Decision:
            case AttentionSourceKind.Constraint:
                var governedPermission = await authorization.CanAsync(
                    db, actor, ResourceType.Project, AuthAction.Administer,
                    projectId: item.ProjectId, ct: ct);
                if (!governedPermission.Success)
                    return false;
                return item.SourceKind == AttentionSourceKind.Decision
                    ? await db.Decisions.AsNoTracking().AnyAsync(
                        entity => entity.Id == item.SourceId && entity.ProjectId == item.ProjectId
                            && entity.Status == DecisionStatus.Proposed, ct)
                    : await db.Constraints.AsNoTracking().AnyAsync(
                        entity => entity.Id == item.SourceId && entity.ProjectId == item.ProjectId
                            && entity.Status == ConstraintStatus.Proposed, ct);
            case AttentionSourceKind.PipelineSession:
                var pipelineSession = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(entity => entity.Id == item.SourceId
                        && entity.ProjectId == item.ProjectId, ct);
                if (pipelineSession is null || pipelineSession.Status != SessionStatus.WaitingForUser)
                    return false;
                var pipelineProject = await db.Projects.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(entity => entity.Id == item.ProjectId, ct);
                if (pipelineProject is null || pipelineProject.DeletedAtUtc is not null)
                    return false;
                if (!Domain.Common.PipelineActivityV1.TryParse(
                        pipelineSession.ActivityJson, out var pipelineActivity)
                    || !PipelineFormAttention.HasUnansweredForm(pipelineActivity)
                    || !PipelineFormAttention.TryGetFormDeviceId(pipelineActivity, out var formDeviceId))
                    return false;
                return await PipelineFormAttention.IsEligibleResponderAsync(
                    db, authorization, actor, item.ProjectId, formDeviceId, ct);
            default:
                return false;
        }
    }
}

public sealed record MarkCustomerAttentionItemReadCommand(
    Guid ItemId,
    ActorContext Actor) : ICommand<Result>;

public sealed class MarkCustomerAttentionItemReadHandler
    : ICommandHandler<MarkCustomerAttentionItemReadCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;

    public MarkCustomerAttentionItemReadHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result> HandleAsync(
        MarkCustomerAttentionItemReadCommand command, CancellationToken ct = default)
    {
        if (command.Actor.UserId is not { } recipientUserId)
            return Result.Forbidden("The authenticated recipient is required to read an attention item.");

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.CustomerAttentionItems.FirstOrDefaultAsync(
            entity => entity.Id == command.ItemId && entity.RecipientUserId == recipientUserId, ct);
        if (item is null)
            return Result.Failure("Attention item not found for the authenticated recipient.");

        // Read state is recipient-specific and never mutates the source record (§4 invariant 3).
        item.MarkRead(DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}

public sealed record DismissCustomerAttentionItemCommand(
    Guid ItemId,
    ActorContext Actor) : ICommand<Result>;

public sealed class DismissCustomerAttentionItemHandler
    : ICommandHandler<DismissCustomerAttentionItemCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;

    public DismissCustomerAttentionItemHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result> HandleAsync(
        DismissCustomerAttentionItemCommand command, CancellationToken ct = default)
    {
        if (command.Actor.UserId is not { } recipientUserId)
            return Result.Forbidden("The authenticated recipient is required to dismiss an attention item.");

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.CustomerAttentionItems.FirstOrDefaultAsync(
            entity => entity.Id == command.ItemId && entity.RecipientUserId == recipientUserId, ct);
        if (item is null)
            return Result.Failure("Attention item not found for the authenticated recipient.");

        // Dismissal removes the pointer from this recipient's active feed; it never
        // approves, rejects or answers the underlying source (§4 invariant 3).
        item.Dismiss(DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}

public sealed record GetCustomerAttentionUnreadCountQuery(
    ActorContext Actor,
    Guid? ProjectId) : IQuery<int>;

public sealed class GetCustomerAttentionUnreadCountHandler
    : IQueryHandler<GetCustomerAttentionUnreadCountQuery, int>
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetCustomerAttentionUnreadCountHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<int> HandleAsync(
        GetCustomerAttentionUnreadCountQuery query, CancellationToken ct = default)
    {
        if (query.Actor.UserId is not { } recipientUserId)
            return 0;

        await using var db = _dbFactory.CreateDbContext();
        var latest = CustomerAttentionQuery.LatestPerSource(
            db.CustomerAttentionItems.AsNoTracking(), recipientUserId);
        if (query.ProjectId is { } projectId)
            latest = latest.Where(item => item.ProjectId == projectId);

        // Access revocation and role demotion mirror the feed as well: the list hides a
        // pointer whose project read access was removed, and requires Project/Administer
        // for governance sources, so the count must apply the same split per source kind
        // (cold review residual + second-pass finding, wave 1).
        var projectIds = await latest.Select(item => item.ProjectId).Distinct().ToListAsync(ct);
        var readable = new List<Guid>();
        var administrable = new List<Guid>();
        if (projectIds.Count > 0)
        {
            var authorization = new AuthorizationService();
            foreach (var candidateProjectId in projectIds)
            {
                var readPermission = await authorization.CanAsync(
                    db, query.Actor, ResourceType.Project, AuthAction.Read,
                    projectId: candidateProjectId, ct: ct);
                if (readPermission.Success)
                    readable.Add(candidateProjectId);
                var administerPermission = await authorization.CanAsync(
                    db, query.Actor, ResourceType.Project, AuthAction.Administer,
                    projectId: candidateProjectId, ct: ct);
                if (administerPermission.Success)
                    administrable.Add(candidateProjectId);
            }
            if (readable.Count == 0)
                return 0;
            latest = latest.Where(item => readable.Contains(item.ProjectId));
        }

        // The unread count mirrors the feed: a pointer whose source resolved, expired or
        // was soft-deleted is inert until the next list hides it, and must not keep
        // counting as unread in the meantime (contract §4 invariant 6, §10.5). The
        // audience split (ordinary review vs. governance administration) mirrors
        // ProposalReviewPolicy.RequiresProjectAdministration and the list's own check.
        var nowUtc = DateTime.UtcNow;

        var contextSectionCount = await latest.CountAsync(item => item.ReadAt == null
            && item.SourceKind == AttentionSourceKind.ContextSection
            && db.ContextSections.Any(section => section.Id == item.SourceId
                && section.ReviewState == ContextReviewState.NeedsReview), ct);

        var ordinaryProposalCount = await latest.CountAsync(item => item.ReadAt == null
            && item.SourceKind == AttentionSourceKind.Proposal
            && db.Proposals.Any(proposal => proposal.Id == item.SourceId
                && (proposal.Status == ProposalStatus.Pending
                    || proposal.Status == ProposalStatus.Conflicted)
                && proposal.ExpiresAt > nowUtc
                && proposal.TargetKind != ContentTargetKind.Decision
                && proposal.TargetKind != ContentTargetKind.Constraint
                && proposal.TargetKind != ContentTargetKind.Milestone
                && !(proposal.TargetKind == ContentTargetKind.ContextSection
                    && proposal.Operation == ProposalOperation.Delete)), ct);

        var governanceProposalCount = await latest.CountAsync(item => item.ReadAt == null
            && item.SourceKind == AttentionSourceKind.Proposal
            && db.Proposals.Any(proposal => proposal.Id == item.SourceId
                && (proposal.Status == ProposalStatus.Pending
                    || proposal.Status == ProposalStatus.Conflicted)
                && proposal.ExpiresAt > nowUtc
                && administrable.Contains(item.ProjectId)
                && (proposal.TargetKind == ContentTargetKind.Decision
                    || proposal.TargetKind == ContentTargetKind.Constraint
                    || proposal.TargetKind == ContentTargetKind.Milestone
                    || (proposal.TargetKind == ContentTargetKind.ContextSection
                        && proposal.Operation == ProposalOperation.Delete))), ct);

        var governanceEntityCount = await latest.CountAsync(item => item.ReadAt == null
            && administrable.Contains(item.ProjectId)
            && ((item.SourceKind == AttentionSourceKind.Decision
                    && db.Decisions.Any(decision => decision.Id == item.SourceId
                        && decision.Status == DecisionStatus.Proposed))
                || (item.SourceKind == AttentionSourceKind.Constraint
                    && db.Constraints.Any(constraint => constraint.Id == item.SourceId
                        && constraint.Status == ConstraintStatus.Proposed))), ct);

        // Family 2 mirrors the feed exactly: the responder rules depend on the activity snapshot
        // (the pinned device), which no column condition can express, so the pipeline bucket
        // re-runs the same per-item visibility check the list uses instead of guessing.
        var pipelineItems = await latest
            .Where(item => item.ReadAt == null
                && item.SourceKind == AttentionSourceKind.PipelineSession)
            .ToListAsync(ct);
        var pipelineCount = 0;
        foreach (var pipelineItem in pipelineItems)
        {
            if (await ListCustomerAttentionItemsHandler.IsSourceVisibleAndActionableAsync(
                    db, pipelineItem, query.Actor, ct))
                pipelineCount++;
        }

        return contextSectionCount + ordinaryProposalCount + governanceProposalCount
            + governanceEntityCount + pipelineCount;
    }
}