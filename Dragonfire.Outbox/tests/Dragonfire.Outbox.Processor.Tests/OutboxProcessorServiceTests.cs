using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Processor;
using Xunit;

namespace Dragonfire.Outbox.Processor.Tests;

public class OutboxProcessorServiceTests
{
    private static OutboxProcessorService Create()
    {
        var signal = Substitute.For<IOutboxSignal>();
        signal.Reader.Returns(Channel.CreateUnbounded<Guid>().Reader);
        var processor = Substitute.For<IOutboxProcessor>();
        processor.ProcessBatchAsync(Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<Guid>?>()).Returns(0);
        return new OutboxProcessorService(processor, signal,
            Microsoft.Extensions.Options.Options.Create(new ProcessorOptions { ShutdownGracePeriod = TimeSpan.FromMilliseconds(200) }),
            Microsoft.Extensions.Options.Options.Create(new OutboxOptions()),
            NullLogger<OutboxProcessorService>.Instance);
    }

    [Fact]
    public async Task StartThenStop_CompletesGracefully()
    {
        var service = Create();
        await service.StartAsync(CancellationToken.None);
        var stop = () => service.StopAsync(CancellationToken.None);
        await stop.Should().CompleteWithinAsync(TimeSpan.FromSeconds(5));
        service.Dispose();
    }

    [Fact]
    public async Task StopAfterDispose_IsANoOp()
    {
        // WebApplicationFactory disposes services before stopping the host.
        var service = Create();
        await service.StartAsync(CancellationToken.None);
        service.Dispose();
        var stop = () => service.StopAsync(CancellationToken.None);
        await stop.Should().NotThrowAsync();
        service.Dispose(); // idempotent
    }
}
