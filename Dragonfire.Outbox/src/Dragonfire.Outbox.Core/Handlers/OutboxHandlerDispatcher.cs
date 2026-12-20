using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;

namespace Dragonfire.Outbox.Handlers;

/// <summary>One registered handler (typed or raw).</summary>
public sealed class OutboxHandlerRegistration
{
    internal OutboxHandlerRegistration(string eventType, Type handlerType, Type? eventClrType, OutboxHandlerOptions options)
    {
        EventType = eventType;
        HandlerType = handlerType;
        EventClrType = eventClrType;
        Options = options;
        Name = options.Name ?? (eventClrType is null
            ? $"{handlerType.FullName}:{eventType}"
            : $"{handlerType.FullName}<{eventClrType.FullName}>");
        SubscriptionId = DeterministicId("handler:" + Name);
        Gate = options.MaxConcurrency is { } n and > 0 ? new SemaphoreSlim(n, n) : null;
        Subscription = new WebhookSubscription
        {
            Id = SubscriptionId,
            EventType = eventType,
            WebhookUrl = OutboxHandlerDispatcher.Scheme + Name,
            Secret = string.Empty,
            IsActive = true,
            MaxRetries = options.MaxRetries,
            Timeout = options.Timeout,
            CreatedAt = DateTimeOffset.UnixEpoch
        };
    }

    public string EventType { get; }
    public Type HandlerType { get; }
    public Type? EventClrType { get; }
    public OutboxHandlerOptions Options { get; }
    public string Name { get; }
    public Guid SubscriptionId { get; }
    internal SemaphoreSlim? Gate { get; }
    internal WebhookSubscription Subscription { get; }
    internal Func<OutboxHandlerContext, IMessageSerializer, CancellationToken, Task>? Invoke { get; set; }

    private static Guid DeterministicId(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }
}

/// <summary>Fluent registration for in-process handlers and middleware.</summary>
public sealed class OutboxHandlerBuilder
{
    internal readonly List<OutboxHandlerRegistration> Registrations = new();
    internal readonly List<Type> Middleware = new();
    private readonly IServiceCollection _services;

    internal OutboxHandlerBuilder(IServiceCollection services) => _services = services;

    /// <summary>Registers <typeparamref name="THandler"/> for <typeparamref name="TEvent"/> (event type from <see cref="OutboxEventAttribute"/> or the class name).</summary>
    public OutboxHandlerBuilder AddHandler<TEvent, THandler>(Action<OutboxHandlerOptions>? configure = null)
        where THandler : class, IOutboxHandler<TEvent>
    {
        var options = new OutboxHandlerOptions();
        configure?.Invoke(options);
        var reg = new OutboxHandlerRegistration(OutboxEventTypes.Resolve<TEvent>(), typeof(THandler), typeof(TEvent), options)
        {
            Invoke = static async (ctx, serializer, ct) =>
            {
                var handler = ctx.Services.GetRequiredService<THandler>();
                await handler.HandleAsync((TEvent)ctx.Event!, ctx, ct).ConfigureAwait(false);
            }
        };
        Add(reg);
        _services.TryAddScoped<THandler>();
        return this;
    }

