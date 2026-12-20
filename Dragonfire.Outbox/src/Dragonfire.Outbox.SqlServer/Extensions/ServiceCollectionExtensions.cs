using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.SqlServer.Stores;

namespace Dragonfire.Outbox.SqlServer.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the direct ADO.NET SQL Server stores and publisher.
    /// Uses raw <see cref="Microsoft.Data.SqlClient.SqlConnection"/> with no EF Core dependency.
    /// The publisher requires an <see cref="ISqlTransactionAccessor"/> registered by the consumer
    /// to participate in the caller's transaction.
    /// </summary>
    public static IOutboxNetBuilder UseDirectSqlServer(
        this IOutboxNetBuilder builder,
        string connectionString)
    {
        builder.Services.Configure<DirectSqlOptions>(o => o.ConnectionString = connectionString);

        builder.Services.AddScoped<DirectSqlOutboxStore>();
        builder.Services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<DirectSqlOutboxStore>());
        builder.Services.AddScoped<IOutboxAdminStore>(sp => sp.GetRequiredService<DirectSqlOutboxStore>());
        Dragonfire.Outbox.Extensions.ServiceCollectionExtensions.AddDatabaseSubscriptions<DirectSqlSubscriptionStore>(builder.Services);
        builder.Services.AddScoped<IDeliveryAttemptStore, DirectSqlDeliveryAttemptStore>();
        builder.Services.AddScoped<IOutboxPublisher, DirectSqlOutboxPublisher>();

        return builder;
    }
}
