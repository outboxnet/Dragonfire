using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;

namespace Dragonfire.Inbox.EntityFrameworkCore.Stores;

internal sealed class EfCoreInboxAdminStore : IInboxAdminStore
{
    private readonly InboxDbContext _db;
    private readonly InboxOptions _options;
    private readonly ILogger<EfCoreInboxAdminStore> _logger;

    public EfCoreInboxAdminStore(InboxDbContext db, IOptions<InboxOptions> options, ILogger<EfCoreInboxAdminStore> logger)
    {
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<InboxStatistics> GetStatisticsAsync(CancellationToken ct = default)
    {
        var counts = await _db.InboxMessages.AsNoTracking()
            .GroupBy(m => m.Status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToListAsync(ct);

        var oldest = await _db.InboxMessages.AsNoTracking()
            .Where(m => m.Status == InboxMessageStatus.Pending || m.Status == InboxMessageStatus.Processing)
            .MinAsync(m => (DateTimeOffset?)m.ReceivedAt, ct);

        long Count(InboxMessageStatus s) => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;
        return new InboxStatistics
        {
            Pending = Count(InboxMessageStatus.Pending),
            Processing = Count(InboxMessageStatus.Processing),
            Processed = Count(InboxMessageStatus.Processed),
            Failed = Count(InboxMessageStatus.Failed),
            DeadLettered = Count(InboxMessageStatus.DeadLettered),
            OldestPendingReceivedAt = oldest,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    public Task<InboxMessage?> GetMessageAsync(Guid id, CancellationToken ct = default) =>
        _db.InboxMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task<IReadOnlyList<InboxMessage>> GetMessagesAsync(
        InboxMessageStatus? status = null, int limit = 100, DateTimeOffset? receivedBefore = null, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        var q = _db.InboxMessages.AsNoTracking();
        if (status is { } s) q = q.Where(m => m.Status == s);
        if (receivedBefore is { } before) q = q.Where(m => m.ReceivedAt < before);
        return await q.OrderByDescending(m => m.ReceivedAt).ThenByDescending(m => m.Id).Take(limit).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InboxHandlerAttempt>> GetAttemptsAsync(Guid messageId, CancellationToken ct = default) =>
        await _db.InboxHandlerAttempts.AsNoTracking()
            .Where(a => a.InboxMessageId == messageId)
            .OrderBy(a => a.AttemptedAt).ThenBy(a => a.AttemptNumber)
            .ToListAsync(ct);

    /// <summary>
    /// One transaction: a guarded UPDATE (<c>Status IN (DeadLettered, Failed)</c>) moves the rows
    /// back to Pending and OUTPUTs the ids it actually changed; only those ids lose their
    /// non-successful attempts. The updated rows stay X-locked until commit, so a dispatcher
    /// (READPAST) cannot pick a message up before its stale attempts are gone, and two
    /// concurrent requeues of the same id cannot both delete attempts.
    /// </summary>
    public async Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return 0;
        var idsJson = JsonSerializer.Serialize(messageIds.Distinct());
        var schema = _options.SchemaName;

        var strategy = _db.Database.CreateExecutionStrategy();
        var requeued = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var conn = _db.Database.GetDbConnection();

            var ids = new List<Guid>();
            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx.GetDbTransaction();
                update.CommandText = $"""
                    UPDATE m
                    SET m.[Status]      = @pending,
                        m.[RetryCount]  = 0,
                        m.[NextRetryAt] = NULL,
                        m.[LockedUntil] = NULL,
                        m.[LockedBy]    = NULL,
                        m.[ProcessedAt] = NULL
                    OUTPUT INSERTED.[Id]
                    FROM [{schema}].[InboxMessages] m
                    WHERE m.[Id] IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@ids))
                      AND m.[Status] IN (@dead, @failed)
                    """;
                update.Parameters.Add(new SqlParameter("@pending", SqlDbType.Int) { Value = (int)InboxMessageStatus.Pending });
                update.Parameters.Add(new SqlParameter("@dead", SqlDbType.Int) { Value = (int)InboxMessageStatus.DeadLettered });
                update.Parameters.Add(new SqlParameter("@failed", SqlDbType.Int) { Value = (int)InboxMessageStatus.Failed });
                update.Parameters.Add(new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = idsJson });

                await using var reader = await update.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
            }

            if (ids.Count > 0)
            {
                await using var delete = conn.CreateCommand();
                delete.Transaction = tx.GetDbTransaction();
                delete.CommandText = $"""
                    DELETE FROM [{schema}].[InboxHandlerAttempts]
                    WHERE [InboxMessageId] IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@ids))
                      AND [Status] <> @success
                    """;
                delete.Parameters.Add(new SqlParameter("@success", SqlDbType.Int) { Value = (int)InboxHandlerStatus.Success });
                delete.Parameters.Add(new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(ids) });
                await delete.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return ids.Count;
        });

        if (requeued > 0)
            _logger.LogInformation("Requeued {Count} inbox message(s)", requeued);
        return requeued;
    }
}
