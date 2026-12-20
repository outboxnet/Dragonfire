using System.Net;
using Dragonfire.WebhookPlatform.Tests.Infrastructure;

namespace Dragonfire.WebhookPlatform.Tests;

public sealed class PagesTests(WebhookPlatformFixture fx) : IClassFixture<WebhookPlatformFixture>
{
    [LocalDbTheory]
    [InlineData("/")]
    [InlineData("/Outgoing")]
    [InlineData("/Incoming")]
    [InlineData("/Subscriptions")]
    [InlineData("/Subscriptions/Create")]
    [InlineData("/Error")]
    public async Task Page_returns_200(string url)
    {
        using var client = fx.CreateClient();

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
    }

    [LocalDbFact]
    public async Task Seeding_skips_disabled_webhook_site_subscription()
    {
        using var client = fx.CreateClient();

        var html = await client.GetStringAsync("/Subscriptions");

        html.Should().NotContain("webhook.site");
        html.Should().Contain(WebhookPlatformFixture.LoopbackUrl);
    }
}
