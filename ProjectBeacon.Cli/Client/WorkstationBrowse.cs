namespace ProjectBeacon.Cli.Client;

using System.Text.Json;
using ProjectBeacon.Application.Common;
/// <summary>
/// Lists one directory level or scans for gguf files. A rooted listing stays inside the given
/// root and fails when the path escapes it; a null root is the unrooted mode used by the
/// model-add flow on the user's own workstation (absolute paths only). Unrooted Windows
/// listings additionally report the machine's drive roots so the picker can offer them.
/// </summary>
public static class WorkstationBrowse
{
    public static Result<string> ListDir(string? root, string? path)
    {
        string full;
        if (root is null)
        {
            if (string.IsNullOrWhiteSpace(path) || path == ".")
            {
                full = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            else if (!WorkspacePath.IsRootedPortable(path))
            {
                return Result.Failure<string>("path must be absolute when browsing without a root.");
            }
            else
            {
                try
                {
                    full = Path.GetFullPath(path);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return Result.Failure<string>("malformed path");
                }
            }
        }
        else
        {
            var resolved = WorkspacePath.ResolveInRoot(root, path, relativeOnly: false);
            if (!resolved.Success)
                return Result.Failure<string>(resolved.Error ?? "missing root");

            full = resolved.Value!;
        }

        // A file path (an engine exe pasted from the launch command, say) browses as its
        // containing directory so the picker shows the folder and the file list instead of
        // failing on a path that is not a directory.
        if (File.Exists(full))
        {
            var containingDirectory = Path.GetDirectoryName(full);
            if (containingDirectory is not null)
                full = containingDirectory;
        }

        if (!Directory.Exists(full))
            return Result.Failure<string>($"directory not found: {full}");

        var parent = Directory.GetParent(full)?.FullName;
        var entries = new List<object>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(full).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    entries.Add(new { name = Path.GetFileName(dir), path = dir, isDirectory = true });
                }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            foreach (var file in Directory.EnumerateFiles(full).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).Take(200))
            {
                try
                {
                    entries.Add(new { name = Path.GetFileName(file), path = file, isDirectory = false });
                }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        List<string> drives = [];
        if (root is null && OperatingSystem.IsWindows())
            drives = SafeDrives();
        return Result.Ok(JsonSerializer.Serialize(new { path = full, parent, entries, drives }));
    }

    private static List<string> SafeDrives()
    {
        try
        {
            return DriveInfo.GetDrives().Select(d => d.Name).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public static Result<string> ScanGguf(string root, string? path)
    {
        var resolved = WorkspacePath.ResolveInRoot(root, path, relativeOnly: false);
        if (!resolved.Success)
            return Result.Failure<string>(resolved.Error ?? "missing root");

        var full = resolved.Value!;
        if (!Directory.Exists(full))
            return Result.Ok(JsonSerializer.Serialize(new { root = full, files = Array.Empty<object>() }));

        var files = Directory.EnumerateFiles(full, "*.gguf", SearchOption.AllDirectories)
            .Take(200)
            .Select(f => new { name = Path.GetFileName(f), path = f, bytes = new FileInfo(f).Length })
            .ToList();
        return Result.Ok(JsonSerializer.Serialize(new { root = full, files }));
    }
}
