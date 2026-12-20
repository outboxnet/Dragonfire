using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

/// <summary>Ambient tenant/user the test can change between publishes.</summary>
public sealed class MutableContext : IOutboxContextAccessor
{
    public string? TenantId { get; set; }
    public string? UserId { get; set; }
}

public class OrderingScopeTests
{
    [SqlFact]
    public async Task UnkeyedEvents_AreNotHeldBack_ByARetryingUnkeyedEventOfTheSameTenant()
    {
        await using var h = await Harness.CreateAsync();
        var ctx = new MutableContext { TenantId = "acme", UserId = "u1" };
        var sp = h.Build(OutboxPublishMode.AutomaticCapture,
            extra: s => s.AddScoped<IOutboxContextAccessor>(_ => ctx));

        // The first un-keyed event of tenant "acme" keeps failing.
        h.Deliverer.Behaviour = (m, _) => m.EventType == "poison"
            ? new DeliveryResult(false, 503, null, "down", 1)
            : null;

        await using (var scope = sp.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            await outbox.PublishAsync("poison", new { n = 0 });
            for (var i = 1; i <= 10; i++)
                await outbox.PublishAsync("normal", new { n = i });
            await scope.ServiceProvider.GetRequiredService<AppDb>().SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>(), TimeSpan.FromSeconds(5));

        h.Deliverer.Delivered.Count(d => d.EventType == "normal").Should().Be(10,
            "events without an EntityId are not ordered, so a failing one cannot block its tenant");
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE EventType = 'poison' AND Status = 3")).Should().Be(0);
    }

    [SqlFact]
    public async Task SameEntity_IsOrdered_AcrossDifferentUsers_ButNotAcrossTenants()
    {
        await using var h = await Harness.CreateAsync();
        var ctx = new MutableContext { TenantId = "acme" };
        var sp = h.Build(OutboxPublishMode.AutomaticCapture,
            extra: s => s.AddScoped<IOutboxContextAccessor>(_ => ctx));

        // The head of (acme, order-1) fails twice; globex's order-1 is a different partition.
        var failures = 0;
        h.Deliverer.Behaviour = (m, _) =>
            m.TenantId == "acme" && m.Payload.Contains("\"n\":1,") && Interlocked.Increment(ref failures) <= 2
                ? new DeliveryResult(false, 503, null, "down", 1)
                : null;

        await using (var scope = sp.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            for (var i = 1; i <= 6; i++)
            {
                ctx.UserId = i % 2 == 0 ? "alice" : "bob"; // different users act on the same entity
                await outbox.PublishAsync(new Step("order-1", i));
            }
            ctx.TenantId = "globex";
            await outbox.PublishAsync(new Step("order-1", 100));
            await scope.ServiceProvider.GetRequiredService<AppDb>().SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());

        var acme = h.Deliverer.Delivered.Where(d => d.EntityId == "order-1" && !d.Payload.Contains("\"n\":100,")).Select(d => d.Payload).ToList();
        acme.Should().Equal(Enumerable.Range(1, 6).Select(i => $$"""{"key":"order-1","n":{{i}},"entityId":"order-1"}"""),
            "one entity is one partition regardless of which user caused each event");

        var all = h.Deliverer.Delivered.Select(d => d.Payload).ToList();
        all.FindIndex(p => p.Contains("\"n\":100,")).Should().BeLessThan(all.FindIndex(p => p.Contains("\"n\":1,")),
            "globex's order-1 is a separate partition and is not held back by acme's retrying head");
    }
}
