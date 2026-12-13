namespace ProjectBeacon.Web.Features.Chat;

using ProjectBeacon.Application.Chat;

/// <summary>
/// Owns the common live-refresh loop used by the full Chat workspace and the quick-access Dock.
/// Each host supplies its own visibility, selected-session and error-presentation callbacks, so
/// the two hosts share lifecycle mechanics without sharing mutable conversation state.
/// </summary>
internal static class ChatSessionPollController
{
    internal sealed record PollTarget(Guid SessionId, Func<bool> IsCurrent);

    public static async Task RunAsync(
        ChatEventSignal events,
        GetChatSessionHandler getSession,
        ListChatPartsHandler listParts,
        Guid userId,
        TimeSpan pollSafetyNet,
        Func<CancellationToken, Task<PollTarget?>> resolveTargetAsync,
        Func<ChatSessionPollReader.Snapshot, Task> applySnapshotAsync,
        Func<Exception, Task> handleExceptionAsync,
        CancellationToken cancellationToken,
        Func<Task>? onIdleAsync = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(getSession);
        ArgumentNullException.ThrowIfNull(listParts);
        ArgumentNullException.ThrowIfNull(resolveTargetAsync);
        ArgumentNullException.ThrowIfNull(applySnapshotAsync);
        ArgumentNullException.ThrowIfNull(handleExceptionAsync);
        if (userId == Guid.Empty)
            throw new ArgumentException("User id is required.", nameof(userId));
        if (pollSafetyNet <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollSafetyNet));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var target = await resolveTargetAsync(cancellationToken);
                if (target is null)
                {
                    await Task.Delay(pollSafetyNet, cancellationToken);
                    if (onIdleAsync is not null)
                        await onIdleAsync();
                    continue;
                }

                ArgumentNullException.ThrowIfNull(target.IsCurrent);
                var snapshot = await ChatSessionPollReader.WaitAndReadAsync(
                    events,
                    getSession,
                    listParts,
                    target.SessionId,
                    userId,
                    pollSafetyNet,
                    target.IsCurrent,
                    cancellationToken);
                if (snapshot.IsStale)
                    continue;

                await applySnapshotAsync(snapshot);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                await handleExceptionAsync(exception);
                try
                {
                    await Task.Delay(pollSafetyNet, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
