namespace ProjectBeacon.Application.Tasks;

using Application.Common;
using Application.Authorization;
using Application.Audit;
using Application.Devices;
using Application.Releases;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Finishes a task as done, failed, skipped, or partial, including review-proof and actor-access checks.
/// Guarded finishes (done, failed) are compare-and-swapped on StateRevision: exactly one
/// rival wins, and a loser that cannot prove its effect is already in place gets
/// ErrorKind.Conflict (409) with no side effects. The state write and the "Work finished"
/// comment commit in one short transaction; a comment-insert or commit failure rolls the
/// whole operation back, so no partial state survives.
/// </summary>
public class FinishWorkHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public FinishWorkHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null, null)
    {
    }

    public FinishWorkHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization, null)
    {
    }

    public FinishWorkHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter auditWriter)
        : this(dbFactory, new ContentWriter(), authorization, auditWriter)
    {
    }

    public FinishWorkHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null, null)
    {
    }

    public FinishWorkHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
        _auditWriter = auditWriter;
    }

    /// <summary>
    /// <c>done</c> requires a review run id for a run of this task that is not failed and is check proof, plus review notes or output. Unfixed regressions block done.
    /// Authorization always uses the required server-resolved ActorContext. Internal Worker callers
    /// must supply the separate WorkerToken value; neither value is derived from request ActorId.
    /// </summary>
    public async Task<Result> HandleAsync(FinishWorkCommand command, CancellationToken ct = default)
    {
        if (!Guid.TryParse(command.Request.TaskId, out var taskId))
            return Result.Failure("Invalid task ID format.");

        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);

        if (task is null)
        {
            // A project-bound API token cannot distinguish a nonexistent task from a
            // task hidden by its tenant scope. Return the same authorization denial for
            // every out-of-scope identifier rather than exposing it as a validation error.
            return command.Actor.IsApiToken
                ? Result.Forbidden("The task is outside the API token's bound project.")
                : Result.Failure("Task not found.", ErrorKind.NotFound);
        }

        var permission = command.Actor.IsWorker
            ? WorkerHasAccess(command.WorkerToken)
                ? Result.Ok()
                : Result.Forbidden()
            : await _authorization.CanAsync(
                db, command.Actor, ResourceType.Work, AuthAction.Execute,
                projectId: task.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure(permission);

        Guid? orgId = null;
        if (_auditWriter is not null)
        {
            orgId = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.Id == task.ProjectId)
                .Select(project => (Guid?)project.OrgId)
                .FirstOrDefaultAsync(ct);
            if (orgId is null)
                return Result.Failure("Task project not found.", ErrorKind.NotFound);
        }

        var resultType = command.Request.Result.ToLowerInvariant();
        var expectedStatus = task.Status;
        var expectedRevision = task.StateRevision;
        var expectedContentRevision = task.ContentRevision;
        var guardedTransition = resultType is "done" or "failed" or "error";
        var failedNote = resultType is "failed" or "error"
            ? "Failed: " + (command.Request.Output ?? "No output provided")
            : null;
        // One short transaction: the state write and its "Work finished" comment commit
        // together, so a winning finish never leaves the row changed without the comment.
        // The whole transaction sits inside the execution strategy: the production Npgsql
        // options enable retrying, which does not support user-initiated transactions
        // started outside a strategy (the ClaimTaskHandler pattern).
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await strategy.ExecuteAsync(async () =>
        {
            attempt++;
            // The project lock and scope guard must be inside the same transaction as the
            // finish operation. This serializes Actor/Reviewer completion with ReleasePrepare
            // and prevents a stale pre-lock task read from bypassing a newly pinned Release.
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, task.ProjectId, ct))
                return Result.Failure("Task not found.", ErrorKind.NotFound);

            var live = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == taskId, ct);
            if (live is null)
                return Result.Failure("Task not found.", ErrorKind.NotFound);
            if (live.ProjectId != task.ProjectId)
                return Result.Failure("Task project changed while finishing; retry.", ErrorKind.Conflict);

            // Revalidate membership, token scope and organization lifecycle after the
            // project lock. A revocation racing with the initial preflight must not
            // authorize a write that starts after the project has been locked.
            var livePermission = command.Actor.IsWorker
                ? WorkerHasAccess(command.WorkerToken)
                    ? Result.Ok()
                    : Result.Forbidden()
                : await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Work, AuthAction.Execute,
                    projectId: live.ProjectId, ct: ct);
            if (!livePermission.Success)
                return Result.Failure(livePermission);

            if (_auditWriter is not null)
            {
                orgId = await db.Projects.IgnoreQueryFilters()
                    .Where(project => project.Id == live.ProjectId)
                    .Select(project => (Guid?)project.OrgId)
                    .FirstOrDefaultAsync(ct);
                if (orgId is null)
                    return Result.Failure("Task project not found.", ErrorKind.NotFound);
            }

            var milestoneBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, live.ProjectId, [live.MilestoneId], ct);
            if (milestoneBlock is not null)
                return Result.Failure(milestoneBlock, ErrorKind.Conflict);

            if (attempt == 1)
            {
                // Refresh the entity snapshot after the project lock, but deliberately keep
                // the original request's compare-and-swap baseline. A rival may have committed
                // after the handler's initial read but before this lock was acquired.
                task = live;
            }
            else
            {
                // A transient failure rolls the attempt back and re-enters this lambda.
                // If the effect is already in place, return an idempotent result; otherwise
                // keep the original committed baseline so the guarded CAS still detects rivals.
                if (guardedTransition
                    && (resultType == "done"
                        ? live.Status == TaskItemStatus.Done
                        : live.Status == TaskItemStatus.Todo && HasNote(live.Description, failedNote!)))
                    return Result.Ok();
                task = live;
            }

            switch (resultType)
            {
                case "done":
                    if (command.Request.Review is { } review
                        && review.RegressionsFound > review.RegressionsFixed)
                        return Result.Failure("Unfixed regressions remain; cannot mark done.");

                    if (command.Request.ReviewRunId is null)
                        return Result.Failure("done requires a completed review run.");

                    var reviewRun = await FindReviewRun(db, taskId, command.Request, ct);
                    if (reviewRun is null)
                        return Result.Failure("Review run not found.");
                    if (reviewRun.Status == ReviewRunStatus.Failed)
                        return Result.Failure("Review run did not pass.");
                    if (!reviewRun.IsCheckProof())
                        return Result.Failure("Review run is not check proof.");

                    var notes = command.Request.Review is null
                        ? (command.Request.Output ?? "").Trim()
                        : FormatReview(command.Request.Review, command.Request.Output);
                    if (string.IsNullOrWhiteSpace(notes))
                        return Result.Failure("done requires review notes or output.");
                    if (task.Status == TaskItemStatus.Done)
                        return Result.Ok();
                    try
                    {
                        task.SetReviewNotes(notes);
                        if (task.Status == TaskItemStatus.Todo)
                            task.MoveToNextStatus();
                        if (task.Status == TaskItemStatus.InProgress)
                            task.MoveToNextStatus();
                        if (task.Status != TaskItemStatus.Done)
                            return Result.Failure("Cannot complete task: status is not Done.");
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Result.Failure($"Cannot complete task: {ex.Message}");
                    }
                    break;

                case "failed":
                case "error":
                    // Sequential replay: the report's effect (Todo + this exact note) is already
                    // in place, so a repeat must not append the note or comment again.
                    if (task.Status == TaskItemStatus.Todo && HasNote(task.Description, failedNote!))
                        return Result.Ok();
                    task.ResetToTodo();
                    task.AppendDescription(failedNote!);
                    break;

                case "skipped":
                case "partial":
                    {
                        var note = "Note: " + (command.Request.Output ?? "No output provided");
                        // No state transition. The note appends atomically in SQL so concurrent
                        // reports both land instead of clobbering each other.
                        var appended = await db.Tasks
                            .Where(t => t.Id == taskId)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(t => t.Description,
                                    t => string.IsNullOrEmpty(t.Description) ? note : t.Description + "\n\n" + note)
                                .SetProperty(t => t.ContentRevision, t => t.ContentRevision + 1), ct);
                        if (appended == 0)
                            return Result.Failure("Task not found.");
                        var currentTask = await db.Tasks.AsNoTracking()
                            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
                        if (currentTask is null)
                            return Result.Failure("Task not found.");
                        var attribution = ResolveContentAttribution(command);
                        _contentWriter.AddVersion(
                            db, currentTask, attribution.Type, attribution.Id);
                        break;
                    }

                default:
                    return Result.Failure("Invalid result type. Use 'done', 'failed', 'skipped', or 'partial'.");
            }

            if (guardedTransition)
            {
                // Guarded transition: only takes effect while the status and the state revision
                // are still the ones validated above. The revision comparison is what makes this
                // a true compare-and-swap: a failed report keeps the task Todo, so a rival that
                // read the row before the winner committed still sees the matching status —
                // its stale revision is what rejects it at the database.
                var updated = failedNote is null
                    ? await db.Tasks
                        .Where(t => t.Id == taskId && t.Status == expectedStatus && t.StateRevision == expectedRevision && t.ContentRevision == expectedContentRevision)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.Status, task.Status)
                            .SetProperty(t => t.CompletedAt, task.CompletedAt)
                            .SetProperty(t => t.ReviewNotes, task.ReviewNotes)
                            .SetProperty(t => t.ContentRevision, task.ContentRevision)
                            .SetProperty(t => t.StateRevision, t => t.StateRevision + 1), ct)
                    : await db.Tasks
                        .Where(t => t.Id == taskId
                            && t.Status == expectedStatus
                            && t.StateRevision == expectedRevision
                            && t.ContentRevision == expectedContentRevision)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.Status, task.Status)
                            .SetProperty(t => t.CompletedAt, task.CompletedAt)
                            .SetProperty(t => t.ReviewNotes, task.ReviewNotes)
                            .SetProperty(t => t.Description, task.Description)
                            .SetProperty(t => t.ContentRevision, task.ContentRevision)
                            .SetProperty(t => t.StateRevision, t => t.StateRevision + 1), ct);
                if (updated == 0)
                {
                    // Lost the race: classify by re-reading. A finish whose effect is already in
                    // place is an idempotent replay; anything else is a conflict.
                    var current = await db.Tasks.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.Id == taskId, ct);
                    if (current is not null)
                    {
                        if (resultType == "done" && current.Status == TaskItemStatus.Done)
                        {
                            await tx.CommitAsync(ct);
                            return Result.Ok();
                        }
                        if (resultType is "failed" or "error"
                            && current.Status == TaskItemStatus.Todo
                            && HasNote(current.Description, "Failed: " + (command.Request.Output ?? "No output provided")))
                        {
                            await tx.CommitAsync(ct);
                            return Result.Ok();
                        }
                    }
                    await tx.RollbackAsync(ct);
                    return Result.Failure("Task state changed while finishing; retry.", ErrorKind.Conflict);
                }
            }

            if (guardedTransition && task.ContentRevision != expectedContentRevision)
            {
                var attribution = ResolveContentAttribution(command);
                _contentWriter.AddVersion(db, task, attribution.Type, attribution.Id);
            }

            // Task comments are human-authored; API tokens and workers are not
            // attributed to the token owner's user id.
            if (command.Actor.IsHuman
                && command.Actor.UserId is { } userId)
            {
                db.TaskComments.Add(TaskComment.Create(
                    $"Work finished: {command.Request.Result}" +
                    (command.Request.Output != null ? $"\nOutput: {command.Request.Output}" : ""),
                    taskId,
                    userId));
            }

            if (_auditWriter is not null)
            {
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    command.Actor,
                    "work.finished",
                    "Task",
                    taskId.ToString(),
                    orgId,
                    task.ProjectId,
                    detailsJson: JsonSerializer.Serialize(new { resultCode = resultType })));
            }

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                // Roll back explicitly: a comment-insert or commit failure must not leave the
                // state write (or the appended note) committed without its comment.
                try
                {
                    await tx.RollbackAsync(ct);
                }
                catch
                {
                    // The transaction is already broken; disposing the connection rolls back.
                }
                throw;
            }
            return Result.Ok();
        });
    }

    private static (string? Type, string? Id) ResolveContentAttribution(FinishWorkCommand command)
    {
        return ContentAttribution.FromActor(command.Actor);
    }

    private static async Task<Domain.Entities.Evals.ReviewRun?> FindReviewRun(
        IBeaconDb db, Guid taskId, FinishWorkRequest request, CancellationToken ct)
    {
        if (request.ReviewRunId is not Guid reviewRunId)
            return null;

        return await db.ReviewRuns.FirstOrDefaultAsync(r => r.Id == reviewRunId && r.TaskId == taskId, ct);
    }

    private static bool WorkerHasAccess(string? suppliedWorkerToken)
    {
        var workerToken = Environment.GetEnvironmentVariable("BEACON_WORKER_TOKEN");
        return !string.IsNullOrEmpty(workerToken)
            && !string.IsNullOrEmpty(suppliedWorkerToken)
            && FixedTimeEquals(suppliedWorkerToken, workerToken);
    }

    private static string FormatReview(FinishWorkReview review, string? output)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"reviewer_run={review.ReviewerRun}");
        sb.AppendLine($"regressions_found={review.RegressionsFound}");
        sb.AppendLine($"regressions_fixed={review.RegressionsFixed}");
        if (!string.IsNullOrWhiteSpace(output))
            sb.AppendLine(output);
        return sb.ToString().Trim();
    }

    /// <summary>
    /// True when <paramref name="note"/> is a complete "\n\n"-separated segment of
    /// <paramref name="description"/> — the exact shape the atomic SQL append produces.
    /// </summary>
    private static bool HasNote(string? description, string note)
        => !string.IsNullOrEmpty(description)
            && description.Split("\n\n").Any(part => part == note);

    private static bool FixedTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        if (aBytes.Length != bBytes.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }
}