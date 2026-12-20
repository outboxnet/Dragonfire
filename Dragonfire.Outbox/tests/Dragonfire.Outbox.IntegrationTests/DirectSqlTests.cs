using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
using Dragonfire.Outbox.Signals;
using Dragonfire.Outbox.SqlServer;
using Dragonfire.Outbox.SqlServer.Extensions;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

/// <summary>
/// Scoped accessor the test drives: holds the connection + transaction the "application" opened,
/// exactly as a real app's unit of work would expose them to the raw ADO.NET publisher.
/// </summary>
public sealed class TestSqlTransactionAccessor : ISqlTransactionAccessor, IAsyncDisposable
{
    public SqlConnection Connection { get; private set; } = null!;
    public SqlTransaction Transaction { get; private set; } = null!;

    public async Task<SqlTransaction> BeginAsync(string connectionString)
    {
        Connection = new SqlConnection(connectionString);
        await Connection.OpenAsync();
        Transaction = (SqlTransaction)await Connection.BeginTransactionAsync();
        OutboxCommitSignals.Track(Transaction);
        return Transaction;
    }

    public async Task EndAsync(bool commit)
    {
        if (commit) await OutboxCommitSignals.CommitAsync(Transaction);
        else
        {
            await Transaction.RollbackAsync();
            OutboxCommitSignals.Discard(Transaction);
        }
        await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
        Transaction = null!;
        Connection = null!;
    }

    public async ValueTask DisposeAsync()
    {
        if (Transaction is not null) await Transaction.DisposeAsync();
        if (Connection is not null) await Connection.DisposeAsync();
    }
}

/// <summary>A fresh SQL Server database per test, outbox wired through <c>UseDirectSqlServer</c>.</summary>
public sealed class DirectSqlHarness : IAsyncDisposable
{
    public string ConnectionString { get; }
    public FakeDeliverer Deliverer { get; } = new();
    private readonly List<ServiceProvider> _providers = new();

    private DirectSqlHarness(string cs) => ConnectionString = cs;

    public static async Task<DirectSqlHarness> CreateAsync()
    {
        var db = "OutboxDirect_" + Guid.NewGuid().ToString("N")[..12];
        var cs = new SqlConnectionStringBuilder(SqlFactAttribute.Master) { InitialCatalog = db }.ConnectionString;
        var h = new DirectSqlHarness(cs);

        // The raw provider uses the same tables as the EF provider: create them with EF.
        var options = new DbContextOptionsBuilder<OutboxDbContext>().UseSqlServer(cs).Options;
        await using (var ctx = new OutboxDbContext(options, "outbox"))
            await ctx.Database.EnsureCreatedAsync();
        await h.ExecAsync("CREATE TABLE dbo.Orders (Id uniqueidentifier NOT NULL PRIMARY KEY, Customer nvarchar(100) NOT NULL)");
        return h;
    }

