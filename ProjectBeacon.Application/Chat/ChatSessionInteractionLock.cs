namespace ProjectBeacon.Application.Chat;

using System.Buffers.Binary;
using System.Data.Common;
using System.Security.Cryptography;
using Application.Persistence;

/// <summary>
/// Serializes chat form replies and aborts across all API instances. PostgreSQL advisory
/// session locks are held on a dedicated DbContext connection while the workstation command
/// is enqueued through its own DbContext. Other providers use a process-local lock for tests.
/// </summary>
internal static class ChatSessionInteractionLock
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private static readonly object LocalLocksSync = new();
    private static readonly Dictionary<Guid, LocalLockEntry> LocalLocks = new();

    public static async ValueTask<IAsyncDisposable> AcquireAsync(
        IBeaconDb db,
        Guid sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (sessionId == Guid.Empty)
            throw new ArgumentException("A chat session id is required.", nameof(sessionId));

        if (!string.Equals(db.Database.ProviderName, NpgsqlProvider, StringComparison.Ordinal))
            return await AcquireLocalAsync(sessionId, ct);

        // A session-level advisory lock (rather than an EF row lock) avoids lock-order
        // inversion with project mutations and device callbacks. Closing the connection
        // also releases the lock if the request is cancelled or the process fails.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var key = CreateLockKey(sessionId);
            await ExecuteAdvisoryCommandAsync(
                db.Database.GetDbConnection(),
                "SELECT pg_advisory_lock(@lock_key)",
                key,
                ct);
            return new PostgresLockLease(db, key);
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    private static long CreateLockKey(Guid sessionId)
    {
        var digest = SHA256.HashData(sessionId.ToByteArray());
        return BinaryPrimitives.ReadInt64LittleEndian(digest);
    }

    private static async Task ExecuteAdvisoryCommandAsync(
        DbConnection connection,
        string sql,
        long key,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "lock_key";
        parameter.Value = key;
        command.Parameters.Add(parameter);
        await command.ExecuteScalarAsync(ct);
    }

    private static async ValueTask<IAsyncDisposable> AcquireLocalAsync(Guid sessionId, CancellationToken ct)
    {
        LocalLockEntry entry;
        lock (LocalLocksSync)
        {
            if (!LocalLocks.TryGetValue(sessionId, out entry!))
            {
                entry = new LocalLockEntry();
                LocalLocks.Add(sessionId, entry);
            }
            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
            return new LocalLockLease(sessionId, entry);
        }
        catch
        {
            ReleaseLocalReference(sessionId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseLocalReference(
        Guid sessionId,
        LocalLockEntry entry,
        bool releaseSemaphore)
    {
        if (releaseSemaphore)
            entry.Semaphore.Release();

        lock (LocalLocksSync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                LocalLocks.Remove(sessionId);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class LocalLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class LocalLockLease(Guid sessionId, LocalLockEntry entry) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseLocalReference(sessionId, entry, releaseSemaphore: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PostgresLockLease(IBeaconDb db, long key) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                await ExecuteAdvisoryCommandAsync(
                    db.Database.GetDbConnection(),
                    "SELECT pg_advisory_unlock(@lock_key)",
                    key,
                    CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
