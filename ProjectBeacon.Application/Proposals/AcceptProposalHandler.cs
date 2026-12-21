namespace ProjectBeacon.Application.Proposals;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Attention;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Roadmap;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record AcceptProposalCommand(
    Guid ProjectId,
    Guid ProposalId,
    ActorContext Actor,
    string? AcceptedPayloadJson = null);

/// <summary>Human-only decisions over a proposal Inbox.</summary>
public sealed class AcceptProposalHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter _auditWriter;
    private readonly ContentWriter _contentWriter;
    private readonly TimeProvider _timeProvider;
    private readonly PipelineActorQueueDispatcher? _plannerDispatcher;

    public AcceptProposalHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter auditWriter,
        ContentWriter contentWriter,
        TimeProvider? timeProvider = null,
        PipelineActorQueueDispatcher? plannerDispatcher = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
        _contentWriter = contentWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _plannerDispatcher = plannerDispatcher;
    }

    public async Task<Result<ProposalDto>> HandleAsync(AcceptProposalCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is null)
            return Result.Forbidden<ProposalDto>("Only a human can accept a proposal.");

        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        var decisionTaskId = (Guid?)null;
        var decisionCommitted = false;
        try
        {
            var result = await strategy.ExecuteAsync(async () =>
            {
                // Reset captured state on every execution-strategy retry. Only a newly
                // committed transition may trigger a Planner wake-up.
                decisionTaskId = null;
                decisionCommitted = false;
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                if (!await ProposalProjectAuthorization.CanWriteAsync(db, command.Actor, command.ProjectId, ct))
                    return Result.Forbidden<ProposalDto>("Project membership is required to accept a proposal.");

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
                            "Only a project or organization Owner/Admin can approve this proposal target and operation.");
                }

                if (proposal.Status == ProposalStatus.Accepted)
                {
                    await transaction.CommitAsync(ct);
                    return Result.Ok(ProposalMapper.Map(proposal));
                }
                if (proposal.Status == ProposalStatus.Applying
                    && proposal.TargetKind == ContentTargetKind.RepoPatch
                    && proposal.ApplyCommandId is { } applyCommandId)
                {
                    var existingCommand = await db.WorkstationCommands.IgnoreQueryFilters()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(item => item.Id == applyCommandId
                            && item.ProjectId == proposal.ProjectId
                            && item.Kind == WorkstationCommandKind.ApplyProposalPatch
                            && (item.Status == WorkstationCommandStatus.Pending
                                || item.Status == WorkstationCommandStatus.Running), ct);
                    if (existingCommand is null)
                        return Result.Failure<ProposalDto>(
                            "The RepoPatch apply command is no longer pending or running. Refresh the proposal state.",
                            ErrorKind.Conflict);

                    // The first approval and command were committed in one transaction.
                    // A retried approval must return that same Applying state, not enqueue
                    // a second workstation command or report a false rejection.
                    await transaction.CommitAsync(ct);
                    return Result.Ok(ProposalMapper.Map(proposal));
                }
                if (proposal.Status != ProposalStatus.Pending)
                    return Result.Failure<ProposalDto>($"Proposal cannot be accepted in status {proposal.Status}.");

                var now = _timeProvider.GetUtcNow().UtcDateTime;
                var orgId = await GetOrgIdAsync(db, proposal.ProjectId, ct);
                if (orgId is null)
                    return Result.Failure<ProposalDto>("Project not found.");

                if (proposal.Expire(now))
                {
                    StageAudit(db, command.Actor, proposal, orgId.Value, "proposal.expired", ProposalStatus.Expired);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return Result.Failure<ProposalDto>("Proposal has expired.", ErrorKind.Conflict);
                }

                if (proposal.Operation == ProposalOperation.Create)
                {
                    if (proposal.TargetKind != ContentTargetKind.Milestone)
                        return Result.Failure<ProposalDto>("Create is supported for Milestone only.");
                    var createPayload = command.AcceptedPayloadJson ?? proposal.PayloadJson;
                    if (!ProposalContentValidation.TryValidateCreatePayload(
                            proposal.TargetKind, createPayload, out var createError))
                        return Result.Failure<ProposalDto>(createError!);
                    if (await db.Milestones.AnyAsync(item =>
                            item.Id == proposal.TargetId && item.ProjectId == proposal.ProjectId, ct))
                        return Result.Failure<ProposalDto>(
                            "The reserved milestone id is already in use.", ErrorKind.Conflict);

                    using var createDocument = JsonDocument.Parse(createPayload);
                    var createRoot = createDocument.RootElement;
                    var milestone = Milestone.CreateWithId(
                        proposal.TargetId,
                        createRoot.GetProperty("name").GetString()!,
                        createRoot.GetProperty("description").ValueKind == JsonValueKind.Null
                            ? null
                            : createRoot.GetProperty("description").GetString(),
                        proposal.ProjectId,
                        createRoot.GetProperty("order").GetInt32());
                    db.Milestones.Add(milestone);
                    _contentWriter.AddVersion(
                        db, milestone,
                        "Human", command.Actor.UserId.Value.ToString("D"),
                        proposalId: proposal.Id);
                    proposal.Accept(
                        command.Actor.UserId.Value,
                        milestone.Revision,
                        command.AcceptedPayloadJson,
                        now);
                    StageAudit(db, command.Actor, proposal, orgId.Value,
                        "proposal.accepted", ProposalStatus.Accepted);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    decisionTaskId = proposal.TaskId;
                    decisionCommitted = true;
                    return Result.Ok(ProposalMapper.Map(proposal));
                }

                if (proposal.TargetKind == ContentTargetKind.RepoPatch)
                {
                    if (command.AcceptedPayloadJson is not null
                        && !string.Equals(command.AcceptedPayloadJson, proposal.PayloadJson, StringComparison.Ordinal))
                        return Result.Failure<ProposalDto>(
                            "RepoPatch payloads are immutable during approval. Reject and resubmit a corrected patch.",
                            ErrorKind.Validation);

                    var queued = await RepoPatchProposalWorkflow.QueueAsync(
                        db, proposal, command.Actor.UserId, command.Actor, _auditWriter, now,
                        requireProfileAuto: false, ct);
                    if (!queued.Success)
                        return Result.Failure<ProposalDto>(
                            queued.Error ?? "RepoPatch could not be queued.",
                            queued.Kind);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return Result.Ok(ProposalMapper.Map(proposal));
                }

                var payload = command.AcceptedPayloadJson ?? proposal.PayloadJson;
                if (proposal.Operation == ProposalOperation.Delete)
                {
                    if (command.AcceptedPayloadJson is not null)
                        return Result.Failure<ProposalDto>(
                            "Delete proposals cannot be edited during approval.",
                            ErrorKind.Validation);
                    if (!ProposalContentValidation.TryValidateDeletePayload(payload, out var deleteError))
                        return Result.Failure<ProposalDto>(deleteError!);
                }
                else if (!ProposalContentValidation.TryValidatePayload(
                    proposal.TargetKind, payload, out var validationError))
                {
                    return Result.Failure<ProposalDto>(validationError!);
                }

                var target = await ProposalContentValidation.LoadTargetAsync(
                    db, proposal.ProjectId, proposal.TargetKind, proposal.TargetId, ct);
                if (target is null)
                    return await MarkConflictAsync(db, transaction, proposal, command.Actor, orgId.Value,
                        null, "TargetMissing", now, ct);
                if (!target.Reviewable)
                    return await MarkConflictAsync(db, transaction, proposal, command.Actor, orgId.Value,
                        target.Revision, "TargetNoLongerReviewable", now, ct);
                if (target.Revision != proposal.BaseRevision)
                    return await MarkConflictAsync(db, transaction, proposal, command.Actor, orgId.Value,
                        target.Revision, "BaseRevisionChanged", now, ct);

                var baseVersion = await db.ContentVersions.FirstOrDefaultAsync(version =>
                    version.ProjectId == proposal.ProjectId
                    && version.TargetKind == proposal.TargetKind
                    && version.TargetId == proposal.TargetId
                    && version.Revision == proposal.BaseRevision, ct);
                if (baseVersion is null)
                    return await MarkConflictAsync(db, transaction, proposal, command.Actor, orgId.Value,
                        target.Revision, "BaseSnapshotMissing", now, ct);

                var currentBaseHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseVersion.ContentJson))).ToLowerInvariant();
                if (!string.Equals(currentBaseHash, proposal.BaseHash, StringComparison.Ordinal))
                    return await MarkConflictAsync(db, transaction, proposal, command.Actor, orgId.Value,
                        target.Revision, "BaseSnapshotChanged", now, ct);

                var attribution = ContentAttribution.FromActor(command.Actor);
                var changedByType = attribution.Type ?? "Human";
                var changedById = attribution.Id ?? command.Actor.UserId.Value.ToString("D");
                try
                {
                    if (proposal.Operation == ProposalOperation.Delete)
                    {
                        switch (target.Entity)
                        {
                            case ContextSection section:
                                section.Delete();
                                _contentWriter.AddVersion(
                                    db, section, changedByType, changedById,
                                    deleted: true, proposalId: proposal.Id);
                                db.ContextSections.Remove(section);
                                break;
                            case Milestone milestone:
                                {
                                    var linkedTaskIds = await db.Tasks
                                        .Where(task => task.ProjectId == proposal.ProjectId
                                            && task.MilestoneId == milestone.Id)
                                        .Select(task => task.Id)
                                        .ToArrayAsync(ct);
                                    milestone.Delete();
                                    _contentWriter.AddVersion(
                                        db, milestone, changedByType, changedById,
                                        deleted: true,
                                        proposalId: proposal.Id,
                                        milestoneTaskIds: linkedTaskIds);
                                    db.Milestones.Remove(milestone);
                                    break;
                                }
                            case Decision decision:
                                decision.Deprecate();
                                _contentWriter.AddVersion(
                                    db, decision, changedByType, changedById,
                                    proposalId: proposal.Id);
                                break;
                            case Constraint constraint:
                                constraint.Reject();
                                _contentWriter.AddVersion(
                                    db, constraint, changedByType, changedById,
                                    proposalId: proposal.Id);
                                break;
                            default:
                                return Result.Failure<ProposalDto>(
                                    "This content target does not support Delete proposals.");
                        }
                    }
                    else
                    {
                        ProposalContentValidation.Apply(
                            target.Entity, proposal.TargetKind, payload, changedByType, changedById);
                    }
                }
                catch (ArgumentException exception)
                {
                    return Result.Failure<ProposalDto>(exception.Message);
                }
                catch (InvalidOperationException exception)
                {
                    return Result.Failure<ProposalDto>(exception.Message);
                }

                var appliedRevision = ProposalContentValidation.GetRevision(target.Entity);
                if (proposal.Operation != ProposalOperation.Delete && appliedRevision != target.Revision)
                {
                    var milestoneTaskIds = target.Entity is Milestone milestoneTarget
                        ? await db.Tasks
                            .Where(task => task.ProjectId == proposal.ProjectId
                                && task.MilestoneId == milestoneTarget.Id)
                            .Select(task => task.Id)
                            .ToArrayAsync(ct)
                        : null;
                    _contentWriter.AddVersion(
                        db, target.Entity, changedByType, changedById,
                        proposalId: proposal.Id,
                        milestoneTaskIds: milestoneTaskIds);
                }

                proposal.Accept(command.Actor.UserId.Value, appliedRevision,
                    proposal.Operation == ProposalOperation.Delete ? null : command.AcceptedPayloadJson,
                    now);
                StageAudit(db, command.Actor, proposal, orgId.Value, "proposal.accepted", ProposalStatus.Accepted);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                decisionTaskId = proposal.TaskId;
                decisionCommitted = true;
                return Result.Ok(ProposalMapper.Map(proposal));
            });

            if (decisionCommitted && decisionTaskId is { } taskId && _plannerDispatcher is not null)
                await _plannerDispatcher.DispatchNextAsync(taskId, ct);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            await using var verify = _dbFactory.CreateDbContext();
            var accepted = await verify.Proposals.FirstOrDefaultAsync(
                item => item.Id == command.ProposalId && item.ProjectId == command.ProjectId, ct);
            if (accepted?.Status == ProposalStatus.Accepted)
                return Result.Ok(ProposalMapper.Map(accepted));
            return Result.Failure<ProposalDto>("The proposal or its target changed while it was being accepted. Refresh and retry.", ErrorKind.Conflict);
        }
        catch (DbUpdateException)
        {
            return Result.Failure<ProposalDto>("The proposal could not be applied atomically. No change was committed.", ErrorKind.Conflict);
        }
    }

    private async Task<Result<ProposalDto>> MarkConflictAsync(
        IBeaconDb db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        Proposal proposal,
        ActorContext actor,
        Guid orgId,
        int? actualRevision,
        string reason,
        DateTime now,
        CancellationToken ct)
    {
        proposal.MarkConflicted(actualRevision, reason, now);
        StageAudit(db, actor, proposal, orgId, "proposal.conflicted", ProposalStatus.Conflicted);
        await CustomerAttentionStager.StageProposalTransitionAsync(db, proposal, orgId, now, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result.Failure<ProposalDto>(
            $"Proposal is conflicted ({reason}); current revision is {actualRevision?.ToString() ?? "missing"}.",
            ErrorKind.Conflict);
    }

    private void StageAudit(IBeaconDb db, ActorContext actor, Proposal proposal, Guid orgId, string action, ProposalStatus status)
    {
        var audit = AuditEventFactory.ForActor(actor, action, "Proposal", proposal.Id.ToString("D"),
            orgId, proposal.ProjectId,
            detailsJson: JsonSerializer.Serialize(new { newState = status.ToString() }));
        _auditWriter.Stage(db, audit);
    }

    internal static async Task<Guid?> GetOrgIdAsync(IBeaconDb db, Guid projectId, CancellationToken ct) =>
        await db.Projects.Where(project => project.Id == projectId)
            .Select(project => (Guid?)project.OrgId).FirstOrDefaultAsync(ct);
}
