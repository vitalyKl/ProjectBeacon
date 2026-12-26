namespace ProjectBeacon.Cli.Client.TaskMemory;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Outcome of one optimistic-concurrency save attempt.</summary>
internal readonly record struct TaskMemorySaveResult(bool IsConflict, int Revision)
{
    public static TaskMemorySaveResult Ok(int revision) => new(false, revision);
    public static TaskMemorySaveResult Conflict(int currentRevision) => new(true, currentRevision);
}

/// <summary>Outcome of one serialized read-modify-write mutation.</summary>
internal readonly record struct TaskMemoryMutationResult<T>(T Value, int Revision)
{
    public static TaskMemoryMutationResult<T> Ok(T value, int revision) => new(value, revision);
}

/// <summary>
/// Durable per-task memory store for the workstation. One JSON aggregate per (project, task),
/// written atomically (temp file plus move) and serialized through a per-key gate. Every mutation
/// bumps the aggregate revision so callers can detect stale reads (optimistic concurrency) and a
/// later server-sync layer can reconcile by revision and event id without reworking the shape.
/// </summary>
internal sealed class TaskMemoryStore
{
    public const int SchemaVersion = 1;

    private readonly Func<string> _resolveDataRoot;
    private readonly ConcurrentDictionary<TaskMemoryKey, TaskMemoryEntry> _cache = new();

    public TaskMemoryStore(Func<string> resolveDataRoot)
    {
        ArgumentNullException.ThrowIfNull(resolveDataRoot);
        _resolveDataRoot = resolveDataRoot;
    }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false
    };

    public async Task<TaskMemoryState> LoadAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var entry = await GetOrLoadEntryAsync(new TaskMemoryKey(projectId, taskId), ct);
        return entry.State;
    }

    /// <summary>
    /// Persists <paramref name="state"/> only when its revision still equals <paramref name="expectedRevision"/>;
    /// a mismatch means a rival mutation landed and the caller must re-read instead of overwrite.
    /// </summary>
    public async Task<TaskMemorySaveResult> SaveAsync(
        TaskMemoryState state,
        int expectedRevision,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        var entry = await GetOrLoadEntryAsync(new TaskMemoryKey(state.ProjectId, state.TaskId), ct);
        await entry.Persistence.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(entry.State, state) || entry.State.Revision != expectedRevision)
                return TaskMemorySaveResult.Conflict(entry.State.Revision);

            entry.State.Revision++;
            entry.State.UpdatedAt = DateTime.UtcNow;
            await PersistAsync(entry.State, ResolveKeyPath(new TaskMemoryKey(state.ProjectId, state.TaskId)), ct);
            return TaskMemorySaveResult.Ok(entry.State.Revision);
        }
        finally
        {
            entry.Persistence.Release();
        }
    }

    /// <summary>
    /// Runs one read-modify-write under the per-key gate: the mutation sees the current aggregate,
    /// and a successful mutation bumps the revision and persists atomically. Mutations that throw
    /// leave the stored aggregate untouched.
    /// </summary>
    public async Task<TaskMemoryMutationResult<T>> MutateAsync<T>(
        Guid projectId,
        Guid taskId,
        Func<TaskMemoryState, Task<T>> mutate,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var key = new TaskMemoryKey(projectId, taskId);
        var entry = await GetOrLoadEntryAsync(key, ct);
        await entry.Persistence.WaitAsync(ct);
        try
        {
            var value = await mutate(entry.State);
            entry.State.Revision++;
            entry.State.UpdatedAt = DateTime.UtcNow;
            await PersistAsync(entry.State, ResolveKeyPath(key), ct);
            return TaskMemoryMutationResult<T>.Ok(value, entry.State.Revision);
        }
        finally
        {
            entry.Persistence.Release();
        }
    }

    /// <summary>Drops the in-memory copy so the next load re-reads disk (tests and out-of-band recovery).</summary>
    public void Invalidate(Guid projectId, Guid taskId) => _cache.TryRemove(new TaskMemoryKey(projectId, taskId), out _);

    public static string ResolvePath(string dataRoot, Guid projectId, Guid taskId)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required.", nameof(projectId));
        if (taskId == Guid.Empty)
            throw new ArgumentException("Task id is required.", nameof(taskId));

        var root = string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectBeacon")
            : dataRoot;
        return Path.Combine(root, "task-memory", projectId.ToString("N"), taskId.ToString("N") + ".json");
    }

    /// <summary>
    /// Resolves the workstation data root the same way the session store does: the parent of the
    /// configured <c>AgentDataDir</c>, or <c>%LocalAppData%\ProjectBeacon</c> when unset. Task memory
    /// lives under <c>{root}/task-memory</c>, alongside <c>{root}/sessions</c>.
    /// </summary>
    public static string ResolveDataRoot(string? agentDataDir)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(agentDataDir)
            ? Path.Combine(localAppData, "ProjectBeacon")
            : Path.GetDirectoryName(Path.GetFullPath(agentDataDir)) ?? localAppData;
    }

    public static TaskMemoryState CreateEmpty(Guid projectId, Guid taskId)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required.", nameof(projectId));
        if (taskId == Guid.Empty)
            throw new ArgumentException("Task id is required.", nameof(taskId));

        var now = DateTime.UtcNow;
        return new TaskMemoryState
        {
            SchemaVersion = SchemaVersion,
            ProjectId = projectId,
            TaskId = taskId,
            CreatedAt = now,
            UpdatedAt = now,
            Revision = 0
        };
    }

    private string ResolveKeyPath(TaskMemoryKey key) => ResolvePath(_resolveDataRoot(), key.ProjectId, key.TaskId);

    private async Task<TaskMemoryEntry> GetOrLoadEntryAsync(TaskMemoryKey key, CancellationToken ct)
    {
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        var path = ResolveKeyPath(key);
        TaskMemoryState state;
        if (File.Exists(path))
        {
            var text = await File.ReadAllTextAsync(path, ct);
            state = JsonSerializer.Deserialize<TaskMemoryState>(text, JsonOptions)
                ?? throw new InvalidDataException("Stored task memory is invalid.");
            if (state.ProjectId != key.ProjectId || state.TaskId != key.TaskId)
                throw new InvalidDataException("Stored task memory does not match the requested task.");
            if (state.SchemaVersion > SchemaVersion)
                throw new InvalidDataException(
                    $"Stored task memory schema {state.SchemaVersion} is newer than supported {SchemaVersion}.");
        }
        else
        {
            state = CreateEmpty(key.ProjectId, key.TaskId);
        }

        var entry = new TaskMemoryEntry(state);
        return _cache.GetOrAdd(key, entry);
    }

    private static async Task PersistAsync(TaskMemoryState state, string path, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("The task memory path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(state, JsonOptions), ct);
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporaryPath); } catch { }
            throw;
        }
    }

    private readonly record struct TaskMemoryKey(Guid ProjectId, Guid TaskId);

    private sealed class TaskMemoryEntry(TaskMemoryState state)
    {
        public TaskMemoryState State { get; } = state;
        public SemaphoreSlim Persistence { get; } = new(1, 1);
    }
}