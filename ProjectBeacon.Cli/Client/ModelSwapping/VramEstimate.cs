namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Estimates model memory in MiB from the model file size (the gguf pack for llama.cpp, the
/// .basalt pack for Basalt — resolved from the launch command, and for Basalt also from the
/// extra flags), or from context size divided by 1024 when the file is missing. Strata packs
/// are not locally resolvable, so Strata stays context-based (TZ §8.3). A Basalt pack with
/// expert placement flags estimates 0: the engine sizes its own VRAM tier, so the pack size
/// is not the footprint and the static admission gate must stand down.
/// </summary>
public static class VramEstimate
{
    public static long FromSpec(RuntimeModelSpec spec)
    {
        var file = ModelFile(spec.LaunchCommand)
            ?? (spec.Engine == RuntimeEngine.Basalt ? ModelFileFromFlags(spec.ExtraFlags) : null);
        if (file is not null && File.Exists(file))
        {
            if (spec.Engine == RuntimeEngine.Basalt && HasExpertPlacementFlags(spec))
                return 0;
            var mb = new FileInfo(file).Length / (1024 * 1024);
            return mb > 0 ? mb : 1;
        }

        var context = spec.ContextSize > 0 ? spec.ContextSize : ContextFromCommand(spec.LaunchCommand);
        if (context <= 0)
            return 0;
        return Math.Max(1, context / 1024);
    }

    // Flags that tell the Basalt engine to place or size expert blobs itself; with any of them
    // the pack size no longer describes the VRAM footprint (expert-cache auto fills the VRAM
    // left after weights, expert-profile picks which experts start in VRAM, mmap-experts moves
    // experts out of the resident copy).
    private static readonly string[] ExpertPlacementFlags =
        ["--expert-profile", "--expert-cache", "--mmap-experts"];

    private static bool HasExpertPlacementFlags(RuntimeModelSpec spec)
    {
        var (_, args) = CommandLineSplit.Split(spec.LaunchCommand);
        return ContainsExpertFlag(args) || ContainsExpertFlag(spec.ExtraFlags);
    }

    private static bool ContainsExpertFlag(IReadOnlyList<string> tokens) =>
        tokens.Any(token => ExpertPlacementFlags.Any(flag =>
            string.Equals(token, flag, StringComparison.Ordinal)
            || token.StartsWith(flag + "=", StringComparison.Ordinal)));

    private static int ContextFromCommand(string? command)
    {
        var (_, args) = CommandLineSplit.Split(command);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token is "--ctx-size" or "--ctx_size" or "-c")
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out var next))
                    return next;
            }
            else if (token.StartsWith("--ctx-size=", StringComparison.Ordinal)
                && int.TryParse(token["--ctx-size=".Length..], out var inline))
            {
                return inline;
            }
        }

        return 0;
    }

    public static string? ModelFile(string? command)
    {
        var (_, args) = CommandLineSplit.Split(command);
        return ModelFileFromTokens(args);
    }

    internal static string? ModelFileFromFlags(IReadOnlyList<string> flags) => ModelFileFromTokens(flags);

    private static string? ModelFileFromTokens(IReadOnlyList<string> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token is "-m" or "--model")
                return i + 1 < tokens.Count ? tokens[i + 1] : null;
            if (token.StartsWith("--model=", StringComparison.Ordinal))
                return token["--model=".Length..];
        }

        return null;
    }
}
