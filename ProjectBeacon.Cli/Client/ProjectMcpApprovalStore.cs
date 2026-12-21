namespace ProjectBeacon.Cli.Client;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProjectBeacon.Application.Runtime;

/// <summary>
/// Device-local MCP approvals. The control plane can report or revoke neither these entries
/// nor create them: only the local CLI command mutates this file.
/// </summary>
internal static class ProjectMcpApprovalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private sealed record Entry(
        Guid ProjectId,
        string ServerName,
        string DescriptorFingerprint,
        string ApprovalFingerprint,
        DateTimeOffset ApprovedAt);

    private sealed record Document(int Version, IReadOnlyList<Entry> Approvals);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectBeacon", "project-mcp-approvals.json");

    public static bool IsApproved(
        Guid projectId, string serverName, string descriptorFingerprint, string approvalFingerprint)
    {
        ValidateFingerprint(descriptorFingerprint, nameof(descriptorFingerprint));
        ValidateFingerprint(approvalFingerprint, nameof(approvalFingerprint));
        return Read().Approvals.Any(entry =>
            entry.ProjectId == projectId
            && string.Equals(entry.ServerName, serverName, StringComparison.OrdinalIgnoreCase)
            && FixedTimeEquals(entry.DescriptorFingerprint, descriptorFingerprint)
            && FixedTimeEquals(entry.ApprovalFingerprint, approvalFingerprint));
    }

    public static void Approve(
        Guid projectId, string serverName, string descriptorFingerprint, string approvalFingerprint)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required.", nameof(projectId));
        ValidateServerName(serverName, nameof(serverName));
        ValidateFingerprint(descriptorFingerprint, nameof(descriptorFingerprint));
        ValidateFingerprint(approvalFingerprint, nameof(approvalFingerprint));

        var entries = Read().Approvals
            .Where(entry => !(entry.ProjectId == projectId
                && string.Equals(entry.ServerName, serverName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        entries.Add(new Entry(projectId, serverName.Trim(), descriptorFingerprint.ToLowerInvariant(),
            approvalFingerprint.ToLowerInvariant(), DateTimeOffset.UtcNow));
        Write(entries);
    }

    public static int Revoke(Guid projectId, string serverName, string? approvalFingerprint = null)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required.", nameof(projectId));
        ValidateServerName(serverName, nameof(serverName));
        if (approvalFingerprint is not null)
            ValidateFingerprint(approvalFingerprint, nameof(approvalFingerprint));

        var document = Read();
        var remaining = document.Approvals.Where(entry =>
            !(entry.ProjectId == projectId
              && string.Equals(entry.ServerName, serverName, StringComparison.OrdinalIgnoreCase)
              && (approvalFingerprint is null
                  || FixedTimeEquals(entry.ApprovalFingerprint, approvalFingerprint)))).ToList();
        var removed = document.Approvals.Count - remaining.Count;
        if (removed > 0)
            Write(remaining);
        return removed;
    }

    public static IReadOnlyList<ProjectMcpApprovalReport> GetReports() =>
        Read().Approvals
            .Select(entry => new ProjectMcpApprovalReport(
                entry.ProjectId, entry.ServerName, entry.DescriptorFingerprint, entry.ApprovalFingerprint))
            .Distinct()
            .ToArray();

    public static IReadOnlyList<string> ListLines() =>
        Read().Approvals
            .OrderBy(entry => entry.ProjectId)
            .ThenBy(entry => entry.ServerName, StringComparer.OrdinalIgnoreCase)
            .Select(entry =>
                $"{entry.ProjectId:D}  {entry.ServerName}  {entry.ApprovalFingerprint}  approved {entry.ApprovedAt:O}")
            .ToArray();

    private sealed record ReadCache(string Path, DateTime LastWriteUtc, long Length, Document Document);

    private static readonly object _cacheSync = new();
    private static ReadCache? _cache;

    private static Document Read()
    {
        var directory = EnsurePrivateDirectory();
        var path = Path.Combine(directory, "project-mcp-approvals.json");
        lock (_cacheSync)
        {
            if (!File.Exists(path))
            {
                _cache = null;
                return new Document(1, []);
            }
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                var forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                if ((mode & forbidden) != 0)
                    throw new InvalidDataException(
                        $"Local MCP approval file '{path}' is accessible by other users. Restrict its mode to 600 before using it.");
            }
            var info = new FileInfo(path);
            var lastWriteUtc = info.LastWriteTimeUtc;
            var length = info.Length;
            // Heartbeats report the approvals every tick; serving an unchanged file from the
            // cache keeps the deserialization off the hot path. The mode check above still runs
            // on every read. The cache key is (path, write time, length): write times can be
            // quantized to filesystem ticks that two quick writes share, while the length
            // changes with the content immediately, so any size-changing rewrite invalidates
            // the cache even on a shared tick.
            if (_cache is not null && _cache.Path == path && _cache.LastWriteUtc == lastWriteUtc && _cache.Length == length)
                return _cache.Document;
            try
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), JsonOptions);
                if (document is null || document.Version != 1 || document.Approvals is null)
                    throw new InvalidDataException("Local MCP approval file has an unsupported format.");
                _cache = new ReadCache(path, lastWriteUtc, length, document);
                return document;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"Could not read local MCP approvals at '{path}'. The file was not overwritten.", exception);
            }
        }
    }

    private static void Write(IReadOnlyList<Entry> entries)
    {
        var path = DefaultPath;
        var directory = EnsurePrivateDirectory();
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var json = JsonSerializer.Serialize(new Document(1, entries), JsonOptions);
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(temporary, json);
            }
            else
            {
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                writer.Write(json);
                writer.Flush();
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
    }

    private static string EnsurePrivateDirectory()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectBeacon");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory;
    }

    internal static void ValidateServerName(string serverName, string parameter)
    {
        if (string.IsNullOrWhiteSpace(serverName)
            || serverName.Length is < 1 or > 24
            || !char.IsAsciiLetterOrDigit(serverName[0])
            || serverName.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-')))
            throw new ArgumentException(
                "Server name must start with an ASCII letter or digit and contain only letters, digits, '_' or '-' (max 24 characters).",
                parameter);
    }

    private static void ValidateFingerprint(string fingerprint, string parameter)
    {
        if (fingerprint is not { Length: 64 } || !fingerprint.All(Uri.IsHexDigit))
            throw new ArgumentException("Fingerprint must be a 64-character SHA-256 hex value.", parameter);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(left), Convert.FromHexString(right));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Local CLI commands for creating and revoking project MCP approvals.</summary>
internal static class ProjectMcpApprovalCommand
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "approve" => Approve(args[1..]),
                "revoke" => Revoke(args[1..]),
                "approvals" or "list" => List(),
                _ => Fail("Unknown MCP approval command.")
            };
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static int Approve(string[] args)
    {
        var projectId = RequiredGuid(args, "--project-id");
        var server = Required(args, "--server");
        ProjectMcpApprovalStore.ValidateServerName(server, "--server");
        var descriptor = Required(args, "--descriptor-fingerprint");
        var fingerprint = Required(args, "--fingerprint");

        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            return Fail("MCP approvals can only be created from an interactive local terminal.");

        Console.WriteLine($"Project: {projectId:D}");
        Console.WriteLine($"MCP server: {server}");
        Console.WriteLine($"Configuration fingerprint: {descriptor}");
        Console.WriteLine($"Local runtime fingerprint: {fingerprint}");
        Console.WriteLine("Review the project's MCP server settings (executable, arguments or endpoint, and environment/header names) before approving.");
        Console.WriteLine("This consent is local to this user account and workstation, and only matches the exact fingerprints shown above.");
        Console.Write("Approve this exact MCP server configuration on this device? Type APPROVE: ");
        var confirmation = Console.ReadLine();
        if (!string.Equals(confirmation, "APPROVE", StringComparison.Ordinal))
            return Fail("Approval was not created.");

        ProjectMcpApprovalStore.Approve(projectId, server, descriptor, fingerprint);
        Console.WriteLine("Local MCP approval saved. It will be reported to Beacon on the next heartbeat.");
        return 0;
    }

    private static int Revoke(string[] args)
    {
        var projectId = RequiredGuid(args, "--project-id");
        var server = Required(args, "--server");
        var fingerprint = Optional(args, "--fingerprint");
        var removed = ProjectMcpApprovalStore.Revoke(projectId, server, fingerprint);
        Console.WriteLine(removed == 0 ? "No matching local MCP approval was found." : $"Revoked {removed} local MCP approval(s).");
        return 0;
    }

    private static int List()
    {
        var lines = ProjectMcpApprovalStore.ListLines();
        if (lines.Count == 0)
        {
            Console.WriteLine("No local project MCP approvals.");
            return 0;
        }
        foreach (var line in lines)
            Console.WriteLine(line);
        return 0;
    }

    private static Guid RequiredGuid(string[] args, string name) =>
        Guid.TryParse(Required(args, name), out var value) && value != Guid.Empty
            ? value
            : throw new ArgumentException($"{name} must be a valid non-empty GUID.");

    private static string Required(string[] args, string name) =>
        Optional(args, name) is { Length: > 0 } value
            ? value
            : throw new ArgumentException($"{name} is required.");

    private static string? Optional(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        return null;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("beacon mcp approvals");
        Console.Error.WriteLine("beacon mcp approve --project-id <guid> --server <name> --descriptor-fingerprint <sha256> --fingerprint <sha256>");
        Console.Error.WriteLine("beacon mcp revoke --project-id <guid> --server <name> [--fingerprint <sha256>]");
    }
}
