using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.AspNetCore;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Providers.Extensions;
using Dragonfire.Inbox.Storage.InMemory;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class EndpointTests
{
    [Fact]
    public async Task Multi_event_webhook_returns_202_then_200_on_redelivery()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddInboxNet().UseInMemoryStorage()
            .AddGenericHmacProvider(o =>
            {
                o.Key = "acme";
                o.Secret = "k";
                o.EventsJsonProperty = "events";
                o.EventIdJsonProperty = "id";
            });

        await using var app = builder.Build();
        app.MapInboxWebhooks();
        await app.StartAsync();
        var client = app.GetTestClient();

        var body = JsonSerializer.Serialize(new { events = new[] { new { id = "1", type = "a" }, new { id = "2", type = "b" } } });
        HttpRequestMessage Request()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/acme") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Signature-256", Hmac.Hex("k", body));
            return req;
        }

        var first = await client.SendAsync(Request());
        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using (var json = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            json.RootElement.GetProperty("messageIds").GetArrayLength().Should().Be(2);
            json.RootElement.GetProperty("accepted").GetInt32().Should().Be(2);
        }

        var replay = await client.SendAsync(Request());
        replay.StatusCode.Should().Be(HttpStatusCode.OK);

        var bad = new HttpRequestMessage(HttpMethod.Post, "/webhooks/acme") { Content = new StringContent(body) };
        bad.Headers.Add("X-Signature-256", "deadbeef");
        (await client.SendAsync(bad)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await client.PostAsync("/webhooks/nope", new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        app.Services.GetRequiredService<InMemoryInboxStorage>().GetMessages().Should().HaveCount(2);
        await app.StopAsync();
    }
}
