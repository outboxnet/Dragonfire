using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Models;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class MiddlewareTests
{
    [Fact]
    public async Task Global_then_per_handler_middleware_run_outermost_first()
    {
        await using var host = InboxTestHost.Create(
            b => b
                .UseMiddleware<OuterMiddleware>()
                .Use(async (ctx, next) =>
                {
                    ctx.Services.GetRequiredService<CallLog>().Add("inline>");
                    await next(ctx);
                    ctx.Services.GetRequiredService<CallLog>().Add("inline<");
                })
                .AddHandler<ScopeProbeHandler>(h => h.ForProvider("p").UseMiddleware<InnerMiddleware>()),
            services: s => s.AddScoped<ScopedUnitOfWork>());

        await host.PublishAsync("p", "e");
        await host.DrainAsync();

        var flow = host.Log.Entries.Where(e => !e.Contains("uow")).ToList();
        flow.Should().Equal("outer>", "inline>", "inner>", "inner<", "inline<", "outer<");
    }

    [Fact]
    public async Task Middleware_shares_the_handler_scope_and_each_handler_gets_its_own_scope()
    {
        await using var host = InboxTestHost.Create(
            b => b
                .UseMiddleware<OuterMiddleware>()
                .AddHandler<ScopeProbeHandler>(h => h.ForProvider("p"))
                .AddHandler<ScopeProbeHandler2>(h => h.ForProvider("p")),
            services: s => s.AddScoped<ScopedUnitOfWork>());

        await host.PublishAsync("p", "e");
        await host.DrainAsync();

        var entries = host.Log.Entries;
        var middlewareScopes = entries.Where(e => e.StartsWith("middleware-uow:")).Select(e => e.Split(':')[1]).ToList();
        var h1 = entries.Single(e => e.StartsWith("handler-uow:")).Split(':')[1];
        var h2 = entries.Single(e => e.StartsWith("handler2-uow:")).Split(':')[1];

        middlewareScopes.Should().HaveCount(2);
        middlewareScopes[0].Should().Be(h1);
        middlewareScopes[1].Should().Be(h2);
        h1.Should().NotBe(h2);
    }

    [Fact]
    public async Task Middleware_can_short_circuit_and_enrich()
    {
        await using var host = InboxTestHost.Create(b => b
            .Use((ctx, next) => ctx.Message.TenantId == "blocked" ? Task.CompletedTask : next(ctx))
            .AddHandler<HandlerA>(h => h.ForProvider("p")));

        var blocked = await host.PublishAsync("p", "e", tenantId: "blocked");
        await host.PublishAsync("p", "e", tenantId: "ok");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(1);
        host.Message(blocked).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Validation_middleware_can_fail_permanently()
    {
        await using var host = InboxTestHost.Create(b => b
            .AddHandler<HandlerA>(h => h.ForProvider("p").Use((ctx, next) =>
                ctx.Message.EntityId is null
                    ? throw new InboxPermanentFailureException("EntityId required")
                    : next(ctx))));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(0);
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
        host.Storage.GetAttempts().Should().ContainSingle()
            .Which.Status.Should().Be(InboxHandlerStatus.DeadLettered);
    }

    [Fact]
    public async Task Typed_payload_can_be_replaced_by_enrichment_middleware()
    {
        await using var host = InboxTestHost.Create(b => b
            .Use((ctx, next) =>
            {
                if (ctx.Registration.PayloadType == typeof(InvoicePaid))
                {
                    var p = ctx.GetPayload<InvoicePaid>();
                    ctx.SetPayload(p with { Amount = p.Amount * 100 });
                }
                return next(ctx);
            })
            .AddTypedHandler<InvoicePaidHandler>());

        await host.PublishAsync("stripe", "invoice.paid", new { invoiceId = "in", amount = 2 });
        await host.DrainAsync();

        host.Log.Entries.Should().Equal("invoice:in:200:attempt1");
    }

    [Fact]
    public async Task Shared_scope_mode_keeps_one_scope_per_message()
    {
        await using var host = InboxTestHost.Create(
            b => b
                .ConfigureHandlers(o => o.ScopePerHandler = false)
                .AddHandler<ScopeProbeHandler>(h => h.ForProvider("p"))
                .AddHandler<ScopeProbeHandler2>(h => h.ForProvider("p")),
            services: s => s.AddScoped<ScopedUnitOfWork>());

        await host.PublishAsync("p", "e");
        await host.DrainAsync();

        var h1 = host.Log.Entries.Single(e => e.StartsWith("handler-uow:")).Split(':')[1];
        var h2 = host.Log.Entries.Single(e => e.StartsWith("handler2-uow:")).Split(':')[1];
        h1.Should().Be(h2);
    }
}
