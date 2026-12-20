using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Connectors.Webhook.Extensions;

public static class ServiceCollectionExtensions
{
    public static IOutboxNetBuilder AddWebhookDelivery(
        this IOutboxNetBuilder builder,
        Action<WebhookDeliveryOptions>? configure = null)
    {
        var options = new WebhookDeliveryOptions();
        configure?.Invoke(options);

        builder.Services.Configure<WebhookDeliveryOptions>(o =>
        {
            o.HttpTimeout = options.HttpTimeout;
            o.Retry = options.Retry;
            o.NonRetryableStatusCodes = options.NonRetryableStatusCodes;
            o.HonorRetryAfter = options.HonorRetryAfter;
            o.MaxRetryAfter = options.MaxRetryAfter;
            o.MaxResponseBodyBytes = options.MaxResponseBodyBytes;
            o.BlockPrivateNetworks = options.BlockPrivateNetworks;
            o.RequireHttps = options.RequireHttps;
            o.SendTimestampedSignature = options.SendTimestampedSignature;
        });

        builder.Services.Configure<RetryPolicyOptions>(o =>
        {
            o.MaxRetries = options.Retry.MaxRetries;
            o.BaseDelay = options.Retry.BaseDelay;
            o.MaxDelay = options.Retry.MaxDelay;
            o.JitterFactor = options.Retry.JitterFactor;
        });

        builder.Services.AddHttpClient<IWebhookDeliverer, HttpWebhookDeliverer>(client =>
            {
                // Per-request timeouts come from subscription.Timeout (CancelAfter); a global
                // timeout would fire with the wrong exception type.
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = new SocketsHttpHandler
                {
                    // Recycle connections so DNS changes (blue/green, failover) are picked up.
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                    MaxConnectionsPerServer = 256,
                    AutomaticDecompression = System.Net.DecompressionMethods.All,
                };
                if (options.BlockPrivateNetworks)
                    handler.ConnectCallback = NetworkGuard.ConnectPublicOnlyAsync;
                return handler;
            });

        builder.Services.AddSingleton<IRetryPolicy, ExponentialBackoffRetryPolicy>();

        return builder;
    }
}
