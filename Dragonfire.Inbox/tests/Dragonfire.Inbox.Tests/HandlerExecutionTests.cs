using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Xunit;

namespace Dragonfire.Inbox.Tests;

public class HandlerExecutionTests
{
    private static InboxTestHost Host(FailurePlan plan, Action<IInboxNetBuilder> configure, Action<InboxOptions>? options = null) =>
        InboxTestHost.Create(configure, options, s => s.AddSingleton(plan));

    [Fact]
    public async Task Sequential_handlers_are_retried_independently_and_succeeded_ones_never_rerun()
    {
        var plan = new FailurePlan().Fail("B", 2);
        await using var host = Host(plan, b => b
            .AddHandler<HandlerA>(h => h.ForProvider("p"))
            .AddHandler<HandlerB>(h => h.ForProvider("p"))
            .AddHandler<HandlerC>(h => h.ForProvider("p")));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(1);
        host.Log.Count("B").Should().Be(3);
        host.Log.Count("C").Should().Be(1, "C only runs once B finally succeeded (sequential stop-on-failure)");
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);
        host.Message(id).RetryCount.Should().Be(2);
    }

    [Fact]
    public async Task ContinueOnFailure_runs_later_handlers_despite_an_earlier_failure()
    {
        var plan = new FailurePlan().Fail("A", 1);
        await using var host = Host(plan, b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .AddHandler<HandlerA>(h => h.ForProvider("p"))
            .AddHandler<HandlerB>(h => h.ForProvider("p")));

        await host.PublishAsync("p", "e");
        await host.Processor.ProcessBatchAsync();

        host.Log.Entries.Where(e => e.Length == 1).Should().Equal("A", "B");
        await host.DrainAsync();
        host.Log.Count("A").Should().Be(2);
        host.Log.Count("B").Should().Be(1);
    }

    [Fact]
    public async Task Parallel_mode_runs_handlers_concurrently_with_independent_retries()
    {
        var plan = new FailurePlan().Fail("A", 2).Fail("B", 1);
        await using var host = Host(plan, b => b
            .ConfigureHandlers(o =>
            {
                o.ExecutionMode = InboxHandlerExecutionMode.Parallel;
                o.MaxDegreeOfParallelism = 3;
            })
            .AddHandler<HandlerA>(h => h.ForProvider("p"))
            .AddHandler<HandlerB>(h => h.ForProvider("p"))
            .AddHandler<HandlerC>(h => h.ForProvider("p")));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(3);
        host.Log.Count("B").Should().Be(2);
        host.Log.Count("C").Should().Be(1);
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Exhausted_handler_dead_letters_message_while_others_succeed_once()
    {
        var plan = new FailurePlan().Fail("B", 100);
        await using var host = Host(plan, b => b
            .AddHandler<HandlerA>(h => h.ForProvider("p"))
            .AddHandler<HandlerB>(h => h.ForProvider("p").WithMaxRetries(3))
            .AddHandler<HandlerC>(h => h.ForProvider("p")));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(1);
        host.Log.Count("B").Should().Be(3);
        host.Log.Count("C").Should().Be(1, "a dead-lettered handler does not block the handlers after it");
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
        host.Storage.GetAttempts().Where(a => a.HandlerName.EndsWith("HandlerB")).Select(a => a.Status)
            .Should().Equal(InboxHandlerStatus.Failed, InboxHandlerStatus.Failed, InboxHandlerStatus.DeadLettered);
    }

    [Fact]
    public async Task Permanent_failure_is_not_retried_but_other_handlers_complete()
    {
        await using var host = Host(new FailurePlan().Fail("A", 1), b => b
            .ConfigureHandlers(o => o.ExecutionMode = InboxHandlerExecutionMode.Parallel)
            .AddHandler<PermanentFailureHandler>(h => h.ForProvider("p"))
            .AddHandler<HandlerA>(h => h.ForProvider("p")));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("permanent").Should().Be(1);
        host.Log.Count("A").Should().Be(2, "the transient failure of A is still retried");
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
    }

    [Fact]
    public async Task Unreadable_payload_for_typed_handler_is_a_permanent_failure()
    {
        await using var host = Host(new FailurePlan(), b => b.AddTypedHandler<InvoicePaidHandler>());

        var id = await host.PublishAsync("stripe", "invoice.paid", "{ not json");
        await host.DrainAsync();

        host.Log.Entries.Should().BeEmpty();
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
        var attempt = host.Storage.GetAttempts().Should().ContainSingle().Subject;
        attempt.Status.Should().Be(InboxHandlerStatus.DeadLettered);
        attempt.ErrorMessage.Should().Contain("could not be read as InvoicePaid");
    }

    [Fact]
    public async Task Custom_permanent_classification()
    {
        await using var host = Host(new FailurePlan(), b => b
            .ConfigureHandlers(o => o.IsPermanentFailure = ex => ex is ArgumentException)
            .Handle("p", "e", (m, ct) => throw new ArgumentException("bad input")));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
        host.Storage.GetAttempts().Should().ContainSingle();
    }

    [Fact]
    public async Task Timeout_fails_the_attempt_without_aborting_the_batch()
    {
        var calls = 0;
        await using var host = Host(new FailurePlan(), b => b
            .Handle("p", "slow", async (m, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }, h => h.WithTimeout(TimeSpan.FromMilliseconds(50)))
            .AddHandler<HandlerA>(h => h.ForEvent("fast")));

        var slow = await host.PublishAsync("p", "slow");
        var fast = await host.PublishAsync("p", "fast");
        await host.Processor.ProcessBatchAsync();

        host.Message(fast).Status.Should().Be(InboxMessageStatus.Processed);
        host.Message(slow).Status.Should().Be(InboxMessageStatus.Pending);
        host.Storage.GetAttempts().Single(a => a.InboxMessageId == slow).ErrorMessage.Should().Contain("timed out");

        await host.DrainAsync();
        host.Message(slow).Status.Should().Be(InboxMessageStatus.Processed);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Handler_throwing_OperationCanceledException_is_retried_not_treated_as_shutdown()
    {
        var calls = 0;
        await using var host = Host(new FailurePlan(), b => b
            .Handle("p", "e", (m, ct) =>
                Interlocked.Increment(ref calls) == 1
                    ? throw new TaskCanceledException("HttpClient timeout")
                    : Task.CompletedTask)
            .AddHandler<HandlerA>(h => h.ForEvent("other")));

        var id = await host.PublishAsync("p", "e");
        var other = await host.PublishAsync("p", "other");

        var act = () => host.Processor.ProcessBatchAsync();
        await act.Should().NotThrowAsync();
        host.Message(other).Status.Should().Be(InboxMessageStatus.Processed);

        await host.DrainAsync();
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task RecordAttemptsOnSuccess_false_still_prevents_rerunning_succeeded_handlers()
    {
        var plan = new FailurePlan().Fail("B", 1);
        await using var host = Host(plan,
            b => b.AddHandler<HandlerA>(h => h.ForProvider("p")).AddHandler<HandlerB>(h => h.ForProvider("p")),
            o => o.RecordAttemptsOnSuccess = false);

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(1);
        host.Log.Count("B").Should().Be(2);
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Bulkhead_limits_concurrent_invocations_of_a_handler()
    {
        await using var host = Host(new FailurePlan(),
            b => b.AddHandler<SlowHandler>(h => h.ForProvider("p").WithMaxConcurrency(2)),
            o => o.MaxConcurrentDispatch = 8);

        for (var i = 0; i < 8; i++) await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("slow").Should().Be(8);
        host.Log.MaxConcurrency.Should().BeLessOrEqualTo(2).And.BeGreaterThan(0);
    }

    [Fact]
    public async Task Configuration_overrides_can_disable_or_retune_a_handler()
    {
        var plan = new FailurePlan().Fail("B", 100);
        await using var host = Host(plan, b => b
            .ConfigureHandlers(o =>
            {
                o.Handlers["a"] = new InboxHandlerOverride { Enabled = false };
                o.Handlers["b"] = new InboxHandlerOverride { MaxRetries = 2 };
            })
            .AddHandler<HandlerA>(h => h.ForProvider("p").WithName("a"))
            .AddHandler<HandlerB>(h => h.ForProvider("p").WithName("b").WithMaxRetries(10)));

        var id = await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(0);
        host.Log.Count("B").Should().Be(2);
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
    }

    [Fact]
    public async Task DefaultMaxRetries_applies_when_registration_does_not_set_one()
    {
        var plan = new FailurePlan().Fail("A", 100);
        await using var host = Host(plan, b => b
            .ConfigureHandlers(o => o.DefaultMaxRetries = 4)
            .AddHandler<HandlerA>(h => h.ForProvider("p")));

        await host.PublishAsync("p", "e");
        await host.DrainAsync();

        host.Log.Count("A").Should().Be(4);
    }

    [Fact]
    public async Task Handler_context_exposes_attempt_information()
    {
        var seen = new List<(int Attempt, int Max, bool Last)>();
        await using var host = Host(new FailurePlan(), b => b
            .Handle<InboxMessage>("p", "e", (m, ctx, ct) =>
            {
                lock (seen) seen.Add((ctx.AttemptNumber, ctx.MaxAttempts, ctx.IsLastAttempt));
                return ctx.AttemptNumber < 3 ? throw new InvalidOperationException("again") : Task.CompletedTask;
            }, h => h.WithMaxRetries(3)));

        await host.PublishAsync("p", "e");
        await host.DrainAsync();

        seen.Should().Equal((1, 3, false), (2, 3, false), (3, 3, true));
    }
}
