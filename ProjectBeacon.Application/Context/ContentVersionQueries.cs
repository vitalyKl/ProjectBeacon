namespace ProjectBeacon.Application.Context;

using System.Text.Json;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Proposals;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>A durable snapshot of one revisioned content target.</summary>
public sealed record ContentVersionDto(
    Guid Id,
    ContentTargetKind TargetKind,
    Guid TargetId,
    int Revision,
    string ContentJson,
    string? ChangedByType,
    string? ChangedById,
    DateTime At);

/// <summary>Reads version history for one project-scoped content target.</summary>
public sealed class ListContentVersionsHandler
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListContentVersionsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<ContentVersionDto>>> HandleAsync(
        Guid projectId,
        ContentTargetKind targetKind,
        Guid targetId,
        ActorContext actor,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (projectId == Guid.Empty || targetId == Guid.Empty)
            return Result.Failure<IList<ContentVersionDto>>("ProjectId and TargetId are required.");
        if (!Enum.IsDefined(targetKind))
            return Result.Forbidden<IList<ContentVersionDto>>("Unknown content history target kind.");

        await using var db = _dbFactory.CreateDbContext();
        if (actor.IsHuman)
        {
            if (!await ProposalProjectAuthorization.CanWriteAsync(db, actor, projectId, ct))
                return Result.Forbidden<IList<ContentVersionDto>>(
                    "Project membership is required to read content history.");
        }
        else if (actor.IsApiToken)
        {
            var requiredCapability = targetKind == ContentTargetKind.TaskDescription
                ? ApiTokenCapability.TaskRead
                : ApiTokenCapability.ContextRead;
            if (actor.ProjectId != projectId
                || !(actor.Capabilities.HasFlag(requiredCapability)
                    || actor.Capabilities.HasFlag(ApiTokenCapability.Admin)))
                return Result.Forbidden<IList<ContentVersionDto>>(
                    $"The API token must be bound to this project and have {requiredCapability} capability.");

            var resource = targetKind switch
            {
                ContentTargetKind.TaskDescription => ResourceType.Task,
                ContentTargetKind.ContextSection => ResourceType.Context,
                ContentTargetKind.Decision => ResourceType.Decision,
                ContentTargetKind.Constraint => ResourceType.Constraint,
                ContentTargetKind.Milestone => ResourceType.Milestone,
                // Project description history is part of the ContextRead surface exposed
                // by the existing generic content-history endpoint.
                ContentTargetKind.ProjectDescription => ResourceType.Context,
                _ => (ResourceType?)null
            };
            if (resource is null)
                return Result.Forbidden<IList<ContentVersionDto>>(
                    "This content target is not available through the token history endpoint.");

            var permission = await new AuthorizationService().CanAsync(
                db, actor, resource.Value, AuthAction.Read,
                projectId: projectId, ct: ct);
            if (!permission.Success)
                return Result.Failure<IList<ContentVersionDto>>(permission);

            // Non-human Context reads expose only currently Reviewed sections, matching
            // the list/get contract. A historical snapshot is not a back door to NeedsReview
            // drafts or physically deleted ContextSections.
            if (targetKind == ContentTargetKind.ContextSection)
            {
                var reviewed = await db.ContextSections.AsNoTracking().AnyAsync(section =>
                    section.Id == targetId
                    && section.ProjectId == projectId
                    && section.ReviewState == ContextReviewState.Reviewed, ct);
                if (!reviewed)
                    return Result.Failure<IList<ContentVersionDto>>(
                        "Content history target not found.", ErrorKind.NotFound);
            }
            else if (targetKind == ContentTargetKind.Decision)
            {
                var exists = await db.Decisions.AsNoTracking().AnyAsync(item =>
                    item.Id == targetId && item.ProjectId == projectId, ct);
                if (!exists)
                    return Result.Failure<IList<ContentVersionDto>>(
                        "Content history target not found.", ErrorKind.NotFound);
            }
            else if (targetKind == ContentTargetKind.Constraint)
            {
                var exists = await db.Constraints.AsNoTracking().AnyAsync(item =>
                    item.Id == targetId && item.ProjectId == projectId, ct);
                if (!exists)
                    return Result.Failure<IList<ContentVersionDto>>(
                        "Content history target not found.", ErrorKind.NotFound);
            }
            else if (targetKind == ContentTargetKind.ProjectDescription && targetId != projectId)
            {
                return Result.Failure<IList<ContentVersionDto>>(
                    "Content history target not found.", ErrorKind.NotFound);
            }
            else if (targetKind == ContentTargetKind.TaskDescription)
            {
                var exists = await db.Tasks.AsNoTracking().AnyAsync(item =>
                    item.Id == targetId && item.ProjectId == projectId, ct);
                if (!exists)
                    return Result.Failure<IList<ContentVersionDto>>(
                        "Content history target not found.", ErrorKind.NotFound);
            }
        }
        else
        {
            return Result.Forbidden<IList<ContentVersionDto>>(
                "Only a project member or project-bound ContextRead token can read content history.");
        }

        var items = await db.ContentVersions
            .Where(v => v.ProjectId == projectId && v.TargetKind == targetKind && v.TargetId == targetId)
            .OrderByDescending(v => v.Revision)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(v => new ContentVersionDto(
                v.Id, v.TargetKind, v.TargetId, v.Revision, v.ContentJson,
                v.ChangedByType, v.ChangedById, v.At))
            .ToListAsync(ct);

        return Result.Ok((IList<ContentVersionDto>)items);
    }
}

