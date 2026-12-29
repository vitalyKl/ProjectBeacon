namespace ProjectBeacon.Cli.Client;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
/// <summary>
/// Persisted control-plane URL, device token, and device id. Default file is client.json beside the user profile data. NeedsWizard is true until both URL and token are set.
/// </summary>
public sealed class ClientStore
{
    private const int ProtectedVersion = 2;

    public string Url { get; set; } = "";
    public string Token { get; set; } = "";
    public Guid DeviceId { get; set; }
    public int Version { get; set; }

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Token);

    public static bool NeedsWizard(ClientStore store) => !store.HasCredentials;

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectBeacon", "client.json");

    public static ClientStore Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            return new ClientStore();
        var json = File.ReadAllText(path);
        var store = JsonSerializer.Deserialize<ClientStore>(json, JsonOptions) ?? new ClientStore();
        if (store.Version >= ProtectedVersion && OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(store.Token))
            store.Token = TryDecryptToken(store.Token);
        return store;
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var snapshot = new ClientStore
        {
            Url = Url,
            Token = string.IsNullOrWhiteSpace(Token)
                ? ""
                : OperatingSystem.IsWindows() ? EncryptToken(Token) : Token,
            DeviceId = DeviceId,
            Version = ProtectedVersion
        };
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(temp, json);
            }
            else
            {
                using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(json);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string EncryptToken(string token)
    {
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(data);
    }

    [SupportedOSPlatform("windows")]
    private static string TryDecryptToken(string encoded)
    {
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(encoded), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (CryptographicException)
        {
            return "";
        }
        catch (FormatException)
        {
            return "";
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
}
/// <summary>
/// Local workstation.json: model root, llama-server binary, port 8080, concurrent port base 9000, and history directory. TryRead returns an error for a corrupt file and does not overwrite it. Load throws when that error is set.
/// </summary>
public sealed class WorkstationSettings
{
    public string? ModelsRoot { get; set; }
    public string? LlamaCppBin { get; set; }
    /// <summary>Port the local model runtime serves on. The persisted JSON key stays llamaSwapPort so existing workstation.json files keep working.</summary>
    [JsonPropertyName("llamaSwapPort")]
    public int ModelRuntimePort { get; set; } = 8080;
    /// <summary>Selected workstation agent harness. Native is the default; MAF is opt-in and experimental.</summary>
    public string AgentRuntime { get; set; } = "native";
    /// <summary>Workstation-wide native command policy: off, ask, or auto. Defaults to ask.</summary>
    public string CommandPolicy { get; set; } = "ask";
    /// <summary>
    /// Workstation-wide master switch for project-configured external MCP servers. This is not an individual server approval;
    /// per-project/per-server approvals are stored separately in ProjectMcpApprovalStore. Defaults to false.
    /// </summary>
    public bool AllowProjectMcpServers { get; set; }
    public int ConcurrentPortBase { get; set; } = 9000;
    /// <summary>Absolute cap for one native pipeline agent turn. The server lease is 75 minutes.</summary>
    public int PipelineTurnTimeoutMinutes { get; set; } = 60;
    /// <summary>Tokens reserved for the model response. Zero uses an automatic 25% of the context window.</summary>
    public int ContextResponseReserveTokens { get; set; }
    /// <summary>Abort a pipeline turn after this many minutes without transcript/tool/form progress.</summary>
    public int PipelineIdleTimeoutMinutes { get; set; } = 15;
    /// <summary>Agent workspace strategy for task/pipeline runs. New and legacy-default installations use persistent task branches.</summary>
    public string WorkspaceMode { get; set; } = WorkstationWorkspaceMode.Branch;
    /// <summary>True when the user explicitly chose a workspace mode. Missing values are migrated to Branch.</summary>
    public bool WorkspaceModeConfigured { get; set; }
    /// <summary>Persistent root for task worktrees. Blank uses the per-user ProjectBeacon worktree directory.</summary>
    public string? WorktreeRoot { get; set; }
    /// <summary>Days to retain a clean, verified-merged task worktree before it can be pruned. Zero disables cleanup.</summary>
    public int TaskWorktreeRetentionDays { get; set; } = 30;
    public string? AgentDataDir { get; set; }
    public string? ProjectsRoot { get; set; }
    public string? BeaconPath { get; set; }

    public static string NormalizeAgentRuntime(string? runtime) =>
        string.Equals(runtime?.Trim(), "maf", StringComparison.OrdinalIgnoreCase) ? "maf" : "native";

    /// <summary>
    /// Shallow copy handed out by TryRead so in-place callers cannot mutate the read cache.
    /// Every current member is a string or a value type, so the copy is fully independent;
    /// deepen this copy if a mutable member is ever added.
    /// </summary>
    public WorkstationSettings Copy() => (WorkstationSettings)MemberwiseClone();

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectBeacon", "workstation.json");

    public static string DefaultModelsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectBeacon", "models");

    private static WorkstationSettings Defaults() => new()
    {
        ModelsRoot = DefaultModelsRoot,
        ProjectsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "projects")
    };

    private sealed record SettingsReadCache(string Path, DateTime? LastWriteUtc, long Length, WorkstationSettings Settings, string? Error);

    private static readonly object _readCacheSync = new();
    private static SettingsReadCache? _readCache;

    public static (WorkstationSettings Settings, string? Error) TryRead(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            lock (_readCacheSync)
            {
                DateTime? lastWriteUtc = null;
                var length = 0L;
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    lastWriteUtc = info.LastWriteTimeUtc;
                    length = info.Length;
                }
                // Heartbeats re-read the settings every tick; serving an unchanged file from the
                // cache keeps the disk read and the double deserialization off the hot path.
                // The key is (path, write time, length): filesystems can quantize write times
                // (measured ~0.5 ms ticks on NTFS), so two writes inside one tick share a
                // timestamp, but the length changes with the content immediately - any rewrite
                // that changes the file size invalidates the cache even on a shared tick. A
                // same-length rewrite inside one shared tick would still be served stale; no
                // current writer can produce two settings writes that close together.
                // Only successful parses are cached: a transient lock or ACL failure must
                // self-heal on the next tick instead of sticking forever.
                // Callers always receive a copy: SaveWorkstation and the TUI edit flow mutate the
                // result in place and can abort before saving, and a mutation of a cached instance
                // would otherwise be reported as real configuration by every later heartbeat.
                if (_readCache is not null
                    && string.Equals(_readCache.Path, path, StringComparison.OrdinalIgnoreCase)
                    && _readCache.LastWriteUtc == lastWriteUtc
                    && _readCache.Length == length)
                    return (_readCache.Settings.Copy(), _readCache.Error);

                var result = ReadUncached(path);
                _readCache = result.Error is null
                    ? new SettingsReadCache(path, lastWriteUtc, length, result.Settings, result.Error)
                    : null;
                return (result.Settings.Copy(), result.Error);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The write-time query can fail on a file deleted under the caller or on a
            // restrictive directory ACL; report it like any other read failure instead of
            // throwing, matching the tuple contract every caller destructures.
            return (Defaults(), $"{path}: {ex.Message}");
        }
    }

    private static (WorkstationSettings Settings, string? Error) ReadUncached(string path)
    {
        if (!File.Exists(path))
            return (Defaults(), null);
        try
        {
            var json = File.ReadAllText(path);
            // Migrate the old transcript directory key and normalize runtime selectors from
            // older clients. Unknown/legacy values always fall back to the safe Native runtime.
            var root = JsonNode.Parse(json) as JsonObject
                ?? throw new JsonException("Workstation settings must be a JSON object.");
            if (!root.ContainsKey("agentDataDir")
                && root.TryGetPropertyValue("opencodeDataDir", out var legacyDataDirectory))
                root["agentDataDir"] = legacyDataDirectory?.DeepClone();
            root.Remove("opencodeDataDir");
            var settings = JsonSerializer.Deserialize<WorkstationSettings>(root.ToJsonString(), JsonOptions)
                ?? new WorkstationSettings();
            settings.AgentRuntime = NormalizeAgentRuntime(settings.AgentRuntime);
            // Snapshot was the old implicit default, not an intentional opt-out. Migrate
            // those settings to Branch; the TUI persists WorkspaceModeConfigured=true
            // whenever the user deliberately chooses Branch or Snapshot.
            if (!settings.WorkspaceModeConfigured)
                settings.WorkspaceMode = WorkstationWorkspaceMode.Branch;
            else if (!WorkstationWorkspaceMode.IsSupported(settings.WorkspaceMode))
                throw new JsonException("workspaceMode must be Branch or Snapshot when explicitly configured.");
            return (settings, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (Defaults(), $"{path}: {ex.Message}");
        }
    }

    public static WorkstationSettings Load(string? path = null)
    {
        var (settings, error) = TryRead(path);
        if (error is null)
            return settings;
        throw new InvalidDataException($"Could not load workstation settings: {error}. Delete the file or re-save it from the client TUI (s).");
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
}

/// <summary>Supported local agent workspace strategies.</summary>
internal static class WorkstationWorkspaceMode
{
    public const string Snapshot = "Snapshot";
    public const string Branch = "Branch";

    public static bool UsesTaskBranches(string? value) =>
        string.Equals(value?.Trim(), Branch, StringComparison.OrdinalIgnoreCase);

    public static bool IsSupported(string? value) =>
        string.Equals(value?.Trim(), Branch, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value?.Trim(), Snapshot, StringComparison.OrdinalIgnoreCase);
}
