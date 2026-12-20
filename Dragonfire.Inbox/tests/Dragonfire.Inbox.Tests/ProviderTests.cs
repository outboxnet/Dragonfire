using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Dragonfire.Inbox.Providers.Generic;
using Dragonfire.Inbox.Providers.GitHub;
using Dragonfire.Inbox.Providers.Stripe;
using Xunit;

namespace Dragonfire.Inbox.Tests;

/// <summary>Malformed-but-signed bodies must produce a 400 (Invalid), never an unhandled exception (500).</summary>
public class ProviderTests
{
    private static readonly IOptions<InboxOptions> Inbox = Microsoft.Extensions.Options.Options.Create(new InboxOptions());

    private static WebhookRequestContext Ctx(string provider, string body, params (string, string)[] headers) => new()
    {
        ProviderKey = provider,
        RawBody = body,
        Headers = headers.ToDictionary(h => h.Item1, h => h.Item2, StringComparer.OrdinalIgnoreCase)
    };

    private static StripeWebhookProvider Stripe() =>
        new(Microsoft.Extensions.Options.Options.Create(new StripeWebhookOptions { SigningSecret = "whsec" }), Inbox);

    private static (string, string) StripeSig(string body)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return ("Stripe-Signature", $"t={t},v1={Hmac.Hex("whsec", $"{t}.{body}")}");
    }

    [Theory]
    [InlineData("""{"id":"evt_1","type":"invoice.paid","data":"oops"}""")]
    [InlineData("""{"id":"evt_1","type":"invoice.paid","data":{"object":"oops"}}""")]
    public async Task Stripe_tolerates_unexpected_data_shapes(string body)
    {
        var result = await Stripe().ParseAsync(Ctx("stripe", body, StripeSig(body)));
        result.IsValid.Should().BeTrue();
        result.EntityId.Should().BeNull();
        result.ProviderEventId.Should().Be("evt_1");
    }

    [Fact]
    public async Task Stripe_rejects_non_object_body()
    {
        const string body = "[1,2]";
        var result = await Stripe().ParseAsync(Ctx("stripe", body, StripeSig(body)));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task GitHub_tolerates_null_repository_and_non_integer_installation()
    {
        var provider = new GitHubWebhookProvider(
            Microsoft.Extensions.Options.Options.Create(new GitHubWebhookOptions { Secret = "gh" }), Inbox);
        const string body = """{"repository":null,"installation":{"id":1.5}}""";

        var result = await provider.ParseAsync(Ctx("github", body,
            ("X-Hub-Signature-256", "sha256=" + Hmac.Hex("gh", body)),
            ("X-GitHub-Event", "push"),
            ("X-GitHub-Delivery", "  ")));

        result.IsValid.Should().BeTrue();
        result.TenantId.Should().Be("1.5");
        result.ContentSha256.Should().NotBeNullOrEmpty("a blank delivery id must not become the dedup key");
    }

    [Fact]
    public async Task Generic_rejects_array_body_without_batch_configuration()
    {
        var provider = new GenericHmacWebhookProvider(new GenericHmacWebhookOptions { Key = "g", Secret = "k" }, Inbox);
        const string body = "[{\"type\":\"a\"}]";
        var result = await provider.ParseAsync(Ctx("g", body, ("X-Signature-256", Hmac.Hex("k", body))));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Generic_splits_root_array_when_configured()
    {
        var provider = new GenericHmacWebhookProvider(
            new GenericHmacWebhookOptions { Key = "g", Secret = "k", EventsJsonProperty = "$", EventIdHeader = "X-Delivery" }, Inbox);
        var body = JsonSerializer.Serialize(new[] { new { type = "a" }, new { type = "b" } });

        var result = await provider.ParseAsync(Ctx("g", body,
            ("X-Signature-256", Hmac.Hex("k", body)), ("X-Delivery", "d1")));

        result.IsBatch.Should().BeTrue();
        result.Events!.Select(e => e.ProviderEventId).Should().Equal("d1:0", "d1:1");
        result.Events!.Select(e => e.EventType).Should().Equal("a", "b");
    }
}