    /// <summary>Registers a raw handler for <paramref name="eventType"/> (<c>"*"</c> = every event).</summary>
    public OutboxHandlerBuilder AddRawHandler<THandler>(string eventType, Action<OutboxHandlerOptions>? configure = null)
        where THandler : class, IOutboxRawHandler
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        var options = new OutboxHandlerOptions();
        configure?.Invoke(options);
        var reg = new OutboxHandlerRegistration(eventType, typeof(THandler), null, options)
        {
            Invoke = static (ctx, _, ct) => ctx.Services.GetRequiredService<THandler>().HandleAsync(ctx, ct)
        };
        Add(reg);
        _services.TryAddScoped<THandler>();
        return this;
    }

    /// <summary>
    /// Registers every concrete <see cref="IOutboxHandler{TEvent}"/> implementation in the assembly
    /// (one registration per implemented event type), with default options.
    /// </summary>
    public OutboxHandlerBuilder AddHandlersFromAssembly(Assembly assembly, Action<Type, OutboxHandlerOptions>? configure = null)
    {
        var method = typeof(OutboxHandlerBuilder).GetMethod(nameof(AddHandler))!;
        foreach (var type in assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }))
        foreach (var iface in type.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IOutboxHandler<>)))
        {
            var eventType = iface.GetGenericArguments()[0];
            Action<OutboxHandlerOptions>? cfg = configure is null ? null : o => configure(type, o);
            method.MakeGenericMethod(eventType, type).Invoke(this, [cfg]);
        }
        return this;
    }

    /// <summary>Adds middleware around every handler invocation (outermost first, in registration order).</summary>
    public OutboxHandlerBuilder Use<TMiddleware>() where TMiddleware : class, IOutboxHandlerMiddleware
    {
        Middleware.Add(typeof(TMiddleware));
        _services.TryAddScoped<TMiddleware>();
        return this;
    }

    private void Add(OutboxHandlerRegistration reg)
    {
        if (Registrations.Any(r => r.Name == reg.Name))
            throw new InvalidOperationException($"An outbox handler named '{reg.Name}' is already registered. Give it a distinct OutboxHandlerOptions.Name.");
        Registrations.Add(reg);
    }
}

/// <summary>
/// Runs in-process handlers as first-class subscriptions of the processing pipeline. Each
/// handler has a deterministic subscription ID derived from its name, so its attempts,
/// successes and retry budget are tracked per message exactly like a webhook endpoint.
/// </summary>
public sealed class OutboxHandlerDispatcher : IOutboxInProcessDispatcher
{
    public const string Scheme = "inproc://";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger<OutboxHandlerDispatcher> _logger;
    private readonly Dictionary<Guid, OutboxHandlerRegistration> _byId;
    private readonly Dictionary<string, WebhookSubscription[]> _byEventType;
    private readonly WebhookSubscription[] _wildcard;
    private readonly IReadOnlyList<Type> _middleware;

