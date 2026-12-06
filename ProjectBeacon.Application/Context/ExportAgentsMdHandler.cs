namespace ProjectBeacon.Application.Context;

using Application.Common;
using Application.Authorization;
using Domain.Entities.Context;
using System.Text.Json;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Exports the reusable Project/Repo/Path Context view as AGENTS.md markdown.
/// Task-scoped context is excluded, and selection/merge semantics are shared with CompileBrief.
/// </summary>
public class ExportAgentsMdHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ExportAgentsMdHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<string>> HandleAsync(ExportAgentsMdCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Context, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<string>(permission);

        if (!ContextScopeRules.TryNormalizeCompileTarget(
                command.Request.RepoId, null, command.Request.Path,
                out var targetPath, out var targetError))
            return Result.Failure<string>(targetError ?? "Export target is invalid.", ErrorKind.Validation);

        var project = await db.Projects
            .Where(item => item.Id == command.Request.ProjectId)
            .Select(item => new { item.Id, item.OrgId })
            .FirstOrDefaultAsync(ct);
        if (project is null)
            return Result.Failure<string>("Project not found.", ErrorKind.NotFound);

        if (command.Request.RepoId is { } repoId
            && !await db.Projects.AnyAsync(
                candidate => candidate.Id == repoId && candidate.OrgId == project.OrgId, ct))
            return Result.Failure<string>(
                "Repository project was not found in this organization.", ErrorKind.NotFound);

        var nodes = await db.ContextSections
            .Where(section => section.ProjectId == command.Request.ProjectId)
            .ToListAsync(ct);
        // Task-scoped context is deliberately excluded from AGENTS.md. This file is
        // reusable project/repository guidance, not a task-specific prompt.
        var sections = ContextSectionSelector.SelectAndOrder(
            nodes, command.Request.RepoId, targetPath, taskId: null);

        var scope = targetPath.Length > 0
            ? "path"
            : command.Request.RepoId is null ? "project" : "repo";
        var header = new List<string>
        {
            "---",
            "managed-by: projectbeacon",
            "revision: uncompiled",
            $"scope: {scope}"
        };
        if (command.Request.RepoId is { } selectedRepoId)
            header.Add($"repo-id: {JsonSerializer.Serialize(selectedRepoId.ToString("D"))}");
        if (targetPath.Length > 0)
            header.Add($"path: {JsonSerializer.Serialize(targetPath)}");
        header.Add("---");
        header.Add(string.Empty);

        var content = sections.Select(section => $"## {section.Title}\n\n{section.BodyMarkdown}");
        var markdown = string.Join("\n", header) + "\n" + string.Join("\n\n", content);
        return Result.Ok(markdown);
    }
}