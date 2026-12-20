using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Context;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Secrets;
using Dragonfire.Outbox.Serialization;
using Dragonfire.Outbox.Signals;
using Dragonfire.Outbox.Subscriptions;

namespace Dragonfire.Outbox.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the outbox core. Options are validated at startup (bad schema names, zero batch
    /// sizes, too-short visibility timeouts fail fast instead of at the first message).
    /// </summary>
    public static IOutboxNetBuilder AddOutboxNet(
        this IServiceCollection services,
        Action<OutboxOptions>? configure = null)
    {
        var optionsBuilder = services.AddOptions<OutboxOptions>();
        if (configure is not null)
            optionsBuilder.Configure(configure);
        return AddCore(services, optionsBuilder);
    }

    /// <summary>
    /// Registers the outbox core, binding <see cref="OutboxOptions"/> from configuration
    /// (e.g. <c>configuration.GetSection("Outbox")</c>), then applying <paramref name="configure"/>.
    /// </summary>
    public static IOutboxNetBuilder AddOutboxNet(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<OutboxOptions>? configure = null)
    {
        var optionsBuilder = services.AddOptions<OutboxOptions>().Bind(configuration);
        if (configure is not null)
            optionsBuilder.Configure(configure);
        return AddCore(services, optionsBuilder);
    }

    private static IOutboxNetBuilder AddCore(IServiceCollection services, OptionsBuilder<OutboxOptions> optionsBuilder)
    {
        optionsBuilder.ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());

        services.AddSingleton<IMessageSerializer, JsonMessageSerializer>();
        // Default accessor returns null for both fields; override with UseHttpContextAccessor().
        services.AddScoped<IOutboxContextAccessor, NullOutboxContextAccessor>();
        // Default no-op reader; replaced when UseSqlServerContext / UseDirectSqlServer /
        // UseConfigWebhooks is called. Prevents startup crash if no store is registered.
        services.AddSingleton<ISubscriptionReader, NullSubscriptionReader>();
        // Push signal: singleton channel that lets publishers wake the processor immediately,
        // eliminating polling-interval latency for the first message after an idle period.
        services.AddSingleton<IOutboxSignal, ChannelOutboxSignal>();
        services.AddScoped<Dispatch.OutboxPublishTracker>();
        services.AddScoped(sp => new Dispatch.OutboxPublishCoordinator(
            sp.GetRequiredService<IOptions<OutboxOptions>>(),
            sp.GetRequiredService<IOutboxSignal>(),
            sp.GetRequiredService<Dispatch.OutboxPublishTracker>()));

        return new OutboxNetBuilder(services);
    }

    /// <summary>
    /// Replaces the default null context accessor with one that resolves TenantId and UserId
    /// from the current HTTP request's claims principal.
    /// </summary>
    public static IOutboxNetBuilder UseHttpContextAccessor(
        this IOutboxNetBuilder builder,
        Action<OutboxContextOptions>? configure = null)
    {
        var opts = new OutboxContextOptions();
        configure?.Invoke(opts);

        builder.Services.Configure<OutboxContextOptions>(o =>
        {
            o.TenantIdClaimType = opts.TenantIdClaimType;
            o.UserIdClaimType = opts.UserIdClaimType;
        });

        builder.Services.AddHttpContextAccessor();
        // Replaces the NullOutboxContextAccessor registered in AddOutboxNet.
        builder.Services.AddScoped<IOutboxContextAccessor, HttpContextOutboxContextAccessor>();

        return builder;
    }

    /// <summary>
    /// Registers a config-driven <see cref="ISubscriptionReader"/> that routes messages to
    /// webhook endpoints defined in <c>appsettings.json</c> under <c>Outbox:Webhooks</c>.
    /// Replaces any previously registered <see cref="ISubscriptionReader"/> / <see cref="ISubscriptionStore"/>
    /// (e.g. the EF Core one).
    /// </summary>
    /// <param name="builder">The outbox builder.</param>
    /// <param name="configuration">The application's <see cref="IConfiguration"/> root.</param>
    /// <param name="sectionName">Config section path; defaults to <c>"Outbox:Webhooks"</c>.</param>
    public static IOutboxNetBuilder UseConfigWebhooks(
        this IOutboxNetBuilder builder,
        IConfiguration configuration,
        string sectionName = WebhookOptions.SectionName)
    {
        builder.Services.Configure<WebhookOptions>(configuration.GetSection(sectionName));
        ReplaceSubscriptionReader<ConfigSubscriptionStore>(builder.Services);
        return builder;
    }

    /// <summary>
    /// Registers a config-driven <see cref="ISubscriptionReader"/> configured via a callback.
    /// Replaces any previously registered <see cref="ISubscriptionReader"/> / <see cref="ISubscriptionStore"/>.
    /// </summary>
    public static IOutboxNetBuilder UseConfigWebhooks(
        this IOutboxNetBuilder builder,
        Action<WebhookOptions> configure)
    {
        var opts = new WebhookOptions();
        configure(opts);

        builder.Services.Configure<WebhookOptions>(o =>
        {
            o.Mode = opts.Mode;
            o.Global = opts.Global;
            o.Tenants = opts.Tenants;
        });

        ReplaceSubscriptionReader<ConfigSubscriptionStore>(builder.Services);
        return builder;
    }

    /// <summary>
    /// Registers <see cref="ConfigurationTenantSecretRetriever"/> as <see cref="ITenantSecretRetriever"/>.
    /// Secrets are read from <see cref="IConfiguration"/> using a key pattern such as
    /// <c>"Outbox:Secrets:{tenantId}:WebhookSecret"</c>. When Azure Key Vault (or any other
    /// <see cref="IConfiguration"/> provider) is configured, secrets are transparently resolved
    /// from that store at delivery time without storing them in the database.
    /// </summary>
    /// <param name="builder">The outbox builder.</param>
    /// <param name="configure">Optional callback to customise <see cref="TenantSecretOptions"/>.</param>
    public static IOutboxNetBuilder UseTenantSecretRetriever(
        this IOutboxNetBuilder builder,
        Action<TenantSecretOptions>? configure = null)
    {
        var opts = new TenantSecretOptions();
        configure?.Invoke(opts);

        builder.Services.Configure<TenantSecretOptions>(o =>
        {
            o.KeyPattern = opts.KeyPattern;
            o.SecretCacheTtl = opts.SecretCacheTtl;
        });
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<ITenantSecretRetriever, ConfigurationTenantSecretRetriever>();

        return builder;
    }

    /// <summary>
    /// Registers a custom <typeparamref name="TRetriever"/> as <see cref="ITenantSecretRetriever"/>.
    /// </summary>
    public static IOutboxNetBuilder UseTenantSecretRetriever<TRetriever>(
        this IOutboxNetBuilder builder)
        where TRetriever : class, ITenantSecretRetriever
    {
        builder.Services.AddScoped<ITenantSecretRetriever, TRetriever>();
        return builder;
    }

    /// <summary>
    /// For storage providers: registers <typeparamref name="TStore"/> as the database-backed
    /// <see cref="ISubscriptionStore"/> and, unless <c>UseConfigWebhooks</c> was already called,
    /// as the <see cref="ISubscriptionReader"/> the processor routes with. Together with
    /// <c>UseConfigWebhooks</c> removing earlier readers, this makes the call order irrelevant:
    /// config webhooks always win when configured.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static void AddDatabaseSubscriptions<TStore>(IServiceCollection services)
        where TStore : class, ISubscriptionStore
    {
        services.AddScoped<TStore>();
        services.AddScoped<ISubscriptionStore>(sp => sp.GetRequiredService<TStore>());
        var configChosen = services.Any(d => d.ServiceType == typeof(ISubscriptionReader)
                                          && d.ImplementationType == typeof(ConfigSubscriptionStore));
        if (!configChosen)
            services.AddScoped<ISubscriptionReader>(sp => sp.GetRequiredService<TStore>());
    }

    // Removes any existing ISubscriptionReader / ISubscriptionStore registrations and adds the
    // config-based reader. Storage providers registered afterwards skip their reader (see
    // AddDatabaseSubscriptions), so call order between UseConfigWebhooks and the storage call
    // does not matter.
    // ConfigSubscriptionStore is registered as singleton: it reads from IOptions<WebhookOptions>
    // (itself a singleton) and has no per-request state.
    private static void ReplaceSubscriptionReader<TStore>(IServiceCollection services)
        where TStore : class, ISubscriptionReader
    {
        var existingStore = services.FirstOrDefault(d => d.ServiceType == typeof(ISubscriptionStore));
        if (existingStore is not null) services.Remove(existingStore);

        var existingReader = services.FirstOrDefault(d => d.ServiceType == typeof(ISubscriptionReader));
        if (existingReader is not null) services.Remove(existingReader);

        services.AddSingleton<ISubscriptionReader, TStore>();
    }
}
