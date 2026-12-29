namespace ProjectBeacon.Infrastructure.LlamaSwap;

using System.Text.RegularExpressions;
/// <summary>
/// One model row for the local model catalog: name, launch command, context size, TTL, extra flags, and whether it may stay resident.
/// </summary>
public sealed record LlamaSwapModelSpec(
    string Name,
    string LaunchCommand,
    int ContextSize,
    int Ttl,
    IReadOnlyList<string> ExtraFlags,
    bool Concurrent = false);
/// <summary>
/// Builds the local-runtime launch command for one model row and enforces the llama.cpp
/// chat-template (jinja) rules. The legacy YAML serialization was removed with the
/// llama-swap external path; command building is the parity source that remains.
/// </summary>
public static class LlamaSwapConfigGenerator
{
    private static readonly Regex ExecutableToken = new(@"^\s*(?:""(?<double>[^""]+)""|'(?<single>[^']+)'|(?<bare>\S+))", RegexOptions.Compiled);
    private static readonly Regex JinjaFlag = new(@"(?<!\S)--jinja(?!\S)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NoJinjaFlag = new(@"(?<!\S)--no-jinja(?!\S)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string BuildCommand(LlamaSwapModelSpec model)
    {
        var extraFlags = model.ExtraFlags
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .ToArray();
        var command = model.LaunchCommand.Trim();
        if (IsLlamaServerCommand(command)
            && !NoJinjaFlag.IsMatch(command)
            && !extraFlags.Any(flag => NoJinjaFlag.IsMatch(flag)))
        {
            // Jinja must precede --chat-template. Normalize a user-supplied extra flag
            // into the command head, or add it automatically when it is absent.
            if (!HasJinjaEnabled(command))
                command = AddJinjaAfterExecutable(command);
            extraFlags = extraFlags.Where(flag => !JinjaFlag.IsMatch(flag)).ToArray();
        }

        var parts = new List<string> { command };
        if (model.ContextSize > 0 &&
            !model.LaunchCommand.Contains("--ctx-size", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"--ctx-size {model.ContextSize}");
        }
        parts.AddRange(extraFlags);
        return string.Join(" ", parts);
    }

    /// <summary>True when the launch command starts the llama.cpp HTTP server.</summary>
    public static bool IsLlamaServerCommand(string? command)
    {
        var token = ExecutableToken.Match(command ?? string.Empty);
        if (!token.Success)
            return false;

        var executable = ExecutableValue(token).Replace('\\', '/');
        var fileName = executable[(executable.LastIndexOf('/') + 1)..];
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];
        return string.Equals(fileName, "llama-server", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks the effective Jinja setting, including an explicit --no-jinja.</summary>
    public static bool HasJinjaEnabled(string? command)
    {
        var value = command ?? string.Empty;
        return JinjaFlag.IsMatch(value) && !NoJinjaFlag.IsMatch(value);
    }

    private static string AddJinjaAfterExecutable(string command)
    {
        var token = ExecutableToken.Match(command);
        return token.Success ? command.Insert(token.Index + token.Length, " --jinja") : command;
    }

    private static string ExecutableValue(Match token) =>
        token.Groups["double"].Success ? token.Groups["double"].Value
        : token.Groups["single"].Success ? token.Groups["single"].Value
        : token.Groups["bare"].Value;
}