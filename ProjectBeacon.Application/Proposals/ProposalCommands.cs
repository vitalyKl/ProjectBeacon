namespace ProjectBeacon.Application.Proposals;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.Attention;
using Application.Audit;
using Application.Agents;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Common;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record RejectProposalCommand(
    Guid ProjectId,
    Guid ProposalId,
    ActorContext Actor,
    string? DecisionNote = null);

public sealed record WithdrawProposalCommand(
    Guid ProjectId,
    Guid ProposalId,
    ActorContext Actor,
    Guid? PipelineTaskId = null,
    Guid? SubtaskId = null,
    Guid? SessionId = null,
    string? PipelineRole = null);

public sealed record ListProposalsQuery(
    Guid ProjectId,
    ProposalStatus? Status = null,
    Guid? TaskId = null,
    int Limit = 100,
    int Offset = 0,
    DateTime? BeforeCreatedAt = null,
    Guid? BeforeId = null);

public sealed record ProposalDto(
    Guid Id,
    Guid ProjectId,
    Guid? TaskId,
    Guid? SubtaskId,
    Guid? SessionId,
    ContentTargetKind TargetKind,
    Guid TargetId,
    ProposalOperation Operation,
    int BaseRevision,
    string BaseHash,
    string PayloadJson,
    string RationaleMarkdown,
    ProposalStatus Status,
    string AuthorKind,
    Guid? AuthorUserId,
    Guid? AuthorTokenId,
    string? AuthorProfileKey,
    string? AuthorRole,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? DecidedAt,
    Guid? DecidedByUserId,
    string? DecisionNote,
    string? AcceptedPayloadJson,
    int? AppliedRevision,
    int? ConflictRevision,
    string? ConflictReason,
    Guid? SupersededById,
    int StateRevision,
    Guid? ApplyCommandId = null,
    string? AuthorModel = null);

/// <summary>Rejects a proposal. Decision/Constraint governance proposals require Owner/Admin.</summary>
public sealed class RejectProposalHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;
    private readonly PipelineActorQueueDispatcher? _plannerDispatcher;

    public RejectProposalHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter auditWriter,
        TimeProvider? timeProvider = null,
        PipelineActorQueueDispatcher? plannerDispatcher = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _plannerDispatcher = plannerDispatcher;
    }

    public async Task<Result<ProposalDto>> HandleAsync(RejectProposalCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<ProposalDto>("Only a human can reject a proposal.");
        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanWriteAsync(db, command.Actor, command.ProjectId, ct))
            return Result.Forbidden<ProposalDto>("Project membership is required to reject a proposal.");

        var proposal = await db.Proposals.FirstOrDefaultAsync(
            item => item.Id == command.ProposalId && item.ProjectId == command.ProjectId, ct);
        if (proposal is null)
            return Result.Failure<ProposalDto>("Proposal not found.");
        if (ProposalProjectAuthorization.RequiresProjectAdministration(proposal))
        {
            var governance = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Project, AuthAction.Administer,
                projectId: proposal.ProjectId, ct: ct);
            if (!governance.Success)
                return Result.Forbidden<ProposalDto>(
                    "Only a project or organization Owner/Admin can reject this proposal target and operation.");
        }

        if (proposal.Status == ProposalStatus.Rejected)
            return Result.Ok(ProposalMapper.Map(proposal));
        if (proposal.Status != ProposalStatus.Pending)
            return Result.Failure<ProposalDto>($"Proposal cannot be rejected in status {proposal.Status}.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (proposal.Expire(now))
        {
            var expiredOrgId = await AcceptProposalHandler.GetOrgIdAsync(db, proposal.ProjectId, ct);
            if (expiredOrgId is null)
                return Result.Failure<ProposalDto>("Project not found.");
            StageAudit(db, command.Actor, proposal, expiredOrgId.Value, "proposal.expired", ProposalStatus.Expired);
            await db.SaveChangesAsync(ct);
            return Result.Failure<ProposalDto>("Proposal has expired.", ErrorKind.Conflict);
        }

        var orgId = await AcceptProposalHandler.GetOrgIdAsync(db, proposal.ProjectId, ct);
        if (orgId is null)
            return Result.Failure<ProposalDto>("Project not found.");
        try
        {
            proposal.Reject(command.Actor.UserId.Value, command.DecisionNote, now);
        }
        catch (ArgumentException exception)
        {
            return Result.Failure<ProposalDto>(exception.Message);
        }

        StageAudit(db, command.Actor, proposal, orgId.Value, "proposal.rejected", ProposalStatus.Rejected);
        try
        {
            await db.SaveChangesAsync(ct);
            if (proposal.TaskId is { } taskId && _plannerDispatcher is not null)
                await _plannerDispatcher.DispatchNextAsync(taskId, ct);
            return Result.Ok(ProposalMapper.Map(proposal));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<ProposalDto>("The proposal changed while it was being rejected. Refresh and retry.", ErrorKind.Conflict);
        }
    }

    private void StageAudit(IBeaconDb db, ActorContext actor, Proposal proposal, Guid orgId, string action, ProposalStatus status)
    {
        var audit = AuditEventFactory.ForActor(actor, action, "Proposal", proposal.Id.ToString("D"),
            orgId, proposal.ProjectId,
            detailsJson: JsonSerializer.Serialize(new { newState = status.ToString() }));
        _auditWriter.Stage(db, audit);
    }
}

