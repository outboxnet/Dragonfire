using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Options;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class OptionsTests
{
    [Fact]
    public void Options_bind_from_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Inbox:BatchSize"] = "25",
            ["Inbox:SchemaName"] = "webhooks",
            ["Inbox:CapturedHeaders:0"] = "X-Tenant",
            ["Inbox:Handlers:ExecutionMode"] = "Parallel",
            ["Inbox:Handlers:MaxDegreeOfParallelism"] = "8",
            ["Inbox:Handlers:DefaultTimeout"] = "00:00:30",
            ["Inbox:Handlers:Handlers:billing:MaxRetries"] = "9",
            ["Inbox:Handlers:Handlers:billing:Enabled"] = "false",
            ["Inbox:Retry:MaxRetries"] = "3",
            ["Inbox:Processor:HotPathBatchSize"] = "64",
            ["Inbox:Purge:RetainProcessed"] = "2.00:00:00",
        }).Build();

        using var sp = new ServiceCollection().AddLogging().AddInboxNet(config.GetSection("Inbox")).Services.BuildServiceProvider();

        var inbox = sp.GetRequiredService<IOptions<InboxOptions>>().Value;
        inbox.BatchSize.Should().Be(25);
        inbox.SchemaName.Should().Be("webhooks");
        inbox.CapturedHeaders.Should().Equal("X-Tenant");

        var handlers = sp.GetRequiredService<IOptions<InboxHandlerOptions>>().Value;
        handlers.ExecutionMode.Should().Be(InboxHandlerExecutionMode.Parallel);
        handlers.MaxDegreeOfParallelism.Should().Be(8);
        handlers.DefaultTimeout.Should().Be(TimeSpan.FromSeconds(30));
        handlers.Handlers["BILLING"].MaxRetries.Should().Be(9);
        handlers.Handlers["billing"].Enabled.Should().BeFalse();

        sp.GetRequiredService<IOptions<InboxRetryPolicyOptions>>().Value.MaxRetries.Should().Be(3);
        sp.GetRequiredService<IOptions<InboxProcessorOptions>>().Value.HotPathBatchSize.Should().Be(64);
        sp.GetRequiredService<IOptions<InboxPurgeOptions>>().Value.RetainProcessed.Should().Be(TimeSpan.FromDays(2));
    }

    [Theory]
    [InlineData("inbox]; DROP TABLE x;--")]
    [InlineData("")]
    public void Unsafe_schema_name_is_rejected(string schema)
    {
        using var sp = new ServiceCollection().AddLogging().AddInboxNet(o => o.SchemaName = schema).Services.BuildServiceProvider();
        var act = () => sp.GetRequiredService<IOptions<InboxOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*SchemaName*");
    }

    [Fact]
    public void Invalid_handler_options_are_rejected()
    {
        using var sp = new ServiceCollection().AddLogging().AddInboxNet()
            .ConfigureHandlers(o => o.MaxDegreeOfParallelism = 0).Services.BuildServiceProvider();
        var act = () => sp.GetRequiredService<IOptions<InboxHandlerOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*MaxDegreeOfParallelism*");
    }

    [Fact]
    public void Duplicate_handler_names_for_overlapping_events_are_rejected()
    {
        using var sp = new ServiceCollection().AddLogging().AddInboxNet()
            .AddHandler<HandlerA>(h => h.ForProvider("stripe").ForEvent("invoice.*"))
            .AddHandler<HandlerA>(h => h.ForProvider("stripe").ForEvent("invoice.paid"))
            .Services.BuildServiceProvider();

        var act = () => sp.GetRequiredService<IOptions<InboxHandlerOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*registered more than once*");
        var registry = () => sp.GetRequiredService<IInboxHandlerRegistry>();
        registry.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Same_handler_for_disjoint_events_is_allowed()
    {
        using var sp = new ServiceCollection().AddLogging().AddInboxNet()
            .AddHandler<HandlerA>(h => h.ForProvider("stripe").ForEvent("invoice.paid"))
            .AddHandler<HandlerA>(h => h.ForProvider("github").ForEvent("push"))
            .Services.BuildServiceProvider();

        sp.GetRequiredService<IOptions<InboxHandlerOptions>>().Value.Should().NotBeNull();
        sp.GetRequiredService<IInboxHandlerRegistry>().All.Should().HaveCount(2);
    }

    [Fact]
    public async Task Invalid_configuration_fails_host_startup()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddInboxNet(o => o.BatchSize = 0);
        using var host = builder.Build();

        var act = () => host.StartAsync();
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*BatchSize*");
    }
}
