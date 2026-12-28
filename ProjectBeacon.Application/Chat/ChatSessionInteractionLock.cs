namespace ProjectBeacon.Application.Chat;

using System.Buffers.Binary;
using System.Data.Common;
using System.Security.Cryptography;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// Serializes chat form replies and aborts across all API instances. PostgreSQL transaction
/// advisory locks are held on a dedicated DbContext while the operation uses its normal
/// context and enqueues through another context. Other providers use a process-local lock for tests.
/// </summary>
internal static class ChatSessionInteractionLock
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private static readonly object LocalLocksSync = new();
    private static readonly Dictionary<Guid, LocalLockEntry> LocalLocks = new();

    public static async ValueTask<IAsyncDisposable> AcquireAsync(
        IBeaconDbFactory dbFactory,
        Guid sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        if (sessionId == Guid.Empty)
            throw new ArgumentException("A chat session id is required.", nameof(sessionId));

        var lockDb = dbFactory.CreateDbContext();
        if (!string.Equals(lockDb.Database.ProviderName, NpgsqlProvider, StringComparison.Ordinal))
        {
            await lockDb.DisposeAsync();
            return await AcquireLocalAsync(sessionId, ct);
        }

        IDbContextTransaction? transaction = null;
        try
        {
            // The lock uses a dedicated connection and transaction. Application reads/writes
            // and the nested command enqueue therefore do not hold row locks while waiting for
            // the project mutation gate, avoiding lock-order inversion with device callbacks.
            transaction = await lockDb.Database.BeginTransactionAsync(ct);
            var key = CreateLockKey(sessionId);
            await ExecuteAdvisoryCommandAsync(
                lockDb.Database.GetDbConnection(),
                transaction.GetDbTransaction(),
                "SELECT pg_advisory_xact_lock(@lock_key)",
                key,
                ct);
            return new PostgresLockLease(lockDb, transaction);
        }
        catch
        {
            try
            {
                if (transaction is not null)
                    await transaction.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                try
                {
                    if (transaction is not null)
                        await transaction.DisposeAsync();
                }
                finally
                {
                    await lockDb.DisposeAsync();
                }
            }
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
        DbTransaction transaction,
        string sql,
        long key,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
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

    private sealed class PostgresLockLease(
        IBeaconDb lockDb,
        IDbContextTransaction transaction) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                // Explicit rollback releases pg_advisory_xact_lock before the connection
                // can be returned to the Npgsql pool, including cancelled/failed requests.
                await transaction.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                finally
                {
                    await lockDb.DisposeAsync();
                }
            }
        }
    }
}
