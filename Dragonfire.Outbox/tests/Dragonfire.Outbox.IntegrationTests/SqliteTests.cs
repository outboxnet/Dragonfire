using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.Connectors.Webhook.Extensions;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Handlers;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Processor.Extensions;
using Dragonfire.Outbox.Sqlite;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

public class SqliteAppDb : DbContext
{
    public SqliteAppDb(DbContextOptions<SqliteAppDb> options) : base(options) { }
    public DbSet<Order> Orders => Set<Order>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().HasKey(o => o.Id);
        modelBuilder.AddSqliteOutboxMessages();
    }
}

/// <summary>A fresh SQLite database file per test; same scenarios as the SQL Server suite.</summary>
public sealed class SqliteHarness : IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"outbox-it-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = new();
    public string ConnectionString => $"Data Source={_path}";
    public FakeDeliverer Deliverer { get; } = new();

    public async Task<ServiceProvider> BuildAsync(
        OutboxPublishMode mode,
        string instanceId = "it",
        bool configWebhook = true,
        Action<IOutboxNetBuilder>? outbox = null,
        Action<OutboxOptions>? options = null,
        Action<IServiceCollection>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SqliteAppDb>((sp, o) => o.UseSqlite(ConnectionString).UseOutbox(sp));
        var b = services.AddOutboxNet(o =>
            {
                o.InstanceId = instanceId;
                o.DefaultVisibilityTimeout = TimeSpan.FromSeconds(30);
                o.BatchSize = 100;
                options?.Invoke(o);
            })
            .UseSqliteContext<SqliteAppDb>(ConnectionString, s => s.PublishMode = mode)
            .AddWebhookDelivery(w =>
            {
                w.Retry.BaseDelay = TimeSpan.FromMilliseconds(1);
                w.Retry.MaxDelay = TimeSpan.FromMilliseconds(1);
                w.Retry.JitterFactor = 0;
                w.Retry.MaxRetries = 50;
            })
            .AddOutboxPipeline();
        if (configWebhook)
            b.UseConfigWebhooks(w =>
            {
                w.Mode = WebhookMode.Global;
                w.Global = new WebhookEndpointConfig { Url = "https://receiver.test/hook", Secret = "s", MaxRetries = 5 };
            });
        services.AddSingleton<IWebhookDeliverer>(Deliverer);
        outbox?.Invoke(b);
        extra?.Invoke(services);

        var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _providers.Add(sp);
        // App tables first: EnsureCreated is a no-op on a database that already has tables.
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SqliteAppDb>().Database.EnsureCreatedAsync();
        await sp.EnsureSqliteOutboxSchemaAsync();
        return sp;
    }

    public async Task<long> ScalarAsync(string sql)
    {
        await using var c = new SqliteConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public async Task ExecAsync(string sql)
    {
        await using var c = new SqliteConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _providers) await p.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(f); } catch { /* best effort */ }
    }
}

public class SqliteTests
{
    private const string M = "outbox_OutboxMessages";