/// <summary>
/// A physically deleted ContextSection or Milestone that can still be recreated from
/// an earlier immutable snapshot. The tombstone revision is the required current revision
/// for the restore command.
/// </summary>
public sealed record DeletedContentTargetDto(
    ContentTargetKind TargetKind,
    Guid TargetId,
    string Title,
    int DeletedRevision,
    Guid SourceVersionId,
    string SourceContentJson,
    DateTime DeletedAt);

/// <summary>Lists the latest restorable tombstones for a project member.</summary>
public sealed class ListDeletedContentTargetsHandler
{
    private const int ScanLimit = 10_000;
    private readonly IBeaconDbFactory _dbFactory;

    public ListDeletedContentTargetsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<DeletedContentTargetDto>>> HandleAsync(
        Guid projectId,
        ActorContext actor,
        CancellationToken ct = default)
    {
        if (projectId == Guid.Empty)
            return Result.Failure<IReadOnlyList<DeletedContentTargetDto>>("ProjectId is required.");
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<IReadOnlyList<DeletedContentTargetDto>>(
                "Only a project member can inspect deleted content history.");

        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanWriteAsync(db, actor, projectId, ct))
            return Result.Forbidden<IReadOnlyList<DeletedContentTargetDto>>(
                "Project membership is required to inspect deleted content history.");

        var versions = await db.ContentVersions
            .AsNoTracking()
            .Where(version => version.ProjectId == projectId
                && (version.TargetKind == ContentTargetKind.ContextSection
                    || version.TargetKind == ContentTargetKind.Milestone))
            .OrderByDescending(version => version.At)
            .ThenByDescending(version => version.Revision)
            .Take(ScanLimit)
            .ToListAsync(ct);

        var deleted = new List<DeletedContentTargetDto>();
        foreach (var group in versions.GroupBy(version => (version.TargetKind, version.TargetId)))
        {
            var ordered = group.OrderByDescending(version => version.Revision).ToArray();
            var latest = ordered[0];
            if (!IsDeleted(latest.ContentJson))
                continue;

            var source = ordered.Skip(1).FirstOrDefault(version => !IsDeleted(version.ContentJson));
            if (source is null)
                continue;

            deleted.Add(new DeletedContentTargetDto(
                latest.TargetKind,
                latest.TargetId,
                ReadTitle(source.ContentJson, latest.TargetKind, latest.TargetId),
                latest.Revision,
                source.Id,
                source.ContentJson,
                latest.At));
        }

        return Result.Ok((IReadOnlyList<DeletedContentTargetDto>)deleted
            .OrderByDescending(item => item.DeletedAt)
            .Take(100)
            .ToArray());
    }

    private static bool IsDeleted(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("deleted", out var deleted)
                && deleted.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadTitle(string json, ContentTargetKind kind, Guid targetId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var key = kind == ContentTargetKind.ContextSection ? "title" : "name";
            if (document.RootElement.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()))
                return value.GetString()!;
        }
        catch (JsonException)
        {
            // Fall back to the immutable target id if the historical snapshot is damaged.
        }

        return $"{kind} {targetId.ToString("N")[..8]}";
    }
}

