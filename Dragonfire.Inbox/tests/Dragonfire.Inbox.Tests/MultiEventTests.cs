using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Providers.Extensions;
using Dragonfire.Inbox.Publishing;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class MultiEventTests
{
    private const string Secret = "s3cr3t";

    private static InboxTestHost Host(Action<IInboxNetBuilder>? handlers = null, Action<Options.InboxOptions>? options = null) =>
        InboxTestHost.Create(b =>
        {
            b.AddGenericHmacProvider(o =>
            {
                o.Key = "acme";
                o.Secret = Secret;
                o.EventsJsonProperty = "events";
                o.EventIdJsonProperty = "id";
                o.EntityIdJsonProperty = "order";
                o.BatchEnvelopeEventType = "acme.batch";
            });
            handlers?.Invoke(b);
        }, options);

    private static async Task<InboxWebhookReceiveResult> ReceiveAsync(InboxTestHost host, string body, Dictionary<string, string>? extraHeaders = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Signature-256"] = Hmac.Hex(Secret, body)
        };
        foreach (var (k, v) in extraHeaders ?? new()) headers[k] = v;

        await using var scope = host.Services.CreateAsyncScope();
        var receiver = scope.ServiceProvider.GetRequiredService<IInboxWebhookReceiver>();
        return await receiver.ReceiveAsync(new WebhookRequestContext { ProviderKey = "acme", RawBody = body, Headers = headers });
    }

    private static string Batch(params (string Id, string Type, string Order)[] events) =>
        JsonSerializer.Serialize(new { events = events.Select(e => new { id = e.Id, type = e.Type, order = e.Order }) });

    [Fact]
    public async Task One_request_is_split_into_individual_messages_each_dispatched_alone()
    {
        await using var host = Host(b => b
            .Handle("acme", "order.*", (m, ct) => { Seen.Add(m.ProviderEventId + "|" + m.EventType); return Task.CompletedTask; },
                h => h.WithName("orders"))
            .Handle("acme", "acme.batch", (m, ct) => { Seen.Add("batch:" + JsonDocument.Parse(m.Payload).RootElement.GetProperty("events").GetArrayLength()); return Task.CompletedTask; },
                h => h.WithName("batch-audit")));
        Seen.Clear();

        var result = await ReceiveAsync(host, Batch(("e1", "order.created", "o1"), ("e2", "order.paid", "o1"), ("e3", "order.created", "o2")));

        result.Status.Should().Be(InboxWebhookReceiveStatus.Accepted);
        result.IsBatch.Should().BeTrue();
        result.Messages.Should().HaveCount(4, "3 events + the opt-in envelope");
        host.Storage.GetMessages().Select(m => m.EventType)
            .Should().Equal("order.created", "order.paid", "order.created", "acme.batch");

        await host.DrainAsync();
        Seen.Should().BeEquivalentTo("e1|order.created", "e2|order.paid", "e3|order.created", "batch:3");
        host.Storage.GetMessages().Should().OnlyContain(m => m.Status == InboxMessageStatus.Processed);
    }

    private static readonly List<string> Seen = new();

    [Fact]
    public async Task Redelivery_and_overlapping_batches_are_deduplicated_per_event()
    {
        await using var host = Host();

        var first = await ReceiveAsync(host, Batch(("e1", "order.created", "o1"), ("e2", "order.paid", "o1")));
        var replay = await ReceiveAsync(host, Batch(("e1", "order.created", "o1"), ("e2", "order.paid", "o1")));
        var overlap = await ReceiveAsync(host, Batch(("e2", "order.paid", "o1"), ("e3", "order.shipped", "o1")));

        first.Messages.Where(m => !m.IsDuplicate).Should().HaveCount(3);
        replay.Status.Should().Be(InboxWebhookReceiveStatus.Duplicate);
        replay.Messages.Select(m => m.MessageId).Should().Equal(first.Messages.Select(m => m.MessageId));
        overlap.Status.Should().Be(InboxWebhookReceiveStatus.Accepted);
        overlap.Messages.Select(m => m.IsDuplicate).Should().Equal(true, false, false);
        overlap.Messages[0].MessageId.Should().Be(first.Messages[1].MessageId);

        host.Storage.GetMessages().Where(m => m.EventType != "acme.batch").Select(m => m.ProviderEventId)
            .Should().Equal("e1", "e2", "e3");
    }

    [Fact]
    public async Task Duplicate_events_inside_one_request_collapse_onto_the_first()
    {
        await using var host = Host();
        var result = await ReceiveAsync(host, Batch(("e1", "a", "o"), ("E1", "a", "o"), ("e2", "b", "o")));

        result.Messages.Select(m => m.IsDuplicate).Should().Equal(false, true, false, false);
        result.Messages[1].MessageId.Should().Be(result.Messages[0].MessageId);
    }

    [Fact]
    public async Task Events_of_one_entity_are_dispatched_in_the_order_sent()
    {
        var order = new List<string>();
        await using var host = Host(b => b.Handle("acme", "*", async (m, ct) =>
        {
            if (m.EventType == "acme.batch") return;
            await Task.Delay(5, ct);
            lock (order) order.Add(m.ProviderEventId!);
        }, h => h.WithName("seq")));

        await ReceiveAsync(host, Batch(("e1", "a", "o1"), ("e2", "b", "o1"), ("e3", "c", "o1"), ("e4", "d", "o1")));
        await host.DrainAsync();

        order.Should().Equal("e1", "e2", "e3", "e4");
    }

    [Fact]
    public async Task Too_many_events_are_rejected_before_anything_is_stored()
    {
        await using var host = Host(options: o => o.MaxEventsPerRequest = 2);
        var result = await ReceiveAsync(host, Batch(("e1", "a", "o"), ("e2", "b", "o")));

        result.Status.Should().Be(InboxWebhookReceiveStatus.Invalid, "2 events + envelope = 3 > 2");
        host.Storage.GetMessages().Should().BeEmpty();
    }

    [Fact]
    public async Task Invalid_event_inside_batch_rejects_the_whole_request()
    {
        await using var host = Host();
        var body = JsonSerializer.Serialize(new { events = new object[] { new { id = "1", type = "a" }, new { id = "2" } } });

        var result = await ReceiveAsync(host, body);

        result.Status.Should().Be(InboxWebhookReceiveStatus.Invalid);
        result.InvalidReason.Should().Contain("Event #1");
        host.Storage.GetMessages().Should().BeEmpty();
    }

    [Fact]
    public async Task Single_event_body_still_works_and_captured_headers_are_persisted()
    {
        await using var host = Host(options: o => o.CapturedHeaders.Add("X-Tenant"));
        var result = await ReceiveAsync(host, JsonSerializer.Serialize(new { id = "solo", type = "a" }),
            new() { ["X-Tenant"] = "t-9", ["Authorization"] = "secret" });

        result.IsBatch.Should().BeFalse();
        var msg = host.Message(result.MessageId);
        msg.ProviderEventId.Should().Be("solo");
        msg.Headers.Should().ContainKey("X-Tenant").And.NotContainKey("Authorization");
    }

    [Fact]
    public void Batch_factory_validates_its_input()
    {
        WebhookParseResult.Batch(Array.Empty<WebhookParseResult>()).IsValid.Should().BeFalse();
        var act = () => WebhookParseResult.Batch(new[] { WebhookParseResult.Invalid("x") });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Batch_ids_sort_in_sql_server_uniqueidentifier_order()
    {
        var ids = Publishing.InboxPublisher.CreateOrderedIds(300);
        var sqlSorted = ids.Select(g => new System.Data.SqlTypes.SqlGuid(g)).OrderBy(g => g).Select(g => g.Value).ToList();
        sqlSorted.Should().Equal(ids);
    }
}
