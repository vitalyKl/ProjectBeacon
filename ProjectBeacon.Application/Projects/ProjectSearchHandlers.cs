namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Releases;
using Domain.Entities.Context;
using Domain.Entities.Reports;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Microsoft.EntityFrameworkCore;

/// <summary>Searchable project data categories returned by the deterministic project search.</summary>
public enum ProjectSearchResultKind
{
    Project,
    Task,
    Context,
    Decision,
    Release,
    Report
}

/// <summary>Identifies which source timestamp is shown in a search result.</summary>
public enum ProjectSearchTimestampKind
{
    Created,
    Updated,
    Completed
}

/// <summary>Bounded search request. Query text is never interpreted as an expression or a filesystem path.</summary>
public sealed record ProjectSearchRequest(Guid ProjectId, string Query, int Limit = 20);

/// <summary>Project-scoped search command using the authenticated actor.</summary>
public sealed record ProjectSearchCommand(ProjectSearchRequest Request, ActorContext Actor)
    : ICommand<Result<IReadOnlyList<ProjectSearchResultDto>>>;

/// <summary>One result that can be opened in its owning project feature.</summary>
public sealed record ProjectSearchResultDto(
    ProjectSearchResultKind Kind,
    Guid Id,
    string Title,
    string Snippet,
    string Href,
    DateTime Timestamp,
    ProjectSearchTimestampKind TimestampKind);

