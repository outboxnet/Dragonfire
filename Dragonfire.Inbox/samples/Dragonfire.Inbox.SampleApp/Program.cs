using Microsoft.EntityFrameworkCore;
using Dragonfire.Inbox.AspNetCore;
using Dragonfire.Inbox.EntityFrameworkCore;
using Dragonfire.Inbox.EntityFrameworkCore.Extensions;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Processor.Extensions;
using Dragonfire.Inbox.Providers.Extensions;
using Dragonfire.Inbox.SampleApp.Handlers;
using Dragonfire.Inbox.SampleApp.Middleware;
using Dragonfire.Inbox.SampleApp.Providers.Acme;

var builder = WebApplication.CreateBuilder(args);

// Every inbox option (incl. handler execution mode, per-handler overrides, retry, processor
// and purge settings) is bound from the "Inbox" section and validated at startup.
var inboxSection = builder.Configuration.GetSection("Inbox");
var useInMemory = string.Equals(inboxSection["Storage"], "InMemory", StringComparison.OrdinalIgnoreCase);

var inbox = builder.Services.AddInboxNet(inboxSection);

if (useInMemory)
{
    // Runs the whole sample without SQL Server (data is lost on restart).
    inbox.UseInMemoryStorage();
}
else
{
    var connectionString = builder.Configuration.GetConnectionString("Default")
        ?? throw new InvalidOperationException("ConnectionStrings:Default is required (or set Inbox:Storage=InMemory).");
    inbox.UseSqlServer(connectionString);
}

inbox
    .AddBackgroundDispatcher()
    .AddPurgeJob()

    // ── Providers ────────────────────────────────────────────────────────────
    .AddStripeProvider(o => o.SigningSecret = builder.Configuration["Webhooks:Stripe:SigningSecret"] ?? "whsec_replace_me")
    .AddGitHubProvider(o => o.Secret = builder.Configuration["Webhooks:GitHub:Secret"] ?? "replace_me")
    // Validator + mapper split; the mapper splits multi-event bodies into individual messages.
    .AddProvider<AcmeSignatureValidator, AcmePayloadMapper>("acme")

    // ── Global middleware (outermost first, runs in each handler's own DI scope) ─
    .UseMiddleware<CorrelationLoggingMiddleware>()
    .UseMiddleware<TenantMiddleware>()

    // ── 1. Simple class handler: every event from every provider ───────────────
    .AddHandler<LoggingInboxHandler>(h => h.WithName("audit.log-everything"))

    // ── 2. Typed handler (payload deserialized for it; identity from [InboxHandler]) ─
    .AddTypedHandler<StripeInvoicePaidHandler>(h => h
        .ForProvider("stripe").ForEvent("invoice.paid")
        .WithTimeout(TimeSpan.FromSeconds(30)))

    // ── 3. Simple lambda handlers — several for the same event, each tracked on its own
    .Handle("stripe", "invoice.paid", (msg, ct) =>
    {
        Console.WriteLine($"[analytics] revenue event {msg.ProviderEventId}");
        return Task.CompletedTask;
    }, h => h.WithName("analytics.revenue").WithMaxConcurrency(2))
    .Handle<StripeEvent<StripeInvoice>>("stripe", "invoice.paid", async (evt, ctx, ct) =>
    {
        var logger = ctx.Services.GetRequiredService<ILogger<Program>>();
        await Task.Delay(5, ct);
        logger.LogInformation("[crm] customer {Customer} paid", evt.Data?.Object?.Customer);
    }, h => h
        .WithName("crm.customer-paid")
        // Per-handler middleware + filter: only Stripe Connect accounts we manage.
        .Where(m => m.TenantId is null || m.TenantId.StartsWith("acct_", StringComparison.Ordinal))
        .Use(async (ctx, next) =>
        {
            ctx.Items["source"] = "crm";
            await next(ctx);
        }))

    // ── 4. GitHub: wildcard pattern (pull_request, pull_request_review, ...) ──
    .Handle("github", "pull_request*", (msg, ct) =>
    {
        Console.WriteLine($"[github] {msg.EventType} on {msg.EntityId}");
        return Task.CompletedTask;
    }, h => h.WithName("github.pull-requests"))

    // ── 5. Attribute-routed handlers ([InboxEvent]) for multi-event Acme webhooks:
    //       fulfilment + notifications (independent retries) + opt-in batch audit ─
    .AddHandlersFromAssembly(typeof(Program).Assembly);

builder.Services.AddControllers();

// Inbox health: degraded on dead letters / backlog older than 5 min, unhealthy past 30 min.
builder.Services.AddHealthChecks().AddInbox();

var app = builder.Build();

if (!useInMemory)
{
    // Ensure inbox tables exist. Demo-only — in production, use migrations
    // (dotnet ef migrations add … --context InboxDbContext).
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
    await db.Database.EnsureCreatedAsync();
}

app.MapHealthChecks("/health");

// Liveness probe.
app.MapGet("/", () => Results.Ok(new { service = "Dragonfire.Inbox.SampleApp", status = "ok", storage = useInMemory ? "in-memory" : "sql-server" }));

// POST /webhooks/{providerKey} — /webhooks/stripe, /webhooks/github, /webhooks/acme.
app.MapInboxWebhooks();

// GET /inbox/stats, /inbox/messages, /inbox/dead-letters, /inbox/messages/{id};
// POST /inbox/messages/{id}/requeue, /inbox/requeue — operator API (see InboxController).
app.MapControllers();

app.Run();

public partial class Program;