/// <summary>Allows the original human author or the same live Actor subtask to withdraw a pending proposal.</summary>
public sealed class WithdrawProposalHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;

    public WithdrawProposalHandler(IBeaconDbFactory dbFactory, IAuditWriter auditWriter, TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<Result<ProposalDto>> HandleAsync(WithdrawProposalCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman && !command.Actor.IsApiToken)
            return Result.Forbidden<ProposalDto>();
        if (command.Actor.IsApiToken
            && !command.Actor.Capabilities.HasFlag(ApiTokenCapability.ContextRead))
            return Result.Forbidden<ProposalDto>("The API token requires ContextRead capability to withdraw proposals.");

        await using var db = _dbFactory.CreateDbContext();
        if (command.Actor.IsHuman)
        {
            if (command.Actor.UserId is null
                || !await ProposalProjectAuthorization.CanWriteAsync(db, command.Actor, command.ProjectId, ct))
                return Result.Forbidden<ProposalDto>(
                    "Project membership is required to withdraw a proposal.");
        }
        else if (command.Actor.IsApiToken)
        {
            if (!await ProposalProjectAuthorization.CanSubmitAsync(
                    db, command.Actor, command.ProjectId, McpToolNames.KnowledgeWithdraw, ct))
                return Result.Forbidden<ProposalDto>(
                    "The Actor token does not have active ContextRead access to this project.");
        }
        else
        {
            return Result.Forbidden<ProposalDto>();
        }

        var proposal = await db.Proposals.FirstOrDefaultAsync(
            item => item.Id == command.ProposalId && item.ProjectId == command.ProjectId, ct);
        if (proposal is null)
            return Result.Failure<ProposalDto>("Proposal not found.");

        var isOriginalHuman = command.Actor.IsHuman
            && command.Actor.UserId is { } userId
            && proposal.AuthorKind == ProposalAuthorKind.Human
            && proposal.AuthorUserId == userId;
        var isOriginalAgent = command.Actor.IsApiToken
            && command.Actor.TokenId is { } tokenId
            && proposal.AuthorKind == ProposalAuthorKind.Agent
            && proposal.AuthorTokenId == tokenId
            && proposal.TaskId == command.PipelineTaskId
            && proposal.SubtaskId == command.SubtaskId
            && proposal.SessionId == command.SessionId
            && string.Equals(command.PipelineRole, PipelineRole.Actor.ToString(), StringComparison.Ordinal);
        if (!isOriginalHuman && !isOriginalAgent)
            return Result.Forbidden<ProposalDto>("Only the original author can withdraw this proposal.");
        if (isOriginalAgent)
        {
            if (command.Actor.ProjectId != command.ProjectId)
                return Result.Forbidden<ProposalDto>("The API token is not bound to this project.");

            var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
                item.Id == command.SubtaskId
                && item.TaskId == command.PipelineTaskId
                && item.ProjectId == command.ProjectId
                && item.Status == SubtaskStatus.InProgress, ct);
            if (subtask is null
                || subtask.ProfileKey is not ("knowledge-curator" or "docs-writer")
                || !subtask.AllowedMcpTools.Contains(McpToolNames.KnowledgeWithdraw, StringComparer.Ordinal))
                return Result.Forbidden<ProposalDto>("The original Actor subtask is no longer active or authorized.");

            var sessionIsActive = await db.PipelineSessions.AnyAsync(item =>
                item.Id == command.SessionId
                && item.ProjectId == command.ProjectId
                && item.TaskId == command.PipelineTaskId
                && item.SubtaskId == command.SubtaskId
                && item.Role == PipelineRole.Actor
                && item.Status == SessionStatus.Active, ct);
            if (!sessionIsActive)
                return Result.Forbidden<ProposalDto>("The original Actor pipeline session is no longer active.");
        }

        if (proposal.Status == ProposalStatus.Withdrawn)
            return Result.Ok(ProposalMapper.Map(proposal));
        if (proposal.Status != ProposalStatus.Pending)
            return Result.Failure<ProposalDto>($"Proposal cannot be withdrawn in status {proposal.Status}.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (proposal.Expire(now))
        {
            var expiryOrg = await AcceptProposalHandler.GetOrgIdAsync(db, proposal.ProjectId, ct);
            if (expiryOrg is null)
                return Result.Failure<ProposalDto>("Project not found.");
            StageAudit(db, command.Actor, proposal, expiryOrg.Value, "proposal.expired", ProposalStatus.Expired);
            await db.SaveChangesAsync(ct);
            return Result.Failure<ProposalDto>("Proposal has expired.", ErrorKind.Conflict);
        }

        var orgId = await AcceptProposalHandler.GetOrgIdAsync(db, proposal.ProjectId, ct);
        if (orgId is null)
            return Result.Failure<ProposalDto>("Project not found.");
        proposal.Withdraw(now);
        StageAudit(db, command.Actor, proposal, orgId.Value, "proposal.withdrawn", ProposalStatus.Withdrawn);
        try
        {
            await db.SaveChangesAsync(ct);
            return Result.Ok(ProposalMapper.Map(proposal));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<ProposalDto>("The proposal changed while it was being withdrawn. Refresh and retry.", ErrorKind.Conflict);
        }
    }

    private void StageAudit(IBeaconDb db, ActorContext actor, Proposal proposal, Guid orgId, string action, ProposalStatus status)
    {
        var audit = AuditEventFactory.ForActor(actor, action, "Proposal", proposal.Id.ToString("D"),
            orgId, proposal.ProjectId,
            detailsJson: JsonSerializer.Serialize(new { newState = status.ToString() }));
        _auditWriter.Stage(db, audit);
    }
}

