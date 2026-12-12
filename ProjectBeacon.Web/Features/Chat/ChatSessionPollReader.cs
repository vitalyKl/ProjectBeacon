namespace ProjectBeacon.Web.Features.Chat;

using ProjectBeacon.Application.Chat;
using ProjectBeacon.Application.Common;

/// <summary>
/// Shared Chat polling read path for the full workspace and the quick-access Dock.
/// Hosts retain their own visibility, selection, error presentation and lifecycle state.
/// </summary>
internal static class ChatSessionPollReader
{
    internal sealed record Snapshot(
        bool IsStale,
        bool Success,
        ChatSessionDto? Session,
        IReadOnlyList<ChatPartDto>? Parts,
        string? Error,
        string? ErrorCode)
    {
        public static Snapshot Stale() => new(
            IsStale: true,
            Success: true,
            Session: null,
            Parts: null,
            Error: null,
            ErrorCode: null);
    }

    public static async Task<Snapshot> WaitAndReadAsync(
        ChatEventSignal events,
        GetChatSessionHandler getSession,
        ListChatPartsHandler listParts,
        Guid sessionId,
        Guid userId,
        TimeSpan safetyNet,
        Func<bool> isCurrent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(getSession);
        ArgumentNullException.ThrowIfNull(listParts);
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (sessionId == Guid.Empty)
            throw new ArgumentException("Session id is required.", nameof(sessionId));
        if (userId == Guid.Empty)
            throw new ArgumentException("User id is required.", nameof(userId));
        if (safetyNet <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(safetyNet));

        await events.WaitAsync(sessionId, safetyNet, cancellationToken);
        if (!isCurrent())
            return Snapshot.Stale();

        // Keep the reads sequential: handlers create their own DbContexts, while several
        // test factories intentionally share one SQLite connection. The owner-scoped
        // handlers remain the security boundary for both the session and its transcript.
        var session = await getSession.HandleAsync(
            new GetChatSessionCommand(new GetChatSessionRequest(sessionId, userId)),
            cancellationToken);
        if (!isCurrent())
            return Snapshot.Stale();

        var parts = await listParts.HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)),
            cancellationToken);
        if (!isCurrent())
            return Snapshot.Stale();

        var sessionErrorCode = session.ErrorCode
            ?? (session.Success ? null : ErrorCodes.For(session.Kind));
        var partsErrorCode = parts.ErrorCode
            ?? (parts.Success ? null : ErrorCodes.For(parts.Kind));

        return new Snapshot(
            IsStale: false,
            Success: session.Success && parts.Success,
            Session: session.Success ? session.Value : null,
            Parts: parts.Success ? parts.Value?.ToList() : null,
            Error: session.Success ? parts.Error : session.Error ?? parts.Error,
            ErrorCode: session.Success ? partsErrorCode : sessionErrorCode ?? partsErrorCode);
    }
}
