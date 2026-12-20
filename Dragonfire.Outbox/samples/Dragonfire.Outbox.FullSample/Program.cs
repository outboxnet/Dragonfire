using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Dragonfire.Outbox.Connectors.Webhook.Extensions;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore.Extensions;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.FullSample;
using Dragonfire.Outbox.FullSample.Infrastructure;
using Dragonfire.Outbox.Handlers;
using Dragonfire.Outbox.Health;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Processor.Extensions;

var builder = WebApplication.CreateBuilder(args);
var cs = builder.Configuration.GetConnectionString("Default")!;
var outboxSection = builder.Configuration.GetSection("Outbox");
var publishMode = outboxSection.GetValue("PublishMode", OutboxPublishMode.AutomaticCapture);
var dispatchMode = outboxSection.GetValue("DispatchMode", OutboxDispatchMode.Background);

builder.Services.AddControllersWithViews();
builder.Services.AddHttpContextAccessor();

// ── 1. Your DbContext + the outbox interceptor (automatic capture, post-commit wake-ups) ──
builder.Services.AddDbContext<ShopDb>((sp, o) => o
    .UseSqlServer(cs, sql => sql.EnableRetryOnFailure())
    .UseOutbox(sp));

// ── 2. The outbox ─────────────────────────────────────────────────────────────────────
builder.Services
    .AddOutboxNet(outboxSection)                                         // OutboxOptions from config, validated at startup
    .UseSqlServerContext<ShopDb>(cs, o => o.PublishMode = publishMode)   // Explicit | AutomaticCapture
    // Target 1: webhooks (pointed at this app's own receiver, WebhooksController).
    .UseConfigWebhooks(builder.Configuration)
    .AddWebhookDelivery(w =>
    {
        w.Retry.MaxRetries = 8;
        w.Retry.BaseDelay = TimeSpan.FromSeconds(2);
        w.Retry.MaxDelay = TimeSpan.FromMinutes(2);
        w.BlockPrivateNetworks = !builder.Environment.IsDevelopment();     // SSRF guard outside dev
    })
    // Target 2: in-process handlers + composable middleware (outermost first).
    .AddHandlers(h => h
        .AddHandlersFromAssembly(typeof(Program).Assembly, (type, o) =>
        {
            if (type == typeof(ConfirmationEmailSender)) { o.Name = "email.confirmation"; o.MaxConcurrency = 8; o.MaxRetries = 10; }
            if (type == typeof(FraudCheck)) o.Name = "fraud.check";
        })
        .AddRawHandler<AuditTrail>("*", o => o.Name = "audit")
        .Use<ActivityFeedMiddleware>()
        .Use<LoggingScopeMiddleware>()
        .Use<TimingMiddleware>())
    // Runner: background processor (always the safety net) + IOutboxDispatcher for explicit dispatch.
    .AddBackgroundProcessor(p => p.ColdPollingInterval = TimeSpan.FromMilliseconds(500));

// Demo tenancy from a cookie (replaces the default null accessor). Real apps: UseHttpContextAccessor(claims).
builder.Services.AddScoped<IOutboxContextAccessor, CookieTenantAccessor>();

builder.Services.AddSingleton<SentEmails>();
builder.Services.AddSingleton<ActivityFeed>();
builder.Services.AddSingleton<WebhookInbox>();
builder.Services.AddScoped(sp => new TargetCatalog(sp.GetService<IOutboxInProcessDispatcher>(), sp.GetRequiredService<ISubscriptionReader>()));
builder.Services.AddHealthChecks().AddOutbox(o => { o.MaxPendingAge = TimeSpan.FromMinutes(2); o.MaxDeadLettered = 100; });

var app = builder.Build();

await EnsureDatabaseAsync(app.Services);

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Home/Error");

app.UseRouting();

// Explicit dispatch mode: run everything a request published before the response completes.
if (dispatchMode == OutboxDispatchMode.Explicit)
    app.UseOutboxDispatch();

app.MapHealthChecks("/health");
app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");

app.Run();

static async Task EnsureDatabaseAsync(IServiceProvider services)
{
    // Demo convenience. In production apply OutboxDbContext migrations (or the SQL script) in your pipeline.
    await using var scope = services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OutboxDbContext>().Database.EnsureCreatedAsync();
    var shop = scope.ServiceProvider.GetRequiredService<ShopDb>();
    try { await shop.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(); }
    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 2714) { /* tables exist */ }
}

public partial class Program;
