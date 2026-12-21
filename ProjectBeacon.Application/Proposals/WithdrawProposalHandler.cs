namespace ProjectBeacon.Application.Proposals;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Common;
using Domain.Entities.Content;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record WithdrawProposalCommand(
    Guid ProjectId,
    Guid ProposalId,
    ActorContext Actor,
    Guid? PipelineTaskId = null,
    Guid? SubtaskId = null,
    Guid? SessionId = null,
    string? PipelineRole = null);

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
