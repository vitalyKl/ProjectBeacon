namespace ProjectBeacon.Application.Context;

using Application.Common;
using Application.Authorization;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Project to compile, optional repo, path, and task scope, token budget, and which capsules to attach.
/// </summary>
public record CompileBriefRequest(
    Guid ProjectId,
    Guid? RepoId,
    string? Path,
    Guid? TaskId,
    int? BudgetTokens,
    bool IncludeHandoff,
    bool IncludeChangedScope,
    bool IncludeTreeCapsule,
    string? TreeCapsule = null,
    string? ChangedScope = null);
/// <summary>
/// Command for compile brief.
/// </summary>
public record CompileBriefCommand(CompileBriefRequest Request, ActorContext Actor) : ICommand<Result<CompileBriefResult>>;
/// <summary>
/// Compiled brief markdown, hash, revision, and token estimate.
/// </summary>
public record CompileBriefResult(
    string SchemaVersion,
    string CompilerVersion,
    string ProjectId,
    string ProjectName,
    string CompiledAt,
    string RevisionId,
    string CompiledHash,
    string BriefMarkdown,
    int TokenEstimate,
    bool BudgetOverflow,
    IList<string> DroppedSections);
/// <summary>
/// Compiles the project brief. Fails when the project is missing. The budget and never-drop sections are applied in this handler.
/// </summary>
public class CompileBriefHandler
{
    private static readonly string[] NeverDropSections =
        ["non_goals", "security", "definition_of_done"];

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public CompileBriefHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<CompileBriefResult>> HandleAsync(CompileBriefCommand command, CancellationToken ct = default)
    {
        if (command.Request.IncludeHandoff)
            return Result.Failure<CompileBriefResult>(
                "Handoff capsules are not supported because no authoritative handoff source is available.",
                ErrorKind.Validation);

        if (!ContextScopeRules.TryNormalizeCompileTarget(
                command.Request.RepoId,
                command.Request.TaskId,
                command.Request.Path,
                out var targetPath,
                out var targetError))
            return Result.Failure<CompileBriefResult>(targetError ?? "Compile target is invalid.");

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Context, AuthAction.Execute,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<CompileBriefResult>(permission);

        var project = await db.Projects
            .FirstOrDefaultAsync(p => p.Id == command.Request.ProjectId, ct);

        if (project is null)
            return Result.Failure<CompileBriefResult>("Project not found.", ErrorKind.NotFound);

        if (command.Request.RepoId is { } repoId
            && !await db.Projects.AnyAsync(
                candidate => candidate.Id == repoId && candidate.OrgId == project.OrgId, ct))
            return Result.Failure<CompileBriefResult>("Repository project was not found in this organization.", ErrorKind.NotFound);

        var budget = command.Request.BudgetTokens ?? 8000;

        TaskItem? task = null;
        if (command.Request.TaskId is { } taskId)
        {
            // ContextRead authorizes compiling project knowledge, but a task-scoped brief
            // also contains the task title and description. Keep that data behind TaskRead.
            var taskPermission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Task, AuthAction.Read,
                projectId: command.Request.ProjectId, ct: ct);
            if (!taskPermission.Success)
                return Result.Failure<CompileBriefResult>(taskPermission);

            task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.ProjectId == command.Request.ProjectId, ct);
            if (task is null)
                return Result.Failure<CompileBriefResult>("Task not found in this project.", ErrorKind.NotFound);
        }

        var nodes = await db.ContextSections
            .Where(section => section.ProjectId == command.Request.ProjectId)
            .ToListAsync(ct);
        var applicableNodes = nodes
            .Where(section => IsApplicable(section, command.Request.RepoId, targetPath, command.Request.TaskId))
            .ToList();
        var sections = MergeSections(applicableNodes);
        var ordered = OrderSections(sections);

        var constraints = await db.Constraints
            .Where(c => c.ProjectId == command.Request.ProjectId && c.Status == ConstraintStatus.Active)
            .ToListAsync(ct);

        var decisions = await db.Decisions
            .Where(d => d.ProjectId == command.Request.ProjectId && d.Status == DecisionStatus.Accepted)
            .ToListAsync(ct);

        var briefParts = new List<(string Id, string Markdown, bool NeverDrop)>();

        if (task is not null)
        {
            var desc = string.IsNullOrWhiteSpace(task.Description) ? task.Title : $"{task.Title}\n\n{task.Description}";
            briefParts.Add(("task_description", $"## Task\n\n{desc}", true));
        }

        foreach (var section in ordered.Where(s => NeverDropSections.Contains(s.SectionId)))
        {
            briefParts.Add((GetSectionOutputId(section), $"## {section.Title}\n\n{section.BodyMarkdown}", true));
        }

        if (constraints.Count > 0)
        {
            var constraintLines = constraints.Select(c => $"- [{c.Kind}] {c.Body}");
            var contradiction = FindContradiction(constraints);
            var body = string.Join("\n", constraintLines);
            if (contradiction is not null)
                body += $"\n\nWarning: conflicting constraints on `{contradiction}` (Must vs MustNot).";
            briefParts.Add(("constraints", $"## Constraints\n\n{body}", true));
        }

        if (decisions.Count > 0)
        {
            var decisionBlocks = decisions.Select(d =>
            {
                var consequences = string.IsNullOrWhiteSpace(d.Consequences)
                    ? ""
                    : $"\n\nConsequences: {d.Consequences}";
                return $"### {d.Title}\n\n{d.DecisionBody}{consequences}";
            });
            briefParts.Add(("decisions", "## Decisions\n\n" + string.Join("\n\n", decisionBlocks), false));
        }

        briefParts.Add(("tools",
            "## Tools for this task\n\n- `context_compile` — compile this brief\n- `claim_task` / `finish_work` — task lifecycle\n- `get_tree` / `search_code` / `get_changed_scope` — code index (when the local daemon is connected)\n- `read_file` / `write_file` / `apply_patch` — Beacon file tools (when the local daemon is connected)",
            true));

        if (command.Request.IncludeTreeCapsule
            && !string.IsNullOrWhiteSpace(command.Request.TreeCapsule))
        {
            var tree = TrimToTokens(command.Request.TreeCapsule, budget);
            if (tree.Length > 0)
                briefParts.Add(("tree_capsule", "## Tree\n\n" + tree, false));
        }

        if (command.Request.IncludeChangedScope
            && !string.IsNullOrWhiteSpace(command.Request.ChangedScope))
        {
            var scope = TrimToTokens(command.Request.ChangedScope, budget);
            if (scope.Length > 0)
                briefParts.Add(("changed_scope", "## Changed scope\n\n" + scope, false));
        }

        foreach (var section in ordered.Where(s => !NeverDropSections.Contains(s.SectionId)))
        {
            briefParts.Add((GetSectionOutputId(section), $"## {section.Title}\n\n{section.BodyMarkdown}", false));
        }

        var kept = new List<string>();
        var dropped = new List<string>();
        var usedTokens = 0;

        foreach (var (id, markdown, neverDrop) in briefParts)
        {
            var tokens = Tokenizer.CountTokens(markdown);
            if (neverDrop || usedTokens + tokens <= budget)
            {
                kept.Add(markdown);
                usedTokens += tokens;
            }
            else
            {
                dropped.Add(id);
            }
        }

        var briefMarkdown = $"# {project.Name}\n\n" + string.Join("\n\n", kept);
        var totalTokens = Tokenizer.CountTokens(briefMarkdown);
        var overflow = totalTokens > budget || dropped.Count > 0;

        var compiledHash = ComputeHash(briefMarkdown);
        var revision = ContextRevision.Create(
            compiledHash: compiledHash,
            briefMarkdown: briefMarkdown,
            briefJson: "",
            tokenEstimate: totalTokens,
            projectId: command.Request.ProjectId,
            sourceNodeIds: sections.Select(section => section.Id).Distinct().ToList(),
            targetRepoId: command.Request.RepoId?.ToString(),
            targetPath: targetPath.Length == 0 ? null : targetPath,
            targetTaskId: command.Request.TaskId?.ToString());

        db.ContextRevisions.Add(revision);
        await db.SaveChangesAsync(ct);

        return Result.Ok(new CompileBriefResult(
            SchemaVersion: "1",
            CompilerVersion: "1.0.0",
            ProjectId: project.Id.ToString(),
            ProjectName: project.Name,
            CompiledAt: DateTime.UtcNow.ToString("o"),
            RevisionId: revision.Id.ToString(),
            CompiledHash: compiledHash,
            BriefMarkdown: briefMarkdown,
            TokenEstimate: totalTokens,
            BudgetOverflow: overflow,
            DroppedSections: dropped));
    }

    private static string TrimToTokens(string text, int maxTokens)
    {
        var trimmed = text.Trim();
        if (maxTokens <= 0 || Tokenizer.CountTokens(trimmed) <= maxTokens)
            return maxTokens <= 0 ? "" : trimmed;

        var low = 0;
        var high = trimmed.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Tokenizer.CountTokens(trimmed[..mid]) <= maxTokens)
                low = mid;
            else
                high = mid - 1;
        }

        return low == 0 ? "" : trimmed[..low];
    }

    private static string? FindContradiction(IReadOnlyList<Constraint> constraints)
    {
        foreach (var group in constraints.GroupBy(c => c.ScopePath ?? string.Empty))
        {
            var kinds = group.Select(c => c.Kind).ToHashSet();
            if (kinds.Contains(ConstraintKind.Must) && kinds.Contains(ConstraintKind.MustNot))
                return group.Key.Length == 0 ? "(project)" : group.Key;
        }

        return null;
    }

    private static bool IsApplicable(
        ContextSection section,
        Guid? repoId,
        string targetPath,
        Guid? taskId)
    {
        // NeedsReview sections are proposals, not accepted project knowledge.
        if (section.ReviewState != ContextReviewState.Reviewed)
            return false;

        if (!ContextScopeRules.TryNormalize(
                section.ScopeType, section.RepoId, section.TaskId, section.Path,
                out var sectionPath, out _))
            return false;

        return section.ScopeType switch
        {
            ContextScopeType.Project => true,
            ContextScopeType.Repo => repoId == section.RepoId,
            ContextScopeType.Path => repoId == section.RepoId
                && targetPath.Length > 0
                && ContextScopeRules.IsPathAtOrBelow(targetPath, sectionPath),
            ContextScopeType.Task => taskId == section.TaskId,
            _ => false
        };
    }

    private static IList<ContextSection> MergeSections(IList<ContextSection> nodes)
    {
        var merged = new List<ContextSection>();

        foreach (var group in nodes.GroupBy(GetLogicalSectionKey, StringComparer.Ordinal))
        {
            // A more specific applicable scope replaces the same logical section from
            // a broader scope: Project < Repo < Path (deepest matching path) < Task.
            var mostSpecific = group.Max(section => ScopeRank(section.ScopeType));
            var selected = group.Where(section => ScopeRank(section.ScopeType) == mostSpecific).ToList();
            if (mostSpecific == ScopeRank(ContextScopeType.Path))
            {
                var deepestPath = selected.Max(section => ContextScopeRules.PathDepth(section.Path));
                selected = selected
                    .Where(section => ContextScopeRules.PathDepth(section.Path) == deepestPath)
                    .ToList();
            }
            var scopedGroup = selected;
            // Beacon-authored Native content remains authoritative over imported copies
            // with the same logical section id.
            var native = scopedGroup
                .Where(section => section.Source == ContextSource.Native)
                .OrderByDescending(section => section.UpdatedAt)
                .FirstOrDefault();
            if (native is not null)
            {
                merged.Add(native);
                continue;
            }

            // Imported files with the same basename are distinct inputs when their
            // SourcePath differs. Keep one latest revision per source file.
            foreach (var imported in scopedGroup
                .Where(section => !string.IsNullOrWhiteSpace(section.SourcePath))
                .GroupBy(section => section.SourcePath!, StringComparer.Ordinal))
            {
                merged.Add(imported
                    .OrderByDescending(section => section.UpdatedAt)
                    .First());
            }

            var legacy = scopedGroup
                .Where(section => string.IsNullOrWhiteSpace(section.SourcePath))
                .OrderByDescending(section => section.UpdatedAt)
                .FirstOrDefault();
            if (legacy is not null)
                merged.Add(legacy);
        }

        return merged;
    }

    private static int ScopeRank(ContextScopeType scopeType) => scopeType switch
    {
        ContextScopeType.Project => 0,
        ContextScopeType.Repo => 1,
        ContextScopeType.Path => 2,
        ContextScopeType.Task => 3,
        _ => -1
    };

    private static string GetLogicalSectionKey(ContextSection section) =>
        section.SectionId == "custom" && !string.IsNullOrEmpty(section.Key)
            ? $"custom:{section.Key}"
            : section.SectionId;

    private static string GetSectionOutputId(ContextSection section)
    {
        var logicalKey = GetLogicalSectionKey(section);
        return section.Source != ContextSource.Native && !string.IsNullOrWhiteSpace(section.SourcePath)
            ? $"{logicalKey}:imported-{ComputeHash(section.SourcePath)[..8]}"
            : logicalKey;
    }

    private static IList<ContextSection> OrderSections(IList<ContextSection> sections)
    {
        var priorityOrder = new Dictionary<string, int>
        {
            { "pitfalls", 0 },
            { "conventions", 1 },
            { "architecture", 2 },
            { "commands", 3 },
            { "goals", 4 },
            { "stack", 5 },
            { "style", 6 },
            { "glossary", 7 },
            { "ownership", 8 }
        };

        return sections.OrderBy(s =>
            {
                if (NeverDropSections.Contains(s.SectionId))
                    return -1000 + Array.IndexOf(NeverDropSections, s.SectionId);

                return priorityOrder.TryGetValue(s.SectionId, out var prio) ? prio : 1000;
            })
            .ThenBy(s => s.SectionId, StringComparer.Ordinal)
            .ThenBy(s => s.SourcePath ?? string.Empty, StringComparer.Ordinal)
            .ToList();
    }

    private static string ComputeHash(string text)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}