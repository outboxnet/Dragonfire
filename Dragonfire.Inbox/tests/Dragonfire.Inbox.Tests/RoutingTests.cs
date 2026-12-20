using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Models;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class RoutingTests
{
    [Fact]
    public async Task Typed_handler_receives_deserialized_payload_routed_by_attribute()
    {
        await using var host = InboxTestHost.Create(b => b.AddTypedHandler<InvoicePaidHandler>());

        var id = await host.PublishAsync("stripe", "invoice.paid", new { invoiceId = "in_1", amount = 42 });
        await host.PublishAsync("stripe", "charge.succeeded", new { invoiceId = "x", amount = 1 });
        await host.DrainAsync();

        host.Log.Entries.Should().Equal("invoice:in_1:42:attempt1");
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);
        host.Storage.GetAttempts().Should().ContainSingle(a => a.HandlerName == "billing.invoice-paid");
    }

    [Fact]
    public void Attribute_defaults_flow_into_registration()
    {
        using var sp = new ServiceCollection().AddLogging().AddInboxNet().AddTypedHandler<InvoicePaidHandler>().Services.BuildServiceProvider();
        var reg = sp.GetRequiredService<IInboxHandlerRegistry>().All.Single();

        reg.HandlerName.Should().Be("billing.invoice-paid");
        reg.MaxRetries.Should().Be(7);
        reg.UseDefaultMaxRetries.Should().BeFalse();
        reg.PayloadType.Should().Be(typeof(InvoicePaid));
        reg.Matches("STRIPE", "Invoice.Paid").Should().BeTrue();
    }

    [Fact]
    public async Task Wildcards_and_multiple_subscriptions_route_correctly()
    {
        await using var host = InboxTestHost.Create(b => b.AddHandler<MultiRouteHandler>());

        await host.PublishAsync("stripe", "invoice.paid");
        await host.PublishAsync("stripe", "invoice.voided");
        await host.PublishAsync("stripe", "charge.succeeded");
        await host.PublishAsync("github", "push");
        await host.PublishAsync("github", "issues");
        await host.DrainAsync();

        host.Log.Entries.Should().BeEquivalentTo("multi:stripe/invoice.paid", "multi:stripe/invoice.voided", "multi:github/push");
    }

    [Fact]
    public async Task ForEvents_and_On_build_several_subscriptions()
    {
        await using var host = InboxTestHost.Create(b => b
            .AddHandler<HandlerA>(h => h.ForProvider("stripe").ForEvents("a", "b"))
            .AddHandler<HandlerB>(h => h.On("github", "push").On("gitlab", "*")));

        await host.PublishAsync("stripe", "a");
        await host.PublishAsync("stripe", "b");
        await host.PublishAsync("stripe", "c");
        await host.PublishAsync("github", "push");
        await host.PublishAsync("gitlab", "merge_request");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(2);
        host.Log.Count("B").Should().Be(2);
    }

    [Fact]
    public async Task Filters_by_tenant_and_header_skip_without_attempt_records()
    {
        await using var host = InboxTestHost.Create(b => b
            .AddHandler<HandlerA>(h => h.ForProvider("acme").ForTenant("t1"))
            .AddHandler<HandlerB>(h => h.ForProvider("acme").WhenHeader("X-Region", "eu")));

        var m1 = await host.PublishAsync("acme", "e", tenantId: "t1", headers: new() { ["x-region"] = "EU" });
        var m2 = await host.PublishAsync("acme", "e", tenantId: "t2", headers: new() { ["X-Region"] = "us" });
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(1);
        host.Log.Count("B").Should().Be(1);
        host.Message(m2).Status.Should().Be(InboxMessageStatus.Processed, "no handler applied → acknowledged");
        host.Storage.GetAttempts().Where(a => a.InboxMessageId == m2).Should().BeEmpty();
        host.Storage.GetAttempts().Where(a => a.InboxMessageId == m1).Should().HaveCount(2);
    }

    [Fact]
    public async Task Lambda_handlers_raw_and_typed()
    {
        await using var host = InboxTestHost.Create(b => b
            .Handle("stripe", "invoice.paid", async (msg, ct) =>
            {
                await Task.Yield();
                Captured.Add("raw:" + msg.EventType);
            })
            .Handle<InvoicePaid>("stripe", "invoice.paid", (p, ctx, ct) =>
            {
                ctx.Services.GetRequiredService<CallLog>().Add($"typed:{p.InvoiceId}:{ctx.HandlerName}");
                return Task.CompletedTask;
            }, h => h.WithName("billing.lambda")));

        Captured.Clear();
        await host.PublishAsync("stripe", "invoice.paid", new { invoiceId = "in_9", amount = 5 });
        await host.DrainAsync();

        Captured.Should().Equal("raw:invoice.paid");
        host.Log.Entries.Should().Equal("typed:in_9:billing.lambda");
        host.Storage.GetAttempts().Select(a => a.HandlerName).Should().BeEquivalentTo("stripe:invoice.paid#1", "billing.lambda");
    }

    private static readonly List<string> Captured = new();

    [Fact]
    public async Task Assembly_scanning_registers_attributed_handlers()
    {
        await using var host = InboxTestHost.Create(b => b.AddHandlersFromAssembly(typeof(RoutingTests).Assembly));

        var names = host.Services.GetRequiredService<IInboxHandlerRegistry>().All.Select(r => r.HandlerName);
        names.Should().Contain(new[] { "billing.invoice-paid", typeof(MultiRouteHandler).FullName! });

        await host.PublishAsync("stripe", "invoice.paid", new { invoiceId = "in_2", amount = 3 });
        await host.DrainAsync();

        host.Log.Entries.Should().BeEquivalentTo("invoice:in_2:3:attempt1", "multi:stripe/invoice.paid");
    }
}
