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
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>Untrusted content proposal submitted by a human or a task-bound Actor session.</summary>
public sealed record CreateProposalRequest(
    ContentTargetKind TargetKind,
    Guid TargetId,
    ProposalOperation Operation,
    int BaseRevision,
    string PayloadJson,
    string RationaleMarkdown,
    string IdempotencyKey);

public sealed record CreateProposalCommand(
    Guid ProjectId,
    CreateProposalRequest Request,
    ActorContext Actor,
    Guid? PipelineTaskId = null,
    Guid? SubtaskId = null,
    Guid? SessionId = null,
    string? PipelineRole = null) : ICommand<Result<ProposalDto>>;

/// <summary>
/// Creates revision-bound proposals. Agent submissions are accepted only from a live Actor
/// pipeline session whose persisted subtask profile has the knowledge-proposal grant.
/// </summary>
public sealed class CreateProposalHandler : ICommandHandler<CreateProposalCommand, Result<ProposalDto>>
{
    private static readonly string EmptyCreateBaseHash =
        Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant();

    private static readonly Regex SecretPattern = new(
        @"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|sk-[A-Za-z0-9_-]{24,}|bcn_[A-Za-z0-9_-]{24,}|bcd_[A-Za-z0-9_-]{24,})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;
    private readonly ContentWriter _contentWriter;
    private readonly TimeProvider _timeProvider;

    public CreateProposalHandler(
        IBeaconDbFactory dbFactory,
        IAuditWriter auditWriter,
        TimeProvider? timeProvider = null,
        ContentWriter? contentWriter = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _contentWriter = contentWriter ?? new ContentWriter();
    }

    public async Task<Result<ProposalDto>> HandleAsync(CreateProposalCommand command, CancellationToken ct = default)
    {
        if (command.ProjectId == Guid.Empty)
            return Result.Failure<ProposalDto>("ProjectId is required.");
        if (!Enum.IsDefined(command.Request.Operation) || !Enum.IsDefined(command.Request.TargetKind))
            return Result.Failure<ProposalDto>("Unknown proposal target or operation.");

        var isCreate = command.Request.Operation == ProposalOperation.Create;
        if (isCreate)
        {
            if (command.Request.TargetKind != ContentTargetKind.Milestone
                || command.Request.TargetId != Guid.Empty
                || command.Request.BaseRevision != 0)
                return Result.Failure<ProposalDto>(
                    "Create is supported for Milestone only; omit TargetId and use BaseRevision 0.");
            if (!ProposalContentValidation.TryValidateCreatePayload(
                    command.Request.TargetKind, command.Request.PayloadJson, out var createError))
                return Result.Failure<ProposalDto>(createError!);
        }
        else
        {
            if (command.Request.TargetId == Guid.Empty || command.Request.BaseRevision < 1)
                return Result.Failure<ProposalDto>("TargetId and a positive BaseRevision are required.");
            if (command.Request.Operation == ProposalOperation.Delete)
            {
                if (command.Request.TargetKind is not (ContentTargetKind.ContextSection
                    or ContentTargetKind.Decision
                    or ContentTargetKind.Constraint
                    or ContentTargetKind.Milestone))
                    return Result.Failure<ProposalDto>(
                        "Delete is supported only for ContextSection, Decision, Constraint and Milestone.");
                if (!ProposalContentValidation.TryValidateDeletePayload(command.Request.PayloadJson, out var deleteError))
                    return Result.Failure<ProposalDto>(deleteError!);
            }
            else if (command.Request.Operation == ProposalOperation.Update
                && command.Request.TargetKind != ContentTargetKind.RepoPatch
                && !ProposalContentValidation.TryValidatePayload(
                    command.Request.TargetKind, command.Request.PayloadJson, out var updateError))
            {
                return Result.Failure<ProposalDto>(updateError!);
            }
        }
        var normalizedIdempotencyKey = command.Request.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedIdempotencyKey)
            || normalizedIdempotencyKey.Length > Proposal.MaxIdempotencyKeyLength
            || normalizedIdempotencyKey.Any(char.IsControl))
            return Result.Failure<ProposalDto>("IdempotencyKey must contain 1-128 printable characters.");
        var normalizedRationale = command.Request.RationaleMarkdown?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedRationale)
            || normalizedRationale.Length > Proposal.MaxRationaleLength)
            return Result.Failure<ProposalDto>("RationaleMarkdown must contain 1-1000 characters.");
        if (!Enum.IsDefined(command.Request.TargetKind))
            return Result.Failure<ProposalDto>("Unknown proposal target kind.");
        if (SecretPattern.IsMatch(command.Request.PayloadJson)
            || SecretPattern.IsMatch(command.Request.RationaleMarkdown ?? string.Empty))
            return Result.Failure<ProposalDto>("Proposal content appears to contain a credential or private key. Remove secrets before submitting.");

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateDbContext();

        if (!await ProposalProjectAuthorization.CanSubmitAsync(
                db, command.Actor, command.ProjectId, McpToolNames.KnowledgePropose, ct))
            return Result.Forbidden<ProposalDto>(
                "An active project member or project-bound ContextRead Actor token is required to submit a proposal.");

        var author = await ResolveAuthorAsync(db, command, ct);
        if (!author.Success)
            return Result.Forbidden<ProposalDto>(author.Error ?? "The proposal author is not authorized.");

        if (command.Request.TargetKind == ContentTargetKind.RepoPatch)
        {
            if (command.Actor.IsHuman || command.Request.TargetId != command.ProjectId
                || !string.Equals(author.ProfileKey, "docs-writer", StringComparison.OrdinalIgnoreCase))
                return Result.Forbidden<ProposalDto>("RepoPatch is restricted to the project-bound docs-writer Actor profile.");

            var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
                item.Id == author.SubtaskId && item.TaskId == author.TaskId
                && item.ProjectId == command.ProjectId, ct);
            if (subtask is null)
                return Result.Forbidden<ProposalDto>("The docs-writer subtask no longer exists.");
            var profile = BuiltInAgentProfiles.Resolve(subtask.ProfileKey, subtask.ProfileSnapshotJson);
            if (profile is null || profile.PathPolicy != AgentProfilePathPolicy.Defaults
                || profile.DefaultPaths.Count == 0
                || subtask.AllowedPaths.Any(path => !BuiltInAgentProfiles.IsWithinDefaults(path, profile.DefaultPaths)))
                return Result.Forbidden<ProposalDto>("RepoPatch requires a valid docs-writer documentation-only path grant.");
            if (!RepoPatchValidation.TryValidate(command.Request.PayloadJson,
                    subtask.AllowedPaths.Count == 0 ? profile.DefaultPaths : subtask.AllowedPaths,
                    profile.DefaultPaths, out _, out var patchError))
                return Result.Failure<ProposalDto>(patchError ?? "RepoPatch failed validation.", ErrorKind.Validation);
        }

        var existingByKey = await db.Proposals.FirstOrDefaultAsync(
            proposal => proposal.ProjectId == command.ProjectId
                && proposal.IdempotencyKey == normalizedIdempotencyKey,
            ct);
        if (existingByKey is not null)
        {
            return await ReturnIdempotentResultAsync(
                db, existingByKey, command, author, normalizedRationale, ct);
        }

        ProposalContentValidation.ProposalTarget? target = null;
        string baseHash;
        var targetId = isCreate ? Guid.CreateVersion7() : command.Request.TargetId;
        if (isCreate)
        {
            baseHash = EmptyCreateBaseHash;
        }
        else if (command.Request.TargetKind == ContentTargetKind.RepoPatch)
        {
            if (command.Request.TargetId != command.ProjectId)
                return Result.Failure<ProposalDto>("RepoPatch TargetId must equal ProjectId.");
            var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
                item.Id == author.SubtaskId && item.ProjectId == command.ProjectId, ct);
            if (subtask is null)
                return Result.Forbidden<ProposalDto>("The docs-writer subtask no longer exists.");
            var profile = BuiltInAgentProfiles.Resolve(subtask.ProfileKey, subtask.ProfileSnapshotJson);
            if (profile is null)
                return Result.Forbidden<ProposalDto>("The docs-writer profile is unavailable.");
            if (!RepoPatchValidation.TryValidate(command.Request.PayloadJson,
                    subtask.AllowedPaths.Count == 0 ? profile.DefaultPaths : subtask.AllowedPaths,
                    profile.DefaultPaths, out var validatedPatch, out var patchError)
                || validatedPatch is null)
                return Result.Failure<ProposalDto>(patchError ?? "RepoPatch failed validation.", ErrorKind.Validation);
            baseHash = validatedPatch.BaseHash;
        }
        else
        {
            target = await ProposalContentValidation.LoadTargetAsync(
                db, command.ProjectId, command.Request.TargetKind, command.Request.TargetId, ct);
            if (target is null)
                return Result.Failure<ProposalDto>("The requested content target was not found.");
            if (!target.Reviewable)
                return Result.Failure<ProposalDto>("Only accepted or reviewed content can receive a new proposal.");

            var baseVersion = await db.ContentVersions.FirstOrDefaultAsync(version =>
                version.ProjectId == command.ProjectId
                && version.TargetKind == command.Request.TargetKind
                && version.TargetId == command.Request.TargetId
                && version.Revision == command.Request.BaseRevision, ct);
            if (baseVersion is null)
                return Result.Failure<ProposalDto>("The requested base revision does not exist.");

            baseHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseVersion.ContentJson))).ToLowerInvariant();
        }
        var project = await db.Projects.FirstOrDefaultAsync(project => project.Id == command.ProjectId, ct);
        if (project is null)
            return Result.Failure<ProposalDto>("Project not found.");
        var projectOrgId = project.OrgId;

        // Expire overdue rows before applying pending limits. Expiration is a durable
        // state transition with its own audit event, not merely a read-time filter.
        var overdue = await db.Proposals
            .Where(proposal => proposal.ProjectId == command.ProjectId
                && proposal.Status == ProposalStatus.Pending
                && proposal.ExpiresAt <= now)
            .OrderBy(proposal => proposal.ExpiresAt)
            .Take(500)
            .ToListAsync(ct);
        if (overdue.Count > 0)
        {
            var expiryActor = new ActorContext(ActorType.Worker, null, false, null, null,
                command.ProjectId, projectOrgId, ApiTokenCapability.None);
            foreach (var item in overdue)
            {
                if (!item.Expire(now))
                    continue;
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    expiryActor, "proposal.expired", "Proposal", item.Id.ToString("D"),
                    projectOrgId, command.ProjectId,
                    detailsJson: JsonSerializer.Serialize(new { newState = ProposalStatus.Expired.ToString() })));
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Failure<ProposalDto>(
                    "An overdue proposal changed while it was being expired. Retry the submission.",
                    ErrorKind.Conflict);
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                // Proposal quotas are project-wide/task-wide predicates. A serializable
                // transaction prevents concurrent submissions from both observing free capacity.
                await using var transaction = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);

                var currentProject = await db.Projects.FirstOrDefaultAsync(
                    item => item.Id == command.ProjectId, ct);
                if (currentProject is null)
                    return Result.Failure<ProposalDto>("Project not found.");

                // Recreate the domain object for every execution-strategy attempt. A
                // serializable retry must not reuse state mutated by the rolled-back attempt.
                Proposal proposal;
                try
                {
                    proposal = Proposal.Create(
                        command.ProjectId,
                        author.TaskId,
                        author.SubtaskId,
                        author.SessionId,
                        command.Request.TargetKind,
                        targetId,
                        command.Request.Operation,
                        command.Request.BaseRevision,
                        baseHash,
                        command.Request.PayloadJson,
                        normalizedRationale,
                        command.Actor.IsHuman ? ProposalAuthorKind.Human : ProposalAuthorKind.Agent,
                        command.Actor.IsHuman ? command.Actor.UserId : null,
                        command.Actor.IsApiToken ? command.Actor.TokenId : null,
                        author.ProfileKey,
                        author.Role,
                        normalizedIdempotencyKey,
                        now,
                        author.Model);
                }
                catch (ArgumentException exception)
                {
                    return Result.Failure<ProposalDto>(exception.Message);
                }

                var projectAutoApply = proposal.Status == ProposalStatus.Pending
                    && ProposalPolicyCatalog.CanAutoApply(proposal.TargetKind, proposal.Operation)
                    && ProposalPolicyCatalog.GetMode(
                        currentProject.ProposalPoliciesJson, proposal.TargetKind, proposal.Operation)
                        == ProposalDecisionMode.Auto;
                var autoAccepted = false;
                var autoApplyQueued = false;

                if (proposal.Status == ProposalStatus.Pending && proposal.TargetKind == ContentTargetKind.RepoPatch)
                {
                    var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
                        item.Id == proposal.SubtaskId && item.ProjectId == proposal.ProjectId, ct);
                    var profile = subtask is null
                        ? null
                        : BuiltInAgentProfiles.Resolve(subtask.ProfileKey, subtask.ProfileSnapshotJson);
                    var profileAutoApply = profile is not null
                        && Enum.TryParse<AgentProfileApplyPolicy>(profile.ApplyPolicy, true, out var applyPolicy)
                        && applyPolicy == AgentProfileApplyPolicy.Auto;
                    if (projectAutoApply && profileAutoApply)
                    {
                        var queued = await RepoPatchProposalWorkflow.QueueAsync(
                            db, proposal, null, command.Actor, _auditWriter, now,
                            requireProfileAuto: true, ct);
                        if (!queued.Success)
                            return Result.Failure<ProposalDto>(queued.Error ?? "RepoPatch could not be queued.", queued.Kind);
                        autoApplyQueued = true;
                    }
                }
                else if (proposal.Status == ProposalStatus.Pending
                    && proposal.Operation != ProposalOperation.Create)
                {
                    var latestTarget = await ProposalContentValidation.LoadTargetAsync(
                        db, command.ProjectId, command.Request.TargetKind, command.Request.TargetId, ct);
                    if (latestTarget is null)
                        proposal.MarkConflicted(null, "TargetMissing", now);
                    else if (!latestTarget.Reviewable)
                        proposal.MarkConflicted(latestTarget.Revision, "TargetNoLongerReviewable", now);
                    else if (latestTarget.Revision != proposal.BaseRevision)
                        proposal.MarkConflicted(latestTarget.Revision, "BaseRevisionChanged", now);
                    else if (projectAutoApply)
                    {
                        var attribution = ContentAttribution.FromActor(
                            command.Actor, author.SubtaskId?.ToString("D"));
                        var changedByType = attribution.Type
                            ?? (command.Actor.IsHuman ? "Human" : "ApiToken");
                        var changedById = attribution.Id
                            ?? command.Actor.UserId?.ToString("D")
                            ?? command.Actor.TokenId?.ToString("D")
                            ?? string.Empty;

                        try
                        {
                            ProposalContentValidation.Apply(
                                latestTarget.Entity, proposal.TargetKind,
                                command.Request.PayloadJson, changedByType, changedById);
                        }
                        catch (ArgumentException exception)
                        {
                            return Result.Failure<ProposalDto>(exception.Message);
                        }
                        catch (InvalidOperationException exception)
                        {
                            return Result.Failure<ProposalDto>(exception.Message);
                        }

                        var appliedRevision = ProposalContentValidation.GetRevision(latestTarget.Entity);
                        if (appliedRevision != latestTarget.Revision)
                            _contentWriter.AddVersion(
                                db, latestTarget.Entity, changedByType, changedById,
                                proposalId: proposal.Id);

                        proposal.AutoAccept(appliedRevision, command.Request.PayloadJson, now);
                        StageAudit(db, command.Actor, proposal, projectOrgId, "proposal.auto_accepted", ProposalStatus.Accepted);
                        autoAccepted = true;
                    }
                }

                // A newer proposal from the same Actor supersedes its previous pending
                // proposal even when the new proposal was accepted by an Auto policy.
                if (proposal.Operation != ProposalOperation.Create
                    && (proposal.Status == ProposalStatus.Pending || autoAccepted || autoApplyQueued)
                    && author.SubtaskId is { } sourceSubtask)
                {
                    var previous = await db.Proposals
                        .Where(existing => existing.ProjectId == command.ProjectId
                            && existing.SubtaskId == sourceSubtask
                            && existing.TargetKind == command.Request.TargetKind
                            && existing.TargetId == command.Request.TargetId
                            && existing.Status == ProposalStatus.Pending)
                        .ToListAsync(ct);
                    foreach (var item in previous)
                    {
                        item.Supersede(proposal.Id, now);
                        StageAudit(db, command.Actor, item, projectOrgId, "proposal.superseded", ProposalStatus.Superseded);
                    }
                    if (previous.Count > 0)
                        await db.SaveChangesAsync(ct);
                }

                // Only proposals that remain Pending consume quota. Superseded rows have
                // already been persisted within this transaction, so a replacement does not
                // consume an additional slot. Conflicted, Accepted and Applying proposals do
                // not count against the pending-work budget.
                if (proposal.Status == ProposalStatus.Pending)
                {
                    var pendingInProject = await db.Proposals.CountAsync(
                        item => item.ProjectId == command.ProjectId
                            && item.Status == ProposalStatus.Pending
                            && item.ExpiresAt > now, ct);
                    if (pendingInProject >= 200)
                        return Result.Failure<ProposalDto>(
                            "The project has reached the limit of 200 pending proposals.");

                    if (author.TaskId is { } taskId)
                    {
                        var pendingForTask = await db.Proposals.CountAsync(
                            item => item.ProjectId == command.ProjectId
                                && item.TaskId == taskId
                                && item.Status == ProposalStatus.Pending
                                && item.ExpiresAt > now, ct);
                        if (pendingForTask >= 50)
                            return Result.Failure<ProposalDto>(
                                "The task has reached the limit of 50 pending proposals.");
                    }
                }

                db.Proposals.Add(proposal);
                StageAudit(db, command.Actor, proposal, projectOrgId, "proposal.created", proposal.Status);
                if (proposal.Status == ProposalStatus.Conflicted)
                    StageAudit(db, command.Actor, proposal, projectOrgId, "proposal.conflicted", ProposalStatus.Conflicted);
                await CustomerAttentionStager.StageProposalTransitionAsync(db, proposal, projectOrgId, now, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Result.Ok(Map(proposal));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return await ResolveConcurrentSubmissionAsync(command, author, normalizedRationale, normalizedIdempotencyKey, ct);
        }
        catch (DbUpdateException)
        {
            return await ResolveConcurrentSubmissionAsync(command, author, normalizedRationale, normalizedIdempotencyKey, ct);
        }
    }

    private async Task<Result<ProposalDto>> ResolveConcurrentSubmissionAsync(
        CreateProposalCommand command,
        ProposalAuthorScope author,
        string normalizedRationale,
        string normalizedIdempotencyKey,
        CancellationToken ct)
    {
        await using var verify = _dbFactory.CreateDbContext();
        var existing = await verify.Proposals.FirstOrDefaultAsync(proposal =>
            proposal.ProjectId == command.ProjectId
            && proposal.IdempotencyKey == normalizedIdempotencyKey, ct);
        if (existing is not null)
        {
            var idempotent = await ReturnIdempotentResultAsync(
                verify, existing, command, author, normalizedRationale, ct);
            if (idempotent.Success || idempotent.Kind != ErrorKind.Conflict)
                return idempotent;
        }

        return Result.Failure<ProposalDto>(
            "The proposal could not be saved because another request changed the same proposal scope. Refresh and retry.",
            ErrorKind.Conflict);
    }

    private async Task<Result<ProposalDto>> ReturnIdempotentResultAsync(
        IBeaconDb db,
        Proposal existing,
        CreateProposalCommand command,
        ProposalAuthorScope author,
        string normalizedRationale,
        CancellationToken ct)
    {
        if (!SameRequest(
                existing,
                command.Request with { RationaleMarkdown = normalizedRationale },
                command.Actor,
                author.TaskId,
                author.SubtaskId,
                author.SessionId))
            return Result.Failure<ProposalDto>(
                "IdempotencyKey has already been used for a different proposal.",
                ErrorKind.Conflict);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (existing.Expire(now))
        {
            var orgId = await AcceptProposalHandler.GetOrgIdAsync(db, command.ProjectId, ct);
            if (orgId is null)
                return Result.Failure<ProposalDto>("Project not found.");

            var systemActor = new ActorContext(
                ActorType.Worker, null, false, null, null,
                command.ProjectId, orgId, ApiTokenCapability.None);
            _auditWriter.Stage(db, AuditEventFactory.ForActor(
                systemActor,
                "proposal.expired",
                "Proposal",
                existing.Id.ToString("D"),
                orgId.Value,
                command.ProjectId,
                detailsJson: JsonSerializer.Serialize(new
                {
                    newState = ProposalStatus.Expired.ToString()
                })));

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return Result.Failure<ProposalDto>(
                    "The proposal changed while its expiry was being recorded. Refresh and retry.",
                    ErrorKind.Conflict);
            }
        }

        return Result.Ok(Map(existing));
    }

    private async Task<ProposalAuthorScope> ResolveAuthorAsync(
        IBeaconDb db,
        CreateProposalCommand command,
        CancellationToken ct)
    {
        if (command.Actor.IsHuman)
        {
            if (command.Actor.UserId is null || command.SubtaskId is not null || command.SessionId is not null)
                return ProposalAuthorScope.Forbidden("Human proposals cannot impersonate a pipeline session.");
            return ProposalAuthorScope.Human;
        }

        if (!command.Actor.IsApiToken
            || command.Actor.TokenId is null
            || command.PipelineRole != PipelineRole.Actor.ToString()
            || command.PipelineTaskId is null
            || command.SubtaskId is null
            || command.SessionId is null)
            return ProposalAuthorScope.Forbidden("An agent proposal must originate from a task-bound Actor session.");

        var subtask = await db.Subtasks.FirstOrDefaultAsync(item =>
            item.Id == command.SubtaskId.Value
            && item.TaskId == command.PipelineTaskId.Value
            && item.ProjectId == command.ProjectId
            && item.Status == SubtaskStatus.InProgress, ct);
        if (subtask is null
            || subtask.ProfileKey is not ("knowledge-curator" or "docs-writer")
            || !subtask.AllowedMcpTools.Contains(McpToolNames.KnowledgePropose, StringComparer.Ordinal))
            return ProposalAuthorScope.Forbidden("The active subtask profile is not granted knowledge proposal access.");

        if (string.Equals(subtask.ProfileKey, "docs-writer", StringComparison.OrdinalIgnoreCase))
        {
            if (command.Request.TargetKind != ContentTargetKind.RepoPatch
                || command.Request.Operation != ProposalOperation.Update)
                return ProposalAuthorScope.Forbidden(
                    "The docs-writer profile can submit RepoPatch Update proposals only.");

            var profile = BuiltInAgentProfiles.Resolve(subtask.ProfileKey, subtask.ProfileSnapshotJson);
            if (profile is null || profile.PathPolicy != AgentProfilePathPolicy.Defaults
                || profile.DefaultPaths.Count == 0)
                return ProposalAuthorScope.Forbidden("The docs-writer profile has no safe documentation path grant.");
            var paths = subtask.AllowedPaths.Count == 0 ? profile.DefaultPaths : subtask.AllowedPaths;
            if (paths.Any(path => !BuiltInAgentProfiles.IsWithinDefaults(path, profile.DefaultPaths)))
                return ProposalAuthorScope.Forbidden("The docs-writer subtask exceeds its documentation-only path grant.");
        }

        var session = await db.PipelineSessions.FirstOrDefaultAsync(item =>
            item.Id == command.SessionId.Value
            && item.ProjectId == command.ProjectId
            && item.TaskId == command.PipelineTaskId.Value
            && item.SubtaskId == command.SubtaskId.Value
            && item.Role == PipelineRole.Actor
            && item.Status == SessionStatus.Active, ct);
        if (session is null)
            return ProposalAuthorScope.Forbidden("The Actor pipeline session is no longer active.");

        string? authorModel = null;
        if (session.ModelBackendId is { } modelBackendId && command.Actor.UserId is { } modelOwnerId)
        {
            var model = await db.LocalModelBackends
                .Where(candidate => candidate.Id == modelBackendId && candidate.UserId == modelOwnerId)
                .Select(candidate => new
                {
                    candidate.BackendType,
                    candidate.Name,
                    candidate.ProviderModelId
                })
                .FirstOrDefaultAsync(ct);
            if (model is not null)
                authorModel = ChatModelSelection.ResolveBackendModelId(
                    model.BackendType, model.Name, model.ProviderModelId);
        }

        var taskExists = await db.Tasks.AnyAsync(task =>
            task.Id == command.PipelineTaskId.Value && task.ProjectId == command.ProjectId, ct);
        if (!taskExists)
            return ProposalAuthorScope.Forbidden("The Actor task does not belong to this project.");

        return new ProposalAuthorScope(true, command.PipelineTaskId, command.SubtaskId, command.SessionId,
            subtask.ProfileKey, PipelineRole.Actor.ToString(), authorModel, null);
    }

    private static bool SameRequest(
        Proposal existing,
        CreateProposalRequest request,
        ActorContext actor,
        Guid? taskId,
        Guid? subtaskId,
        Guid? sessionId) =>
        existing.TargetKind == request.TargetKind
        && (request.Operation == ProposalOperation.Create || existing.TargetId == request.TargetId)
        && existing.Operation == request.Operation
        && existing.BaseRevision == request.BaseRevision
        && existing.PayloadJson == request.PayloadJson
        && existing.RationaleMarkdown == request.RationaleMarkdown
        && existing.AuthorKind == (actor.IsHuman ? ProposalAuthorKind.Human : ProposalAuthorKind.Agent)
        && existing.AuthorUserId == (actor.IsHuman ? actor.UserId : null)
        && existing.AuthorTokenId == (actor.IsApiToken ? actor.TokenId : null)
        && existing.TaskId == taskId
        && existing.SubtaskId == subtaskId
        && existing.SessionId == sessionId;

    private void StageAudit(
        IBeaconDb db,
        ActorContext actor,
        Proposal proposal,
        Guid orgId,
        string action,
        ProposalStatus status)
    {
        var audit = AuditEventFactory.ForActor(
            actor,
            action,
            "Proposal",
            proposal.Id.ToString("D"),
            orgId,
            proposal.ProjectId,
            detailsJson: JsonSerializer.Serialize(new { newState = status.ToString() }));
        _auditWriter.Stage(db, audit);
    }

    private sealed record ProposalAuthorScope(
        bool Success,
        Guid? TaskId,
        Guid? SubtaskId,
        Guid? SessionId,
        string? ProfileKey,
        string? Role,
        string? Model,
        string? Error)
    {
        public static ProposalAuthorScope Human => new(true, null, null, null, null, "Human", null, null);
        public static ProposalAuthorScope Forbidden(string reason) => new(false, null, null, null, null, null, null, reason);
    }

    private static ProposalDto Map(Proposal proposal) => ProposalMapper.Map(proposal);
}
