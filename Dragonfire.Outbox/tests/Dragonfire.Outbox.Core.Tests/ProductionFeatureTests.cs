using System.Data.SqlTypes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Options;
using Xunit;

namespace Dragonfire.Outbox.Core.Tests;

[OutboxEvent("order.placed")]
public sealed record OrderPlaced(Guid OrderId, decimal Total) : IEntityEvent
{
    public string? EntityId => $"order:{OrderId}";
}

public sealed record Untagged(int X);

public class ProductionFeatureTests
{
    [Fact]
    public void SequentialGuid_SortsInCreationOrder_UnderSqlServerRules()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => SequentialGuid.NewGuid()).ToList();
        var sorted = ids.OrderBy(g => new SqlGuid(g)).ToList();
        sorted.Should().Equal(ids);
        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void LockToken_IsUniqueAndBounded()
    {
        var a = LockToken.Create(new string('x', 400));
        var b = LockToken.Create(new string('x', 400));
        a.Should().NotBe(b);
        a.Length.Should().BeLessThanOrEqualTo(256);
    }

    [Fact]
    public void Envelope_ResolvesTypeNameAndPartition()
    {
        var id = Guid.NewGuid();
        var e = OutboxEnvelope.For(new OrderPlaced(id, 10m));
        e.EventType.Should().Be("order.placed");
        e.EntityId.Should().Be($"order:{id}");
        OutboxEnvelope.For(new Untagged(1)).EventType.Should().Be("Untagged");
        OutboxEnvelope.For(new OrderPlaced(id, 1m), entityId: "override").EntityId.Should().Be("override");
    }

    [Theory]
    [InlineData("outbox", 50, true)]
    [InlineData("out box", 50, false)]
    [InlineData("x]; DROP TABLE y;--", 50, false)]
    [InlineData("outbox", 0, false)]
    public void Options_AreValidatedAtStartup(string schema, int batchSize, bool valid)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOutboxNet(o => { o.SchemaName = schema; o.BatchSize = batchSize; });
        using var sp = services.BuildServiceProvider();
        var act = () => sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
        if (valid) act.Should().NotThrow();
        else act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void AddOutboxNet_KeepsEveryOption()
    {
        var services = new ServiceCollection();
        services.AddOutboxNet(o => { o.MaxConcurrentSubscriptionDeliveries = 9; o.TenantFilter = "t1"; });
        using var sp = services.BuildServiceProvider();
        var opts = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
        opts.MaxConcurrentSubscriptionDeliveries.Should().Be(9);
        opts.TenantFilter.Should().Be("t1");
    }

    [Fact]
    public async Task PublishManyAsync_DefaultImplementation_PublishesInOrder()
    {
        var publisher = new RecordingPublisher();
        await ((IOutboxPublisher)publisher).PublishManyAsync(new OrderPlaced(Guid.NewGuid(), 1), new Untagged(2));
        publisher.Types.Should().Equal("order.placed", "Untagged");
    }

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        public List<string> Types { get; } = new();
        public Task PublishAsync(string eventType, object payload, string? correlationId = null, string? entityId = null,
            Dictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
        {
            Types.Add(eventType);
            return Task.CompletedTask;
        }
    }
}
