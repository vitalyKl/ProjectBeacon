namespace ProjectBeacon.Application.Context;

using Domain.Entities.Context;
using Domain.Enums;

/// <summary>
/// Selects and merges the Context sections that apply to one project/repository/path/task target.
/// Both brief compilation and AGENTS.md export use this policy so they cannot silently disagree
/// about scope inheritance or source precedence.
/// </summary>
internal static class ContextSectionSelector
{
    private static readonly string[] NeverDropSections =
        ["non_goals", "security", "definition_of_done"];

    public static IList<ContextSection> SelectAndOrder(
        IEnumerable<ContextSection> nodes,
        Guid? repoId,
        string targetPath,
        Guid? taskId)
    {
        var applicable = nodes
            .Where(section => IsApplicable(section, repoId, targetPath, taskId))
            .ToList();

        var merged = MergeSections(applicable);
        return OrderSections(merged);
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
            // a broader scope: Project < Repo < deepest matching Path < Task.
            var mostSpecific = group.Max(section => ScopeRank(section.ScopeType));
            var selected = group.Where(section => ScopeRank(section.ScopeType) == mostSpecific).ToList();
            if (mostSpecific == ScopeRank(ContextScopeType.Path))
            {
                var deepestPath = selected.Max(section => ContextScopeRules.PathDepth(section.Path));
                selected = selected
                    .Where(section => ContextScopeRules.PathDepth(section.Path) == deepestPath)
                    .ToList();
            }

            // Beacon-authored Native content remains authoritative over imported copies
            // with the same logical section id and effective scope.
            var native = selected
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
            foreach (var imported in selected
                .Where(section => !string.IsNullOrWhiteSpace(section.SourcePath))
                .GroupBy(section => section.SourcePath!, StringComparer.Ordinal))
            {
                merged.Add(imported
                    .OrderByDescending(section => section.UpdatedAt)
                    .First());
            }

            var legacy = selected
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

    public static string GetLogicalSectionKey(ContextSection section) =>
        section.SectionId == "custom" && !string.IsNullOrEmpty(section.Key)
            ? $"custom:{section.Key}"
            : section.SectionId;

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

        return sections.OrderBy(section =>
            {
                if (NeverDropSections.Contains(section.SectionId))
                    return -1000 + Array.IndexOf(NeverDropSections, section.SectionId);

                return priorityOrder.TryGetValue(section.SectionId, out var priority) ? priority : 1000;
            })
            .ThenBy(section => section.SectionId, StringComparer.Ordinal)
            .ThenBy(section => section.SourcePath ?? string.Empty, StringComparer.Ordinal)
            .ToList();
    }
}
