namespace ProjectBeacon.Cli.Client.AgentHarness;

/// <summary>
/// Request-shaping profile per wire protocol (TZ §6.2–6.3). Optional request parameters are
/// gated by capabilities so unsupported fields are never sent to an endpoint. Defaults are
/// validated adapter profiles per protocol, never guesses from provider names. Per-connection
/// manual overrides wire in with the connection settings source.
/// </summary>
/// <param name="Streaming">The endpoint accepts streaming chat requests.</param>
/// <param name="ToolCalling">The endpoint accepts the tools and tool_choice fields.</param>
/// <param name="UsageReporting">The endpoint reports token usage in-stream (stream_options.include_usage).</param>
/// <param name="ReasoningEffort">The endpoint accepts reasoning_effort with the harness value set.</param>
/// <param name="MaxTokensParameter">Name of the max-output-tokens parameter for this API family.</param>
internal sealed record ChatProviderCapabilities(
    bool Streaming = true,
    bool ToolCalling = true,
    bool UsageReporting = true,
    bool ReasoningEffort = true,
    string MaxTokensParameter = "max_tokens")
{
    /// <summary>
    /// OpenAI Chat Completions-compatible family. Keeps the legacy parameter forwarding
    /// (reasoning_effort, include_usage) as the validated default for this family.
    /// </summary>
    public static ChatProviderCapabilities OpenAiCompatible { get; } = new();

    /// <summary>
    /// Anthropic Messages API: max_tokens is required and not renameable, usage is reported on
    /// every stream, and reasoning effort maps onto extended thinking.
    /// </summary>
    public static ChatProviderCapabilities AnthropicMessages { get; } = new()
    {
        MaxTokensParameter = "max_tokens"
    };
}