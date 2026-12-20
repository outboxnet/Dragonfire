using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Hashing;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Dragonfire.Inbox.Processor;
using Dragonfire.Inbox.Storage.InMemory;

namespace Dragonfire.Inbox.Tests;

/// <summary>Thread-safe record of what handlers/middleware did.</summary>
public sealed class CallLog
{
    private readonly ConcurrentQueue<string> _entries = new();
    private readonly ConcurrentDictionary<string, int> _counts = new();
    private int _current;
    private int _max;

    public void Add(string entry)
    {
        _entries.Enqueue(entry);
        _counts.AddOrUpdate(entry, 1, (_, c) => c + 1);
    }

    public IReadOnlyList<string> Entries => _entries.ToList();
    public int Count(string entry) => _counts.TryGetValue(entry, out var c) ? c : 0;

    public IDisposable Enter()
    {
        var now = Interlocked.Increment(ref _current);
        int seen;
        while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
        return new Exit(this);
    }

    public int MaxConcurrency => Volatile.Read(ref _max);

    private sealed class Exit : IDisposable
    {
        private readonly CallLog _log;
        public Exit(CallLog log) => _log = log;
        public void Dispose() => Interlocked.Decrement(ref _log._current);
    }
}

/// <summary>Builds an in-memory inbox with a dispatcher that tests drive manually.</summary>
public sealed class InboxTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private InboxTestHost(ServiceProvider provider) => _provider = provider;

    public IServiceProvider Services => _provider;
    public CallLog Log => _provider.GetRequiredService<CallLog>();
    public InMemoryInboxStorage Storage => _provider.GetRequiredService<InMemoryInboxStorage>();
    public IInboxProcessor Processor => _provider.GetRequiredService<IInboxProcessor>();

    public static InboxTestHost Create(
        Action<IInboxNetBuilder> configure,
        Action<InboxOptions>? options = null,
        Action<IServiceCollection>? services = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        sc.AddSingleton<CallLog>();
        var builder = sc.AddInboxNet(o =>
            {
                o.InstanceId = "test";
                o.BatchSize = 100;
                options?.Invoke(o);
            })
            .UseInMemoryStorage()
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
        return new InboxTestHost(sc.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
    }

    public async Task<Guid> PublishAsync(
        string provider, string eventType, object? payload = null,
        string? entityId = null, string? tenantId = null, string? eventId = null,
        Dictionary<string, string>? headers = null)
    {
        var json = payload as string ?? JsonSerializer.Serialize(payload ?? new { });
        await using var scope = _provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IInboxPublisher>();
        var result = await publisher.PublishAsync(provider, WebhookParseResult.Valid(
            eventType, json, WebhookPayloadHashing.ComputeSha256Hex(json + Guid.NewGuid()),
            providerEventId: eventId, entityId: entityId, tenantId: tenantId, headers: headers));
        return result.MessageId;
    }

    /// <summary>Runs cold-path batches (making retries due between rounds) until nothing is left.</summary>
    public async Task<int> DrainAsync(int maxRounds = 50)
    {
        var total = 0;
        for (var i = 0; i < maxRounds; i++)
        {
            Storage.MakeRetriesDue();
            var n = await Processor.ProcessBatchAsync();
            total += n;
            if (n == 0 && !Storage.GetMessages().Any(m => m.Status is InboxMessageStatus.Pending)) break;
        }
        return total;
    }

    public InboxMessage Message(Guid id) => Storage.GetMessage(id) ?? throw new InvalidOperationException("missing " + id);

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

public static class Hmac
{
    public static string Hex(string secret, string body) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
}
