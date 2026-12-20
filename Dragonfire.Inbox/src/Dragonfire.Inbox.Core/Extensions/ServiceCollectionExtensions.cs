using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Attributes;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Dragonfire.Inbox.Options.Validation;
using Dragonfire.Inbox.Providers;
using Dragonfire.Inbox.Publishing;
using Dragonfire.Inbox.Retry;
using Dragonfire.Inbox.Serialization;
using Dragonfire.Inbox.Signals;
using Dragonfire.Inbox.Storage.InMemory;

namespace Dragonfire.Inbox.Extensions;

public static class ServiceCollectionExtensions
{
    public static IInboxNetBuilder AddInboxNet(
        this IServiceCollection services,
        Action<InboxOptions>? configure = null)
    {
        // Use the options pipeline directly so multiple Configure calls and
        // IConfiguration.Bind callers compose normally.
        var optionsBuilder = services.AddOptions<InboxOptions>().ValidateOnStart();
        if (configure is not null) optionsBuilder.Configure(configure);

        services.AddOptions<InboxRetryPolicyOptions>().ValidateOnStart();
        services.AddOptions<InboxHandlerOptions>().ValidateOnStart();
        services.AddOptions<InboxProcessorOptions>().ValidateOnStart();
        services.AddOptions<InboxPurgeOptions>().ValidateOnStart();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InboxOptions>, InboxOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InboxRetryPolicyOptions>, InboxRetryPolicyOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InboxHandlerOptions>, InboxHandlerOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InboxProcessorOptions>, InboxProcessorOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<InboxPurgeOptions>, InboxPurgeOptionsValidator>());

        services.TryAddSingleton<IInboxSignal, ChannelInboxSignal>();
        // Singleton: the registry is built once from the singleton provider list.
        // Composite providers that need scoped collaborators resolve them per-request
        // from the IServiceScopeFactory passed into ParseAsync.
        services.TryAddSingleton<IWebhookProviderRegistry, WebhookProviderRegistry>();
        services.TryAddSingleton<IInboxHandlerRegistry, InboxHandlerRegistry>();
        services.TryAddSingleton<IInboxRetryPolicy, ExponentialBackoffInboxRetryPolicy>();
        services.TryAddSingleton<IInboxPayloadDeserializer>(sp =>
            new SystemTextJsonInboxPayloadDeserializer(
                sp.GetRequiredService<IOptions<InboxHandlerOptions>>().Value.JsonSerializerOptions));
        services.TryAddScoped<IInboxWebhookReceiver, InboxWebhookReceiver>();

