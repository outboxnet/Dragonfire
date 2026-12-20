using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.EntityFrameworkCore;
using Dragonfire.Inbox.EntityFrameworkCore.Extensions;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Hashing;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Processor;
using Xunit;

namespace Dragonfire.Inbox.Tests;

/// <summary>
/// Runs against SQL Server LocalDB (<c>(localdb)\mssqllocaldb</c>, or the connection string in
/// the <c>DRAGONFIRE_INBOX_TEST_SQL</c> environment variable). Each run creates and drops its
/// own database. Tests are skipped when the server is unreachable.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public string? ConnectionString { get; private set; }
    public string? SkipReason { get; private set; }

    public async Task InitializeAsync()
    {
        var server = Environment.GetEnvironmentVariable("DRAGONFIRE_INBOX_TEST_SQL")
                     ?? @"Server=(localdb)\mssqllocaldb;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=15";
        var csb = new SqlConnectionStringBuilder(server) { InitialCatalog = "DragonfireInboxTests_" + Guid.NewGuid().ToString("N")[..12] };
        try
        {
            var master = new SqlConnectionStringBuilder(csb.ConnectionString) { InitialCatalog = "master" };
            await using var conn = new SqlConnection(master.ConnectionString);
            await conn.OpenAsync();
            ConnectionString = csb.ConnectionString;
        }
        catch (Exception ex)
        {
            SkipReason = "SQL Server not reachable: " + ex.Message;
        }
    }

    public async Task DisposeAsync()
    {
        if (ConnectionString is null) return;
        try
        {
            var csb = new SqlConnectionStringBuilder(ConnectionString);
            var db = csb.InitialCatalog;
            csb.InitialCatalog = "master";
            SqlConnection.ClearAllPools();
            await using var conn = new SqlConnection(csb.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END";
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // best effort cleanup
        }
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlServerFixture>;

[Collection("sql")]
public class SqlServerIntegrationTests
{
    private readonly SqlServerFixture _fx;
    private static int _created;
    private static readonly SemaphoreSlim CreateGate = new(1, 1);

    public SqlServerIntegrationTests(SqlServerFixture fx) => _fx = fx;

    private async Task<ServiceProvider> BuildAsync(Action<IInboxNetBuilder>? configure = null)
    {
        Skip.If(_fx.SkipReason is not null, _fx.SkipReason);

        var sc = new ServiceCollection();
        sc.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        sc.AddSingleton<CallLog>();
        var builder = sc.AddInboxNet(o => o.InstanceId = "sql-test")
            .UseSqlServer(_fx.ConnectionString!)
            .ConfigureRetry(r => { r.BaseDelay = TimeSpan.Zero; r.MaxDelay = TimeSpan.Zero; r.JitterFactor = 0; r.MaxRetries = 20; });
        sc.AddSingleton<IInboxProcessor, InboxProcessingPipeline>();
        configure?.Invoke(builder);
        var sp = sc.BuildServiceProvider();

        await CreateGate.WaitAsync();
        try
        {
            if (Interlocked.Exchange(ref _created, 1) == 0)
            {
                await using var scope = sp.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<InboxDbContext>().Database.EnsureCreatedAsync();
            }
        }
        finally
        {
            CreateGate.Release();
        }
        return sp;
    }

    private static WebhookParseResult Event(string type, string id, string? entity = null) =>
        WebhookParseResult.Valid(type, $"{{\"id\":\"{id}\"}}", WebhookPayloadHashing.ComputeSha256Hex(id), providerEventId: id, entityId: entity);

    private static async Task<T> InScope<T>(IServiceProvider sp, Func<IServiceProvider, Task<T>> body)
    {
        await using var scope = sp.CreateAsyncScope();
        return await body(scope.ServiceProvider);
    }

    [SkippableFact]
    public async Task Batch_insert_is_atomic_and_dedups_each_event()
    {
        await using var sp = await BuildAsync();
        var p = "batch-" + Guid.NewGuid().ToString("N")[..8];

        var first = await InScope(sp, s => s.GetRequiredService<IInboxPublisher>()
            .PublishBatchAsync(p, new[] { Event("a", "e1"), Event("b", "e2"), Event("b", "E2") }));
        var second = await InScope(sp, s => s.GetRequiredService<IInboxPublisher>()
            .PublishBatchAsync(p, new[] { Event("b", "e2"), Event("c", "e3") }));

        first.Results.Select(r => r.IsDuplicate).Should().Equal(false, false, true);
        second.Results.Select(r => r.IsDuplicate).Should().Equal(true, false);
        second.Results[0].MessageId.Should().Be(first.Results[1].MessageId);

        var stored = await InScope(sp, s => s.GetRequiredService<InboxDbContext>().InboxMessages
            .Where(m => m.ProviderKey == p).OrderBy(m => m.ReceivedAt).Select(m => m.ProviderEventId).ToListAsync());
        stored.Should().BeEquivalentTo(new[] { "e1", "e2", "e3" });
    }

    [SkippableFact]
    public async Task Ordered_locking_returns_only_partition_heads_on_cold_and_hot_paths()
    {
        await using var sp = await BuildAsync();
        var p = "order-" + Guid.NewGuid().ToString("N")[..8];

        var batch = await InScope(sp, s => s.GetRequiredService<IInboxPublisher>().PublishBatchAsync(p, new[]
        {
            Event("x", "a1", "A"), Event("x", "a2", "A"), Event("x", "a3", "A"), Event("x", "b1", "B")
        }));
        var ids = batch.Results.Select(r => r.MessageId).ToArray();

        // Hot path with every id: only the heads (a1, b1) may be locked.
        var hot = await InScope(sp, s => s.GetRequiredService<IInboxStore>().LockByIdsAsync(ids, TimeSpan.FromMinutes(5), "w1"));
        hot.Select(m => m.ProviderEventId).Should().BeEquivalentTo(new[] { "a1", "b1" });

        // a1 goes into retry backoff → a2 must still wait (it previously overtook a1).
        await InScope(sp, s => s.GetRequiredService<IInboxStore>().IncrementRetryAsync(ids[0], "w1", DateTimeOffset.UtcNow.AddMinutes(10), "boom"));
        var cold = await InScope(sp, s => s.GetRequiredService<IInboxStore>().LockNextBatchAsync(100, TimeSpan.FromMinutes(5), "w2"));
        cold.Where(m => m.ProviderKey == p).Should().BeEmpty();

        // Finish a1 → a2 becomes the head (and only a2, not a3).
        var db = sp.CreateScope().ServiceProvider.GetRequiredService<InboxDbContext>();
        await db.InboxMessages.Where(m => m.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, InboxMessageStatus.Processed));
        var next = await InScope(sp, s => s.GetRequiredService<IInboxStore>().LockNextBatchAsync(100, TimeSpan.FromMinutes(5), "w2"));
        next.Where(m => m.ProviderKey == p).Select(m => m.ProviderEventId).Should().Equal("a2");
    }

    [SkippableFact]
    public async Task End_to_end_dispatch_with_independent_handlers_and_permanent_failure()
    {
        var plan = new FailurePlan().Fail("B", 1);
        await using var sp = await BuildAsync(b =>
        {
            b.Services.AddSingleton(plan);
            b.AddHandler<HandlerA>(h => h.ForProvider("e2e"))
             .AddHandler<HandlerB>(h => h.ForProvider("e2e"))
             .AddHandler<PermanentFailureHandler>(h => h.ForProvider("e2e").ForEvent("poison"));
        });

        var ok = await InScope(sp, s => s.GetRequiredService<IInboxPublisher>().PublishAsync("e2e", Event("fine", Guid.NewGuid().ToString())));
        var poison = await InScope(sp, s => s.GetRequiredService<IInboxPublisher>().PublishAsync("e2e", Event("poison", Guid.NewGuid().ToString())));

        var processor = sp.GetRequiredService<IInboxProcessor>();
        for (var i = 0; i < 10; i++)
        {
            if (await processor.ProcessBatchAsync() == 0) break;
        }

        var log = sp.GetRequiredService<CallLog>();
        log.Count("A:fine").Should().Be(1);
        log.Count("B:fine").Should().Be(2);
        log.Count("permanent").Should().Be(1);

        var statuses = await InScope(sp, s => s.GetRequiredService<InboxDbContext>().InboxMessages
            .Where(m => m.Id == ok.MessageId || m.Id == poison.MessageId)
            .ToDictionaryAsync(m => m.Id, m => m.Status));
        statuses[ok.MessageId].Should().Be(InboxMessageStatus.Processed);
        statuses[poison.MessageId].Should().Be(InboxMessageStatus.DeadLettered);

        var states = await InScope(sp, s => s.GetRequiredService<IInboxHandlerAttemptStore>()
            .GetHandlerStatesAsync(poison.MessageId, new[] { typeof(PermanentFailureHandler).FullName! }));
        states.Single().Value.IsDeadLettered.Should().BeTrue();
    }

    [SkippableFact]
    public async Task Stale_lease_from_the_same_instance_cannot_overwrite_the_new_owner()
    {
        // A unique tenant filter isolates the cold-path lock from other tests' rows.
        var tenant = "fence-" + Guid.NewGuid().ToString("N")[..8];
        await using var sp = await BuildAsync(b => b.Services.Configure<Dragonfire.Inbox.Options.InboxOptions>(o => o.TenantFilter = tenant));

        var msg = new InboxMessage
        {
            Id = Guid.NewGuid(), ProviderKey = "fence", EventType = "e", Payload = "{}",
            ContentSha256 = new string('0', 64), DedupKey = Guid.NewGuid().ToString("N"),
            Status = InboxMessageStatus.Pending, ReceivedAt = DateTimeOffset.UtcNow, TenantId = tenant
        };
        await InScope(sp, s => s.GetRequiredService<IInboxStore>().InsertOrGetDuplicateAsync(msg));

        var tokenA = InboxLockToken.Create("sql-test");
        (await InScope(sp, s => s.GetRequiredService<IInboxStore>().LockNextBatchAsync(10, TimeSpan.Zero, tokenA))).Should().ContainSingle();
        await Task.Delay(50); // lease A expires while "worker A" is still running

        var tokenB = InboxLockToken.Create("sql-test");
        (await InScope(sp, s => s.GetRequiredService<IInboxStore>().LockNextBatchAsync(10, TimeSpan.FromMinutes(5), tokenB))).Should().ContainSingle();

        await InScope(sp, async s =>
        {
            var store = s.GetRequiredService<IInboxStore>();
            (await store.MarkAsProcessedAsync(msg.Id, tokenA)).Should().BeFalse();
            (await store.IncrementRetryAsync(msg.Id, tokenA, DateTimeOffset.UtcNow, "stale")).Should().BeFalse();
            (await store.MarkAsDeadLetteredAsync(msg.Id, tokenA)).Should().BeFalse();
            (await store.MarkAsProcessedBulkAsync(new[] { msg.Id }, tokenA)).Should().Be(0);
            (await store.IncrementRetryBulkAsync(new[] { new InboxRetrySchedule(msg.Id, DateTimeOffset.UtcNow, "x") }, tokenA)).Should().Be(0);
            (await store.MarkAsDeadLetteredBulkAsync(new[] { msg.Id }, tokenA)).Should().Be(0);
            return 0;
        });

        var current = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetMessageAsync(msg.Id));
        current!.Status.Should().Be(InboxMessageStatus.Processing);
        current.LockedBy.Should().Be(tokenB);
        current.RetryCount.Should().Be(0);

        (await InScope(sp, s => s.GetRequiredService<IInboxStore>().MarkAsProcessedAsync(msg.Id, tokenB))).Should().BeTrue();
        (await InScope(sp, s => s.GetRequiredService<IInboxStore>().MarkAsDeadLetteredAsync(msg.Id, tokenB))).Should().BeFalse("settled rows are fenced on Status = Processing");
        (await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetMessageAsync(msg.Id)))!.Status.Should().Be(InboxMessageStatus.Processed);
    }

    [SkippableFact]
    public async Task Requeue_reruns_only_the_failed_handler_and_statistics_track_states()
    {
        var log = new CallLog();
        var broken = true;
        var provider = "redrive-" + Guid.NewGuid().ToString("N")[..8];
        await using var sp = await BuildAsync(b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .Handle(provider, "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle(provider, "e", (m, ct) =>
            {
                log.Add("B");
                return broken ? throw new InboxPermanentFailureException("unknown customer") : Task.CompletedTask;
            }, h => h.WithName("B")));

        var stats0 = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetStatisticsAsync());
        var id = (await InScope(sp, s => s.GetRequiredService<IInboxPublisher>().PublishAsync(provider, Event("e", Guid.NewGuid().ToString())))).MessageId;
        var processor = sp.GetRequiredService<IInboxProcessor>();

        (await processor.TryProcessByIdAsync(id)).Should().BeTrue();
        log.Count("A").Should().Be(1);
        log.Count("B").Should().Be(1);

        var stats1 = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetStatisticsAsync());
        stats1.DeadLettered.Should().Be(stats0.DeadLettered + 1);

        var dead = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetMessagesAsync(InboxMessageStatus.DeadLettered, 1000));
        dead.Select(m => m.Id).Should().Contain(id);
        var attempts = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetAttemptsAsync(id));
        attempts.Select(a => (a.HandlerName, a.Status)).Should().BeEquivalentTo(new[]
        {
            ("A", InboxHandlerStatus.Success), ("B", InboxHandlerStatus.DeadLettered)
        });

        broken = false;
        (await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().RequeueAsync(new[] { id, Guid.NewGuid() }))).Should().Be(1);
        var requeued = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetMessageAsync(id));
        requeued!.Status.Should().Be(InboxMessageStatus.Pending);
        requeued.RetryCount.Should().Be(0);
        (await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetAttemptsAsync(id))).Select(a => a.HandlerName).Should().Equal("A");
        var stats2 = await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetStatisticsAsync());
        stats2.DeadLettered.Should().Be(stats0.DeadLettered);
        stats2.Pending.Should().Be(stats1.Pending + 1);

        (await processor.TryProcessByIdAsync(id)).Should().BeTrue();
        log.Count("A").Should().Be(1, "A already succeeded and must never re-run");
        log.Count("B").Should().Be(2);
        (await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().GetMessageAsync(id)))!.Status.Should().Be(InboxMessageStatus.Processed);
        (await InScope(sp, s => s.GetRequiredService<IInboxAdminStore>().RequeueAsync(new[] { id }))).Should().Be(0);
    }
}
