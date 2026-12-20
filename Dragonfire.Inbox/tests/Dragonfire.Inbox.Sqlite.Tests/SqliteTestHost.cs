using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Hashing;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Dragonfire.Inbox.Processor;

namespace Dragonfire.Inbox.Sqlite.Tests;

/// <summary>A temp SQLite file, deleted (with its WAL/SHM side files) on dispose.</summary>
public sealed class TempDb : IDisposable
{
    public TempDb() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inbox-sqlite-{Guid.NewGuid():N}.db");

    public string Path { get; }

    // Pooling off so the file can be deleted when the test ends.
    public string ConnectionString => $"Data Source={Path};Pooling=False";

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { Path, Path + "-wal", Path + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { /* best effort */ }
        }
    }
}

/// <summary>Thread-safe record of handler invocations.</summary>
public sealed class CallLog
{
    private readonly ConcurrentQueue<string> _entries = new();
    private readonly ConcurrentDictionary<string, int> _counts = new();

    public void Add(string entry)
    {
        _entries.Enqueue(entry);
        _counts.AddOrUpdate(entry, 1, (_, c) => c + 1);
    }

    public IReadOnlyList<string> Entries => _entries.ToList();
    public int Count(string entry) => _counts.TryGetValue(entry, out var c) ? c : 0;
}

/// <summary>
/// A complete inbox (publisher + SQLite store + dispatch pipeline) on one database file. Tests
/// drive the dispatcher manually; several hosts on the same file act as competing processors.
/// </summary>
public sealed class SqliteTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private SqliteTestHost(ServiceProvider provider) => _provider = provider;

    public IServiceProvider Services => _provider;
    public IInboxProcessor Processor => _provider.GetRequiredService<IInboxProcessor>();
    public SqliteInboxStore Store => _provider.GetRequiredService<SqliteInboxStore>();

    public static SqliteTestHost Create(
        string connectionString,
        Action<IInboxNetBuilder> configure,
        Action<InboxOptions>? options = null,
        string instanceId = "test",
        Action<SqliteInboxOptions>? sqlite = null,
        Action<IServiceCollection>? services = null)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        sc.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var builder = sc.AddInboxNet(o =>
            {
                o.InstanceId = instanceId;
                o.BatchSize = 100;
                options?.Invoke(o);
            })
            .UseSqlite(connectionString, sqlite)
            .ConfigureRetry(r =>
            {
                r.MaxRetries = 20;
                r.BaseDelay = TimeSpan.Zero;
                r.MaxDelay = TimeSpan.Zero;
                r.JitterFactor = 0;
            });
        sc.AddSingleton<IInboxProcessor, InboxProcessingPipeline>();
        configure(builder);
        services?.Invoke(sc);
        return new SqliteTestHost(sc.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }));
    }

    public async Task<InboxPublishResult> PublishAsync(
        string provider, string eventType, object? payload = null,
        string? entityId = null, string? tenantId = null, string? eventId = null)
    {
        var json = payload as string ?? JsonSerializer.Serialize(payload ?? new { });
        await using var scope = _provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IInboxPublisher>();
        return await publisher.PublishAsync(provider, WebhookParseResult.Valid(
            eventType, json, WebhookPayloadHashing.ComputeSha256Hex(json),
            providerEventId: eventId, entityId: entityId, tenantId: tenantId));
    }

    /// <summary>A unique event (distinct dedup key) — returns its message id.</summary>
    public async Task<Guid> PublishNewAsync(string provider, string eventType, string? entityId = null, string? payload = null) =>
        (await PublishAsync(provider, eventType, payload, entityId, eventId: Guid.NewGuid().ToString("N"))).MessageId;

    /// <summary>Runs cold-path batches (retry delay is zero, so retries are due immediately) until nothing is left.</summary>
    public async Task<int> DrainAsync(int maxRounds = 100)
    {
        var total = 0;
        for (var i = 0; i < maxRounds; i++)
        {
            var n = await Processor.ProcessBatchAsync();
            total += n;
            if (n == 0 && !(await Store.GetRecentMessagesAsync(10_000))
                    .Any(m => m.Status is InboxMessageStatus.Pending or InboxMessageStatus.Processing))
                break;
        }
        return total;
    }

    public async Task<InboxMessage> MessageAsync(Guid id) =>
        await Store.GetMessageAsync(id) ?? throw new InvalidOperationException("missing " + id);

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

public static class Messages
{
    public static InboxMessage New(string provider = "p", string? entityId = null, DateTimeOffset? receivedAt = null, string? dedup = null)
    {
        var id = Guid.NewGuid();
        return new InboxMessage
        {
            Id = id,
            ProviderKey = provider,
            EventType = "e",
            Payload = "{}",
            ContentSha256 = new string('0', 64),
            DedupKey = dedup ?? id.ToString("N"),
            Status = InboxMessageStatus.Pending,
            ReceivedAt = receivedAt ?? DateTimeOffset.UtcNow,
            EntityId = entityId
        };
    }
}
