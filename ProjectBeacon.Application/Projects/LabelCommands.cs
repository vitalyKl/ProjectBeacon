namespace ProjectBeacon.Application.Projects;

using Application.Common;
using Application.Authorization;
using Domain.Enums;
using Application.Releases;
using Domain.Entities.Projects;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Project and file path to match against active label prefixes.
/// </summary>
public record MatchLabelRequest(Guid ProjectId, string Path);
/// <summary>
/// Label and the path prefix to add. A blank path fails.
/// </summary>
public record AddLabelPathRequest(Guid ProjectId, Guid LabelId, string Path, ActorContext Actor = default);
/// <summary>
/// Project, name, optional color, and optional path prefix.
/// </summary>
public record CreateLabelRequest(Guid ProjectId, string Name, string? Color, string? PathPrefix, ActorContext Actor = default);
/// <summary>
/// Fields for update label.
/// </summary>
public record UpdateLabelRequest(Guid ProjectId, Guid LabelId, string? Name, string? Color, string? PathPrefix, ActorContext Actor = default);
/// <summary>
/// Fields for delete label.
/// </summary>
public record DeleteLabelRequest(Guid ProjectId, Guid LabelId, ActorContext Actor = default);
/// <summary>
/// Returns the active label whose path prefix matches, or null.
/// </summary>
public class MatchLabelHandler
{
    private readonly IBeaconDbFactory _dbFactory;

    public MatchLabelHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<LabelDto?>> HandleAsync(MatchLabelRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var labels = await db.Labels
            .Include(l => l.Paths)
            .Where(l => l.ProjectId == request.ProjectId)
            .ToListAsync(ct);
        var match = AutoLabel.Match(labels, request.Path);
        if (match is null)
            return Result.Ok<LabelDto?>(null);
        return Result.Ok<LabelDto?>(new LabelDto(match.Id, match.Name, match.Color, match.PathPrefix, match.ProjectId));
    }
}
/// <summary>
/// Adds a path prefix to a label. A blank path fails.
/// </summary>
public class AddLabelPathHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public AddLabelPathHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<LabelDto>> HandleAsync(AddLabelPathRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, request.Actor, ResourceType.Label, AuthAction.Update,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<LabelDto>(permission);

        var path = PathMatcher.Normalize(request.Path);
        if (string.IsNullOrWhiteSpace(path))
            return Result.Failure<LabelDto>("Path is required.");

        var label = await db.Labels
            .Include(l => l.Paths)
            .FirstOrDefaultAsync(l => l.Id == request.LabelId && l.ProjectId == request.ProjectId, ct);
        if (label is null)
            return Result.Failure<LabelDto>("Label not found.");

        if (!label.Paths.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase)))
            db.LabelPaths.Add(LabelPath.Create(label.Id, path, label.ProjectId));
        if (string.IsNullOrWhiteSpace(label.PathPrefix))
            label.SetPathPrefix(path);
        await db.SaveChangesAsync(ct);
        return Result.Ok(new LabelDto(label.Id, label.Name, label.Color, label.PathPrefix, label.ProjectId));
    }
}
/// <summary>
/// Creates a project label. Name is required.
/// </summary>
public class CreateLabelHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public CreateLabelHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<LabelDto>> HandleAsync(CreateLabelRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Result.Failure<LabelDto>("Name is required.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, request.Actor, ResourceType.Label, AuthAction.Create,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<LabelDto>(permission);

        var projectExists = await db.Projects.AnyAsync(p => p.Id == request.ProjectId, ct);
        if (!projectExists)
            return Result.Failure<LabelDto>("Project not found.");

        var color = string.IsNullOrWhiteSpace(request.Color) ? "#52525b" : request.Color.Trim();
        var prefix = string.IsNullOrWhiteSpace(request.PathPrefix) ? null : PathMatcher.Normalize(request.PathPrefix);
        var label = Label.Create(request.Name.Trim(), color, request.ProjectId, prefix);
        db.Labels.Add(label);
        await db.SaveChangesAsync(ct);
        return Result.Ok(new LabelDto(label.Id, label.Name, label.Color, label.PathPrefix, label.ProjectId));
    }
}
/// <summary>
/// Renames a label or changes its color.
/// </summary>
public class UpdateLabelHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public UpdateLabelHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<LabelDto>> HandleAsync(UpdateLabelRequest request, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, request.Actor, ResourceType.Label, AuthAction.Update,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<LabelDto>(permission);

        var label = await db.Labels
            .FirstOrDefaultAsync(l => l.Id == request.LabelId && l.ProjectId == request.ProjectId, ct);
        if (label is null)
            return Result.Failure<LabelDto>("Label not found.");

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
            return Result.Failure<LabelDto>("Name is required.");

        label.Update(request.Name?.Trim(), request.Color?.Trim());
        if (request.PathPrefix is not null)
            label.SetPathPrefix(PathMatcher.Normalize(request.PathPrefix));

        await db.SaveChangesAsync(ct);
        return Result.Ok(new LabelDto(label.Id, label.Name, label.Color, label.PathPrefix, label.ProjectId));
    }
}
/// <summary>
/// Deletes a label.
/// </summary>
public class DeleteLabelHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public DeleteLabelHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result> HandleAsync(DeleteLabelRequest request, CancellationToken ct = default)
    {
        var result = await ReleaseScopeMutationCoordinator.ExecuteForProjectAsync(
            _dbFactory,
            request.ProjectId,
            [],
            async (db, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, request.Actor, ResourceType.Label, AuthAction.Delete,
                    projectId: request.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<bool>(permission);

                var label = await db.Labels.FirstOrDefaultAsync(
                    item => item.Id == request.LabelId && item.ProjectId == request.ProjectId, token);
                if (label is null)
                    return Result.Failure<bool>("Label not found.", ErrorKind.NotFound);

                var tasks = await db.Tasks
                    .Where(task => task.ProjectId == request.ProjectId && task.LabelId == label.Id)
                    .ToListAsync(token);
                var blockReason = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                    db, request.ProjectId, tasks.Select(task => task.MilestoneId), token);
                if (blockReason is not null)
                    return Result.Failure<bool>(blockReason, ErrorKind.Conflict);

                foreach (var task in tasks)
                    task.AssignLabel(null);
                db.Labels.Remove(label);
                await db.SaveChangesAsync(token);
                return Result.Ok(true);
            },
            ct);

        return result.Success
            ? Result.Ok()
            : Result.Failure(result.Error ?? "Label delete conflict.", result.Kind);
    }
}
