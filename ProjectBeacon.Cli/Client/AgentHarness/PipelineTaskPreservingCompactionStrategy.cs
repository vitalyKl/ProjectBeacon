namespace ProjectBeacon.Cli.Client.AgentHarness;

using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

#pragma warning disable MAAI001

/// <summary>
/// Wraps the framework's context-window compaction while protecting every user request in a scoped run.
/// The framework compacts old tool results and truncates old non-system groups; Beacon temporarily
/// moves all user groups to the protected tail and restores their exact relative placement afterwards.
/// A forced instance runs after a provider context-length rejection: its stages ignore the framework's
/// token estimates (which can undercount against the provider's real window) and compact down to the
/// protected floor instead.
/// </summary>
internal sealed class PipelineTaskPreservingCompactionStrategy : CompactionStrategy
{
    private readonly int _maxContextWindowTokens;
    private readonly int _maxOutputTokens;
    private readonly string? _originalTaskPrompt;
    private readonly bool _forced;
    private readonly Action<string>? _onCompaction;

    public PipelineTaskPreservingCompactionStrategy(
        int maxContextWindowTokens,
        int maxOutputTokens,
        string? originalTaskPrompt = null,
        bool forced = false,
        Action<string>? onCompaction = null)
        : base(CompactionTriggers.Always)
    {
        if (maxContextWindowTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxContextWindowTokens));
        if (maxOutputTokens < 0 || maxOutputTokens >= maxContextWindowTokens)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        if (!forced)
            ArgumentException.ThrowIfNullOrWhiteSpace(originalTaskPrompt);

        _maxContextWindowTokens = maxContextWindowTokens;
        _maxOutputTokens = maxOutputTokens;
        _originalTaskPrompt = originalTaskPrompt;
        _forced = forced;
        _onCompaction = onCompaction;
    }

    protected override async ValueTask<bool> CompactCoreAsync(
        CompactionMessageIndex index,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // A prior MAF history reducer may have removed the initial task request. Rehydrate that
        // Beacon-owned user message before compaction so the task contract cannot silently vanish.
        // Chat retries have no pipeline task prompt; every user request is still protected below.
        CompactionMessageGroup? taskAnchor = null;
        var insertedTaskAnchor = false;
        if (_originalTaskPrompt is not null)
        {
            taskAnchor = index.Groups.FirstOrDefault(group =>
                group.Kind == CompactionGroupKind.User
                && group.Messages.Any(message =>
                    message.Role == ChatRole.User
                    && string.Equals(message.Text, _originalTaskPrompt, StringComparison.Ordinal)));

            if (taskAnchor is null)
            {
                var systemPrefixCount = index.Groups.TakeWhile(group => group.Kind == CompactionGroupKind.System).Count();
                taskAnchor = index.InsertGroup(
                    systemPrefixCount,
                    CompactionGroupKind.User,
                    [new ChatMessage(ChatRole.User, _originalTaskPrompt)],
                    turnIndex: 1);
                insertedTaskAnchor = true;
            }
        }

        // Capture every user group, not only the first task prompt. Recovery/follow-up requests
        // are also part of the task contract and must survive a long MAF conversation.
        var originalGroups = index.Groups.ToList();
        var userPlacements = originalGroups
            .Select((group, originalIndex) => new { Group = group, OriginalIndex = originalIndex })
            .Where(item => item.Group.Kind == CompactionGroupKind.User)
            .Select(item => new UserGroupPlacement(
                item.Group,
                item.OriginalIndex,
                originalGroups.Skip(item.OriginalIndex + 1)
                    .Where(group => group.Kind != CompactionGroupKind.User)
                    .ToArray()))
            .ToArray();

        foreach (var placement in userPlacements)
        {
            placement.Group.IsExcluded = false;
            placement.Group.ExcludeReason = null;
            index.Groups.Remove(placement.Group);
        }

        // Keep all user requests at the newest edge while the framework applies its own
        // tool-result eviction and truncation stages. The dynamic floor protects them all.
        foreach (var placement in userPlacements)
            index.Groups.Add(placement.Group);

        try
        {
            var compacted = await CreateContextWindowPipeline(userPlacements.Length)
                .CompactAsync(index, logger, cancellationToken)
                .ConfigureAwait(false);
            if (compacted)
                _onCompaction?.Invoke(_forced
                    ? $"forced context-window compaction applied after the provider rejected the prompt (window {_maxContextWindowTokens} tokens)"
                    : $"context-window compaction applied to the transcript (window {_maxContextWindowTokens} tokens)");
            return insertedTaskAnchor || compacted;
        }
        finally
        {
            foreach (var placement in userPlacements)
            {
                var currentIndex = index.Groups.IndexOf(placement.Group);
                if (currentIndex >= 0)
                    index.Groups.RemoveAt(currentIndex);
            }

            // Restore each user request before its next original non-user group. Iterating in
            // original order also preserves consecutive user messages that share the same anchor.
            foreach (var placement in userPlacements.OrderBy(item => item.OriginalIndex))
            {
                // The immediate next non-user group may itself be compacted. Choose the
                // first surviving later anchor so an earlier user request cannot drift behind
                // a later follow-up request whose anchor happened to survive.
                var nextIndex = -1;
                foreach (var nextGroup in placement.FollowingNonUserGroups)
                {
                    nextIndex = index.Groups.IndexOf(nextGroup);
                    if (nextIndex >= 0)
                        break;
                }

                if (nextIndex >= 0)
                    index.Groups.Insert(nextIndex, placement.Group);
                else
                    index.Groups.Add(placement.Group);

                placement.Group.IsExcluded = false;
                placement.Group.ExcludeReason = null;
            }
        }
    }

    private PipelineCompactionStrategy CreateContextWindowPipeline(int userGroupCount)
    {
        var inputBudget = _maxContextWindowTokens - _maxOutputTokens;
        var toolEvictionThreshold = Math.Max(1, (int)(inputBudget * 0.5));
        var truncationThreshold = Math.Max(
            toolEvictionThreshold,
            (int)(inputBudget * 0.8));
        var minimumPreservedGroups = Math.Max(2, userGroupCount);

        // These are the same two stages and default thresholds used by
        // ContextWindowCompactionStrategy; only the protected-group floor differs.
        // A forced pass replaces the token-count triggers with Always: the framework tokenizer
        // can undercount against the provider's real window, so a retry must compact regardless
        // of its estimates. The default target (inverse of the trigger) then compacts down to
        // the hard minimumPreservedGroups floor, which keeps the result bounded.
        return new PipelineCompactionStrategy(
            new ToolResultCompactionStrategy(
                _forced ? CompactionTriggers.Always : CompactionTriggers.TokensExceed(toolEvictionThreshold),
                minimumPreservedGroups),
            new TruncationCompactionStrategy(
                _forced ? CompactionTriggers.Always : CompactionTriggers.TokensExceed(truncationThreshold),
                minimumPreservedGroups));
    }

    private sealed record UserGroupPlacement(
        CompactionMessageGroup Group,
        int OriginalIndex,
        IReadOnlyList<CompactionMessageGroup> FollowingNonUserGroups);
}

#pragma warning restore MAAI001
