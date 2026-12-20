-- Dragonfire.Outbox 8.4: ordering is per (TenantId, EntityId) and only for messages with an EntityId.
-- Replaces the old (TenantId, UserId, EntityId, Status, LockedUntil) index with a small filtered one.
-- EF Core users: apply the "OrderingByEntity" migration (or add your own: the model already has the index).
-- Safe to run online; ONLINE = ON requires Enterprise/Developer edition or Azure SQL, remove it otherwise.

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OutboxMessages_Ordering' AND object_id = OBJECT_ID('[outbox].[OutboxMessages]'))
    CREATE NONCLUSTERED INDEX [IX_OutboxMessages_Ordering]
        ON [outbox].[OutboxMessages] ([EntityId], [TenantId], [CreatedAt])
        WHERE [Status] IN (0, 1) AND [EntityId] IS NOT NULL
        WITH (ONLINE = ON);

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OutboxMessages_PartitionKey_Status' AND object_id = OBJECT_ID('[outbox].[OutboxMessages]'))
    DROP INDEX [IX_OutboxMessages_PartitionKey_Status] ON [outbox].[OutboxMessages];
