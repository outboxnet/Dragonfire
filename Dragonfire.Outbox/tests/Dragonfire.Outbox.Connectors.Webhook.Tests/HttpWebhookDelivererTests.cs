using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;
using Xunit;

namespace Dragonfire.Outbox.Connectors.Webhook.Tests;

public class HttpWebhookDelivererTests
{
    private static OutboxMessage CreateMessage(string eventType = "order.placed", string payload = """{"id":1}""")
    {
        return new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            Payload = payload,
            CorrelationId = "corr-123",
            Status = MessageStatus.Processing,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static WebhookSubscription CreateSubscription(string url = "https://example.com/webhook")
    {
        return new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            EventType = "order.placed",
            WebhookUrl = url,
            Secret = "test-secret",
            IsActive = true,
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    [Fact]
    public async Task DeliverAsync_SuccessfulDelivery_ReturnsSuccess()
    {
        var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("OK")
        });
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());

        result.Success.Should().BeTrue();
        result.HttpStatusCode.Should().Be(200);
    }

    [Fact]
    public async Task DeliverAsync_ServerError_ReturnsFailure()
    {
        var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("Internal Server Error")
        });
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());

        result.Success.Should().BeFalse();
        result.HttpStatusCode.Should().Be(500);
    }

    [Fact]
    public async Task DeliverAsync_SetsCorrectHeaders()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK),
            req => capturedRequest = req);
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var message = CreateMessage();
        var subscription = CreateSubscription();

        await deliverer.DeliverAsync(message, subscription);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Headers.GetValues("X-Outbox-Signature").First().Should().StartWith("sha256=");
        capturedRequest.Headers.GetValues("X-Outbox-Event").First().Should().Be(message.EventType);
        capturedRequest.Headers.GetValues("X-Outbox-Delivery-Id").Should().ContainSingle();
        capturedRequest.Headers.GetValues("X-Outbox-Timestamp").Should().ContainSingle();
        capturedRequest.Headers.GetValues("X-Outbox-Correlation-Id").First().Should().Be("corr-123");
    }

    [Fact]
    public async Task DeliverAsync_SetsCustomHeaders()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK),
            req => capturedRequest = req);
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var subscription = CreateSubscription();
        subscription.CustomHeaders = new Dictionary<string, string>
        {
            ["X-Custom-Header"] = "custom-value"
        };

        await deliverer.DeliverAsync(CreateMessage(), subscription);

        capturedRequest!.Headers.GetValues("X-Custom-Header").First().Should().Be("custom-value");
    }

    [Fact]
    public async Task DeliverAsync_NetworkError_ReturnsFailure()
    {
        var handler = new MockHttpMessageHandler(exception: new HttpRequestException("Connection refused"));
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());

        result.Success.Should().BeFalse();
        result.HttpStatusCode.Should().BeNull();
        result.ErrorMessage.Should().Contain("Connection refused");
    }

    [Fact]
    public async Task DeliverAsync_TruncatesLongResponseBody()
    {
        var longBody = new string('x', 4000);
        var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(longBody)
        });
        var httpClient = new HttpClient(handler);
        var deliverer = Create(httpClient);

        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());

        result.ResponseBody!.Length.Should().Be(4000);
    }

    private static HttpWebhookDeliverer Create(HttpClient client, WebhookDeliveryOptions? options = null)
        => new(client, Microsoft.Extensions.Options.Options.Create(options ?? new WebhookDeliveryOptions()), NullLogger<HttpWebhookDeliverer>.Instance);

    [Theory]
    [InlineData(400, true)]
    [InlineData(410, true)]
    [InlineData(422, true)]
    [InlineData(404, false)]
    [InlineData(429, false)]
    [InlineData(500, false)]
    public async Task DeliverAsync_ClassifiesPermanentFailures(int status, bool permanent)
    {
        var deliverer = Create(new HttpClient(new MockHttpMessageHandler(new HttpResponseMessage((HttpStatusCode)status))));
        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());
        result.Success.Should().BeFalse();
        result.IsPermanentFailure.Should().Be(permanent);
    }

    [Fact]
    public async Task DeliverAsync_HonoursRetryAfter_CappedByMax()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(5));
        var deliverer = Create(new HttpClient(new MockHttpMessageHandler(response)),
            new WebhookDeliveryOptions { MaxRetryAfter = TimeSpan.FromMinutes(10) });
        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription());
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(10));
        result.IsPermanentFailure.Should().BeFalse();
    }

    [Fact]
    public async Task DeliverAsync_SendsVerifiableTimestampedSignature()
    {
        HttpRequestMessage? captured = null;
        var deliverer = Create(new HttpClient(new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK), r => captured = r)));
        var message = CreateMessage();
        await deliverer.DeliverAsync(message, CreateSubscription());
        var header = captured!.Headers.GetValues("X-Outbox-Signature-256").Single();
        WebhookSignatureVerifier.Verify(message.Payload, header, "test-secret").Should().BeTrue();
        WebhookSignatureVerifier.Verify(message.Payload + " ", header, "test-secret").Should().BeFalse();
        WebhookSignatureVerifier.Verify(message.Payload, header, "wrong").Should().BeFalse();
        WebhookSignatureVerifier.Verify(message.Payload, header, "test-secret", now: DateTimeOffset.UtcNow.AddMinutes(10)).Should().BeFalse("replays outside the tolerance window are rejected");
        WebhookSignatureVerifier.Verify(message.Payload, header, new[] { "old", "test-secret" }).Should().BeTrue("rotation accepts any current secret");
    }

    [Fact]
    public async Task DeliverAsync_RequireHttps_RejectsHttpPermanently()
    {
        var deliverer = Create(new HttpClient(new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK))),
            new WebhookDeliveryOptions { RequireHttps = true });
        var result = await deliverer.DeliverAsync(CreateMessage(), CreateSubscription("http://example.com/hook"));
        result.Success.Should().BeFalse();
        result.IsPermanentFailure.Should().BeTrue();
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void NetworkGuard_ClassifiesAddresses(string ip, bool isPublic)
        => NetworkGuard.IsPublic(IPAddress.Parse(ip)).Should().Be(isPublic);

    private class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage? _response;
        private readonly Exception? _exception;
        private readonly Action<HttpRequestMessage>? _onRequest;

        public MockHttpMessageHandler(HttpResponseMessage? response = null, Action<HttpRequestMessage>? onRequest = null, Exception? exception = null)
        {
            _response = response;
            _onRequest = onRequest;
            _exception = exception;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _onRequest?.Invoke(request);

            if (_exception is not null)
                throw _exception;

            return Task.FromResult(_response!);
        }
    }
}