    internal OutboxHandlerDispatcher(
        IReadOnlyList<OutboxHandlerRegistration> registrations,
        IReadOnlyList<Type> middleware,
        IServiceScopeFactory scopeFactory,
        IMessageSerializer serializer,
        ILogger<OutboxHandlerDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _serializer = serializer;
        _logger = logger;
        _middleware = middleware;
        _byId = registrations.ToDictionary(r => r.SubscriptionId);
        _byEventType = registrations.Where(r => r.EventType != "*")
            .GroupBy(r => r.EventType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Subscription).ToArray(), StringComparer.Ordinal);
        _wildcard = registrations.Where(r => r.EventType == "*").Select(r => r.Subscription).ToArray();
    }

    public IReadOnlyList<OutboxHandlerRegistration> Registrations => _byId.Values.ToList();

    public IReadOnlyList<WebhookSubscription> GetSubscriptions(OutboxMessage message)
    {
        _byEventType.TryGetValue(message.EventType, out var specific);
        if (_wildcard.Length == 0) return specific ?? Array.Empty<WebhookSubscription>();
        return specific is null ? _wildcard : [.. specific, .. _wildcard];
    }

    public bool Owns(WebhookSubscription subscription) => _byId.ContainsKey(subscription.Id);

    public async Task<DeliveryResult> DispatchAsync(OutboxMessage message, WebhookSubscription subscription, int attemptNumber, CancellationToken ct)
    {
        var reg = _byId[subscription.Id];
        var eventTag = new KeyValuePair<string, object?>("event_type", message.EventType);
        var handlerTag = new KeyValuePair<string, object?>("handler", reg.Name);

        using var activity = OutboxActivitySource.Source.StartActivity("outbox.handle", ActivityKind.Consumer);
        activity?.SetTag("outbox.message_id", message.Id.ToString());
        activity?.SetTag("outbox.event_type", message.EventType);
        activity?.SetTag("outbox.handler", reg.Name);
        activity?.SetTag("outbox.attempt", attemptNumber);

        var sw = Stopwatch.StartNew();
        var gateTaken = false;
        try
        {
            if (reg.Gate is not null)
            {
                await reg.Gate.WaitAsync(ct).ConfigureAwait(false);
                gateTaken = true;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(reg.Options.Timeout);

            await using var scope = _scopeFactory.CreateAsyncScope();
            var ctx = new OutboxHandlerContext(message, reg.Name, reg.EventClrType, attemptNumber, scope.ServiceProvider);

            if (reg.EventClrType is not null)
            {
                try
                {
                    ctx.Event = DeserializeAs(reg.EventClrType, message.Payload);
                }
                catch (Exception ex)
                {
                    // A payload that cannot be read will never become readable: don't burn retries.
                    throw new OutboxPermanentException($"Cannot deserialize payload as {reg.EventClrType.Name}: {ex.Message}", ex);
                }
                if (ctx.Event is null)
                    throw new OutboxPermanentException($"Payload deserialized to null for {reg.EventClrType.Name}.");
            }

            OutboxHandlerDelegate pipeline = (c, t) => reg.Invoke!(c, _serializer, t);
            for (var i = _middleware.Count - 1; i >= 0; i--)
            {
                var middleware = (IOutboxHandlerMiddleware)scope.ServiceProvider.GetRequiredService(_middleware[i]);
                var next = pipeline;
                pipeline = (c, t) => middleware.InvokeAsync(c, next, t);
            }

            try
            {
                await pipeline(ctx, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Handler '{reg.Name}' exceeded its {reg.Options.Timeout.TotalSeconds:F0}s timeout.");
            }

            sw.Stop();
            OutboxMetrics.DeliveryAttempts.Add(1, eventTag, handlerTag);
            OutboxMetrics.DeliverySuccesses.Add(1, eventTag, handlerTag);
            OutboxMetrics.DeliveryDuration.Record(sw.Elapsed.TotalMilliseconds, eventTag, handlerTag);
            return new DeliveryResult(true, null, null, null, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutdown: the lease expires and the message is retried elsewhere
        }
        catch (Exception ex)
        {
            sw.Stop();
            var permanent = ex is OutboxPermanentException;
            OutboxMetrics.DeliveryAttempts.Add(1, eventTag, handlerTag);
            OutboxMetrics.DeliveryFailures.Add(1, eventTag, handlerTag);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogWarning(ex,
                "Outbox handler {Handler} failed for message {MessageId} (attempt {Attempt}, permanent: {Permanent})",
                reg.Name, message.Id, attemptNumber, permanent);
            return new DeliveryResult(false, null, null, $"{ex.GetType().Name}: {ex.Message}", sw.ElapsedMilliseconds)
            {
                IsPermanentFailure = permanent
            };
        }
        finally
        {
            if (gateTaken) reg.Gate!.Release();
        }
    }

    private object? DeserializeAs(Type type, string payload) =>
        DeserializeMethod.MakeGenericMethod(type).Invoke(_serializer, [payload]);

    private static readonly MethodInfo DeserializeMethod =
        typeof(IMessageSerializer).GetMethod(nameof(IMessageSerializer.Deserialize))!;
}

public static class OutboxHandlerServiceCollectionExtensions
{
    /// <summary>
    /// Adds in-process handlers. They run in the processor (background service or Azure Function)
    /// next to any webhook/queue targets:
    /// <code>
    /// services.AddOutboxNet(...)
    ///     .UseSqlServerContext&lt;AppDb&gt;(cs)
    ///     .AddBackgroundProcessor()
    ///     .AddHandlers(h => h
    ///         .AddHandler&lt;OrderPlaced, SendConfirmationEmail&gt;(o => o.MaxConcurrency = 8)
    ///         .AddHandlersFromAssembly(typeof(Program).Assembly)
    ///         .Use&lt;TenantScopeMiddleware&gt;());
    /// </code>
    /// </summary>
    public static IOutboxNetBuilder AddHandlers(this IOutboxNetBuilder builder, Action<OutboxHandlerBuilder> configure)
    {
        var handlers = new OutboxHandlerBuilder(builder.Services);
        configure(handlers);

        builder.Services.AddSingleton<IOutboxInProcessDispatcher>(sp => new OutboxHandlerDispatcher(
            handlers.Registrations,
            handlers.Middleware,
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IMessageSerializer>(),
            sp.GetRequiredService<ILogger<OutboxHandlerDispatcher>>()));

        // Handler-only deployments need a retry policy even without the webhook connector.
        builder.Services.TryAddSingleton<IRetryPolicy, Retry.DefaultRetryPolicy>();
        return builder;
    }
}