    [Fact]
    public async Task AutomaticCapture_WritesEntityEvents_InTheSameSaveChanges_AndFailedSaveWritesNothing()
    {
        await using var h = new SqliteHarness();
        var sp = await h.BuildAsync(OutboxPublishMode.AutomaticCapture);

        Guid existing;
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SqliteAppDb>();
            var order = Order.Place("alice");
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            existing = order.Id;
            order.Ship();
            await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new Step("audit", 1));
            await db.SaveChangesAsync();
        }
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(3);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE EntityId LIKE 'Order:%'")).Should().Be(2);

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SqliteAppDb>();
            var dup = Order.Place("dup");
            dup.Id = existing; // primary-key violation
            db.Orders.Add(dup);
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(3, "the failed SaveChanges rolled back its outbox rows too");
    }

    [Fact]
    public async Task Explicit_RequiresTransaction_UnitOfWorkCommits_RollbackWritesNothing()
    {
        await using var h = new SqliteHarness();
        var sp = await h.BuildAsync(OutboxPublishMode.Explicit);
        await using var scope = sp.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();

        var noTx = () => outbox.PublishAsync(new Step("a", 1));
        await noTx.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction*");

        var db = scope.ServiceProvider.GetRequiredService<SqliteAppDb>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await outbox.PublishManyAsync(new Step("a", 1), new Step("a", 2));
            await tx.RollbackAsync();
        }
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(0);

        var signal = sp.GetRequiredService<IOutboxSignal>();
        var uow = scope.ServiceProvider.GetRequiredService<OutboxUnitOfWork<SqliteAppDb>>();
        await uow.ExecuteAsync(async ct =>
        {
            uow.DbContext.Orders.Add(new Order { Id = Guid.NewGuid(), Customer = "bob" });
            await uow.DbContext.SaveChangesAsync(ct);
            await outbox.PublishManyAsync([OutboxEnvelope.For(new Step("b", 1)), OutboxEnvelope.For(new Step("b", 2))], ct);
            signal.Reader.TryRead(out _).Should().BeFalse("wake-ups wait for commit");
        });
        signal.Reader.TryRead(out _).Should().BeTrue();
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(2);
    }

    [Fact]
    public async Task Ordering_StrictPerEntity_WhileHeadRetries_AndUnkeyedNotBlocked()
    {
        await using var h = new SqliteHarness();
        var sp = await h.BuildAsync(OutboxPublishMode.AutomaticCapture);
        var failures = 0;
        h.Deliverer.Behaviour = (m, _) =>
            (m.EntityId == "k" && m.Payload.Contains("\"n\":1,") && Interlocked.Increment(ref failures) <= 2) || m.EventType == "poison"
                ? new DeliveryResult(false, 503, null, "down", 1)
                : null;

        await using (var scope = sp.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            for (var i = 1; i <= 15; i++) await outbox.PublishAsync(new Step("k", i));
            await outbox.PublishAsync("poison", new { x = 0 });
            for (var i = 1; i <= 5; i++) await outbox.PublishAsync("free", new { x = i });
            await scope.ServiceProvider.GetRequiredService<SqliteAppDb>().SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>(), TimeSpan.FromSeconds(10));

        h.Deliverer.Delivered.Where(d => d.EntityId == "k").Select(d => d.Payload).Should()
            .Equal(Enumerable.Range(1, 15).Select(i => $$"""{"key":"k","n":{{i}},"entityId":"k"}"""));
        h.Deliverer.Delivered.Count(d => d.EventType == "free").Should().Be(5);
        failures.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task StaleLeaseHolder_CannotChangeState()
    {
        await using var h = new SqliteHarness();
        var sp = await h.BuildAsync(OutboxPublishMode.AutomaticCapture);
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new Step("f", 1));
        await scope.ServiceProvider.GetRequiredService<SqliteAppDb>().SaveChangesAsync();

        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var first = LockToken.Create("same");
        (await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), first)).Should().HaveCount(1);
        await h.ExecAsync($"UPDATE {M} SET LockedUntil = 0");
        var second = LockToken.Create("same");
        var relocked = await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), second);
        relocked.Should().HaveCount(1);

        (await store.MarkAsProcessedAsync(relocked[0].Id, first)).Should().BeFalse();
        (await store.MarkAsProcessedAsync(relocked[0].Id, second)).Should().BeTrue();
        (await store.MarkAsProcessedAsync(relocked[0].Id, second)).Should().BeFalse();
    }

    [Fact]
    public async Task CompetingProcessors_DeliverEachMessageOnce_InOrderPerEntity()
    {
        await using var h = new SqliteHarness();
        var publisher = await h.BuildAsync(OutboxPublishMode.AutomaticCapture);
        const int total = 600;
        await using (var scope = publisher.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishManyAsync(Enumerable.Range(0, total)
                .Select(i => (object)OutboxEnvelope.For(new Step($"p{i % 20}", i), entityId: i % 2 == 0 ? $"p{i % 20}" : null)));
            await scope.ServiceProvider.GetRequiredService<SqliteAppDb>().SaveChangesAsync();
        }

        var processors = new List<IOutboxProcessor>();
        for (var i = 0; i < 3; i++)
            processors.Add((await h.BuildAsync(OutboxPublishMode.AutomaticCapture, instanceId: $"node-{i}")).GetRequiredService<IOutboxProcessor>());
        await Task.WhenAll(processors.Select(p => Harness.DrainAsync(p, TimeSpan.FromSeconds(90))));

        h.Deliverer.Count.Should().HaveCount(total);
        h.Deliverer.Count.Values.Should().OnlyContain(n => n == 1);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status <> 3")).Should().Be(0);
        foreach (var g in h.Deliverer.Delivered.Where(d => d.EntityId is not null).GroupBy(d => d.EntityId))
            g.Select(d => System.Text.Json.JsonDocument.Parse(d.Payload).RootElement.GetProperty("n").GetInt32())
                .Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task PermanentFailure_DeadLetters_RedriveDeliversOnlyToUnfinishedTargets()
    {
        await using var h = new SqliteHarness();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var rejecting = true;
        h.Deliverer.Behaviour = (_, _) => rejecting ? new DeliveryResult(false, 422, null, "HTTP 422", 1) { IsPermanentFailure = true } : null;
        var sp = await h.BuildAsync(OutboxPublishMode.AutomaticCapture,
            outbox: b => b.AddHandlers(x => x.AddHandler<OrderPlaced, EmailHandler>(o => o.Name = "email")).Services.AddSingleton(log));

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SqliteAppDb>();
            db.Orders.Add(Order.Place("dora"));
            await db.SaveChangesAsync();
        }
        var processor = sp.GetRequiredService<IOutboxProcessor>();
        await Harness.DrainAsync(processor);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 5")).Should().Be(1);
        log.Calls["email"].Should().Be(1, "the handler succeeded although the webhook was rejected");

        await using (var scope = sp.CreateAsyncScope())
        {
            var admin = scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
            (await admin.GetStatisticsAsync()).DeadLettered.Should().Be(1);
            rejecting = false;
            var dead = await admin.GetMessagesAsync(MessageStatus.DeadLettered);
            (await admin.RequeueAsync(dead.Select(m => m.Id).ToList())).Should().Be(1);
        }
        await Harness.DrainAsync(processor);

        h.Deliverer.Count.Should().ContainSingle();
        log.Calls["email"].Should().Be(1, "redrive does not re-run a target that already succeeded");
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 3")).Should().Be(1);
    }

    [Fact]
    public async Task ExplicitDispatch_RunsInline_AndDbSubscriptionsRoute()
    {
        await using var h = new SqliteHarness();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var sp = await h.BuildAsync(OutboxPublishMode.AutomaticCapture, configWebhook: false,
            options: o => { o.DispatchMode = OutboxDispatchMode.Explicit; o.ExplicitDispatchGrace = TimeSpan.FromMinutes(5); },
            outbox: b => b.AddHandlers(x => x.AddHandler<OrderPlaced, EmailHandler>(o => o.Name = "email")).Services.AddSingleton(log));

        await using var scope = sp.CreateAsyncScope();
        var subs = scope.ServiceProvider.GetRequiredService<ISubscriptionStore>();
        await subs.AddAsync(new WebhookSubscription { EventType = "order.placed", WebhookUrl = "https://a.test", Secret = "s", MaxRetries = 3, Timeout = TimeSpan.FromSeconds(5) });
        await subs.AddAsync(new WebhookSubscription { EventType = "order.shipped", WebhookUrl = "https://b.test", Secret = "s" });

        var db = scope.ServiceProvider.GetRequiredService<SqliteAppDb>();
        db.Orders.Add(Order.Place("erin"));
        await db.SaveChangesAsync();

        (await sp.GetRequiredService<IOutboxProcessor>().ProcessBatchAsync()).Should().Be(0, "held for the explicit dispatcher");
        var results = await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync();
        results.Should().ContainSingle().Which.Delivered.Should().BeTrue();
        log.Calls["email"].Should().Be(1);
        h.Deliverer.Count.Should().ContainSingle("only the order.placed DB subscription matches");
    }
}
