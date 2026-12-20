using System.ComponentModel.DataAnnotations;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.FullSample.Infrastructure;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.FullSample.Models;

public sealed record TargetInfo(Guid SubscriptionId, string Kind, string Name, string EventType, int MaxRetries, TimeSpan Timeout, int? MaxConcurrency);

public sealed class DashboardViewModel
{
    public required OutboxPublishMode PublishMode { get; init; }
    public required OutboxDispatchMode DispatchMode { get; init; }
    public required OutboxStatistics Stats { get; init; }
    public required IReadOnlyList<TargetInfo> Targets { get; init; }
    public required IReadOnlyList<ActivityEntry> Activity { get; init; }
    public required string HealthStatus { get; init; }
    public required string? Tenant { get; init; }
}

public sealed class OrderRow
{
    public required Order Order { get; init; }
    public OrderSummary? Summary { get; init; }
}

public enum PublishPath
{
    [Display(Name = "Automatic capture: entity raises the event, SaveChanges writes it")]
    Automatic,
    [Display(Name = "Explicit: OutboxUnitOfWork + PublishAsync")]
    Explicit
}

public sealed class CreateOrderInput
{
    [Required, StringLength(100)]
    public string Customer { get; set; } = "";

    [Range(0.01, 1_000_000)]
    public decimal Total { get; set; } = 42;

    public PublishPath Path { get; set; } = PublishPath.Automatic;

    /// <summary>Call IOutboxDispatcher right after commit instead of leaving it to the processor.</summary>
    public bool DispatchNow { get; set; }
}

public sealed class OrderDetailsViewModel
{
    public required Order Order { get; init; }
    public OrderSummary? Summary { get; init; }
    public required IReadOnlyList<MessageWithAttempts> Messages { get; init; }
    public required IReadOnlyDictionary<Guid, string> TargetNames { get; init; }
}

public sealed record MessageWithAttempts(OutboxMessage Message, IReadOnlyList<DeliveryAttempt> Attempts);

public sealed class ReserveStockInput
{
    /// <summary>One "SKU quantity" per line, e.g. "A-100 2".</summary>
    [Required]
    public string Lines { get; set; } = "WIDGET 2\nWIDGET 1\nGADGET 5";

    public bool DispatchNow { get; set; }
}

public sealed class OutboxIndexViewModel
{
    public required OutboxStatistics Stats { get; init; }
    public MessageStatus? Status { get; init; }
    public required IReadOnlyList<OutboxMessage> Messages { get; init; }
    public bool Live { get; init; }
}

public sealed class OutboxDetailsViewModel
{
    public required OutboxMessage Message { get; init; }
    public required IReadOnlyList<DeliveryAttempt> Attempts { get; init; }
    public required IReadOnlyList<TargetInfo> Targets { get; init; }
}

public sealed class DispatchSummary
{
    public static string Describe(IReadOnlyList<OutboxDispatchResult> results) =>
        results.Count == 0
            ? "Nothing to dispatch."
            : string.Join("; ", results.Select(r =>
                $"{r.MessageId.ToString()[..8]}: {(r.Acquired ? "dispatched inline" : "not acquired (processor has it / waiting for predecessor)")}, now {r.Status}"));
}
