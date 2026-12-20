using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.EntityFrameworkCore.Stores;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.EntityFrameworkCore.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the EF Core / SQL Server stores and the publisher for <typeparamref name="TDbContext"/>.
    /// <para>
    /// Pick how events are written with <see cref="EfCoreSqlServerOptions.PublishMode"/>:
    /// <list type="bullet">
    ///   <item><see cref="OutboxPublishMode.Explicit"/> (default): <c>PublishAsync</c> inside your transaction.</item>
    ///   <item><see cref="OutboxPublishMode.AutomaticCapture"/>: entities raise events / <c>PublishAsync</c>
    ///   queues them, and your own <c>SaveChanges</c> writes them. No transaction code.</item>
    /// </list>
    /// </para>
    /// </summary>
    public static IOutboxNetBuilder UseSqlServerContext<TDbContext>(
        this IOutboxNetBuilder builder,
        string connectionString,
        Action<EfCoreSqlServerOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var sqlOptions = new EfCoreSqlServerOptions();
        configure?.Invoke(sqlOptions);

        builder.Services.AddDbContext<OutboxDbContext>((sp, options) =>
        {
            options.UseSqlServer(connectionString, sql =>
            {
                if (sqlOptions.MigrationsAssembly is not null)
                    sql.MigrationsAssembly(sqlOptions.MigrationsAssembly);
                sqlOptions.ConfigureSqlServer?.Invoke(sql);
            });
        });
        // Honour OutboxOptions.SchemaName for the outbox's own context.
        builder.Services.AddScoped(sp => new OutboxDbContext(
            sp.GetRequiredService<DbContextOptions<OutboxDbContext>>(),
            sp.GetRequiredService<IOptions<OutboxOptions>>().Value.SchemaName));

        builder.Services.AddScoped<EfCoreOutboxStore>();
        builder.Services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<EfCoreOutboxStore>());
        builder.Services.AddScoped<IOutboxAdminStore>(sp => sp.GetRequiredService<EfCoreOutboxStore>());
        Dragonfire.Outbox.Extensions.ServiceCollectionExtensions.AddDatabaseSubscriptions<EfCoreSubscriptionStore>(builder.Services);
        builder.Services.AddScoped<IDeliveryAttemptStore, EfCoreDeliveryAttemptStore>();
        builder.Services.AddScoped<OutboxUnitOfWork<TDbContext>>();

        if (sqlOptions.PublishMode == OutboxPublishMode.AutomaticCapture)
            builder.Services.AddScoped<IOutboxPublisher, EfCoreCapturingPublisher<TDbContext>>();
        else
            builder.Services.AddScoped<IOutboxPublisher, EfCoreOutboxPublisher<TDbContext>>();

        return builder;
    }
}

public class EfCoreSqlServerOptions
{
    public string? MigrationsAssembly { get; set; }

    /// <summary>How application code writes events. Default: <see cref="OutboxPublishMode.Explicit"/>.</summary>
    public OutboxPublishMode PublishMode { get; set; } = OutboxPublishMode.Explicit;

    /// <summary>Extra SQL Server provider configuration for the outbox's own DbContext (e.g. command timeout).</summary>
    public Action<Microsoft.EntityFrameworkCore.Infrastructure.SqlServerDbContextOptionsBuilder>? ConfigureSqlServer { get; set; }
}
