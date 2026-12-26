namespace ProjectBeacon.Cli.Client.AgentHarness;

/// <summary>
/// The token budget one provider request may occupy. Derived from the effective context window
/// (probed n_ctx for local models, the configured limit otherwise), the output reserve, and a
/// safety margin that absorbs chat-template overhead and tokenizer mismatch. A null budget means
/// no window is known; the guard then stays out of the way and provider rejections are handled
/// by the existing turn-level retry.
/// </summary>
internal sealed class HarnessContextBudget
{
    private HarnessContextBudget(int contextWindow, int reserveTokens, int safetyMargin, int promptBudget)
    {
        ContextWindow = contextWindow;
        ReserveTokens = reserveTokens;
        SafetyMargin = safetyMargin;
        PromptBudget = promptBudget;
    }

    public int ContextWindow { get; }
    public int ReserveTokens { get; }
    public int SafetyMargin { get; }

    /// <summary>Maximum tokens the request payload (prompt plus tool declarations) may occupy.</summary>
    public int PromptBudget { get; }

    public static HarnessContextBudget? Create(int? contextWindow, int? reserveTokens)
    {
        if (contextWindow is not > 0)
            return null;

        var window = contextWindow.Value;
        var reserve = reserveTokens is > 0 ? reserveTokens.Value : Math.Max(512, window / 4);
        reserve = Math.Clamp(reserve, 0, window / 2);
        var margin = Math.Max(
            HarnessContextLimits.ContextSafetyMarginFloorTokens,
            (int)Math.Floor(window * HarnessContextLimits.ContextSafetyMarginRatio));
        return new HarnessContextBudget(window, reserve, margin, Math.Max(1, window - reserve - margin));
    }

    /// <summary>Compaction target for the post-rejection retry <paramref name="retryIndex"/> (0-based).</summary>
    public int RetryTarget(int retryIndex)
    {
        var ratio = retryIndex <= 0
            ? HarnessContextLimits.ContextRetryFirstTargetRatio
            : HarnessContextLimits.ContextRetryFinalTargetRatio;
        return Math.Max(1, (int)(PromptBudget * ratio));
    }
}