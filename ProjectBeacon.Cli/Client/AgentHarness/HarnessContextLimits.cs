namespace ProjectBeacon.Cli.Client.AgentHarness;

/// <summary>
/// Central limits for context packaging: how much tool output, journal history, and summary
/// input the harness packs into a model turn. These values were scattered as literals and
/// private constants across McpStdioClient and NativeAgentContextBuilder (audit finding F8);
/// this class is their single home. Timing intervals live in DaemonTiming and are unchanged.
/// Structural message counts (protected prefix, preserved tail) and the response reserve
/// ratio stay at their use sites: they are transcript-structure policy, not packaging size.
/// </summary>
internal static class HarnessContextLimits
{
    /// <summary>Maximum characters kept from one MCP tool result before it is clipped.</summary>
    public const int MaxToolResultCharacters = 16_000;

    /// <summary>Journal entries carried into the compaction prompt excerpt.</summary>
    public const int JournalExcerptEntries = 30;

    /// <summary>Maximum characters kept from each journal entry result in the excerpt.</summary>
    public const int JournalExcerptEntryCharacters = 1_200;

    /// <summary>Journal entries carried into the deterministic fallback checkpoint.</summary>
    public const int FallbackJournalEntries = 8;

    /// <summary>Maximum characters kept from each journal entry in the fallback checkpoint.</summary>
    public const int FallbackJournalEntryCharacters = 400;

    /// <summary>Recent user messages carried into the deterministic fallback checkpoint.</summary>
    public const int FallbackRecentUserMessages = 6;

    /// <summary>Recent assistant notes carried into the deterministic fallback checkpoint.</summary>
    public const int FallbackRecentAssistantNotes = 4;

    /// <summary>Maximum characters kept from the previous checkpoint carried into a fallback.</summary>
    public const int FallbackPreviousCheckpointCharacters = 6_000;

    /// <summary>Fraction of the context window at which compaction starts.</summary>
    public const double CompactionTriggerRatio = 0.82;

    /// <summary>Fraction of the context window the compacted prompt should fit under.</summary>
    public const double CompactionTargetRatio = 0.6;

    /// <summary>Threshold passed to the older-tool-result elision step during compaction.</summary>
    public const int ElidedToolResultThreshold = 2_000;

    /// <summary>Stricter elision threshold used by the aggressive compaction pass after a provider rejection.</summary>
    public const int AggressiveElidedToolResultThreshold = 500;

    /// <summary>Maximum characters kept from each message on the first summary-input pass.</summary>
    public const int SummaryInputItemCharacters = 2_000;

    /// <summary>Maximum characters kept from each message when the first summary pass still overflows.</summary>
    public const int SummaryInputItemRetryCharacters = 400;

    /// <summary>Summary input budget as a fraction of the summary limit.</summary>
    public const double SummaryInputBudgetRatio = 0.6;

    /// <summary>Minimum summary input budget in tokens, whatever the ratio computes.</summary>
    public const int SummaryInputBudgetFloorTokens = 2_048;
}