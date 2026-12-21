namespace ProjectBeacon.Application.Proposals;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Content;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record ListProposalsQuery(
    Guid ProjectId,
    ProposalStatus? Status = null,
    Guid? TaskId = null,
    int Limit = 100,
    int Offset = 0,
    DateTime? BeforeCreatedAt = null,
    Guid? BeforeId = null);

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