/// <summary>Lists project proposals and materializes elapsed 30-day expirations.</summary>
public sealed class ListProposalsHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;

    public ListProposalsHandler(IBeaconDbFactory dbFactory, IAuditWriter auditWriter, TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<Result<IReadOnlyList<ProposalDto>>> HandleAsync(
        ListProposalsQuery query,
        ActorContext actor,
        CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<IReadOnlyList<ProposalDto>>("The proposal Inbox is human-only.");
        if (query.BeforeCreatedAt.HasValue != query.BeforeId.HasValue)
            return Result.Failure<IReadOnlyList<ProposalDto>>(
                "Both BeforeCreatedAt and BeforeId are required for cursor pagination.",
                ErrorKind.Validation);
        if (query.BeforeCreatedAt.HasValue && query.Offset != 0)
            return Result.Failure<IReadOnlyList<ProposalDto>>(
                "Cursor pagination cannot be combined with a non-zero offset.",
                ErrorKind.Validation);

        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanWriteAsync(db, actor, query.ProjectId, ct))
            return Result.Forbidden<IReadOnlyList<ProposalDto>>("Project membership is required to view proposals.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var orgId = await AcceptProposalHandler.GetOrgIdAsync(db, query.ProjectId, ct);
        if (orgId is null)
            return Result.Failure<IReadOnlyList<ProposalDto>>("Project not found.");

        var expired = await db.Proposals
            .Where(proposal => proposal.ProjectId == query.ProjectId
                && proposal.Status == ProposalStatus.Pending
                && proposal.ExpiresAt <= now)
            .OrderBy(proposal => proposal.ExpiresAt)
            .Take(500)
            .ToListAsync(ct);
        if (expired.Count > 0)
        {
            var systemActor = new ActorContext(ActorType.Worker, null, false, null, null,
                query.ProjectId, orgId, ApiTokenCapability.None);
            foreach (var proposal in expired)
            {
                if (!proposal.Expire(now))
                    continue;
                var audit = AuditEventFactory.ForActor(systemActor, "proposal.expired", "Proposal",
                    proposal.Id.ToString("D"), orgId, query.ProjectId,
                    detailsJson: JsonSerializer.Serialize(new { newState = ProposalStatus.Expired.ToString() }));
                _auditWriter.Stage(db, audit);
            }
            await db.SaveChangesAsync(ct);
        }

        IQueryable<Proposal> proposalQuery = db.Proposals
            .Where(proposal => proposal.ProjectId == query.ProjectId
                && (query.Status == null || proposal.Status == query.Status)
                && (query.TaskId == null || proposal.TaskId == query.TaskId))
            .OrderByDescending(proposal => proposal.CreatedAt)
            .ThenByDescending(proposal => proposal.Id);

        if (query.BeforeCreatedAt is { } beforeCreatedAt && query.BeforeId is { } beforeId)
        {
            // The keyset predicate and the ordering above compare the Guid with the
            // same provider-level semantics, so cursor pages never overlap or skip rows.
            proposalQuery = proposalQuery.Where(proposal =>
                proposal.CreatedAt < beforeCreatedAt
                || (proposal.CreatedAt == beforeCreatedAt && proposal.Id < beforeId));
        }
        else
        {
            // Skip must follow ordering: EF Core translates a Skip placed before
            // OrderBy into an unordered LIMIT/OFFSET subquery, which makes offset
            // pages overlap and drop rows.
            proposalQuery = proposalQuery.Skip(Math.Clamp(query.Offset, 0, 100_000));
        }

        var items = await proposalQuery
            .Take(Math.Clamp(query.Limit, 1, 100))
            .Select(proposal => new ProposalDto(
                proposal.Id, proposal.ProjectId, proposal.TaskId, proposal.SubtaskId, proposal.SessionId,
                proposal.TargetKind, proposal.TargetId, proposal.Operation, proposal.BaseRevision, proposal.BaseHash,
                proposal.PayloadJson, proposal.RationaleMarkdown, proposal.Status, proposal.AuthorKind.ToString(),
                proposal.AuthorUserId, proposal.AuthorTokenId, proposal.AuthorProfileKey, proposal.AuthorRole,
                proposal.CreatedAt, proposal.ExpiresAt, proposal.DecidedAt, proposal.DecidedByUserId,
                proposal.DecisionNote, proposal.AcceptedPayloadJson, proposal.AppliedRevision,
                proposal.ConflictRevision, proposal.ConflictReason, proposal.SupersededById, proposal.StateRevision,
                proposal.ApplyCommandId, proposal.AuthorModel))
            .ToListAsync(ct);
        return Result.Ok((IReadOnlyList<ProposalDto>)items);
    }
}

