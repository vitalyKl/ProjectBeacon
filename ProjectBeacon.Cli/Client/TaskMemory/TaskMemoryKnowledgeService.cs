namespace ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>Compact projection of a knowledge entry for search results; full content is read separately.</summary>
internal sealed record KnowledgeSearchResult(
    Guid Id,
    KnowledgeEntryType Type,
    string Title,
    IReadOnlyList<string> Tags,
    KnowledgeConfidence Confidence,
    KnowledgeFreshness Freshness,
    int Version,
    TaskMemoryScope Scope,
    Guid? SubtaskId,
    IReadOnlyList<string> PlanRefs,
    int SourceCount,
    DateTime UpdatedAt);

/// <summary>
/// Knowledge-base operations over <see cref="TaskMemoryStore"/>: typed, scoped, sourced, and
/// confidence-marked entries with version history. Search returns compact projections and honours
/// task/subtask separation (a subtask sees shared task knowledge plus its own, never a sibling's).
/// Updating supersedes into a new version and retains history; archiving marks without deleting.
/// </summary>
internal sealed class TaskMemoryKnowledgeService(TaskMemoryStore store)
{
    private const int DefaultSearchTake = 50;

    private readonly TaskMemoryStore _store = store;

    public async Task<KnowledgeEntry> SaveKnowledgeAsync(
        Guid projectId,
        Guid taskId,
        KnowledgeEntryType type,
        string title,
        string content,
        IReadOnlyList<string>? tags,
        TaskMemoryScope scope,
        Guid? subtaskId,
        KnowledgeConfidence confidence,
        IReadOnlyList<string>? sources,
        IReadOnlyList<string>? planRefs,
        string? author,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new TaskMemoryValidationException("A knowledge entry requires a title.");
        if (string.IsNullOrWhiteSpace(content))
            throw new TaskMemoryValidationException("A knowledge entry requires content.");
        if (scope == TaskMemoryScope.Subtask && subtaskId is null)
            throw new TaskMemoryValidationException("Subtask-scoped knowledge requires a subtask id.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            var entry = new KnowledgeEntry
            {
                TaskId = taskId,
                Scope = scope,
                SubtaskId = subtaskId,
                Type = type,
                Title = title.Trim(),
                Content = content,
                Tags = NormalizeTags(tags),
                Author = author,
                Confidence = confidence,
                Sources = sources?.Select(s => s.Trim()).Where(s => s.Length > 0).ToList() ?? [],
                PlanRefs = planRefs?.Select(p => p.Trim()).Where(p => p.Length > 0).ToList() ?? [],
                Version = 1,
                Freshness = KnowledgeFreshness.Current,
                CreatedAt = now,
                UpdatedAt = now
            };
            state.Knowledge.Add(entry);
            state.KnowledgeRevision++;
            TaskMemoryService.AppendJournal(
                state, TaskMemoryJournalKind.KnowledgeCreated, entry.Title, subtaskId, author, refs: [entry.Id.ToString()]);
            return Task.FromResult(entry);
        }, ct);
        return result.Value;
    }

    public async Task<KnowledgeEntry> UpdateKnowledgeAsync(
        Guid projectId,
        Guid taskId,
        Guid entryId,
        int? expectedVersion,
        string? title,
        string? content,
        IReadOnlyList<string>? tags,
        KnowledgeConfidence? confidence,
        IReadOnlyList<string>? sources,
        IReadOnlyList<string>? planRefs,
        string? author,
        CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var entry = FindEntry(state, entryId);
            if (expectedVersion is { } version && version != entry.Version)
                throw new TaskMemoryConflictException(entry.Version, $"knowledge entry '{entry.Title}'");

            var oldVersion = entry.Version;
            var oldTitle = entry.Title;
            var oldContent = entry.Content;
            var oldAuthor = entry.Author;
            var oldUpdatedAt = entry.UpdatedAt;

            if (title is not null)
            {
                if (string.IsNullOrWhiteSpace(title))
                    throw new TaskMemoryValidationException("A knowledge entry title cannot be empty.");
                entry.Title = title.Trim();
            }
            if (content is not null)
            {
                if (string.IsNullOrWhiteSpace(content))
                    throw new TaskMemoryValidationException("A knowledge entry cannot be empty.");
                entry.Content = content;
            }
            if (tags is not null)
                entry.Tags = NormalizeTags(tags);
            if (confidence is { } conf)
                entry.Confidence = conf;
            if (sources is not null)
                entry.Sources = sources.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (planRefs is not null)
                entry.PlanRefs = planRefs.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (author is not null)
                entry.Author = author;

            entry.History.Add(new KnowledgeRevision
            {
                Version = oldVersion,
                Title = oldTitle,
                Content = oldContent,
                Author = oldAuthor,
                RecordedAt = oldUpdatedAt
            });
            entry.Version++;
            entry.UpdatedAt = DateTime.UtcNow;
            state.KnowledgeRevision++;
            TaskMemoryService.AppendJournal(
                state, TaskMemoryJournalKind.KnowledgeUpdated, entry.Title, entry.SubtaskId, author, refs: [entry.Id.ToString()]);
            return Task.FromResult(entry);
        }, ct);
        return result.Value;
    }

    public async Task<IReadOnlyList<KnowledgeSearchResult>> SearchKnowledgeAsync(
        Guid projectId,
        Guid taskId,
        string? query,
        KnowledgeEntryType? type,
        IReadOnlyList<string>? tags,
        Guid? subtaskId,
        bool includeArchived,
        int? take,
        CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        var limit = take is > 0 ? take.Value : DefaultSearchTake;

        return state.Knowledge
            .Where(entry => includeArchived || entry.Freshness == KnowledgeFreshness.Current)
            .Where(entry => type is null || entry.Type == type)
            .Where(entry => InScope(entry, subtaskId))
            .Where(entry => MatchesTags(entry, tags))
            .Where(entry => MatchesQuery(entry, query))
            .OrderByDescending(entry => entry.UpdatedAt)
            .Take(limit)
            .Select(Compact)
            .ToList();
    }

    public async Task<KnowledgeEntry> ReadKnowledgeAsync(
        Guid projectId, Guid taskId, Guid entryId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return FindEntry(state, entryId);
    }

    public async Task<KnowledgeEntry> LinkKnowledgeAsync(
        Guid projectId,
        Guid taskId,
        Guid entryId,
        IReadOnlyList<string>? planRefs,
        IReadOnlyList<string>? sources,
        IReadOnlyList<string>? tags,
        CancellationToken ct)
    {
        if (planRefs is null && sources is null && tags is null)
            throw new TaskMemoryValidationException("Linking requires plan refs, sources, or tags.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var entry = FindEntry(state, entryId);
            if (planRefs is not null)
                entry.PlanRefs = Merge(entry.PlanRefs, planRefs);
            if (sources is not null)
                entry.Sources = Merge(entry.Sources, sources);
            if (tags is not null)
                entry.Tags = Merge(entry.Tags, tags);
            entry.UpdatedAt = DateTime.UtcNow;
            state.KnowledgeRevision++;
            TaskMemoryService.AppendJournal(
                state, TaskMemoryJournalKind.KnowledgeLinked, entry.Title, entry.SubtaskId, refs: [entry.Id.ToString()]);
            return Task.FromResult(entry);
        }, ct);
        return result.Value;
    }

    public async Task<KnowledgeEntry> ArchiveKnowledgeAsync(
        Guid projectId, Guid taskId, Guid entryId, KnowledgeFreshness target, CancellationToken ct)
    {
        if (target is not (KnowledgeFreshness.Outdated or KnowledgeFreshness.Archived))
            throw new TaskMemoryValidationException("Archive must mark an entry Outdated or Archived, never Current.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var entry = FindEntry(state, entryId);
            entry.Freshness = target;
            entry.UpdatedAt = DateTime.UtcNow;
            state.KnowledgeRevision++;
            TaskMemoryService.AppendJournal(
                state, TaskMemoryJournalKind.KnowledgeArchived, entry.Title, entry.SubtaskId, refs: [entry.Id.ToString()]);
            return Task.FromResult(entry);
        }, ct);
        return result.Value;
    }

    // ---- Helpers ----

    private static KnowledgeEntry FindEntry(TaskMemoryState state, Guid entryId)
        => state.Knowledge.FirstOrDefault(k => k.Id == entryId)
            ?? throw new TaskMemoryValidationException($"Knowledge entry {entryId} does not exist.");

    private static KnowledgeSearchResult Compact(KnowledgeEntry entry) => new(
        entry.Id,
        entry.Type,
        entry.Title,
        entry.Tags,
        entry.Confidence,
        entry.Freshness,
        entry.Version,
        entry.Scope,
        entry.SubtaskId,
        entry.PlanRefs,
        entry.Sources.Count,
        entry.UpdatedAt);

    private static bool InScope(KnowledgeEntry entry, Guid? subtaskId)
        => subtaskId is null
            || entry.Scope == TaskMemoryScope.Task
            || (entry.Scope == TaskMemoryScope.Subtask && entry.SubtaskId == subtaskId);

    private static bool MatchesTags(KnowledgeEntry entry, IReadOnlyList<string>? tags)
        => tags is null || tags.Count == 0
            || entry.Tags.Any(tag => tags.Any(t => string.Equals(tag, t?.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static bool MatchesQuery(KnowledgeEntry entry, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var q = query.Trim();
        return entry.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || entry.Content.Contains(q, StringComparison.OrdinalIgnoreCase)
            || entry.Tags.Any(tag => tag.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null)
            return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var tag in tags)
        {
            var trimmed = tag.Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
                continue;
            result.Add(trimmed);
        }
        return result;
    }

    private static List<string> Merge(IReadOnlyList<string> existing, IReadOnlyList<string> additions)
    {
        var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var result = existing.ToList();
        foreach (var item in additions)
        {
            var trimmed = item.Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
                continue;
            result.Add(trimmed);
        }
        return result;
    }
}