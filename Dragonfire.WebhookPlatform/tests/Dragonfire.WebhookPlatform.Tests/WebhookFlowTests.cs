using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dragonfire.Inbox.EntityFrameworkCore;
using Dragonfire.Inbox.Models;
using Dragonfire.Outbox.Connectors.Webhook;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Models;
using Dragonfire.WebhookPlatform.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dragonfire.WebhookPlatform.Tests;

public sealed class WebhookFlowTests(WebhookPlatformFixture fx) : IClassFixture<WebhookPlatformFixture>
{
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(60);

    private async Task<Guid> CreateOrderAsync(HttpClient client, string tenant = "tenant-a")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new { customerId = "cust-test", total = 12.50m, currency = "EUR" })
        };
        request.Headers.Add("X-Tenant-Id", tenant);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("id").GetGuid();
    }

    private Task<InboxMessage> WaitForInboxMessageAsync(Guid orderId) =>
        WebhookPlatformFixture.EventuallyAsync(async () =>
        {
            using var scope = fx.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
            var id = orderId.ToString();
            return await db.InboxMessages.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ProviderKey == "loopback" && m.Payload.Contains(id));
        }, DeliveryTimeout, $"inbox message for order {orderId}");

    private static HttpRequestMessage LoopbackRequest(string body, string? messageId, params (string Key, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/loopback")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Outbox-Event", "order.created");
        if (messageId is not null) request.Headers.Add("X-Outbox-Message-Id", messageId);
        foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        return request;
    }

    private static string NewOrderBody() =>
        JsonSerializer.Serialize(new { orderId = Guid.NewGuid(), tenantId = "tenant-a", customerId = "cust-1", total = 1m, currency = "USD" });

    private static string Sign(string body, DateTimeOffset at, string secret = WebhookPlatformFixture.LoopbackSecret) =>
        HmacSignatureGenerator.ComputeTimestampedSignature(body, secret, at.ToUnixTimeSeconds());

    [LocalDbFact]
    public async Task Created_order_is_published_delivered_through_loopback_and_received_by_inbox()
    {
        using var client = fx.CreateClient();

        var orderId = await CreateOrderAsync(client);

        // Outbox row exists and gets a successful delivery attempt (HTTP 2xx from the loopback).
        var attempt = await WebhookPlatformFixture.EventuallyAsync(async () =>
        {
            using var scope = fx.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var id = orderId.ToString();
            var msg = await db.OutboxMessages.AsNoTracking()
                .FirstOrDefaultAsync(m => m.EventType == "order.created" && m.Payload.Contains(id));
            if (msg is null) return null;
            msg.TenantId.Should().Be("tenant-a");
            return await db.DeliveryAttempts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.OutboxMessageId == msg.Id && a.Status == DeliveryStatus.Success);
        }, DeliveryTimeout, $"successful outbox delivery for order {orderId}");
        attempt.HttpStatusCode.Should().Be(202);

        // ...and lands in the inbox, deduped on the outbox message id.
        var inbox = await WaitForInboxMessageAsync(orderId);
        inbox.EventType.Should().Be("order.created");
        inbox.TenantId.Should().Be("tenant-a");
        inbox.ProviderEventId.Should().Be(attempt.OutboxMessageId.ToString());
        inbox.EntityId.Should().Be("cust-test",
            "the inbox orders on the same key the outbox published with (X-Outbox-Entity-Id = customer id)");

        // ...and is visible on the Incoming page.
        var html = await client.GetStringAsync("/Incoming");
        html.Should().Contain(inbox.Id.ToString());
    }

    [LocalDbFact]
    public async Task Duplicate_loopback_delivery_is_deduped()
    {
        using var client = fx.CreateClient();
        var body = NewOrderBody();
        var messageId = Guid.NewGuid().ToString();

        var first = await client.SendAsync(LoopbackRequest(body, messageId, ("X-Outbox-Signature-256", Sign(body, DateTimeOffset.UtcNow))));
        var second = await client.SendAsync(LoopbackRequest(body, messageId, ("X-Outbox-Signature-256", Sign(body, DateTimeOffset.UtcNow))));

        first.StatusCode.Should().Be(HttpStatusCode.Accepted, await first.Content.ReadAsStringAsync());
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        (await second.Content.ReadAsStringAsync()).Should().Contain("\"duplicate\":true");

        using var scope = fx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
        (await db.InboxMessages.CountAsync(m => m.ProviderKey == "loopback" && m.ProviderEventId == messageId))
            .Should().Be(1);
    }

    public static TheoryData<string> BadSignatureCases => new() { "missing", "wrong-secret", "stale", "future", "malformed", "legacy-only", "tampered" };

    [LocalDbTheory]
    [MemberData(nameof(BadSignatureCases))]
    public async Task Loopback_rejects_bad_old_or_missing_signature(string scenario)
    {
        using var client = fx.CreateClient();
        var body = NewOrderBody();
        var messageId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;

        (string Key, string Value)[] headers = scenario switch
        {
            "missing" => [],
            "wrong-secret" => [("X-Outbox-Signature-256", Sign(body, now, "not-the-secret"))],
            "stale" => [("X-Outbox-Signature-256", Sign(body, now.AddMinutes(-10)))],
            "future" => [("X-Outbox-Signature-256", Sign(body, now.AddMinutes(10)))],
            "malformed" => [("X-Outbox-Signature-256", "sha256=abc")],
            "legacy-only" => [("X-Outbox-Signature", HmacSignatureGenerator.ComputeSignature(body, WebhookPlatformFixture.LoopbackSecret))],
            "tampered" => [("X-Outbox-Signature-256", Sign(body.Replace("cust-1", "cust-2"), now))],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var response = await client.SendAsync(LoopbackRequest(body, messageId, headers));

        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized);

        using var scope = fx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
        (await db.InboxMessages.AnyAsync(m => m.ProviderEventId == messageId)).Should().BeFalse();
    }

    [LocalDbTheory]
    [InlineData("https://evil.example.com/phish", "/Outgoing")]
    [InlineData("http://localhost.evil.example.com/Incoming", "/Outgoing")]
    [InlineData("http://localhost//evil.example.com", "/Outgoing")]
    [InlineData(null, "/Outgoing")]
    [InlineData("http://localhost/Incoming?eventType=order.created", "/Incoming?eventType=order.created")]
    public async Task Ui_generate_only_redirects_back_to_same_host(string? referer, string expectedLocation)
    {
        using var client = fx.CreateClient(allowAutoRedirect: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ui/generate");
        if (referer is not null) request.Headers.TryAddWithoutValidation("Referer", referer);

        var response = await client.SendAsync(request);

        ((int)response.StatusCode).Should().BeInRange(300, 399);
        response.Headers.Location!.OriginalString.Should().Be(expectedLocation);
    }

    [LocalDbTheory]
    [InlineData(null, 5)]
    [InlineData(3, 3)]
    [InlineData(0, 1)]
    [InlineData(-7, 1)]
    [InlineData(100, 50)]
    public async Task Burst_honours_n_clamped_between_1_and_50(int? n, int expected)
    {
        using var client = fx.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, n is null ? "/api/demo/burst" : $"/api/demo/burst?n={n}");
        request.Headers.Add("X-Tenant-Id", "tenant-burst");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("created").GetInt32().Should().Be(expected);
        var ids = json.GetProperty("ids").EnumerateArray().Select(e => e.GetGuid().ToString()).ToList();
        ids.Should().HaveCount(expected).And.OnlyHaveUniqueItems();

        using var scope = fx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        var published = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.TenantId == "tenant-burst")
            .Select(m => m.Payload)
            .ToListAsync();
        ids.Should().OnlyContain(id => published.Any(p => p.Contains(id)));
    }

    [LocalDbTheory]
    [InlineData("/Outgoing")]
    [InlineData("/Incoming")]
    public async Task Malformed_json_path_filter_returns_200_with_error(string page)
    {
        using var client = fx.CreateClient();
        // JSON_VALUE only fails when it evaluates a row, so make sure both tables have one.
        var orderId = await CreateOrderAsync(client);
        await WaitForInboxMessageAsync(orderId);

        var response = await client.GetAsync($"{page}?jsonPath=customerId&jsonValue=x");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("JSON filter rejected");
    }

    [LocalDbTheory]
    [InlineData("/Outgoing")]
    [InlineData("/Incoming")]
    public async Task Valid_json_path_filter_matches_payload(string page)
    {
        using var client = fx.CreateClient();
        var orderId = await CreateOrderAsync(client);
        await WaitForInboxMessageAsync(orderId);

        var response = await client.GetAsync($"{page}?jsonPath=$.orderId&jsonValue={orderId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("JSON filter rejected");
    }

    [LocalDbFact]
    public async Task Subscription_create_and_delete_require_antiforgery_token()
    {
        using var client = fx.CreateClient(allowAutoRedirect: false);
        var url = $"https://example.test/hooks/{Guid.NewGuid():N}";
        var fields = new Dictionary<string, string>
        {
            ["Name"] = "test subscription",
            ["WebhookUrl"] = url,
            ["EventType"] = "order.created",
            ["Secret"] = "a-long-enough-secret",
            ["TenantId"] = "",
            ["MaxRetries"] = "2",
            ["TimeoutSeconds"] = "10",
            ["IsActive"] = "false",
        };

        // Without a token → 400 and nothing persisted.
        var rejected = await client.PostAsync("/Subscriptions/Create", new FormUrlEncodedContent(fields));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // With token → redirect to the list, row persisted.
        var token = await WebhookPlatformFixture.GetAntiforgeryTokenAsync(client, "/Subscriptions/Create");
        var created = await client.PostAsync("/Subscriptions/Create",
            new FormUrlEncodedContent(new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token }));
        created.StatusCode.Should().Be(HttpStatusCode.Redirect, await created.Content.ReadAsStringAsync());
        created.Headers.Location!.OriginalString.Should().Be("/Subscriptions");

        Guid id;
        using (var scope = fx.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var sub = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(s => s.WebhookUrl == url);
            sub.EventType.Should().Be("order.created");
            sub.IsActive.Should().BeFalse();
            sub.MaxRetries.Should().Be(2);
            sub.Timeout.Should().Be(TimeSpan.FromSeconds(10));
            id = sub.Id;
        }

        (await client.GetStringAsync("/Subscriptions")).Should().Contain(url);

        // Delete without token → 400; with token → redirect and row gone.
        (await client.PostAsync($"/Subscriptions/Delete/{id}", new FormUrlEncodedContent([])))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        token = await WebhookPlatformFixture.GetAntiforgeryTokenAsync(client, "/Subscriptions");
        var deleted = await client.PostAsync($"/Subscriptions/Delete/{id}",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        deleted.StatusCode.Should().Be(HttpStatusCode.Redirect);

        using (var scope = fx.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            (await db.WebhookSubscriptions.AnyAsync(s => s.Id == id)).Should().BeFalse();
        }
    }
}