/// <summary>Minimal status view of proposals authored by the current Actor subtask.</summary>
public sealed record OwnProposalDto(
    Guid Id,
    ContentTargetKind TargetKind,
    Guid TargetId,
    ProposalOperation Operation,
    ProposalStatus Status,
    int BaseRevision,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? DecidedAt,
    string? DecisionNote,
    int? AppliedRevision,
    int? ConflictRevision,
    string? ConflictReason,
    Guid? SupersededById,
    int StateRevision);

/// <summary>Lists only proposals belonging to the current live Actor subtask.</summary>
public sealed class ListOwnProposalsHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;

    public ListOwnProposalsHandler(
        IBeaconDbFactory dbFactory,
        IAuditWriter auditWriter,
        TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<Result<IReadOnlyList<OwnProposalDto>>> HandleAsync(
        Guid projectId,
        ActorContext actor,
        Guid? taskId,
        Guid? subtaskId,
        Guid? sessionId,
        string? pipelineRole,
        ProposalStatus? status = null,
        CancellationToken ct = default)
    {
        if (!actor.IsApiToken
            || actor.TokenId is not { } tokenId
            || actor.ProjectId != projectId
            || !actor.Capabilities.HasFlag(ApiTokenCapability.ContextRead)
            || taskId is not { } scopedTaskId
            || subtaskId is not { } scopedSubtaskId
            || sessionId is not { } scopedSessionId
            || !string.Equals(pipelineRole, PipelineRole.Actor.ToString(), StringComparison.Ordinal))
            return Result.Forbidden<IReadOnlyList<OwnProposalDto>>("A live, project-bound Actor session with ContextRead is required.");

        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanSubmitAsync(
                db, actor, projectId, McpToolNames.KnowledgeProposals, ct))
            return Result.Forbidden<IReadOnlyList<OwnProposalDto>>(
                "The Actor token does not have active ContextRead access to this project.");

        var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
            item.Id == scopedSubtaskId
            && item.TaskId == scopedTaskId
            && item.ProjectId == projectId
            && item.Status == SubtaskStatus.InProgress, ct);
        if (subtask is null
            || subtask.ProfileKey is not ("knowledge-curator" or "docs-writer")
            || !subtask.AllowedMcpTools.Contains(McpToolNames.KnowledgeProposals, StringComparer.Ordinal))
            return Result.Forbidden<IReadOnlyList<OwnProposalDto>>("This Actor profile is not granted knowledge_proposals.");

        var activeSession = await db.PipelineSessions.AnyAsync(item =>
            item.Id == scopedSessionId
            && item.ProjectId == projectId
            && item.TaskId == scopedTaskId
            && item.SubtaskId == scopedSubtaskId
            && item.Role == PipelineRole.Actor
            && item.Status == SessionStatus.Active, ct);
        if (!activeSession)
            return Result.Forbidden<IReadOnlyList<OwnProposalDto>>("The Actor pipeline session is no longer active.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var items = await db.Proposals
            .Where(proposal => proposal.ProjectId == projectId
                && proposal.TaskId == scopedTaskId
                && proposal.SubtaskId == scopedSubtaskId
                && proposal.SessionId == scopedSessionId
                && proposal.AuthorKind == ProposalAuthorKind.Agent
                && proposal.AuthorTokenId == tokenId)
            .OrderByDescending(proposal => proposal.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        var expired = items.Where(proposal => proposal.Status == ProposalStatus.Pending
            && proposal.ExpiresAt <= now).ToArray();
        if (expired.Length > 0)
        {
            var orgId = await AcceptProposalHandler.GetOrgIdAsync(db, projectId, ct);
            if (orgId is null)
                return Result.Failure<IReadOnlyList<OwnProposalDto>>("Project not found.");
            var systemActor = new ActorContext(
                ActorType.Worker, null, false, null, null, projectId, orgId, ApiTokenCapability.None);
            foreach (var proposal in expired)
            {
                if (!proposal.Expire(now))
                    continue;
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    systemActor, "proposal.expired", "Proposal", proposal.Id.ToString("D"),
                    orgId, projectId,
                    detailsJson: JsonSerializer.Serialize(new { newState = ProposalStatus.Expired.ToString() })));
            }
            await db.SaveChangesAsync(ct);
        }

        var result = items
            .Where(proposal => status is null || proposal.Status == status)
            .Select(proposal => new OwnProposalDto(
                proposal.Id, proposal.TargetKind, proposal.TargetId, proposal.Operation,
                proposal.Status, proposal.BaseRevision, proposal.CreatedAt, proposal.ExpiresAt,
                proposal.DecidedAt, proposal.DecisionNote, proposal.AppliedRevision,
                proposal.ConflictRevision, proposal.ConflictReason, proposal.SupersededById,
                proposal.StateRevision))
            .ToArray();
        return Result.Ok<IReadOnlyList<OwnProposalDto>>(result);
    }
}

