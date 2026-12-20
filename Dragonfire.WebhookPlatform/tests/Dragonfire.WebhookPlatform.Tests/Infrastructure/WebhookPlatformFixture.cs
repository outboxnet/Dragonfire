using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Dragonfire.WebhookPlatform.Tests.Infrastructure;

/// <summary>
/// Probes LocalDB once per test run. Tests use <see cref="LocalDbFactAttribute"/> /
/// <see cref="LocalDbTheoryAttribute"/> so they are reported as skipped (not failed) when
/// LocalDB is not installed or unreachable.
/// </summary>
public static class LocalDb
{
    public const string ServerConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=60";

    private static readonly Lazy<string?> _unavailableReason = new(() =>
    {
        try
        {
            using var conn = new SqlConnection(ServerConnectionString + ";Database=master");
            conn.Open();
            return null;
        }
        catch (Exception ex)
        {
            return $"LocalDB (MSSQLLocalDB) is unreachable: {ex.Message}";
        }
    });

    public static bool IsAvailable => _unavailableReason.Value is null;
    public static string? UnavailableReason => _unavailableReason.Value;
}

public sealed class LocalDbFactAttribute : FactAttribute
{
    public LocalDbFactAttribute()
    {
        if (!LocalDb.IsAvailable) Skip = LocalDb.UnavailableReason;
    }
}

public sealed class LocalDbTheoryAttribute : TheoryAttribute
{
    public LocalDbTheoryAttribute()
    {
        if (!LocalDb.IsAvailable) Skip = LocalDb.UnavailableReason;
    }
}

/// <summary>
/// Hosts the sample app in-memory against a fresh LocalDB database (one per test class via
/// <c>IClassFixture</c>), dropped on dispose. The external webhook.site subscription is disabled,
/// the loopback subscription points at the in-memory server, and every outgoing HttpClient
/// (including the outbox webhook deliverer) is routed into the TestServer — so the full
/// outbox → HTTP → inbox loop runs with no real network.
/// </summary>
public sealed class WebhookPlatformFixture : IAsyncLifetime
{
    public const string LoopbackSecret = "loopback-secret-for-tests";
    public const string LoopbackUrl = "http://localhost/webhooks/loopback";

    private WebApplicationFactory<Program>? _factory;

    public string DatabaseName { get; } = "DragonfireWebhookPlatformTests_" + Guid.NewGuid().ToString("N");

    public string ConnectionString =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={DatabaseName};Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=60";

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException(LocalDb.UnavailableReason ?? "Fixture not initialized.");

    public IServiceProvider Services => Factory.Services;

    public Task InitializeAsync()
    {
        if (!LocalDb.IsAvailable) return Task.CompletedTask;

        _factory = new TestAppFactory(this);
        // Force host start (migrations + seeding) up front so test timings aren't skewed.
        _ = _factory.Server;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        try
        {
            await _factory.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
            // WebApplicationFactory disposes the TestServer (and its services) before calling
            // host.StopAsync(); Dragonfire.Outbox's OutboxProcessorService.StopAsync then calls
            // Cancel() on an already-disposed CancellationTokenSource. The background loops are
            // already cancelled by that point, so this is harmless for the tests.
        }
        finally
        {
            await DropDatabaseAsync();
        }
    }

    private async Task DropDatabaseAsync()
    {
        SqlConnection.ClearAllPools();

        await using var conn = new SqlConnection(LocalDb.ServerConnectionString + ";Database=master");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID(N'{DatabaseName}') IS NOT NULL BEGIN " +
            $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            $"DROP DATABASE [{DatabaseName}]; END";
        await cmd.ExecuteNonQueryAsync();
    }

    public HttpClient CreateClient(bool allowAutoRedirect = true) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = allowAutoRedirect });

    /// <summary>Polls <paramref name="probe"/> until it returns non-null or the timeout elapses.</summary>
    public static async Task<T> EventuallyAsync<T>(Func<Task<T?>> probe, TimeSpan timeout, string because)
        where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var value = await probe();
            if (value is not null) return value;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s waiting for: {because}");
            await Task.Delay(200);
        }
    }

    private static readonly Regex TokenRegex = new(
        "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"", RegexOptions.Compiled);

    /// <summary>GETs <paramref name="url"/> and extracts the antiforgery form token (cookie is kept by the client).</summary>
    public static async Task<string> GetAntiforgeryTokenAsync(HttpClient client, string url)
    {
        var html = await client.GetStringAsync(url);
        var match = TokenRegex.Match(html);
        if (!match.Success) throw new InvalidOperationException($"No antiforgery token found on {url}");
        return match.Groups[1].Value;
    }

    private sealed class TestAppFactory(WebhookPlatformFixture fixture) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");

            // UseSetting lands in host configuration, which minimal-hosting Program.cs sees
            // BEFORE it reads ConnectionStrings:Default.
            builder.UseSetting("ConnectionStrings:Default", fixture.ConnectionString);

            // Never call the real webhook.site from tests.
            builder.UseSetting("WebhookPlatform:Subscriptions:0:Enabled", "false");
            builder.UseSetting("WebhookPlatform:Subscriptions:1:Name", "loopback (tests)");
            builder.UseSetting("WebhookPlatform:Subscriptions:1:Url", LoopbackUrl);
            builder.UseSetting("WebhookPlatform:Subscriptions:1:Secret", LoopbackSecret);
            builder.UseSetting("WebhookPlatform:Subscriptions:1:EventType", "*");
            builder.UseSetting("WebhookPlatform:Subscriptions:1:Enabled", "true");
            builder.UseSetting("LoopbackProvider:Secret", LoopbackSecret);
            builder.UseSetting("LoopbackProvider:AcceptLegacySignature", "false");

            builder.ConfigureTestServices(services =>
            {
                // Route every IHttpClientFactory client (the outbox deliverer included) into the
                // in-memory TestServer. Resolved lazily: the handler is only built on the first
                // delivery, long after the server has started.
                services.ConfigureAll<HttpClientFactoryOptions>(o =>
                    o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = Server.CreateHandler()));
            });
        }
    }
}
