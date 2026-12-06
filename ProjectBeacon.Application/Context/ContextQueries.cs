namespace ProjectBeacon.Application.Context;

using Application.Common;
using Application.Audit;
using Application.Authorization;
using Application.Proposals;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Lists context sections for the project.
/// </summary>
public class ListContextNodesHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListContextNodesHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<ContextSectionDto>>> HandleAsync(ListContextNodesCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Context, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<ContextSectionDto>>(permission);

        var sectionsQuery = db.ContextSections
            .Where(section => section.ProjectId == command.Request.ProjectId);
        if (!command.Actor.IsHuman)
            sectionsQuery = sectionsQuery.Where(section => section.ReviewState == ContextReviewState.Reviewed);

        var sections = await sectionsQuery
            .OrderByDescending(section => section.UpdatedAt)
            .ToListAsync(ct);

        return Result.Ok(sections.MapToDtos());
    }
}
/// <summary>
/// Loads one context section. Fails when it is missing.
/// </summary>
public class GetContextNodeHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetContextNodeHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<ContextSectionDto>> HandleAsync(GetContextNodeCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Context, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<ContextSectionDto>(permission);

        var sectionQuery = db.ContextSections
            .Where(item => item.Id == command.Request.NodeId && item.ProjectId == command.Request.ProjectId);
        if (!command.Actor.IsHuman)
            sectionQuery = sectionQuery.Where(item => item.ReviewState == ContextReviewState.Reviewed);

        var section = await sectionQuery.FirstOrDefaultAsync(ct);

        if (section is null)
            return Result.Failure<ContextSectionDto>("Context node not found.");

        return Result.Ok(section.MapToDto());
    }
}
/// <summary>
/// Deletes one context section.
/// </summary>
public class DeleteContextNodeHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuditWriter? _auditWriter;
    private readonly IAuthorizationService _authorization;

    public DeleteContextNodeHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null, null)
    {
    }

    public DeleteContextNodeHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null, null)
    {
    }

    public DeleteContextNodeHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuditWriter? auditWriter)
        : this(dbFactory, contentWriter, auditWriter, null)
    {
    }

    public DeleteContextNodeHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuditWriter? auditWriter,
        IAuthorizationService? authorization)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _auditWriter = auditWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result> HandleAsync(DeleteContextNodeCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (command.Actor is not { IsHuman: true, UserId: not null } actor)
            return Result.Forbidden("Only a human project or organization Owner/Admin can delete an authoritative context section.");

        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Forbidden("Only a project or organization Owner/Admin can delete an authoritative context section.");

        var section = await db.ContextSections
            .FirstOrDefaultAsync(s => s.Id == command.Request.NodeId && s.ProjectId == command.Request.ProjectId, ct);

        if (section is null)
            return Result.Failure("Context node not found.");

        var orgId = await db.Projects
            .Where(project => project.Id == section.ProjectId)
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
        if (orgId is null)
            return Result.Failure("Project not found.");

        section.Delete();
        db.ContextSections.Remove(section);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            actor, "content.deleted", nameof(ContentTargetKind.ContextSection),
            section.Id.ToString("D"), orgId, section.ProjectId));
        var attribution = ContentAttribution.FromActor(actor);
        var saved = await _contentWriter.SaveAsync(
            db, section, attribution.Type ?? "Human", attribution.Id, ct, deleted: true);
        return saved.Success
            ? Result.Ok()
            : Result.Failure(saved.Error ?? "Context section delete conflict.", ErrorKind.Conflict);
    }
}