internal static class ProposalProjectAuthorization
{
    /// <summary>
    /// Milestone lifecycle changes and deletion of authoritative ContextSections require a
    /// project or organization Owner/Admin decision. Ordinary ContextSection edits remain
    /// member-reviewable; Decision and Constraint governance always remains manager-only.
    /// </summary>
    public static bool RequiresProjectAdministration(Proposal proposal) =>
        ProposalReviewPolicy.RequiresProjectAdministration(
            proposal.TargetKind, proposal.Operation);

    /// <summary>
    /// Human writes require the canonical active-project read permission. Actor submissions
    /// require the exact project-bound ContextRead capability and pass through the same
    /// organization/project lifecycle gate before any content is written.
    /// </summary>
    public static async Task<bool> CanSubmitAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        string requiredMcpTool,
        CancellationToken ct)
    {
        if (actor.IsHuman)
            return await CanWriteAsync(db, actor, projectId, ct);

        var permission = await KnowledgeWriteAuthorization.CanWriteAsync(
            db,
            new AuthorizationService(),
            actor,
            ResourceType.Context,
            AuthAction.Create,
            projectId,
            requiredMcpTool,
            ct);
        return permission.Success;
    }

    /// <summary>
    /// Ordinary proposal access follows the canonical project read boundary. Project Members
    /// and inherited organization Owner/Admin can access the project; organization Members
    /// without direct project membership cannot. The authorization service also rejects
    /// suspended/closed organizations and soft-deleted projects.
    /// </summary>
    public static async Task<bool> CanWriteAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        CancellationToken ct)
    {
        var permission = await new AuthorizationService().CanAsync(
            db, actor, ResourceType.Project, AuthAction.Read,
            projectId: projectId, ct: ct);
        return permission.Success;
    }
}

