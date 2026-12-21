namespace ProjectBeacon.Application.Proposals;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Content;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record RejectProposalCommand(
    Guid ProjectId,
    Guid ProposalId,
    ActorContext Actor,
    string? DecisionNote = null);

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