    public ServiceProvider Build(
        string instanceId = "it",
        bool configWebhook = true,
        int maxRetries = 5,
        Action<IOutboxNetBuilder>? outbox = null,
        Action<OutboxOptions>? options = null,
        Action<IServiceCollection>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var b = services.AddOutboxNet(o =>
            {
                o.InstanceId = instanceId;
                o.DefaultVisibilityTimeout = TimeSpan.FromSeconds(30);
                o.BatchSize = 100;
                options?.Invoke(o);
            })
            .UseDirectSqlServer(ConnectionString)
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
                w.Global = new WebhookEndpointConfig { Url = "https://receiver.test/hook", Secret = "s", MaxRetries = maxRetries };
            });
        services.AddScoped<TestSqlTransactionAccessor>();
        services.AddScoped<ISqlTransactionAccessor>(sp => sp.GetRequiredService<TestSqlTransactionAccessor>());
        services.AddSingleton<IWebhookDeliverer>(Deliverer);
        outbox?.Invoke(b);
        extra?.Invoke(services);
        var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _providers.Add(sp);
        return sp;
    }

    /// <summary>Runs <paramref name="work"/> in a scope inside one app transaction; commits or rolls back.</summary>
    public async Task InTransactionAsync(IServiceProvider sp, Func<IServiceProvider, SqlConnection, SqlTransaction, Task> work, bool commit = true)
    {
        await using var scope = sp.CreateAsyncScope();
        var accessor = scope.ServiceProvider.GetRequiredService<TestSqlTransactionAccessor>();
        var tx = await accessor.BeginAsync(ConnectionString);
        await work(scope.ServiceProvider, accessor.Connection, tx);
        await accessor.EndAsync(commit);
    }

    public Task PublishAsync(IServiceProvider sp, params object[] events)
        => InTransactionAsync(sp, (s, _, _) => s.GetRequiredService<IOutboxPublisher>().PublishManyAsync(events));

    public async Task<int> ScalarAsync(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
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

/// <summary>The raw ADO.NET SQL Server provider (<c>UseDirectSqlServer</c>) against a real database.</summary>
public class DirectSqlTests
{
    private const string M = "outbox.OutboxMessages";

    private static async Task InsertOrderAsync(SqlConnection c, SqlTransaction tx, Guid id, string customer)
    {
        await using var cmd = new SqlCommand("INSERT INTO dbo.Orders (Id, Customer) VALUES (@id, @c)", c, tx);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@c", customer);
        await cmd.ExecuteNonQueryAsync();
    }

    [SqlFact]
    public async Task Publish_IsAtomicWithTheCallersTransaction_AndRequiresOne()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        var signal = sp.GetRequiredService<IOutboxSignal>();

        await using (var scope = sp.CreateAsyncScope())
        {
            var noTx = () => scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new Step("a", 1));
            await noTx.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction*");
        }

        await h.InTransactionAsync(sp, async (s, c, tx) =>
        {
            await InsertOrderAsync(c, tx, Guid.NewGuid(), "rolled-back");
            await s.GetRequiredService<IOutboxPublisher>().PublishManyAsync(new Step("a", 1), new Step("a", 2));
        }, commit: false);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(0);
        (await h.ScalarAsync("SELECT COUNT(*) FROM dbo.Orders")).Should().Be(0);
        signal.Reader.TryRead(out _).Should().BeFalse("a rolled-back publish never signals");

        await h.InTransactionAsync(sp, async (s, c, tx) =>
        {
            await InsertOrderAsync(c, tx, Guid.NewGuid(), "bob");
            await s.GetRequiredService<IOutboxPublisher>().PublishManyAsync(
                [OutboxEnvelope.For(new Step("b", 1)), OutboxEnvelope.For(new OrderPlaced(Guid.NewGuid(), "bob"), headers: new() { ["x-h"] = "v" })]);
            signal.Reader.TryRead(out _).Should().BeFalse("wake-ups wait for commit");
        });
        signal.Reader.TryRead(out _).Should().BeTrue();
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(2);
        (await h.ScalarAsync("SELECT COUNT(*) FROM dbo.Orders")).Should().Be(1);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE EntityId = 'b' AND Status = 0 AND RetryCount = 0 AND NextRetryAt IS NULL")).Should().Be(1);

        // Round-trips through the mapper: headers, entity, payload.
        await using var scope2 = sp.CreateAsyncScope();
        var admin = scope2.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
        var pending = await admin.GetMessagesAsync(MessageStatus.Pending);
        pending.Should().HaveCount(2);
        pending.Single(m => m.EventType == "order.placed").Headers.Should().ContainKey("x-h").WhoseValue.Should().Be("v");
        (await admin.GetMessageAsync(pending[0].Id))!.Id.Should().Be(pending[0].Id);
    }

    [SqlFact]
    public async Task PublishMany_ChunksLargeBatches_InOneTransaction()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        const int total = 451; // 150 + 150 + 150 + 1

        await h.InTransactionAsync(sp, (s, _, _) => s.GetRequiredService<IOutboxPublisher>()
            .PublishManyAsync(Enumerable.Range(0, total).Select(i => (object)new Step($"c{i % 7}", i))), commit: false);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(0, "every chunk was enlisted in the rolled-back transaction");

        await h.InTransactionAsync(sp, (s, _, _) => s.GetRequiredService<IOutboxPublisher>()
            .PublishManyAsync(Enumerable.Range(0, total).Select(i => (object)new Step($"c{i % 7}", i))));
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(total);
        (await h.ScalarAsync($"SELECT COUNT(DISTINCT Id) FROM {M}")).Should().Be(total);

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());
        h.Deliverer.Count.Should().HaveCount(total);
        foreach (var g in h.Deliverer.Delivered.GroupBy(d => d.EntityId))
            g.Select(d => System.Text.Json.JsonDocument.Parse(d.Payload).RootElement.GetProperty("n").GetInt32())
                .Should().BeInAscendingOrder("publish order is kept within one PublishMany");
    }

    [SqlFact]
    public async Task Ordering_StrictPerEntity_WhileHeadRetries_AndUnkeyedNotBlocked()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        var failures = 0;
        h.Deliverer.Behaviour = (m, _) =>
            (m.EntityId == "k" && m.Payload.Contains("\"n\":1,") && Interlocked.Increment(ref failures) <= 2) || m.EventType == "poison"
                ? new DeliveryResult(false, 503, null, "down", 1)
                : null;

        await h.InTransactionAsync(sp, async (s, _, _) =>
        {
            var outbox = s.GetRequiredService<IOutboxPublisher>();
            for (var i = 1; i <= 15; i++) await outbox.PublishAsync(new Step("k", i));
            await outbox.PublishAsync("poison", new { x = 0 });
            for (var i = 1; i <= 5; i++) await outbox.PublishAsync("free", new { x = i });
        });

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>(), TimeSpan.FromSeconds(10));

        h.Deliverer.Delivered.Where(d => d.EntityId == "k").Select(d => d.Payload).Should()
            .Equal(Enumerable.Range(1, 15).Select(i => $$"""{"key":"k","n":{{i}},"entityId":"k"}"""));
        h.Deliverer.Delivered.Count(d => d.EventType == "free").Should().Be(5);
        failures.Should().BeGreaterThanOrEqualTo(3);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE EventType = 'poison' AND Status = 3")).Should().Be(0);
    }

    [SqlFact]
    public async Task StaleLeaseHolder_CannotChangeState()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        await h.PublishAsync(sp, new Step("f", 1));

        await using var scope = sp.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var first = LockToken.Create("same");
        (await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), first)).Should().HaveCount(1);
        (await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), LockToken.Create("other"))).Should().BeEmpty("the lease is held");

        await h.ExecAsync($"UPDATE {M} SET LockedUntil = DATEADD(SECOND, -1, SYSDATETIMEOFFSET())");
        var second = LockToken.Create("same");
        var relocked = await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), second);
        relocked.Should().HaveCount(1);
        var id = relocked[0].Id;

        (await store.IsLockHeldAsync(id, first)).Should().BeFalse();
        (await store.IsLockHeldAsync(id, second)).Should().BeTrue();
        (await store.MarkAsProcessedAsync(id, first)).Should().BeFalse();
        (await store.IncrementRetryAsync(id, first, DateTimeOffset.UtcNow, "stale")).Should().BeFalse();
        (await store.MarkAsDeadLetteredAsync(id, first)).Should().BeFalse();
        (await store.MarkAsFailedAsync(id, first, "stale")).Should().BeFalse();
        (await store.MarkAsProcessedAsync(id, second)).Should().BeTrue();
        (await store.MarkAsProcessedAsync(id, second)).Should().BeFalse();
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 3 AND LockedBy IS NULL AND ProcessedAt IS NOT NULL")).Should().Be(1);
    }

    [SqlFact]
    public async Task ExpiredLocks_AreReleased_WithoutConsumingARetry_AndTryLockByIdHonoursOrdering()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        await h.PublishAsync(sp, new Step("r", 1), new Step("r", 2));

        await using var scope = sp.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var ids = (await scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>().GetMessagesAsync(MessageStatus.Pending))
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Payload).Select(m => m.Id).ToList();

        (await store.TryLockByIdAsync(ids[1], TimeSpan.FromSeconds(30), "t")).Should().BeNull("its predecessor is still pending");
        var head = await store.TryLockByIdAsync(ids[0], TimeSpan.FromSeconds(30), "t");
        head.Should().NotBeNull();
        head!.Status.Should().Be(MessageStatus.Processing);
        (await store.TryLockByIdAsync(ids[0], TimeSpan.FromSeconds(30), "u")).Should().BeNull("already leased");

        await h.ExecAsync($"UPDATE {M} SET LockedUntil = DATEADD(SECOND, -1, SYSDATETIMEOFFSET()) WHERE Status = 1");
        await store.ReleaseExpiredLocksAsync();
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 0 AND RetryCount = 0 AND LockedBy IS NULL")).Should().Be(2);
    }

    [SqlFact]
    public async Task TenantContext_IsWritten_AndTenantFilterAndSkipIdsAreHonoured()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var ctx = new MutableContext { TenantId = "acme", UserId = "u1" };
        var sp = h.Build(extra: s => s.AddScoped<IOutboxContextAccessor>(_ => ctx));
        await h.PublishAsync(sp, new Step("t", 1), new Step("t2", 1));
        ctx.TenantId = "globex";
        await h.PublishAsync(sp, new Step("t", 1));

        // SaveMessageAsync (non-transactional store write) round-trips too.
        await using (var scope = sp.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOutboxStore>().SaveMessageAsync(
                new OutboxMessage { EventType = "direct", Payload = "{}", TenantId = "acme", Status = MessageStatus.Pending });

        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE TenantId = 'acme' AND (UserId = 'u1' OR EventType = 'direct')")).Should().Be(3);

        var filtered = h.Build(instanceId: "acme-only", options: o => o.TenantFilter = "acme");
        await using var s2 = filtered.CreateAsyncScope();
        var store = s2.ServiceProvider.GetRequiredService<IOutboxStore>();
        var acmeIds = (await s2.ServiceProvider.GetRequiredService<IOutboxAdminStore>().GetMessagesAsync(MessageStatus.Pending))
            .Where(m => m.TenantId == "acme").Select(m => m.Id).ToList();
        acmeIds.Should().HaveCount(3);

        var skip = new HashSet<Guid> { acmeIds[0] };
        var locked = await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), "t", skip);
        locked.Should().HaveCount(2).And.OnlyContain(m => m.TenantId == "acme" && m.Id != acmeIds[0]);
        (await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), "t")).Select(m => m.Id).Should().Equal(acmeIds[0]);
    }

    [SqlFact]
    public async Task CompetingProcessors_DeliverEachMessageOnce_InOrderPerEntity()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var publisher = h.Build();
        const int total = 1500;
        await h.InTransactionAsync(publisher, (s, _, _) => s.GetRequiredService<IOutboxPublisher>().PublishManyAsync(Enumerable.Range(0, total)
            .Select(i => (object)OutboxEnvelope.For(new Step($"p{i % 20}", i), entityId: i % 2 == 0 ? $"p{i % 20}" : null))));

        var processors = Enumerable.Range(0, 3)
            .Select(i => h.Build(instanceId: $"node-{i}").GetRequiredService<IOutboxProcessor>())
            .ToList();
        await Task.WhenAll(processors.Select(p => Task.Run(() => Harness.DrainAsync(p, TimeSpan.FromSeconds(120)))));

        h.Deliverer.Count.Should().HaveCount(total);
        h.Deliverer.Count.Values.Should().OnlyContain(n => n == 1);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status <> 3")).Should().Be(0);
        foreach (var g in h.Deliverer.Delivered.Where(d => d.EntityId is not null).GroupBy(d => d.EntityId))
            g.Select(d => System.Text.Json.JsonDocument.Parse(d.Payload).RootElement.GetProperty("n").GetInt32())
                .Should().BeInAscendingOrder();
    }

    [SqlFact]
    public async Task PermanentFailure_DeadLetters_RequeueRunsOnlyUnfinishedTargets()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var rejecting = true;
        h.Deliverer.Behaviour = (_, _) => rejecting ? new DeliveryResult(false, 422, null, "HTTP 422", 1) { IsPermanentFailure = true } : null;
        var sp = h.Build(outbox: b => b.AddHandlers(x => x.AddHandler<OrderPlaced, EmailHandler>(o => o.Name = "email")).Services.AddSingleton(log));

        await h.PublishAsync(sp, new OrderPlaced(Guid.NewGuid(), "dora"));
        var processor = sp.GetRequiredService<IOutboxProcessor>();
        await Harness.DrainAsync(processor);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 5")).Should().Be(1);
        log.Calls["email"].Should().Be(1, "the handler succeeded although the webhook was rejected");

        await using (var scope = sp.CreateAsyncScope())
        {
            var admin = scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
            var stats = await admin.GetStatisticsAsync();
            stats.DeadLettered.Should().Be(1);
            stats.Pending.Should().Be(0);
            var dead = await admin.GetMessagesAsync(MessageStatus.DeadLettered);
            dead.Should().ContainSingle();
            var attempts = await scope.ServiceProvider.GetRequiredService<IDeliveryAttemptStore>().GetByMessageIdAsync(dead[0].Id);
            attempts.Should().NotBeEmpty();
            rejecting = false;
            (await admin.RequeueAsync([dead[0].Id, dead[0].Id, Guid.NewGuid()])).Should().Be(1);
            (await admin.RequeueAsync([dead[0].Id])).Should().Be(0, "already pending");
            (await admin.GetStatisticsAsync()).Pending.Should().Be(1);
        }
        await Harness.DrainAsync(processor);

        h.Deliverer.Count.Should().ContainSingle();
        log.Calls["email"].Should().Be(1, "redrive does not re-run a target that already succeeded");
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 3")).Should().Be(1);
    }

    [SqlFact]
    public async Task ExplicitDispatch_IsHeldFromBackground_AndDispatchPendingDelivers_ViaDbSubscriptions()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var sp = h.Build(configWebhook: false,
            options: o => { o.DispatchMode = OutboxDispatchMode.Explicit; o.ExplicitDispatchGrace = TimeSpan.FromMinutes(5); },
            outbox: b => b.AddHandlers(x => x.AddHandler<OrderPlaced, EmailHandler>(o => o.Name = "email")).Services.AddSingleton(log));

        await using (var setup = sp.CreateAsyncScope())
        {
            var subs = setup.ServiceProvider.GetRequiredService<ISubscriptionStore>();
            await subs.AddAsync(new WebhookSubscription { EventType = "order.placed", WebhookUrl = "https://a.test", Secret = "s", MaxRetries = 3, Timeout = TimeSpan.FromSeconds(5) });
            await subs.AddAsync(new WebhookSubscription { EventType = "order.shipped", WebhookUrl = "https://b.test", Secret = "s" });
        }

        await using var scope = sp.CreateAsyncScope();
        var accessor = scope.ServiceProvider.GetRequiredService<TestSqlTransactionAccessor>();
        await accessor.BeginAsync(h.ConnectionString);
        await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new OrderPlaced(Guid.NewGuid(), "erin"));
        await accessor.EndAsync(commit: true);
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE NextRetryAt > SYSDATETIMEOFFSET()")).Should().Be(1, "held for the grace period");

        (await sp.GetRequiredService<IOutboxProcessor>().ProcessBatchAsync()).Should().Be(0, "held for the explicit dispatcher");
        var results = await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync();
        results.Should().ContainSingle().Which.Delivered.Should().BeTrue();
        log.Calls["email"].Should().Be(1);
        h.Deliverer.Count.Should().ContainSingle("only the order.placed DB subscription matches");
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M} WHERE Status = 3")).Should().Be(1);
    }

    [SqlFact]
    public async Task SubscriptionStore_Crud_AndRoutingByEventTypeAndTenant()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build(configWebhook: false);
        await using var scope = sp.CreateAsyncScope();
        var subs = scope.ServiceProvider.GetRequiredService<ISubscriptionStore>();
        scope.ServiceProvider.GetRequiredService<ISubscriptionReader>().Should().BeSameAs(subs);

        var global = await subs.AddAsync(new WebhookSubscription
        {
            EventType = "order.placed", WebhookUrl = "https://global.test", Secret = "g", MaxRetries = 7,
            Timeout = TimeSpan.FromSeconds(12), CustomHeaders = new() { ["x-k"] = "1" },
        });
        var acme = await subs.AddAsync(new WebhookSubscription { TenantId = "acme", EventType = "order.placed", WebhookUrl = "https://acme.test", Secret = "a" });
        var wildcard = await subs.AddAsync(new WebhookSubscription { TenantId = "acme", EventType = "*", WebhookUrl = "https://all.test", Secret = "w" });
        await subs.AddAsync(new WebhookSubscription { EventType = "order.shipped", WebhookUrl = "https://ship.test", Secret = "s" });

        var loaded = await subs.GetByIdAsync(global.Id);
        loaded!.WebhookUrl.Should().Be("https://global.test");
        loaded.MaxRetries.Should().Be(7);
        loaded.Timeout.Should().Be(TimeSpan.FromSeconds(12));
        loaded.CustomHeaders.Should().ContainKey("x-k");
        loaded.IsActive.Should().BeTrue();
        (await subs.GetByIdAsync(Guid.NewGuid())).Should().BeNull();

        (await subs.GetByEventTypeAsync("order.placed")).Select(s => s.Id).Should().BeEquivalentTo([global.Id, acme.Id, wildcard.Id]);

        static OutboxMessage Msg(string type, string? tenant) => new() { Id = Guid.NewGuid(), EventType = type, Payload = "{}", TenantId = tenant };
        (await subs.GetForMessageAsync(Msg("order.placed", "acme"))).Select(s => s.Id).Should().BeEquivalentTo([global.Id, acme.Id, wildcard.Id]);
        (await subs.GetForMessageAsync(Msg("order.placed", "globex"))).Select(s => s.Id).Should().BeEquivalentTo([global.Id]);
        (await subs.GetForMessageAsync(Msg("order.placed", null))).Select(s => s.Id).Should().BeEquivalentTo([global.Id]);
        (await subs.GetForMessageAsync(Msg("order.cancelled", "acme"))).Select(s => s.Id).Should().BeEquivalentTo([wildcard.Id]);

        loaded.WebhookUrl = "https://global2.test";
        loaded.CustomHeaders = null;
        await subs.UpdateAsync(loaded);
        var updated = await subs.GetByIdAsync(global.Id);
        updated!.WebhookUrl.Should().Be("https://global2.test");
        updated.CustomHeaders.Should().BeNull();
        updated.UpdatedAt.Should().NotBeNull();

        await subs.DeactivateAsync(acme.Id);
        (await subs.GetByIdAsync(acme.Id))!.IsActive.Should().BeFalse();
        (await subs.GetForMessageAsync(Msg("order.placed", "acme"))).Select(s => s.Id).Should().BeEquivalentTo([global.Id, wildcard.Id]);
    }

    [SqlFact]
    public async Task Admin_Statistics_Paging_AndPurge()
    {
        await using var h = await DirectSqlHarness.CreateAsync();
        var sp = h.Build();
        await h.PublishAsync(sp, Enumerable.Range(1, 6).Select(i => (object)new Step($"s{i}", i)).ToArray());

        await using var scope = sp.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var admin = scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
        var attempts = scope.ServiceProvider.GetRequiredService<IDeliveryAttemptStore>();

        var empty = await admin.GetStatisticsAsync();
        empty.Pending.Should().Be(6);
        empty.OldestPendingCreatedAt.Should().NotBeNull();

        var token = LockToken.Create("admin");
        var locked = await store.LockNextBatchAsync(6, TimeSpan.FromSeconds(30), token);
        locked.Should().HaveCount(6);
        (await store.MarkAsProcessedAsync(locked[0].Id, token)).Should().BeTrue();
        (await store.MarkAsProcessedAsync(locked[1].Id, token)).Should().BeTrue();
        (await store.MarkAsDeadLetteredAsync(locked[2].Id, token)).Should().BeTrue();
        (await store.MarkAsFailedAsync(locked[3].Id, token, "boom")).Should().BeTrue();
        (await store.IncrementRetryAsync(locked[4].Id, token, DateTimeOffset.UtcNow.AddMinutes(5), "later")).Should().BeTrue();
        // locked[5] stays Processing

        await attempts.SaveAttemptsAsync([
            new DeliveryAttempt { OutboxMessageId = locked[0].Id, WebhookSubscriptionId = Guid.NewGuid(), AttemptNumber = 1, Status = DeliveryStatus.Success, DurationMs = 3 },
            new DeliveryAttempt { OutboxMessageId = locked[2].Id, WebhookSubscriptionId = Guid.NewGuid(), AttemptNumber = 1, Status = DeliveryStatus.Failed, ErrorMessage = "x", HttpStatusCode = 500 },
        ]);

        var stats = await admin.GetStatisticsAsync();
        stats.Pending.Should().Be(1);
        stats.Processing.Should().Be(1);
        stats.Failed.Should().Be(1);
        stats.DeadLettered.Should().Be(1);
        stats.ScheduledRetries.Should().Be(1);

        (await admin.GetMessagesAsync(MessageStatus.Delivered)).Should().HaveCount(2);
        var page1 = await admin.GetMessagesAsync(MessageStatus.Delivered, limit: 1);
        page1.Should().ContainSingle();
        var page2 = await admin.GetMessagesAsync(MessageStatus.Delivered, limit: 1, createdBefore: page1[0].CreatedAt);
        page2.Where(m => m.CreatedAt >= page1[0].CreatedAt).Should().BeEmpty("createdBefore is an exclusive cursor");
        (await admin.GetMessagesAsync(MessageStatus.Failed)).Single().LastError.Should().Be("boom");
        (await admin.GetMessageAsync(locked[4].Id))!.RetryCount.Should().Be(1);

        (await store.PurgeProcessedMessagesAsync(DateTimeOffset.UtcNow.AddMinutes(-5))).Should().Be(0, "nothing is old enough");
        (await store.PurgeProcessedMessagesAsync(DateTimeOffset.UtcNow.AddMinutes(1))).Should().Be(3, "delivered + dead-lettered only");
        (await h.ScalarAsync($"SELECT COUNT(*) FROM {M}")).Should().Be(3);
        (await h.ScalarAsync("SELECT COUNT(*) FROM outbox.DeliveryAttempts")).Should().Be(0, "attempts cascade with their message");

        await attempts.SaveAttemptAsync(new DeliveryAttempt { OutboxMessageId = locked[3].Id, WebhookSubscriptionId = Guid.NewGuid(), AttemptNumber = 1, Status = DeliveryStatus.Failed });
        (await attempts.PurgeOldAttemptsAsync(DateTimeOffset.UtcNow.AddMinutes(1))).Should().Be(1);
    }
}