internal static class ProposalMapper
{
    public static ProposalDto Map(Proposal proposal) => new(
        proposal.Id, proposal.ProjectId, proposal.TaskId, proposal.SubtaskId, proposal.SessionId,
        proposal.TargetKind, proposal.TargetId, proposal.Operation, proposal.BaseRevision, proposal.BaseHash,
        proposal.PayloadJson, proposal.RationaleMarkdown, proposal.Status,
        proposal.AuthorKind.ToString(), proposal.AuthorUserId, proposal.AuthorTokenId,
        proposal.AuthorProfileKey, proposal.AuthorRole, proposal.CreatedAt, proposal.ExpiresAt,
        proposal.DecidedAt, proposal.DecidedByUserId, proposal.DecisionNote, proposal.AcceptedPayloadJson,
        proposal.AppliedRevision, proposal.ConflictRevision, proposal.ConflictReason,
        proposal.SupersededById, proposal.StateRevision, proposal.ApplyCommandId, proposal.AuthorModel);
}

/// <summary>Strict target-specific proposal payload validation and content application.</summary>
internal static class ProposalContentValidation
{
    public static bool TryValidateCreatePayload(ContentTargetKind kind, string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            var root = document.RootElement;
            if (kind != ContentTargetKind.Milestone)
                throw new ArgumentException("Only Milestone creation proposals are supported.");
            Exact(root, "name", "description", "order");
            Required(root, "name", 200);
            Optional(root, "description", 5_000);
            if (!root.GetProperty("order").TryGetInt32(out _))
                throw new ArgumentException("Milestone order must be an integer.");
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static bool TryValidateDeletePayload(string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            Exact(document.RootElement);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static bool TryValidatePayload(ContentTargetKind kind, string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            var root = document.RootElement;
            switch (kind)
            {
                case ContentTargetKind.ContextSection:
                    if (root.TryGetProperty("edits", out var edits))
                    {
                        Exact(root, "edits");
                        if (!ProposalMarkdownEditApplier.TryValidate(edits, out var editsError))
                            throw new ArgumentException(editsError);
                    }
                    else
                    {
                        Exact(root, "title", "bodyMarkdown");
                        Required(root, "title", 500);
                        Required(root, "bodyMarkdown", 30_000);
                    }
                    break;
                case ContentTargetKind.Decision:
                    Exact(root, "title", "context", "decisionBody", "consequences");
                    Required(root, "title", 200);
                    Required(root, "context", 5_000);
                    Required(root, "decisionBody", 20_000);
                    Optional(root, "consequences", 5_000);
                    break;
                case ContentTargetKind.Constraint:
                    Exact(root, "body", "scopePath");
                    Required(root, "body", 5_000);
                    Optional(root, "scopePath", 1_000);
                    break;
                case ContentTargetKind.Milestone:
                    Exact(root, "name", "description", "order");
                    Required(root, "name", 200);
                    Optional(root, "description", 5_000);
                    if (!root.GetProperty("order").TryGetInt32(out _))
                        throw new ArgumentException("Milestone order must be an integer.");
                    break;
                case ContentTargetKind.ProjectDescription:
                    Exact(root, "description");
                    Optional(root, "description", 20_000);
                    break;
                case ContentTargetKind.TaskDescription:
                    Exact(root, "description", "reviewNotes");
                    Optional(root, "description", 20_000);
                    Optional(root, "reviewNotes", 20_000);
                    break;
                default:
                    throw new ArgumentException("This target kind does not support content proposals.");
            }
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static async Task<ProposalTarget?> LoadTargetAsync(
        IBeaconDb db, Guid projectId, ContentTargetKind kind, Guid targetId, CancellationToken ct)
    {
        switch (kind)
        {
            case ContentTargetKind.ContextSection:
                {
                    var target = await db.ContextSections.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.ReviewState == ContextReviewState.Reviewed);
                }
            case ContentTargetKind.Decision:
                {
                    var target = await db.Decisions.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.Status == DecisionStatus.Accepted);
                }
            case ContentTargetKind.Constraint:
                {
                    var target = await db.Constraints.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.Status == ConstraintStatus.Active);
                }
            case ContentTargetKind.Milestone:
                {
                    var target = await db.Milestones.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision, true);
                }
            case ContentTargetKind.ProjectDescription:
                {
                    if (targetId != projectId)
                        return null;
                    var target = await db.Projects.FirstOrDefaultAsync(item => item.Id == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision, true);
                }
            case ContentTargetKind.TaskDescription:
                {
                    var target = await db.Tasks.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.ContentRevision, true);
                }
            default:
                return null;
        }
    }

    public static void Apply(object target, ContentTargetKind kind, string payload, string changedByType, string changedById)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        switch (kind)
        {
            case ContentTargetKind.ContextSection:
                var section = (ContextSection)target;
                if (root.TryGetProperty("edits", out var edits))
                {
                    if (!ProposalMarkdownEditApplier.TryApply(
                            section.BodyMarkdown, edits, out var updatedBody, out var editError))
                        throw new ArgumentException(editError ?? "Markdown section edits could not be applied.");
                    section.Update(section.Title, updatedBody, changedByType, changedById);
                }
                else
                {
                    section.Update(Required(root, "title", 500), Required(root, "bodyMarkdown", 30_000),
                        changedByType, changedById);
                }
                break;
            case ContentTargetKind.Decision:
                ((Decision)target).UpdateContent(Required(root, "title", 200), Required(root, "context", 5_000),
                    Required(root, "decisionBody", 20_000), Optional(root, "consequences", 5_000));
                break;
            case ContentTargetKind.Constraint:
                ((Constraint)target).UpdateContent(Required(root, "body", 5_000), Optional(root, "scopePath", 1_000));
                break;
            case ContentTargetKind.Milestone:
                ((Milestone)target).Update(Required(root, "name", 200), Optional(root, "description", 5_000),
                    root.GetProperty("order").GetInt32());
                break;
            case ContentTargetKind.ProjectDescription:
                ((Project)target).RestoreDescriptionFromHistory(Optional(root, "description", 20_000));
                break;
            case ContentTargetKind.TaskDescription:
                ((TaskItem)target).RestoreContentFromHistory(Optional(root, "description", 20_000),
                    Optional(root, "reviewNotes", 20_000));
                break;
            default:
                throw new ArgumentException("This target kind does not support content proposals.");
        }
    }

    public static int GetRevision(object target) => target switch
    {
        ContextSection section => section.Revision,
        Decision decision => decision.Revision,
        Constraint constraint => constraint.Revision,
        Milestone milestone => milestone.Revision,
        Project project => project.Revision,
        TaskItem task => task.ContentRevision,
        _ => throw new ArgumentException("Unknown revisioned target.", nameof(target))
    };

    private static void Exact(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Proposal payload must be a JSON object.");
        var actual = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (actual.Count != names.Length || names.Any(name => !actual.Contains(name)))
            throw new ArgumentException("Proposal payload contains missing or unsupported fields.");
    }

    private static string Required(JsonElement root, string name, int maximum)
    {
        var property = root.GetProperty(name);
        if (property.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{name}' must be a string.");
        var value = property.GetString()!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum)
            throw new ArgumentException($"'{name}' must contain 1-{maximum} characters.");
        return value;
    }

    private static string? Optional(JsonElement root, string name, int maximum)
    {
        var property = root.GetProperty(name);
        if (property.ValueKind == JsonValueKind.Null)
            return null;
        if (property.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{name}' must be a string or null.");
        var value = property.GetString();
        if (value?.Length > maximum)
            throw new ArgumentException($"'{name}' must not exceed {maximum} characters.");
        return value;
    }

    public sealed record ProposalTarget(object Entity, int Revision, bool Reviewable);
}
