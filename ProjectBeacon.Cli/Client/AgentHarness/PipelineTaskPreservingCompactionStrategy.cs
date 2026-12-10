namespace ProjectBeacon.Cli.Client.AgentHarness;

using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

#pragma warning disable MAAI001

/// <summary>
/// Wraps the framework's context-window strategy while protecting the original scoped task request.
/// The MAF strategy first evicts old tool results and then truncates the oldest non-system groups;
/// temporarily moving the first user group to the protected tail keeps the task contract intact.
/// </summary>
internal sealed class PipelineTaskPreservingCompactionStrategy : CompactionStrategy
{
    private readonly ContextWindowCompactionStrategy _inner;
    private readonly string _originalTaskPrompt;

    public PipelineTaskPreservingCompactionStrategy(
        int maxContextWindowTokens,
        int maxOutputTokens,
        string originalTaskPrompt)
        : base(CompactionTriggers.Always)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalTaskPrompt);
        _originalTaskPrompt = originalTaskPrompt;
        _inner = new ContextWindowCompactionStrategy(maxContextWindowTokens, maxOutputTokens);
    }

    protected override async ValueTask<bool> CompactCoreAsync(
        CompactionMessageIndex index,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // A prior MAF history reducer may have removed the first request. Rehydrate that one
        // user message from Beacon's durable transcript before applying framework compaction.
        var anchor = index.Groups.FirstOrDefault(group =>
            group.Kind == CompactionGroupKind.User
            && group.Messages.Any(message =>
                message.Role == ChatRole.User
                && string.Equals(message.Text, _originalTaskPrompt, StringComparison.Ordinal)));

        var inserted = false;
        if (anchor is null)
        {
            var systemPrefixCount = index.Groups.TakeWhile(group => group.Kind == CompactionGroupKind.System).Count();
            anchor = index.InsertGroup(
                systemPrefixCount,
                CompactionGroupKind.User,
                [new ChatMessage(ChatRole.User, _originalTaskPrompt)],
                turnIndex: 1);
            inserted = true;
        }

        var originalIndex = index.Groups.IndexOf(anchor);
        anchor.IsExcluded = false;
        anchor.ExcludeReason = null;

        var wasAlreadyLast = originalIndex == index.Groups.Count - 1;
        if (!wasAlreadyLast)
        {
            index.Groups.RemoveAt(originalIndex);
            index.Groups.Add(anchor);
        }

        try
        {
            var compacted = await _inner.CompactAsync(index, logger, cancellationToken).ConfigureAwait(false);
            return inserted || compacted;
        }
        finally
        {
            if (!wasAlreadyLast)
            {
                var currentIndex = index.Groups.IndexOf(anchor);
                if (currentIndex >= 0)
                {
                    index.Groups.RemoveAt(currentIndex);
                    index.Groups.Insert(Math.Min(originalIndex, index.Groups.Count), anchor);
                }
            }

            // The original request is never discarded, even when earlier history was compacted
            // by a previous version of MAF before this strategy was selected.
            anchor.IsExcluded = false;
            anchor.ExcludeReason = null;
        }
    }
}

#pragma warning restore MAAI001
