namespace ProjectBeacon.Application.Decisions;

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
/// A decision, its status, and the decision that superseded it when one did.
/// </summary>
public record DecisionDto(
    Guid Id,
    string Title,
    string Context,
    string DecisionBody,
    string? Consequences,
    DecisionStatus Status,
    Guid ProjectId,
    Guid? SupersededById = null,
    int Revision = 1,
    DateTime CreatedAt = default);
/// <summary>
/// Project, title, context, body, and optional consequences for a proposed decision.
/// </summary>
public record CreateDecisionRequest(Guid ProjectId, string Title, string Context, string Body, string? Consequences, ActorContext? Actor = null, string? AgentId = null);
/// <summary>
/// Records a proposed decision. Title and body are required.
/// </summary>
public class CreateDecisionHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;

    public CreateDecisionHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter())
    {
    }

    public CreateDecisionHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
    }

    public async Task<Result<DecisionDto>> HandleAsync(CreateDecisionRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Body))
            return Result.Failure<DecisionDto>("Title and body are required.");

        if (request.Actor is not { IsHuman: true, UserId: not null } actor)
            return Result.Forbidden<DecisionDto>("A verified human project member is required to create a decision.");

        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanWriteAsync(db, actor, request.ProjectId, ct))
            return Result.Forbidden<DecisionDto>("Project membership is required to create a decision.");

        var decision = Decision.Create(
            request.Title.Trim(),
            request.Context.Trim(),
            request.Body.Trim(),
            request.ProjectId,
            string.IsNullOrWhiteSpace(request.Consequences) ? null : request.Consequences.Trim());
        db.Decisions.Add(decision);
        await CustomerAttentionStager.StageGovernedEntityProposedAsync(
            db, request.ProjectId, AttentionSourceKind.Decision, decision.Id, decision.Revision, DateTime.UtcNow, ct);
        var attribution = ContentAttribution.FromActor(request.Actor, request.AgentId);
        var saved = await _contentWriter.SaveAsync(db, decision, attribution.Type, attribution.Id, ct);
        return saved.Success
            ? Result.Ok(Map(decision))
            : Result.Failure<DecisionDto>(saved.Error ?? "Decision version could not be saved.", ErrorKind.Conflict);
    }

    public async Task<Result<DecisionDto>> HandleProposalAsync(CreateDecisionRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Body))
            return Result.Failure<DecisionDto>("Title and body are required.");

        if (request.Actor is not { } actor)
            return Result.Forbidden<DecisionDto>("A verified actor is required to propose a decision.");

        await using var db = _dbFactory.CreateDbContext();
        if (!await ProposalProjectAuthorization.CanSubmitAsync(
                db, actor, request.ProjectId, McpToolNames.DecisionPropose, ct))
            return Result.Forbidden<DecisionDto>("Project membership is required to propose a decision.");

        var title = request.Title.Trim();
        var context = request.Context?.Trim() ?? string.Empty;
        var body = request.Body.Trim();
        var consequences = string.IsNullOrWhiteSpace(request.Consequences) ? null : request.Consequences.Trim();
        var existing = await db.Decisions.FirstOrDefaultAsync(d =>
            d.ProjectId == request.ProjectId && d.Title == title && d.Context == context
            && d.DecisionBody == body && d.Consequences == consequences
            && d.Status == DecisionStatus.Proposed, ct);
        if (existing is not null)
            return Result.Ok(Map(existing));

        var decision = Decision.Create(title, context, body, request.ProjectId, consequences);
        db.Decisions.Add(decision);
        await CustomerAttentionStager.StageGovernedEntityProposedAsync(
            db, request.ProjectId, AttentionSourceKind.Decision, decision.Id, decision.Revision, DateTime.UtcNow, ct);
        var attribution = ContentAttribution.FromActor(request.Actor, request.AgentId);
        var saved = await _contentWriter.SaveAsync(db, decision, attribution.Type, attribution.Id, ct);
        return saved.Success
            ? Result.Ok(Map(decision))
            : Result.Failure<DecisionDto>(saved.Error ?? "Decision version could not be saved.", ErrorKind.Conflict);
    }

    private static DecisionDto Map(Decision d) =>
        new(d.Id, d.Title, d.Context, d.DecisionBody, d.Consequences, d.Status, d.ProjectId, d.SupersededById, d.Revision);
}
/// <summary>
/// Lists decisions for the project.
/// </summary>
public class ListDecisionsHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListDecisionsHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<DecisionDto>>> HandleAsync(
        Guid projectId, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Decision, AuthAction.Read,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<DecisionDto>>(permission);

        var items = await db.Decisions
            .Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new DecisionDto(d.Id, d.Title, d.Context, d.DecisionBody, d.Consequences, d.Status, d.ProjectId, d.SupersededById, d.Revision, d.CreatedAt))
            .ToListAsync(ct);
        return Result.Ok((IList<DecisionDto>)items);
    }
}
/// <summary>
/// Accepts a proposed decision.
/// </summary>
public class AcceptDecisionHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ContentWriter _contentWriter;

    public AcceptDecisionHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, authorization, new ContentWriter())
    {
    }

    public AcceptDecisionHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _contentWriter = contentWriter;
    }

    public async Task<Result<DecisionDto>> HandleAsync(
        Guid projectId, Guid decisionId, ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<DecisionDto>("Only a human Owner/Admin can accept a decision.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<DecisionDto>("Only a project or organization Owner/Admin can accept decisions.");

        var decision = await db.Decisions.FirstOrDefaultAsync(
            item => item.Id == decisionId && item.ProjectId == projectId, ct);
        if (decision is null)
            return Result.Failure<DecisionDto>("Decision not found.", ErrorKind.NotFound);

        var previousRevision = decision.Revision;
        decision.Accept();
        if (decision.Revision == previousRevision)
            return Result.Ok(new DecisionDto(
                decision.Id, decision.Title, decision.Context, decision.DecisionBody,
                decision.Consequences, decision.Status, decision.ProjectId, decision.SupersededById, decision.Revision));

        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, decision, attribution.Type ?? "Human", attribution.Id, ct);
        return saved.Success
            ? Result.Ok(new DecisionDto(
                decision.Id, decision.Title, decision.Context, decision.DecisionBody,
                decision.Consequences, decision.Status, decision.ProjectId, decision.SupersededById, decision.Revision))
            : Result.Failure<DecisionDto>(saved.Error ?? "Decision content conflict.", ErrorKind.Conflict);
    }
}
/// <summary>
/// Marks a decision deprecated.
/// </summary>
public class DeprecateDecisionHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ContentWriter _contentWriter;

    public DeprecateDecisionHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, authorization, new ContentWriter())
    {
    }

    public DeprecateDecisionHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _contentWriter = contentWriter;
    }

    public async Task<Result<DecisionDto>> HandleAsync(
        Guid projectId, Guid decisionId, ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<DecisionDto>("Only a human Owner/Admin can deprecate a decision.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<DecisionDto>("Only a project or organization Owner/Admin can deprecate decisions.");

        var decision = await db.Decisions.FirstOrDefaultAsync(
            item => item.Id == decisionId && item.ProjectId == projectId, ct);
        if (decision is null)
            return Result.Failure<DecisionDto>("Decision not found.", ErrorKind.NotFound);

        var previousRevision = decision.Revision;
        decision.Deprecate();
        if (decision.Revision == previousRevision)
            return Result.Ok(Map(decision));

        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, decision, attribution.Type ?? "Human", attribution.Id, ct);
        return saved.Success
            ? Result.Ok(Map(decision))
            : Result.Failure<DecisionDto>(saved.Error ?? "Decision deprecation conflict.", ErrorKind.Conflict);
    }

    private static DecisionDto Map(Decision d) =>
        new(d.Id, d.Title, d.Context, d.DecisionBody, d.Consequences, d.Status, d.ProjectId, d.SupersededById, d.Revision);
}
/// <summary>
/// Supersedes an accepted decision with a different one. The domain rejects a decision that is not accepted.
/// </summary>
public class SupersedeDecisionHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ContentWriter _contentWriter;

    public SupersedeDecisionHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, authorization, new ContentWriter())
    {
    }

    public SupersedeDecisionHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ContentWriter contentWriter)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _contentWriter = contentWriter;
    }

    public async Task<Result<DecisionDto>> HandleAsync(
        Guid projectId, Guid decisionId, Guid replacementId, ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.IsHuman || actor.UserId is null)
            return Result.Forbidden<DecisionDto>("Only a human Owner/Admin can supersede a decision.");
        if (decisionId == replacementId)
            return Result.Failure<DecisionDto>("Replacement must be a different decision.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden<DecisionDto>("Only a project or organization Owner/Admin can supersede decisions.");

        var decision = await db.Decisions.FirstOrDefaultAsync(
            item => item.Id == decisionId && item.ProjectId == projectId, ct);
        if (decision is null)
            return Result.Failure<DecisionDto>("Decision not found.", ErrorKind.NotFound);

        var replacement = await db.Decisions.FirstOrDefaultAsync(
            item => item.Id == replacementId && item.ProjectId == projectId, ct);
        if (replacement is null)
            return Result.Failure<DecisionDto>("Replacement not found.", ErrorKind.NotFound);

        try
        {
            decision.Supersede(replacement);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure<DecisionDto>(ex.Message);
        }

        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, decision, attribution.Type ?? "Human", attribution.Id, ct);
        return saved.Success
            ? Result.Ok(new DecisionDto(
                decision.Id, decision.Title, decision.Context, decision.DecisionBody,
                decision.Consequences, decision.Status, decision.ProjectId, decision.SupersededById, decision.Revision))
            : Result.Failure<DecisionDto>(saved.Error ?? "Decision supersession conflict.", ErrorKind.Conflict);
    }
}