/// <summary>
/// Performs deterministic substring search over the current project's persisted domain content.
/// Authorization is checked once at the project boundary; every subsequent query remains
/// tenant-bound and is also subject to EF query filters and PostgreSQL RLS.
/// </summary>
public sealed class ProjectSearchHandler
    : ICommandHandler<ProjectSearchCommand, Result<IReadOnlyList<ProjectSearchResultDto>>>
{
    private const int MinimumQueryLength = 2;
    private const int MaximumQueryLength = 120;
    private const int MaximumResults = 50;
    private const int SnippetLength = 180;

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ProjectSearchHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IReadOnlyList<ProjectSearchResultDto>>> HandleAsync(
        ProjectSearchCommand command,
        CancellationToken ct = default)
    {
        var request = command.Request;
        var query = request.Query?.Trim() ?? string.Empty;

        if (request.ProjectId == Guid.Empty)
            return Result.Failure<IReadOnlyList<ProjectSearchResultDto>>(
                "A project is required for search.", ErrorKind.Validation);
        if (query.Length < MinimumQueryLength)
            return Result.Failure<IReadOnlyList<ProjectSearchResultDto>>(
                "Enter at least two characters to search.", ErrorKind.Validation);
        if (query.Length > MaximumQueryLength)
            return Result.Failure<IReadOnlyList<ProjectSearchResultDto>>(
                $"Search text cannot exceed {MaximumQueryLength} characters.", ErrorKind.Validation);
        if (!command.Actor.IsHuman || command.Actor.UserId is null || command.Actor.UserId == Guid.Empty)
            return Result.Forbidden<IReadOnlyList<ProjectSearchResultDto>>();

        var limit = Math.Clamp(request.Limit, 1, MaximumResults);
        var needle = query.ToLowerInvariant();

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Project, AuthAction.Read,
            projectId: request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IReadOnlyList<ProjectSearchResultDto>>(permission);

        var matches = new List<SearchCandidate>(limit * 6);

        var project = await db.Projects.AsNoTracking()
            .Where(item => item.Id == request.ProjectId
                && (item.Name.ToLower().Contains(needle)
                    || (item.Description != null && item.Description.ToLower().Contains(needle))))
            .Select(item => new SearchCandidate(
                ProjectSearchResultKind.Project,
                item.Id,
                item.Name,
                item.Description ?? string.Empty,
                "/project/settings",
                item.UpdatedAt ?? item.CreatedAt,
                item.UpdatedAt is null ? ProjectSearchTimestampKind.Created : ProjectSearchTimestampKind.Updated))
            .FirstOrDefaultAsync(ct);
        if (project is not null)
            matches.Add(project);

        var tasks = await db.Tasks.AsNoTracking()
            .Where(item => item.ProjectId == request.ProjectId
                && (item.Title.ToLower().Contains(needle)
                    || (item.Description != null && item.Description.ToLower().Contains(needle))
                    || (item.ReviewNotes != null && item.ReviewNotes.ToLower().Contains(needle))))
            .OrderByDescending(item => item.Title.ToLower().StartsWith(needle))
            .ThenByDescending(item => item.Title.ToLower().Contains(needle))
            .ThenByDescending(item => item.CreatedAt)
            .Take(limit)
            .Select(item => new SearchCandidate(
                ProjectSearchResultKind.Task,
                item.Id,
                item.Title,
                (item.Description ?? string.Empty) + " " + (item.ReviewNotes ?? string.Empty),
                $"/task/{item.Id}",
                item.CompletedAt ?? item.CreatedAt,
                item.CompletedAt is null ? ProjectSearchTimestampKind.Created : ProjectSearchTimestampKind.Completed))
            .ToListAsync(ct);
        matches.AddRange(tasks);

        var context = await db.ContextSections.AsNoTracking()
            .Where(item => item.ProjectId == request.ProjectId
                && (item.Title.ToLower().Contains(needle)
                    || item.SectionsText.ToLower().Contains(needle)))
            .OrderByDescending(item => item.Title.ToLower().StartsWith(needle))
            .ThenByDescending(item => item.Title.ToLower().Contains(needle))
            .ThenByDescending(item => item.UpdatedAt)
            .Take(limit)
            .Select(item => new SearchCandidate(
                ProjectSearchResultKind.Context,
                item.Id,
                item.Title,
                item.SectionsText,
                "/context",
                item.UpdatedAt,
                ProjectSearchTimestampKind.Updated))
            .ToListAsync(ct);
        matches.AddRange(context);

        var decisions = await db.Decisions.AsNoTracking()
            .Where(item => item.ProjectId == request.ProjectId
                && (item.Title.ToLower().Contains(needle)
                    || item.Context.ToLower().Contains(needle)
                    || item.DecisionBody.ToLower().Contains(needle)
                    || (item.Consequences != null && item.Consequences.ToLower().Contains(needle))))
            .OrderByDescending(item => item.Title.ToLower().StartsWith(needle))
            .ThenByDescending(item => item.Title.ToLower().Contains(needle))
            .ThenByDescending(item => item.CreatedAt)
            .Take(limit)
            .Select(item => new SearchCandidate(
                ProjectSearchResultKind.Decision,
                item.Id,
                item.Title,
                item.Context + " " + item.DecisionBody + " " + (item.Consequences ?? string.Empty),
                "/decisions",
                item.CreatedAt,
                ProjectSearchTimestampKind.Created))
            .ToListAsync(ct);
        matches.AddRange(decisions);

        // Releases are a separately feature-gated project capability. Use the same
        // policy gate as the Roadmap/API rather than exposing stored release rows when
        // Release Management is disabled.
        var releaseAccess = await ReleaseAuthorization.RequireEnabledAsync(db, request.ProjectId, ct);
        if (releaseAccess.Success)
        {
            var releases = await db.Releases.AsNoTracking()
                .Where(item => item.ProjectId == request.ProjectId
                    && (item.Name.ToLower().Contains(needle)
                        || (item.Description != null && item.Description.ToLower().Contains(needle))
                        || (item.TargetVersion != null && item.TargetVersion.ToLower().Contains(needle))
                        || item.TargetBranch.ToLower().Contains(needle)))
                .OrderByDescending(item => item.Title.ToLower().StartsWith(needle))
                .ThenByDescending(item => item.Title.ToLower().Contains(needle))
                .ThenByDescending(item => item.UpdatedAt ?? item.CreatedAt)
                .Take(limit)
                .Select(item => new SearchCandidate(
                    ProjectSearchResultKind.Release,
                    item.Id,
                    item.Name,
                    (item.Description ?? string.Empty) + " " + (item.TargetVersion ?? string.Empty) + " " + item.TargetBranch,
                    "/roadmap",
                    item.UpdatedAt ?? item.CreatedAt,
                    item.UpdatedAt is null ? ProjectSearchTimestampKind.Created : ProjectSearchTimestampKind.Updated))
                .ToListAsync(ct);
            matches.AddRange(releases);
        }

        var reports = await db.Reports.AsNoTracking()
            .Where(item => item.ProjectId == request.ProjectId
                && (item.Title.ToLower().Contains(needle)
                    || item.BodyMarkdown.ToLower().Contains(needle)))
            .OrderByDescending(item => item.Title.ToLower().StartsWith(needle))
            .ThenByDescending(item => item.Title.ToLower().Contains(needle))
            .ThenByDescending(item => item.CreatedAt)
            .Take(limit)
            .Select(item => new SearchCandidate(
                ProjectSearchResultKind.Report,
                item.Id,
                item.Title,
                item.BodyMarkdown,
                "/reports",
                item.CreatedAt,
                ProjectSearchTimestampKind.Created))
            .ToListAsync(ct);
        matches.AddRange(reports);

        var results = matches
            .OrderByDescending(item => TitleScore(item.Title, query))
            .ThenByDescending(item => item.Timestamp)
            .ThenBy(item => item.Kind)
            .Take(limit)
            .Select(item => new ProjectSearchResultDto(
                item.Kind,
                item.Id,
                item.Title,
                CreateSnippet(item.Title, item.Content, query),
                item.Href,
                item.Timestamp,
                item.TimestampKind))
            .ToList();

        return Result.Ok<IReadOnlyList<ProjectSearchResultDto>>(results);
    }

    private static int TitleScore(string title, string query)
    {
        if (title.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 3;
        return title.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    private static string CreateSnippet(string title, string content, string query)
    {
        var source = string.IsNullOrWhiteSpace(content) ? title : content;
        var index = source.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            source = title;
        else
            source = source.Trim();

        index = source.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var start = index < 0 ? 0 : Math.Max(0, index - 70);
        var length = Math.Min(SnippetLength, source.Length - start);
        var snippet = source.Substring(start, length).Trim();
        if (start > 0)
            snippet = "… " + snippet;
        if (start + length < source.Length)
            snippet += " …";
        return snippet;
    }

    private sealed record SearchCandidate(
        ProjectSearchResultKind Kind,
        Guid Id,
        string Title,
        string Content,
        string Href,
        DateTime Timestamp,
        ProjectSearchTimestampKind TimestampKind);
}
