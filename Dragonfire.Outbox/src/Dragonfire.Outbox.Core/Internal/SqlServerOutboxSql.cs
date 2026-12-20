using System.ComponentModel;

namespace Dragonfire.Outbox.Internal;

/// <summary>
/// SQL Server text shared by the EF Core and ADO.NET providers so both enforce exactly the
/// same locking and ordering rules. Not intended for application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlServerOutboxSql
{
    /// <summary>
    /// Strict per-partition FIFO ("head of line") predicate for a candidate row aliased <c>m</c>.
    /// <para>
    /// Ordering applies only to messages with an <c>EntityId</c>. The partition is
    /// (TenantId, EntityId): events about the same entity are ordered whichever user caused them,
    /// and the same entity key in two tenants is two partitions. Messages without an EntityId are
    /// never held back, so one failing un-keyed event cannot stall the rest of its tenant or user.
    /// </para>
    /// <para>
    /// A keyed message may only be locked when no EARLIER message of its partition is still
    /// Pending or Processing. That covers:
    /// <list type="bullet">
    ///   <item>a predecessor in flight on any instance,</item>
    ///   <item>a predecessor waiting for a scheduled retry (NextRetryAt in the future),</item>
    ///   <item>two messages of one partition in the same batch (only the head qualifies).</item>
    /// </list>
    /// Delivered, Failed and DeadLettered predecessors do not block, so a poisoned message
    /// stops its partition only until it is dead-lettered.
    /// "Earlier" is (CreatedAt, Id); Ids are sequential per process, so ties within one
    /// millisecond keep publish order.
    /// Served by the filtered index <c>IX_OutboxMessages_Ordering</c> (EntityId, TenantId, CreatedAt).
    /// </para>
    /// Requires parameters <c>@pendingStatus</c> and <c>@processingStatus</c>.
    /// </summary>
    public static string HeadOfPartitionPredicate(string schema) => $"""
        AND (
            m.[EntityId] IS NULL
            OR NOT EXISTS (
                SELECT 1 FROM [{schema}].[OutboxMessages] p WITH (READCOMMITTEDLOCK)
                WHERE p.[EntityId] = m.[EntityId]
                  AND p.[EntityId] IS NOT NULL                    -- literal: lets the optimizer match the filtered index
                  AND p.[Status] IN (0, 1)                        -- literal Pending/Processing, same reason
                  AND (p.[TenantId] = m.[TenantId] OR (p.[TenantId] IS NULL AND m.[TenantId] IS NULL))
                  AND p.[Status] IN (@pendingStatus, @processingStatus)
                  AND p.[Id] <> m.[Id]
                  AND (p.[CreatedAt] < m.[CreatedAt] OR (p.[CreatedAt] = m.[CreatedAt] AND p.[Id] < m.[Id]))
            )
        )
        """;

    public const string OutputColumns = """
        INSERTED.[Id], INSERTED.[EventType], INSERTED.[Payload],
        INSERTED.[CorrelationId], INSERTED.[TraceId], INSERTED.[Status],
        INSERTED.[RetryCount], INSERTED.[CreatedAt], INSERTED.[ProcessedAt],
        INSERTED.[LockedUntil], INSERTED.[LockedBy], INSERTED.[NextRetryAt],
        INSERTED.[LastError], INSERTED.[Headers],
        INSERTED.[TenantId], INSERTED.[UserId], INSERTED.[EntityId]
        """;

    /// <summary>
    /// Locks the next batch. Parameters: @batchSize, @pendingStatus, @processingStatus,
    /// @visibilityTimeoutSeconds, @lockedBy, optional @tenantFilter / @skipJson.
    /// </summary>
    public static string LockNextBatch(string schema, bool ordered, bool tenantFilter, bool skipIds) => $"""
        WITH Candidates AS (
            SELECT TOP (@batchSize) m.[Id]
            FROM [{schema}].[OutboxMessages] m WITH (UPDLOCK, READPAST)
            WHERE m.[Status] IN (0, 1)                          -- literal Pending/Processing: matches IX_OutboxMessages_Lock_Candidate filter
              AND m.[Status] IN (@pendingStatus, @processingStatus)
              AND (m.[LockedUntil] IS NULL OR m.[LockedUntil] < SYSDATETIMEOFFSET())
              AND (m.[NextRetryAt] IS NULL OR m.[NextRetryAt] <= SYSDATETIMEOFFSET())
              {(tenantFilter ? "AND m.[TenantId] = @tenantFilter" : "")}
              {(skipIds ? "AND m.[Id] NOT IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@skipJson))" : "")}
              {(ordered ? HeadOfPartitionPredicate(schema) : "")}
            ORDER BY m.[CreatedAt], m.[Id]
        )
        UPDATE m
        SET m.[Status]      = @processingStatus,
            m.[LockedUntil] = DATEADD(SECOND, @visibilityTimeoutSeconds, SYSDATETIMEOFFSET()),
            m.[LockedBy]    = @lockedBy
        OUTPUT {OutputColumns}
        FROM [{schema}].[OutboxMessages] m
        INNER JOIN Candidates c ON c.[Id] = m.[Id]
        """;

    /// <summary>
    /// PK-seek lock for the hot path. READPAST: never wait on a row another session holds
    /// (e.g. a publisher that has not committed yet); the cold path picks it up instead.
    /// Parameters: @id, @pendingStatus, @processingStatus, @visibilityTimeoutSeconds, @lockedBy.
    /// </summary>
    public static string TryLockById(string schema, bool ordered, bool explicitDispatch = false) => $"""
        UPDATE m
        SET m.[Status]      = @processingStatus,
            m.[LockedUntil] = DATEADD(SECOND, @visibilityTimeoutSeconds, SYSDATETIMEOFFSET()),
            m.[LockedBy]    = @lockedBy
        OUTPUT {OutputColumns}
        FROM [{schema}].[OutboxMessages] m WITH (UPDLOCK, ROWLOCK, READPAST)
        WHERE m.[Id] = @id
          AND m.[Status] = @pendingStatus
          AND (m.[LockedUntil] IS NULL OR m.[LockedUntil] < SYSDATETIMEOFFSET())
          AND (m.[NextRetryAt] IS NULL OR m.[NextRetryAt] <= SYSDATETIMEOFFSET()
               {(explicitDispatch ? "OR m.[RetryCount] = 0" : "")})
          {(ordered ? HeadOfPartitionPredicate(schema) : "")}
        """;
}
