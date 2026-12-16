namespace ProjectBeacon.Application.Context;

using Application.Attention;
using Application.Common;
using Application.Authorization;
using Domain.Common;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Application.Proposals;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// A project constraint and whether it is still proposed.
/// </summary>
public record ConstraintDto(Guid Id, string Body, ConstraintKind Kind, ConstraintStatus Status, Guid ProjectId, int Revision = 1, DateTime CreatedAt = default);
/// <summary>
/// Project, body, and kind for a new proposed constraint.
/// </summary>
public record CreateConstraintRequest(Guid ProjectId, string Body, ConstraintKind Kind, ActorContext? Actor = null, string? AgentId = null);
/// <summary>
/// Proposes a constraint. The body is required.
/// </summary>
public class CreateConstraintHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public CreateConstraintHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public CreateConstraintHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<ConstraintDto>> HandleAsync(CreateConstraintRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Body))
            return Result.Failure<ConstraintDto>("Constraint body is required.");

        if (request.Actor is not { IsHuman: true, UserId: not null } actor)
            return Result.Forbidden<ConstraintDto>("An authenticated project member is required to create a constraint.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Constraint, AuthAction.Create,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<ConstraintDto>(permission);

        var constraint = Constraint.Create(request.Body.Trim(), request.Kind, request.ProjectId);
        db.Constraints.Add(constraint);
        await CustomerAttentionStager.StageGovernedEntityProposedAsync(
            db, request.ProjectId, AttentionSourceKind.Constraint, constraint.Id, constraint.Revision, DateTime.UtcNow, ct);
        var attribution = ContentAttribution.FromActor(actor, request.AgentId);
        var saved = await _contentWriter.SaveAsync(db, constraint, attribution.Type, attribution.Id, ct);
        return saved.Success
            ? Result.Ok(Map(constraint))
            : Result.Failure<ConstraintDto>(saved.Error ?? "Constraint version could not be saved.", ErrorKind.Conflict);
    }

    public async Task<Result<ConstraintDto>> HandleProposalAsync(
        CreateConstraintRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Body))
            return Result.Failure<ConstraintDto>("Constraint body is required.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await KnowledgeWriteAuthorization.CanWriteAsync(
            db, _authorization, actor, ResourceType.Constraint, AuthAction.Create,
            request.ProjectId, McpToolNames.ConstraintPropose, ct);
        if (!permission.Success)
            return Result.Failure<ConstraintDto>(permission);

        var body = request.Body.Trim();
        var existing = await db.Constraints.FirstOrDefaultAsync(c =>
            c.ProjectId == request.ProjectId && c.Body == body && c.Kind == request.Kind
            && c.Status == ConstraintStatus.Proposed, ct);
        if (existing is not null)
            return Result.Ok(Map(existing));

        var constraint = Constraint.Create(body, request.Kind, request.ProjectId);
        db.Constraints.Add(constraint);
        await CustomerAttentionStager.StageGovernedEntityProposedAsync(
            db, request.ProjectId, AttentionSourceKind.Constraint, constraint.Id, constraint.Revision, DateTime.UtcNow, ct);
        var attribution = ContentAttribution.FromActor(actor, request.AgentId);
        var saved = await _contentWriter.SaveAsync(db, constraint, attribution.Type, attribution.Id, ct);
        return saved.Success
            ? Result.Ok(Map(constraint))
            : Result.Failure<ConstraintDto>(saved.Error ?? "Constraint version could not be saved.", ErrorKind.Conflict);
    }

    private static ConstraintDto Map(Constraint c) =>
        new(c.Id, c.Body, c.Kind, c.Status, c.ProjectId, c.Revision);
}
/// <summary>
/// Lists constraints for the current project.
/// </summary>
public class ListConstraintsHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListConstraintsHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<ConstraintDto>>> HandleAsync(Guid projectId, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Constraint, AuthAction.Read,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<ConstraintDto>>(permission);

        var items = await db.Constraints
            .Where(c => c.ProjectId == projectId)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new ConstraintDto(c.Id, c.Body, c.Kind, c.Status, c.ProjectId, c.Revision, c.CreatedAt))
            .ToListAsync(ct);
        return Result.Ok((IList<ConstraintDto>)items);
    }
}
/// <summary>
/// Marks a proposed constraint active.
/// </summary>
public class ActivateConstraintHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ContentWriter _contentWriter;

    public ActivateConstraintHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, authorization, new ContentWriter())
    {
    }

    public ActivateConstraintHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _contentWriter = contentWriter;
    }

    public async Task<Result<ConstraintDto>> HandleAsync(
        Guid projectId, Guid constraintId, ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<ConstraintDto>("Only a human Owner/Admin can activate a constraint.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<ConstraintDto>("Only a project or organization Owner/Admin can activate constraints.");

        var constraint = await db.Constraints.FirstOrDefaultAsync(
            item => item.Id == constraintId && item.ProjectId == projectId, ct);
        if (constraint is null)
            return Result.Failure<ConstraintDto>("Constraint not found.", ErrorKind.NotFound);

        var previousRevision = constraint.Revision;
        constraint.Activate();
        if (constraint.Revision == previousRevision)
            return Result.Ok(new ConstraintDto(constraint.Id, constraint.Body, constraint.Kind, constraint.Status, constraint.ProjectId, constraint.Revision, constraint.CreatedAt));

        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, constraint, attribution.Type ?? "Human", attribution.Id, ct);
        return saved.Success
            ? Result.Ok(new ConstraintDto(constraint.Id, constraint.Body, constraint.Kind, constraint.Status, constraint.ProjectId, constraint.Revision, constraint.CreatedAt))
            : Result.Failure<ConstraintDto>(saved.Error ?? "Constraint activation conflict.", ErrorKind.Conflict);
    }
}
/// <summary>
/// Marks a constraint rejected.
/// </summary>
public class RejectConstraintHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ContentWriter _contentWriter;

    public RejectConstraintHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, authorization, new ContentWriter())
    {
    }

    public RejectConstraintHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _contentWriter = contentWriter;
    }

    public async Task<Result<ConstraintDto>> HandleAsync(
        Guid projectId, Guid constraintId, ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<ConstraintDto>("Only a human Owner/Admin can reject a constraint.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<ConstraintDto>("Only a project or organization Owner/Admin can reject constraints.");

        var constraint = await db.Constraints.FirstOrDefaultAsync(
            item => item.Id == constraintId && item.ProjectId == projectId, ct);
        if (constraint is null)
            return Result.Failure<ConstraintDto>("Constraint not found.", ErrorKind.NotFound);

        var previousRevision = constraint.Revision;
        constraint.Reject();
        if (constraint.Revision == previousRevision)
            return Result.Ok(new ConstraintDto(constraint.Id, constraint.Body, constraint.Kind, constraint.Status, constraint.ProjectId, constraint.Revision, constraint.CreatedAt));

        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, constraint, attribution.Type ?? "Human", attribution.Id, ct);
        return saved.Success
            ? Result.Ok(new ConstraintDto(constraint.Id, constraint.Body, constraint.Kind, constraint.Status, constraint.ProjectId, constraint.Revision, constraint.CreatedAt))
            : Result.Failure<ConstraintDto>(saved.Error ?? "Constraint rejection conflict.", ErrorKind.Conflict);
    }
}