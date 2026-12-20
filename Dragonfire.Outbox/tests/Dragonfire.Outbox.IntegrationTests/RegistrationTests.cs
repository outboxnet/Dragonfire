using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.EntityFrameworkCore.Extensions;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Sqlite;
using Dragonfire.Outbox.Subscriptions;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

public class RegistrationTests
{
    private static void Config(WebhookOptions w)
    {
        w.Mode = WebhookMode.Global;
        w.Global = new WebhookEndpointConfig { Url = "https://x.test", Secret = "s" };
    }

    private static Type ReaderType(Action<IOutboxNetBuilder> wire)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDb>(o => o.UseSqlServer("Server=.;Database=unused"));
        wire(services.AddOutboxNet());
        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ISubscriptionReader>().GetType();
    }

    [Fact]
    public void ConfigWebhooks_Win_RegardlessOfCallOrder_SqlServer()
    {
        ReaderType(b => b.UseSqlServerContext<AppDb>("Server=.;Database=unused").UseConfigWebhooks(Config))
            .Should().Be(typeof(ConfigSubscriptionStore));
        ReaderType(b => b.UseConfigWebhooks(Config).UseSqlServerContext<AppDb>("Server=.;Database=unused"))
            .Should().Be(typeof(ConfigSubscriptionStore), "registering storage after config must not silently switch to DB subscriptions");
    }

    [Fact]
    public void ConfigWebhooks_Win_RegardlessOfCallOrder_Sqlite()
    {
        ReaderType(b => b.UseConfigWebhooks(Config).UseSqlite("Data Source=unused.db"))
            .Should().Be(typeof(ConfigSubscriptionStore));
    }

    [Fact]
    public void WithoutConfigWebhooks_DatabaseSubscriptionsAreUsed()
    {
        ReaderType(b => b.UseSqlServerContext<AppDb>("Server=.;Database=unused"))
            .Name.Should().Be("EfCoreSubscriptionStore");
    }
}
