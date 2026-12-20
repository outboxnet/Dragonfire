using Dragonfire.Inbox.Models;
using Dragonfire.Outbox.Connectors.Webhook;
using Dragonfire.WebhookPlatform.SampleApp.Inbox.LoopbackProvider;
using Microsoft.Extensions.Configuration;

namespace Dragonfire.WebhookPlatform.Tests;

/// <summary>Pure unit tests — no database needed.</summary>
public sealed class LoopbackSignatureValidatorTests
{
    private const string Secret = "unit-test-secret";
    private const string Body = """{"orderId":"8a5e8d1c-0000-0000-0000-000000000001","tenantId":"t1"}""";

    private static LoopbackSignatureValidator CreateValidator(bool acceptLegacy = false) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LoopbackProvider:Secret"] = Secret,
            ["LoopbackProvider:AcceptLegacySignature"] = acceptLegacy ? "true" : "false",
        }).Build());

    private static WebhookRequestContext Request(string body, params (string Key, string Value)[] headers) => new()
    {
        ProviderKey = "loopback",
        RawBody = body,
        Headers = headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase),
    };

    private static string Sign(string body, string secret, DateTimeOffset at) =>
        HmacSignatureGenerator.ComputeTimestampedSignature(body, secret, at.ToUnixTimeSeconds());

    [Fact]
    public async Task Accepts_fresh_timestamped_signature()
    {
        var result = await CreateValidator().ValidateAsync(
            Request(Body, ("X-Outbox-Signature-256", Sign(Body, Secret, DateTimeOffset.UtcNow))));

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(-3600)]
    [InlineData(+301)]
    public async Task Rejects_timestamp_outside_5_minute_tolerance(int offsetSeconds)
    {
        var result = await CreateValidator().ValidateAsync(
            Request(Body, ("X-Outbox-Signature-256", Sign(Body, Secret, DateTimeOffset.UtcNow.AddSeconds(offsetSeconds)))));

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_wrong_secret_and_tampered_body()
    {
        var validator = CreateValidator();

        (await validator.ValidateAsync(Request(Body,
            ("X-Outbox-Signature-256", Sign(Body, "other-secret", DateTimeOffset.UtcNow))))).IsValid.Should().BeFalse();

        (await validator.ValidateAsync(Request(Body + " ",
            ("X-Outbox-Signature-256", Sign(Body, Secret, DateTimeOffset.UtcNow))))).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Rejects_missing_or_malformed_header()
    {
        var validator = CreateValidator();

        (await validator.ValidateAsync(Request(Body))).IsValid.Should().BeFalse();
        (await validator.ValidateAsync(Request(Body, ("X-Outbox-Signature-256", "garbage")))).IsValid.Should().BeFalse();
        (await validator.ValidateAsync(Request(Body, ("X-Outbox-Signature-256", "t=abc,v1=00")))).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Legacy_header_is_rejected_by_default()
    {
        var legacy = HmacSignatureGenerator.ComputeSignature(Body, Secret);

        var result = await CreateValidator().ValidateAsync(Request(Body, ("X-Outbox-Signature", legacy)));

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Legacy_header_is_accepted_only_when_flag_enabled()
    {
        var validator = CreateValidator(acceptLegacy: true);
        var legacy = HmacSignatureGenerator.ComputeSignature(Body, Secret);

        (await validator.ValidateAsync(Request(Body, ("X-Outbox-Signature", legacy)))).IsValid.Should().BeTrue();
        (await validator.ValidateAsync(Request(Body, ("X-Outbox-Signature", "sha256=deadbeef")))).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Invalid_timestamped_header_is_not_rescued_by_legacy_header()
    {
        var validator = CreateValidator(acceptLegacy: true);
        var legacy = HmacSignatureGenerator.ComputeSignature(Body, Secret);
        var stale = Sign(Body, Secret, DateTimeOffset.UtcNow.AddHours(-1));

        var result = await validator.ValidateAsync(Request(Body,
            ("X-Outbox-Signature-256", stale), ("X-Outbox-Signature", legacy)));

        result.IsValid.Should().BeFalse();
    }
}
