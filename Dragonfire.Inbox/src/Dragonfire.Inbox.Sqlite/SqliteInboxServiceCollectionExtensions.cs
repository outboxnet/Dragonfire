using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Publishing;

namespace Dragonfire.Inbox.Sqlite;

public static class SqliteInboxServiceCollectionExtensions
{
    /// <summary>
    /// Stores inbox messages and handler attempts in SQLite (ADO.NET, no EF model). The schema
    /// is created on first use (<see cref="SqliteInboxOptions.AutoCreateSchema"/>), WAL mode is
    /// enabled, and SQLITE_BUSY/LOCKED are retried. Supports the full pipeline: atomic
    /// multi-event receipt with per-event dedup, ordered dispatch, per-handler attempts,
    /// retries and dead-lettering.
    /// <para>
    /// Single writer: correct with several dispatchers, but it does not scale horizontally —
    /// use SQL Server for multi-node deployments. Local files only.
    /// </para>
    /// <code>
    /// services.AddInboxNet().UseSqlite("Data Source=inbox.db");
    /// </code>
    /// </summary>
    public static IInboxNetBuilder UseSqlite(
        this IInboxNetBuilder builder,
        string connectionString,
        Action<SqliteInboxOptions>? configure = null)
    {
        var options = new SqliteInboxOptions();
        configure?.Invoke(options);

        builder.Services.TryAddSingleton(sp => new SqliteInboxDatabase(
            connectionString, options, sp.GetRequiredService<ILogger<SqliteInboxDatabase>>()));
        builder.Services.TryAddSingleton<SqliteInboxStore>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxStore>(sp => sp.GetRequiredService<SqliteInboxStore>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxHandlerAttemptStore>(sp => sp.GetRequiredService<SqliteInboxStore>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IInboxAdminStore>(sp => sp.GetRequiredService<SqliteInboxStore>()));
        builder.Services.Replace(ServiceDescriptor.Scoped<IInboxPublisher, InboxPublisher>());
        return builder;
    }

    /// <summary>
    /// Creates the SQLite inbox tables/indexes now (idempotent) and enables WAL. Use it at
    /// startup when <see cref="SqliteInboxOptions.AutoCreateSchema"/> is off, or to fail fast
    /// on a bad path before the first webhook arrives. If the application also creates its own
    /// tables with EF Core <c>EnsureCreated</c> on the same file, call that first —
    /// <c>EnsureCreated</c> is a no-op on a non-empty database.
    /// </summary>
    public static Task EnsureInboxSqliteSchemaAsync(this IServiceProvider services, CancellationToken ct = default) =>
        services.GetRequiredService<SqliteInboxDatabase>().EnsureSchemaAsync(ct);
}
