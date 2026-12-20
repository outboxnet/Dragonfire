using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Processor.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the background processor (hosted service) plus <see cref="IOutboxDispatcher"/>
    /// for explicit dispatch from controllers/services. In <see cref="OutboxDispatchMode.Explicit"/>
    /// mode the background processor is the safety net for anything not dispatched explicitly.
    /// </summary>
    public static IOutboxNetBuilder AddBackgroundProcessor(
        this IOutboxNetBuilder builder,
        Action<ProcessorOptions>? configure = null)
    {
        var options = new ProcessorOptions();
        configure?.Invoke(options);

        builder.Services.Configure<ProcessorOptions>(o =>
        {
            o.ColdPollingInterval = options.ColdPollingInterval;
            o.ShutdownGracePeriod = options.ShutdownGracePeriod;
        });

        builder.AddOutboxPipeline();
        builder.Services.AddHostedService<OutboxProcessorService>();
        return builder;
    }

    /// <summary>
    /// Registers the processing pipeline and <see cref="IOutboxDispatcher"/> without a hosted
    /// service (e.g. Azure Functions, or a web tier that only dispatches explicitly while a
    /// separate worker runs the background processor).
    /// </summary>
    public static IOutboxNetBuilder AddOutboxPipeline(this IOutboxNetBuilder builder)
    {
        // Singleton: the pipeline only takes singletons and creates its own child scopes.
        builder.Services.TryAddSingleton<OutboxProcessingPipeline>();
        builder.Services.TryAddSingleton<IOutboxProcessor>(sp => sp.GetRequiredService<OutboxProcessingPipeline>());
        builder.Services.TryAddScoped<IOutboxDispatcher, OutboxDispatcher>();
        return builder;
    }
}
