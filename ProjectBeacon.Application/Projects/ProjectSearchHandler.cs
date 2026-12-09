namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Context;
using Domain.Entities.Reports;
using Domain.Entities.Roadmap;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>A deterministic, tenant-bound result from project content search.</summary>
public sealed record ProjectSearchItemDto(
    Guid Id,
    string Kind,
    string Title,
    string Snippet,
    DateTime UpdatedAt);

/// <summary>Bounded search results for one active project.</summary>
public sealed record ProjectSearchResultDto(
    Guid ProjectId,
    string Query,
    IReadOnlyList<ProjectSearchItemDto> Items,
    bool Truncated);

public sealed record SearchProjectRequest(Guid ProjectId, string Query, int? Limit = null);

public sealed record SearchProjectCommand(SearchProjectRequest Request, ActorContext Actor)
    : ICommand<Result<ProjectSearchResultDto>>;

/// <summary>
/// Searches only content that is already visible in the selected active project.
/// Every result category is gated by its canonical resource permission; EF query filters
/// and PostgreSQL RLS remain in force for all reads.
/// </summary>
public sealed class SearchProjectHandler
    : ICommandHandler<SearchProjectCommand, Result<ProjectSearchResultDto>>
{
    public const int DefaultLimit = 25;
    public const int MaximumLimit = 50;
    public const int MaximumQueryLength = 128;
    private const int SnippetLength = 220;

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public SearchProjectHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<ProjectSearchResultDto>> HandleAsync(
        SearchProjectCommand command,
        CancellationToken ct = default)
    {
        if (command.Request.ProjectId == Guid.Empty)
            return Result.Failure<ProjectSearchResultDto>(
                "Project id is required.", ErrorKind.Validation);

        if (!command.Actor.IsHuman)
            return Result.Forbidden<ProjectSearchResultDto>();

        var query = command.Request.Query?.Trim() ?? string.Empty;
        if (query.Length < 2 || query.Length > MaximumQueryLength
            || query.Any(char.IsControl))
            return Result.Failure<ProjectSearchResultDto>(
                $"Search query must contain 2 to {MaximumQueryLength} printable characters.",
                ErrorKind.Validation);

        var limit = Math.Clamp(command.Request.Limit ?? DefaultLimit, 1, MaximumLimit);
        var term = query.ToLowerInvariant();

        await using var db = _dbFactory.CreateDbContext();

        var canReadProject = await CanReadAsync(
            db, command.Actor, ResourceType.Project, command.Request.ProjectId, ct);
        var canReadTasks = await CanReadAsync(
            db, command.Actor, ResourceType.Task, command.Request.ProjectId, ct);
        var canReadContext = await CanReadAsync(
            db, command.Actor, ResourceType.Context, command.Request.ProjectId, ct);
        var canReadDecisions = await CanReadAsync(
            db, command.Actor, ResourceType.Decision, command.Request.ProjectId, ct);
        var canReadReports = await CanReadAsync(
            db, command.Actor, ResourceType.Report, command.Request.ProjectId, ct);

        if (!canReadProject && !canReadTasks && !canReadContext
            && !canReadDecisions && !canReadReports)
            return Result.Forbidden<ProjectSearchResultDto>();

        var matches = new List<ProjectSearchItemDto>();
        var truncated = false;
        var projectId = command.Request.ProjectId;

        if (canReadProject)
        {
            var rows = await db.Projects.AsNoTracking()
                .Where(project => project.Id == projectId && project.DeletedAtUtc == null
                    && (project.Name.ToLower().Contains(term)
                        || (project.Description != null && project.Description.ToLower().Contains(term))))
                .Select(project => new SearchSource(
                    project.Id, project.Name, project.Description ?? string.Empty, project.UpdatedAt ?? project.CreatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Project", query, limit, ref truncated);
        }

        if (canReadTasks)
        {
            var rows = await db.Tasks.AsNoTracking()
                .Where(task => task.ProjectId == projectId
                    && (task.Title.ToLower().Contains(term)
                        || (task.Description != null && task.Description.ToLower().Contains(term))))
                .OrderByDescending(task => task.CreatedAt)
                .Select(task => new SearchSource(
                    task.Id, task.Title, task.Description ?? string.Empty, task.CreatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Task", query, limit, ref truncated);
        }

        if (canReadContext)
        {
            var rows = await db.ContextSections.AsNoTracking()
                .Where(section => section.ProjectId == projectId
                    && (section.Title.ToLower().Contains(term)
                        || section.BodyMarkdown.ToLower().Contains(term)))
                .OrderByDescending(section => section.UpdatedAt)
                .Select(section => new SearchSource(
                    section.Id, section.Title, section.BodyMarkdown, section.UpdatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Context", query, limit, ref truncated);
        }

        if (canReadDecisions)
        {
            var rows = await db.Decisions.AsNoTracking()
                .Where(decision => decision.ProjectId == projectId
                    && (decision.Title.ToLower().Contains(term)
                        || decision.Context.ToLower().Contains(term)
                        || decision.DecisionBody.ToLower().Contains(term)
                        || (decision.Consequences != null && decision.Consequences.ToLower().Contains(term))))
                .OrderByDescending(decision => decision.CreatedAt)
                .Select(decision => new SearchSource(
                    decision.Id,
                    decision.Title,
                    decision.Context + " " + decision.DecisionBody + " " + (decision.Consequences ?? string.Empty),
                    decision.CreatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Decision", query, limit, ref truncated);
        }

        if (canReadTasks)
        {
            // Release list/detail uses the canonical Task/Read permission.
            var rows = await db.Releases.AsNoTracking()
                .Where(release => release.ProjectId == projectId
                    && (release.Name.ToLower().Contains(term)
                        || (release.Description != null && release.Description.ToLower().Contains(term))
                        || (release.TargetVersion != null && release.TargetVersion.ToLower().Contains(term))
                        || release.TargetBranch.ToLower().Contains(term)))
                .OrderByDescending(release => release.UpdatedAt ?? release.CreatedAt)
                .Select(release => new SearchSource(
                    release.Id,
                    release.Name,
                    (release.Description ?? string.Empty) + " "
                        + (release.TargetVersion ?? string.Empty) + " " + release.TargetBranch,
                    release.UpdatedAt ?? release.CreatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Release", query, limit, ref truncated);
        }

        if (canReadReports)
        {
            var rows = await db.Reports.AsNoTracking()
                .Where(report => report.ProjectId == projectId
                    && (report.Title.ToLower().Contains(term)
                        || report.BodyMarkdown.ToLower().Contains(term)))
                .OrderByDescending(report => report.CreatedAt)
                .Select(report => new SearchSource(
                    report.Id, report.Title, report.BodyMarkdown, report.CreatedAt))
                .Take(limit + 1)
                .ToListAsync(ct);
            AddMatches(matches, rows, "Report", query, limit, ref truncated);
        }

        var ordered = matches
            .OrderByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count > limit)
        {
            truncated = true;
            ordered.RemoveRange(limit, ordered.Count - limit);
        }

        return Result.Ok(new ProjectSearchResultDto(projectId, query, ordered, truncated));
    }

    private async Task<bool> CanReadAsync(
        IBeaconDb db,
        ActorContext actor,
        ResourceType resource,
        Guid projectId,
        CancellationToken ct)
    {
        var access = await _authorization.CanAsync(
            db, actor, resource, AuthAction.Read, projectId: projectId, ct: ct);
        return access.Success;
    }

    private static void AddMatches(
        ICollection<ProjectSearchItemDto> target,
        IReadOnlyList<SearchSource> rows,
        string kind,
        string query,
        int limit,
        ref bool truncated)
    {
        if (rows.Count > limit)
            truncated = true;

        foreach (var row in rows.Take(limit))
            target.Add(new ProjectSearchItemDto(
                row.Id, kind, row.Title, BuildSnippet(row.Text, query), row.UpdatedAt));
    }

    private static string BuildSnippet(string? value, string query)
    {
        var text = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        if (text.Length == 0)
            return string.Empty;

        var index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var start = index < 0 ? 0 : Math.Max(0, index - 70);
        if (start > 0)
            start = Math.Min(start, Math.Max(0, text.Length - SnippetLength));

        var length = Math.Min(SnippetLength, text.Length - start);
        var snippet = text.Substring(start, length).Trim();
        if (start > 0)
            snippet = "…" + snippet;
        if (start + length < text.Length)
            snippet += "…";
        return snippet;
    }

    private sealed record SearchSource(Guid Id, string Title, string Text, DateTime UpdatedAt);
}
