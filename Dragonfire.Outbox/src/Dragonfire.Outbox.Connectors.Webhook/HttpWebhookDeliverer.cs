using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Connectors.Webhook;

internal sealed class HttpWebhookDeliverer : IWebhookDeliverer
{
    private readonly HttpClient _httpClient;
    private readonly WebhookDeliveryOptions _options;
    private readonly ILogger<HttpWebhookDeliverer> _logger;

    public HttpWebhookDeliverer(HttpClient httpClient, IOptions<WebhookDeliveryOptions> options, ILogger<HttpWebhookDeliverer> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<DeliveryResult> DeliverAsync(
        OutboxMessage message,
        WebhookSubscription subscription,
        Guid? deliveryId = null,
        CancellationToken ct = default)
    {
        using var activity = OutboxActivitySource.Source.StartActivity("outbox.deliver_webhook", ActivityKind.Client);
        activity?.SetTag("outbox.message_id", message.Id.ToString());
        activity?.SetTag("outbox.subscription_id", subscription.Id.ToString());
        activity?.SetTag("outbox.event_type", message.EventType);
        activity?.SetTag("url.full", subscription.WebhookUrl);
        // Link to the trace that published the message so a delivery shows up under its cause.
        if (message.TraceId is not null)
            activity?.SetTag("outbox.publish_trace_id", message.TraceId);

        var eventTag = new KeyValuePair<string, object?>("event_type", message.EventType);
        var stopwatch = Stopwatch.StartNew();

        if (!Uri.TryCreate(subscription.WebhookUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || (_options.RequireHttps && uri.Scheme != Uri.UriSchemeHttps))
        {
            OutboxMetrics.DeliveryAttempts.Add(1, eventTag);
            OutboxMetrics.DeliveryFailures.Add(1, eventTag);
            return new DeliveryResult(false, null, null, $"Invalid or disallowed webhook URL '{subscription.WebhookUrl}'", 0)
            {
                IsPermanentFailure = true
            };
        }

        var resolvedDeliveryId = deliveryId ?? Guid.NewGuid();
        var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Content = new StringContent(message.Payload, Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

            request.Headers.Add("X-Outbox-Signature",       HmacSignatureGenerator.ComputeSignature(message.Payload, subscription.Secret));
            if (_options.SendTimestampedSignature)
                request.Headers.Add("X-Outbox-Signature-256", HmacSignatureGenerator.ComputeTimestampedSignature(message.Payload, subscription.Secret, unix));
            request.Headers.Add("X-Outbox-Event",            message.EventType);
            request.Headers.Add("X-Outbox-Message-Id",       message.Id.ToString());
            request.Headers.Add("X-Outbox-Delivery-Id",      resolvedDeliveryId.ToString());
            request.Headers.Add("X-Outbox-Subscription-Id",  subscription.Id.ToString());
            request.Headers.Add("X-Outbox-Timestamp",        unix.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (message.EntityId is not null)
                request.Headers.TryAddWithoutValidation("X-Outbox-Entity-Id", message.EntityId);
            if (message.CorrelationId is not null)
                request.Headers.TryAddWithoutValidation("X-Outbox-Correlation-Id", message.CorrelationId);

            if (subscription.CustomHeaders is not null)
                foreach (var header in subscription.CustomHeaders)
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(subscription.Timeout);

            // Headers-only first: the body is read with a hard size cap below, so a hostile or
            // broken endpoint cannot make us buffer an unbounded response.
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var responseBody = await ReadBoundedAsync(response.Content, _options.MaxResponseBodyBytes, cts.Token);
            stopwatch.Stop();

            var statusCode = (int)response.StatusCode;
            var success = response.IsSuccessStatusCode;
            var permanent = !success && IsPermanent(statusCode);
            var retryAfter = success ? null : GetRetryAfter(response);

            OutboxMetrics.DeliveryAttempts.Add(1, eventTag);
            OutboxMetrics.DeliveryDuration.Record(stopwatch.Elapsed.TotalMilliseconds, eventTag);

            if (success)
            {
                OutboxMetrics.DeliverySuccesses.Add(1, eventTag);
                _logger.LogDebug("Webhook delivered to {Url} for message {MessageId} (HTTP {StatusCode})",
                    subscription.WebhookUrl, message.Id, statusCode);
            }
            else
            {
                OutboxMetrics.DeliveryFailures.Add(1, eventTag);
                _logger.LogWarning("Webhook delivery failed to {Url} for message {MessageId} (HTTP {StatusCode}, permanent: {Permanent})",
                    subscription.WebhookUrl, message.Id, statusCode, permanent);
            }

            activity?.SetTag("http.response.status_code", statusCode);
            activity?.SetTag("outbox.delivery.success", success);
            if (!success) activity?.SetStatus(ActivityStatusCode.Error, $"HTTP {statusCode}");

            return new DeliveryResult(success, statusCode, responseBody, success ? null : $"HTTP {statusCode}", stopwatch.ElapsedMilliseconds)
            {
                IsPermanentFailure = permanent,
                RetryAfter = retryAfter
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            OutboxMetrics.DeliveryAttempts.Add(1, eventTag);
            OutboxMetrics.DeliveryFailures.Add(1, eventTag);
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            _logger.LogWarning("Webhook delivery timed out to {Url} for message {MessageId} after {Timeout}s",
                subscription.WebhookUrl, message.Id, subscription.Timeout.TotalSeconds);
            return new DeliveryResult(false, null, null, "Request timed out", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            OutboxMetrics.DeliveryAttempts.Add(1, eventTag);
            OutboxMetrics.DeliveryFailures.Add(1, eventTag);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Webhook delivery failed to {Url} for message {MessageId}", subscription.WebhookUrl, message.Id);
            return new DeliveryResult(false, null, null, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    private bool IsPermanent(int statusCode) =>
        statusCode is not (408 or 429) && statusCode < 500 && _options.NonRetryableStatusCodes.Contains(statusCode);

    private TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        if (!_options.HonorRetryAfter) return null;
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)) return null;

        var header = response.Headers.RetryAfter;
        TimeSpan? delay = header?.Delta
            ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (delay is not { } d || d <= TimeSpan.Zero) return null;
        return d > _options.MaxRetryAfter ? _options.MaxRetryAfter : d;
    }

    private static async Task<string?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[maxBytes];
        var total = 0;
        int read;
        while (total < maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct)) > 0)
            total += read;
        return total == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, total);
    }
}