        return new InboxNetBuilder(services);
    }

    /// <summary>
    /// Registers the inbox and binds every options class from <paramref name="configuration"/>
    /// (typically <c>builder.Configuration.GetSection("Inbox")</c>):
    /// <list type="bullet">
    /// <item><description>root keys → <see cref="InboxOptions"/></description></item>
    /// <item><description><c>Handlers</c> → <see cref="InboxHandlerOptions"/> (incl. per-handler overrides)</description></item>
    /// <item><description><c>Retry</c> → <see cref="InboxRetryPolicyOptions"/></description></item>
    /// <item><description><c>Processor</c> → <see cref="InboxProcessorOptions"/></description></item>
    /// <item><description><c>Purge</c> → <see cref="InboxPurgeOptions"/></description></item>
    /// </list>
    /// All options are validated at startup. <paramref name="configure"/> runs after binding.
    /// </summary>
    public static IInboxNetBuilder AddInboxNet(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<InboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<InboxOptions>().Bind(configuration);
        services.AddOptions<InboxHandlerOptions>().Bind(configuration.GetSection("Handlers"));
        services.AddOptions<InboxRetryPolicyOptions>().Bind(configuration.GetSection("Retry"));
        services.AddOptions<InboxProcessorOptions>().Bind(configuration.GetSection("Processor"));
        services.AddOptions<InboxPurgeOptions>().Bind(configuration.GetSection("Purge"));

        return services.AddInboxNet(configure);
    }

    /// <summary>
    /// Configures the retry policy applied to failed inbox messages. Replaces the default
    /// <see cref="ExponentialBackoffInboxRetryPolicy"/>'s options.
    /// </summary>
    public static IInboxNetBuilder ConfigureRetry(
        this IInboxNetBuilder builder,
        Action<InboxRetryPolicyOptions> configure)
    {
        builder.Services.Configure<InboxRetryPolicyOptions>(configure);
        return builder;
    }

    /// <summary>
    /// Configures handler execution: sequential vs parallel, default retries/timeout,
    /// permanent-failure classification, serializer settings and per-handler overrides.
    /// </summary>
    public static IInboxNetBuilder ConfigureHandlers(
        this IInboxNetBuilder builder,
        Action<InboxHandlerOptions> configure)
    {
        builder.Services.Configure(configure);
        return builder;
    }

    /// <summary>
    /// Stores inbox messages and handler attempts in process memory
    /// (<see cref="InMemoryInboxStorage"/>). For tests, local development and demos only —
    /// nothing survives a restart and multiple instances do not share state.
    /// </summary>
    public static IInboxNetBuilder UseInMemoryStorage(this IInboxNetBuilder builder)
    {
        builder.Services.TryAddSingleton<InMemoryInboxStorage>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxStore>(sp => sp.GetRequiredService<InMemoryInboxStorage>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxHandlerAttemptStore>(sp => sp.GetRequiredService<InMemoryInboxStorage>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxAdminStore>(sp => sp.GetRequiredService<InMemoryInboxStorage>()));
        builder.Services.Replace(ServiceDescriptor.Scoped<IInboxPublisher, InboxPublisher>());
        return builder;
    }

    // ── Providers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers <typeparamref name="TProvider"/> as a webhook provider. Providers validate
    /// and parse incoming requests before they are persisted; the <c>Key</c> property on the
    /// provider determines how it is resolved by the receive endpoint.
    /// </summary>
    public static IInboxNetBuilder AddProvider<TProvider>(this IInboxNetBuilder builder)
        where TProvider : class, IWebhookProvider
    {
        builder.Services.AddSingleton<IWebhookProvider, TProvider>();
        return builder;
    }

    /// <summary>
    /// Registers a provider instance.
    /// </summary>
    public static IInboxNetBuilder AddProvider(this IInboxNetBuilder builder, IWebhookProvider provider)
    {
        builder.Services.AddSingleton(provider);
        return builder;
    }

    /// <summary>
    /// Registers a provider as a keyed (<typeparamref name="TValidator"/>, <typeparamref name="TMapper"/>)
    /// pair under <paramref name="providerKey"/> and exposes them as an
    /// <see cref="IWebhookProvider"/> for the endpoint and registry. Use this when the
    /// signature check and payload parsing should be testable and replaceable independently.
    /// A mapper may return <see cref="WebhookParseResult.Batch"/> to split one request into
    /// several inbox messages.
    /// </summary>
    public static IInboxNetBuilder AddProvider<TValidator, TMapper>(
        this IInboxNetBuilder builder,
        string providerKey)
        where TValidator : class, IWebhookSignatureValidator
        where TMapper : class, IWebhookPayloadMapper
    {
        builder.Services.AddKeyedScoped<IWebhookSignatureValidator, TValidator>(providerKey);
        builder.Services.AddKeyedScoped<IWebhookPayloadMapper, TMapper>(providerKey);

        // Singleton composite that resolves its scoped collaborators per request from
        // an IServiceScopeFactory. Keeps the singleton registry usable while still letting
        // validators/mappers inject scoped services (DbContext etc.).
        builder.Services.AddSingleton<IWebhookProvider>(sp =>
            new CompositeWebhookProvider(
                providerKey,
                sp.GetRequiredService<IServiceScopeFactory>()));

        return builder;
    }

    // ── Middleware ────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds global handler middleware, resolved from each handler's DI scope (registered as
    /// scoped if not already registered). Global middleware wraps every handler; the first
    /// registered is the outermost.
    /// </summary>
    public static IInboxNetBuilder UseMiddleware<TMiddleware>(this IInboxNetBuilder builder)
        where TMiddleware : class, IInboxHandlerMiddleware
    {
        builder.Services.TryAddScoped<TMiddleware>();
        builder.Services.AddSingleton(InboxMiddlewareDescriptor.FromType(typeof(TMiddleware)));
        return builder;
    }

    /// <summary>Adds inline global handler middleware.</summary>
    public static IInboxNetBuilder Use(
        this IInboxNetBuilder builder,
        Func<InboxHandlerContext, InboxHandlerDelegate, Task> middleware)
    {
        builder.Services.AddSingleton(InboxMiddlewareDescriptor.FromDelegate(middleware));
        return builder;
    }

    // ── Handlers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers an inbox handler. Each handler's success or failure is recorded separately in
    /// <c>InboxHandlerAttempts</c>, so a retry never re-runs a handler that already succeeded.
    /// Routing defaults to the class's <see cref="InboxEventAttribute"/>s (or every event).
    /// </summary>
    /// <param name="builder">The inbox builder.</param>
    /// <param name="configure">Optional routing, retry, timeout, bulkhead, filter and middleware settings.</param>
    public static IInboxNetBuilder AddHandler<THandler>(
        this IInboxNetBuilder builder,
        Action<InboxHandlerRegistrationBuilder>? configure = null)
        where THandler : class, IInboxHandler
    {
        var regBuilder = new InboxHandlerRegistrationBuilder(typeof(THandler));
        configure?.Invoke(regBuilder);

        builder.Services.TryAddScoped<THandler>();
        builder.Services.AddSingleton(regBuilder.Build(NextHandlerOrder(builder.Services), payloadType: null, invoker: null));
        return builder;
    }

    /// <summary>
    /// Registers a typed handler (one implementing <see cref="IInboxHandler{TPayload}"/>). The
    /// payload is deserialized for it; an unreadable payload fails it permanently. A class
    /// implementing several <c>IInboxHandler&lt;T&gt;</c> interfaces must be registered with
    /// <see cref="AddTypedHandler{THandler, TPayload}"/> once per payload type.
    /// </summary>
    public static IInboxNetBuilder AddTypedHandler<THandler>(
        this IInboxNetBuilder builder,
        Action<InboxHandlerRegistrationBuilder>? configure = null)
        where THandler : class
    {
        var payloadTypes = InboxHandlerInvokers.GetTypedPayloadTypes(typeof(THandler));
        if (payloadTypes.Count != 1)
            throw new InvalidOperationException(
                $"{typeof(THandler).FullName} must implement exactly one IInboxHandler<T> to use AddTypedHandler<THandler>(); " +
                $"found {payloadTypes.Count}. Use AddTypedHandler<THandler, TPayload>() instead.");
        return builder.AddTypedHandlerCore(typeof(THandler), payloadTypes[0], configure, nameSuffix: null);
    }

    /// <summary>Registers <typeparamref name="THandler"/> for the <typeparamref name="TPayload"/> it handles.</summary>
    public static IInboxNetBuilder AddTypedHandler<THandler, TPayload>(
        this IInboxNetBuilder builder,
        Action<InboxHandlerRegistrationBuilder>? configure = null)
        where THandler : class, IInboxHandler<TPayload>
    {
        var multi = InboxHandlerInvokers.GetTypedPayloadTypes(typeof(THandler)).Count > 1;
        return builder.AddTypedHandlerCore(typeof(THandler), typeof(TPayload), configure,
            nameSuffix: multi ? "<" + typeof(TPayload).Name + ">" : null);
    }

    private static IInboxNetBuilder AddTypedHandlerCore(
        this IInboxNetBuilder builder, Type handlerType, Type payloadType,
        Action<InboxHandlerRegistrationBuilder>? configure, string? nameSuffix)
    {
        var regBuilder = new InboxHandlerRegistrationBuilder(handlerType, nameSuffix);
        configure?.Invoke(regBuilder);

        builder.Services.TryAddScoped(handlerType);
        builder.Services.AddSingleton(regBuilder.Build(
            NextHandlerOrder(builder.Services),
            payloadType,
            InboxHandlerInvokers.ForTypedHandler(handlerType, payloadType)));
        return builder;
    }

    /// <summary>
    /// Registers every concrete class in <paramref name="assembly"/> that carries at least one
    /// <see cref="InboxEventAttribute"/> and implements <see cref="IInboxHandler"/> and/or
    /// <see cref="IInboxHandler{TPayload}"/>. Routing and defaults come from the attributes.
    /// </summary>
    public static IInboxNetBuilder AddHandlersFromAssembly(this IInboxNetBuilder builder, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var types = assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false })
            .Where(t => t.GetCustomAttributes<InboxEventAttribute>(inherit: false).Any())
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var type in types)
        {
            var payloadTypes = InboxHandlerInvokers.GetTypedPayloadTypes(type);
            var isRaw = typeof(IInboxHandler).IsAssignableFrom(type);
            if (!isRaw && payloadTypes.Count == 0) continue;

            if (isRaw)
            {
                var regBuilder = new InboxHandlerRegistrationBuilder(type,
                    nameSuffix: payloadTypes.Count > 0 ? "<raw>" : null);
                builder.Services.TryAddScoped(type);
                builder.Services.AddSingleton(regBuilder.Build(NextHandlerOrder(builder.Services), null, null));
            }

            foreach (var payloadType in payloadTypes)
            {
                var suffix = payloadTypes.Count > 1 || isRaw ? "<" + payloadType.Name + ">" : null;
                builder.AddTypedHandlerCore(type, payloadType, configure: null, nameSuffix: suffix);
            }
        }
        return builder;
    }

    /// <summary>
    /// Registers a delegate handler for (<paramref name="providerKey"/>, <paramref name="eventType"/>).
    /// <paramref name="eventType"/> may be <c>"*"</c> or a prefix pattern like <c>"invoice.*"</c>.
    /// Give it a stable name with <c>WithName</c> — the default name is derived from the
    /// route and the registration position, so reordering delegate registrations for the same
    /// route would change their identity.
    /// </summary>
    public static IInboxNetBuilder Handle(
        this IInboxNetBuilder builder,
        string providerKey,
        string eventType,
        Func<InboxMessage, CancellationToken, Task> handler,
        Action<InboxHandlerRegistrationBuilder>? configure = null)
    {
        return builder.AddDelegate(providerKey, eventType, InboxHandlerInvokers.ForDelegate(handler), payloadType: null, configure);
    }

    /// <summary>
    /// Registers a typed delegate handler. <typeparamref name="TPayload"/> may also be
    /// <see cref="InboxMessage"/>, <see cref="string"/> (raw payload) or
    /// <see cref="System.Text.Json.JsonElement"/>. The context exposes the handler's DI scope
    /// (<see cref="InboxHandlerContext.Services"/>), the raw message and the attempt number.
    /// </summary>
    public static IInboxNetBuilder Handle<TPayload>(
        this IInboxNetBuilder builder,
        string providerKey,
        string eventType,
        Func<TPayload, InboxHandlerContext, CancellationToken, Task> handler,
        Action<InboxHandlerRegistrationBuilder>? configure = null)
    {
        return builder.AddDelegate(providerKey, eventType, InboxHandlerInvokers.ForDelegate(handler), typeof(TPayload), configure);
    }

    private static IInboxNetBuilder AddDelegate(
        this IInboxNetBuilder builder,
        string providerKey,
        string eventType,
        InboxHandlerDelegate invoker,
        Type? payloadType,
        Action<InboxHandlerRegistrationBuilder>? configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        var defaultName = $"{providerKey}:{eventType}#{CountDelegates(builder.Services, providerKey, eventType) + 1}";
        var regBuilder = new InboxHandlerRegistrationBuilder(typeof(InboxDelegateHandler), defaultName: defaultName);
        regBuilder.ForProvider(providerKey).ForEvent(eventType);
        configure?.Invoke(regBuilder);

        builder.Services.AddSingleton(regBuilder.Build(NextHandlerOrder(builder.Services), payloadType, invoker));
        return builder;
    }

    private static int CountDelegates(IServiceCollection services, string providerKey, string eventType)
    {
        var count = 0;
        foreach (var d in services)
        {
            if (d.ServiceType == typeof(InboxHandlerRegistration) &&
                d.ImplementationInstance is InboxHandlerRegistration r &&
                r.HandlerType == typeof(InboxDelegateHandler) &&
                string.Equals(r.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.EventType, eventType, StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    private static int NextHandlerOrder(IServiceCollection services)
    {
        var existing = 0;
        foreach (var d in services)
        {
            if (d.ServiceType == typeof(InboxHandlerRegistration))
                existing++;
        }
        return existing;
    }
}

/// <summary>
/// Fluent per-handler configuration: routing, identity, retry budget, timeout, bulkhead,
/// filter and middleware. Every setting except routing and name can also be overridden at
/// runtime from configuration via <see cref="InboxHandlerOptions.Handlers"/>.
/// </summary>
public sealed class InboxHandlerRegistrationBuilder
{
    private readonly Type _handlerType;
    private readonly List<string> _events = new();
    private readonly List<InboxEventSubscription> _explicit = new();
    private readonly List<InboxEventSubscription> _attributeSubscriptions = new();
    private readonly List<InboxMiddlewareDescriptor> _middleware = new();
    private readonly List<Func<InboxMessage, bool>> _filters = new();
    private string? _providerKey;
    private int? _maxRetries;
    private string? _handlerName;
    private TimeSpan? _timeout;
    private int? _maxConcurrency;
    private int? _order;

    internal InboxHandlerRegistrationBuilder(Type handlerType, string? nameSuffix = null, string? defaultName = null)
    {
        _handlerType = handlerType;

        var attr = handlerType.GetCustomAttribute<InboxHandlerAttribute>(inherit: false);
        var baseName = attr?.Name ?? defaultName ?? handlerType.FullName ?? handlerType.Name;
        _handlerName = nameSuffix is null ? baseName : baseName + nameSuffix;
        if (attr is not null)
        {
            if (attr.MaxRetries > 0) _maxRetries = attr.MaxRetries;
            if (attr.TimeoutSeconds > 0) _timeout = TimeSpan.FromSeconds(attr.TimeoutSeconds);
            if (attr.MaxConcurrency > 0) _maxConcurrency = attr.MaxConcurrency;
            if (attr.Order != 0) _order = attr.Order;
        }

        foreach (var e in handlerType.GetCustomAttributes<InboxEventAttribute>(inherit: false))
            _attributeSubscriptions.Add(new InboxEventSubscription(e.ProviderKey, e.EventType));
    }

    /// <summary>Only messages from this provider.</summary>
    public InboxHandlerRegistrationBuilder ForProvider(string providerKey)
    {
        _providerKey = providerKey;
        return this;
    }

    /// <summary>Only this event type (replaces earlier <c>ForEvent</c>/<c>ForEvents</c>). Supports <c>*</c> and <c>prefix.*</c>.</summary>
    public InboxHandlerRegistrationBuilder ForEvent(string eventType)
    {
        _events.Clear();
        _events.Add(eventType);
        return this;
    }

    /// <summary>Adds several event types (combined with <see cref="ForProvider"/>).</summary>
    public InboxHandlerRegistrationBuilder ForEvents(params string[] eventTypes)
    {
        _events.AddRange(eventTypes);
        return this;
    }

    /// <summary>Adds an explicit (provider, event) subscription — for handlers spanning providers.</summary>
    public InboxHandlerRegistrationBuilder On(string? providerKey, string? eventType)
    {
        _explicit.Add(new InboxEventSubscription(providerKey, eventType));
        return this;
    }

    public InboxHandlerRegistrationBuilder WithMaxRetries(int maxRetries)
    {
        _maxRetries = maxRetries;
        return this;
    }

    /// <summary>
    /// Override the persisted handler name. Defaults to the handler type's
    /// <see cref="Type.FullName"/>. Changing this value after deployment makes prior
    /// success records invisible — treat it as a stable identity.
    /// </summary>
    public InboxHandlerRegistrationBuilder WithName(string name)
    {
        _handlerName = name;
        return this;
    }

    /// <summary>Per-attempt timeout; on expiry the attempt fails (retryable).</summary>
    public InboxHandlerRegistrationBuilder WithTimeout(TimeSpan timeout)
    {
        _timeout = timeout;
        return this;
    }

    /// <summary>Bulkhead: at most <paramref name="maxConcurrency"/> concurrent invocations of this handler per instance.</summary>
    public InboxHandlerRegistrationBuilder WithMaxConcurrency(int maxConcurrency)
    {
        _maxConcurrency = maxConcurrency;
        return this;
    }

    /// <summary>Explicit position in sequential execution (lower first). Default: registration order.</summary>
    public InboxHandlerRegistrationBuilder WithOrder(int order)
    {
        _order = order;
        return this;
    }

    /// <summary>
    /// Only run when <paramref name="predicate"/> returns <c>true</c>. Multiple filters are
    /// AND-ed. A filtered-out handler is not invoked and leaves no attempt record.
    /// </summary>
    public InboxHandlerRegistrationBuilder Where(Func<InboxMessage, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _filters.Add(predicate);
        return this;
    }

    /// <summary>Only messages whose <see cref="InboxMessage.TenantId"/> equals <paramref name="tenantId"/>.</summary>
    public InboxHandlerRegistrationBuilder ForTenant(string tenantId) =>
        Where(m => string.Equals(m.TenantId, tenantId, StringComparison.Ordinal));

    /// <summary>
    /// Only messages carrying header <paramref name="name"/> (optionally equal to
    /// <paramref name="value"/>, case-insensitive). Headers are only persisted when the
    /// provider supplies them or they are listed in <see cref="InboxOptions.CapturedHeaders"/>.
    /// </summary>
    public InboxHandlerRegistrationBuilder WhenHeader(string name, string? value = null) =>
        Where(m => m.TryGetHeader(name, out var v) &&
                   (value is null || string.Equals(v, value, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Adds per-handler middleware (runs inside global middleware, in registration order).</summary>
    public InboxHandlerRegistrationBuilder UseMiddleware<TMiddleware>()
        where TMiddleware : class, IInboxHandlerMiddleware
    {
        _middleware.Add(InboxMiddlewareDescriptor.FromType(typeof(TMiddleware)));
        return this;
    }

    /// <summary>Adds inline per-handler middleware.</summary>
    public InboxHandlerRegistrationBuilder Use(Func<InboxHandlerContext, InboxHandlerDelegate, Task> middleware)
    {
        _middleware.Add(InboxMiddlewareDescriptor.FromDelegate(middleware));
        return this;
    }

    internal InboxHandlerRegistration Build(int order, Type? payloadType, InboxHandlerDelegate? invoker)
    {
        var subs = new List<InboxEventSubscription>(_explicit);
        foreach (var e in _events) subs.Add(new InboxEventSubscription(_providerKey, e));
        if (_events.Count == 0 && _providerKey is not null) subs.Add(new InboxEventSubscription(_providerKey, null));
        if (subs.Count == 0) subs.AddRange(_attributeSubscriptions);

        Func<InboxMessage, bool>? filter = _filters.Count switch
        {
            0 => null,
            1 => _filters[0],
            _ => CombineFilters(_filters.ToArray())
        };

        return new InboxHandlerRegistration
        {
            HandlerType = _handlerType,
            HandlerName = _handlerName ?? _handlerType.FullName ?? _handlerType.Name,
            ProviderKey = subs.Count == 1 ? subs[0].ProviderKey : null,
            EventType = subs.Count == 1 ? subs[0].EventType : null,
            Subscriptions = subs.Count > 0 ? subs : null,
            MaxRetries = _maxRetries ?? 5,
            UseDefaultMaxRetries = _maxRetries is null,
            Order = _order ?? order,
            Timeout = _timeout,
            MaxConcurrency = _maxConcurrency,
            Filter = filter,
            Middleware = _middleware.ToArray(),
            PayloadType = payloadType,
            Invoker = invoker
        };
    }

    private static Func<InboxMessage, bool> CombineFilters(Func<InboxMessage, bool>[] filters) =>
        m =>
        {
            foreach (var f in filters)
                if (!f(m)) return false;
            return true;
        };
}
