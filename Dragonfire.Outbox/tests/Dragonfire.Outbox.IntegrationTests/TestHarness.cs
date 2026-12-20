using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.Connectors.Webhook.Extensions;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore.Extensions;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Processor.Extensions;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

/// <summary>Skips when no SQL Server is reachable. Override with OUTBOX_TEST_SQL (master connection string).</summary>
public sealed class SqlFactAttribute : FactAttribute
{
    public static readonly string Master =
        Environment.GetEnvironmentVariable("OUTBOX_TEST_SQL")
        ?? @"Server=(localdb)\mssqllocaldb;Database=master;Trusted_Connection=True;TrustServerCertificate=True";

    private static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            using var c = new SqlConnection(Master + ";Connect Timeout=15");
            c.Open();
            return true;
        }
        catch { return false; }
    });

    public SqlFactAttribute()
    {
        if (!Available.Value) Skip = "SQL Server not reachable (set OUTBOX_TEST_SQL).";
    }
}

public class Order : OutboxEntity
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public string Status { get; set; } = "New";

    public static Order Place(string customer)
    {
        var o = new Order { Id = Guid.NewGuid(), Customer = customer };
        o.Raise(new OrderPlaced(o.Id, customer));
        return o;
    }

    public void Ship()
    {
        Status = "Shipped";
        Raise(new OrderShipped(Id));
    }
}

[OutboxEvent("order.placed")] public sealed record OrderPlaced(Guid OrderId, string Customer);
[OutboxEvent("order.shipped")] public sealed record OrderShipped(Guid OrderId);
[OutboxEvent("test.step")] public sealed record Step(string Key, int N) : IEntityEvent { public string? EntityId => Key; }

public class AppDb : DbContext
{
    public AppDb(DbContextOptions<AppDb> options) : base(options) { }
    public DbSet<Order> Orders => Set<Order>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().HasKey(o => o.Id);
        modelBuilder.AddOutboxMessages();
    }
}

/// <summary>Records deliveries; can be scripted to fail.</summary>
public sealed class FakeDeliverer : IWebhookDeliverer
{
    public ConcurrentQueue<(Guid MessageId, string EventType, string? EntityId, string Payload)> Delivered { get; } = new();
    public ConcurrentDictionary<Guid, int> Count { get; } = new();
    public Func<OutboxMessage, WebhookSubscription, DeliveryResult?>? Behaviour { get; set; }

    public async Task<DeliveryResult> DeliverAsync(OutboxMessage message, WebhookSubscription subscription, Guid? deliveryId = null, CancellationToken ct = default)
    {
        await Task.Yield();
        var scripted = Behaviour?.Invoke(message, subscription);
        if (scripted is { Success: false }) return scripted;
        Count.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        Delivered.Enqueue((message.Id, message.EventType, message.EntityId, message.Payload));
        return new DeliveryResult(true, 200, "ok", null, 1);
    }
}

public sealed class Harness : IAsyncDisposable
{
    public string ConnectionString { get; }
    public FakeDeliverer Deliverer { get; } = new();
    private readonly List<ServiceProvider> _providers = new();

    private Harness(string cs) => ConnectionString = cs;

    public static async Task<Harness> CreateAsync()
    {
        var db = "OutboxIT_" + Guid.NewGuid().ToString("N")[..12];
        var cs = new SqlConnectionStringBuilder(SqlFactAttribute.Master) { InitialCatalog = db }.ConnectionString;
        var h = new Harness(cs);

        await using var sp = h.Build(OutboxPublishMode.Explicit, "setup", track: false);
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDbContext>().Database.EnsureCreatedAsync();
        var app = scope.ServiceProvider.GetRequiredService<AppDb>();
        await app.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        return h;
    }

    public ServiceProvider Build(
        OutboxPublishMode mode,
        string instanceId = "it",
        bool ordered = true,
        int maxRetries = 5,
        Action<IServiceCollection>? extra = null,
        Action<OutboxOptions>? options = null,
        Action<IOutboxNetBuilder>? outbox = null,
        bool track = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDb>((sp, o) => o.UseSqlServer(ConnectionString).UseOutbox(sp));
        services.AddOutboxNet(o =>
            {
                o.InstanceId = instanceId;
                o.EnableOrderedProcessing = ordered;
                o.DefaultVisibilityTimeout = TimeSpan.FromSeconds(30);
                o.BatchSize = 100;
                options?.Invoke(o);
            })
            .UseSqlServerContext<AppDb>(ConnectionString, s => s.PublishMode = mode)
            .AddWebhookDelivery(w =>
            {
                w.Retry.BaseDelay = TimeSpan.FromMilliseconds(1);
                w.Retry.MaxDelay = TimeSpan.FromMilliseconds(1);
                w.Retry.JitterFactor = 0;
                w.Retry.MaxRetries = 50;
            })
            .AddBackgroundProcessor()
            .UseConfigWebhooks(w =>
            {
                w.Mode = WebhookMode.Global;
                w.Global = new WebhookEndpointConfig { Url = "https://receiver.test/hook", Secret = "s", MaxRetries = maxRetries };
            });
        services.AddSingleton<IWebhookDeliverer>(Deliverer);
        if (outbox is not null) outbox(new BuilderShim(services));
        extra?.Invoke(services);
        var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        if (track) _providers.Add(sp);
        return sp;
    }

    /// <summary>Scans that threw (after the store's own deadlock retries); diagnostic only.</summary>
    public static int ScanFailures;

    /// <summary>Runs cold-path batches until nothing is left or the timeout passes.</summary>
    public static async Task DrainAsync(IOutboxProcessor processor, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var idle = 0;
        while (DateTime.UtcNow < until && idle < 3)
        {
            int n;
            try
            {
                n = await processor.ProcessBatchAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Same as the production cold loop: a failed scan (e.g. deadlock victim after retries) is retried.
                Interlocked.Increment(ref ScanFailures);
                n = -1;
            }
            idle = n == 0 ? idle + 1 : 0;
            if (n == 0) await Task.Delay(20);
        }
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }

    public async Task ExecAsync(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _providers) await p.DisposeAsync();
        SqlConnection.ClearAllPools();
        try
        {
            var db = new SqlConnectionStringBuilder(ConnectionString).InitialCatalog;
            await using var c = new SqlConnection(SqlFactAttribute.Master);
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", c);
            await cmd.ExecuteNonQueryAsync();
        }
        catch { /* best effort */ }
    }
}

internal sealed class BuilderShim : IOutboxNetBuilder
{
    public BuilderShim(IServiceCollection services) => Services = services;
    public IServiceCollection Services { get; }
}
