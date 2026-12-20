using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Dispatch;

namespace Dragonfire.Outbox.EntityFrameworkCore;

/// <summary>
/// <b>Explicit mode.</b> Inserts outbox rows immediately, enlisted in the caller's active
/// transaction on <typeparamref name="TDbContext"/>. Throws when no transaction is active,
/// because a row written outside the domain transaction would break atomicity.
/// </summary>
internal sealed class EfCoreOutboxPublisher<TDbContext> : IOutboxPublisher where TDbContext : DbContext
{
    private readonly TDbContext _userDbContext;
    private readonly OutboxDbContext _outboxDbContext;
    private readonly IMessageSerializer _serializer;
    private readonly IOutboxContextAccessor _contextAccessor;
    private readonly OutboxPublishCoordinator _coordinator;
    private readonly ILogger<EfCoreOutboxPublisher<TDbContext>> _logger;

    public EfCoreOutboxPublisher(
        TDbContext userDbContext,
        OutboxDbContext outboxDbContext,
        IMessageSerializer serializer,
        IOutboxContextAccessor contextAccessor,
        OutboxPublishCoordinator coordinator,
        ILogger<EfCoreOutboxPublisher<TDbContext>> logger)
    {
        _userDbContext = userDbContext;
        _outboxDbContext = outboxDbContext;
        _serializer = serializer;
        _contextAccessor = contextAccessor;
        _coordinator = coordinator;
        _logger = logger;
    }

    public Task PublishAsync(
        string eventType,
        object payload,
        string? correlationId = null,
        string? entityId = null,
        Dictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
        => PublishManyAsync([new OutboxEnvelope(eventType, payload, correlationId, entityId, headers)], cancellationToken);

    public async Task PublishManyAsync(IReadOnlyList<OutboxEnvelope> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return;

        using var activity = OutboxActivitySource.Source.StartActivity("outbox.publish");
        activity?.SetTag("outbox.message_count", events.Count);

        var transaction = _userDbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Explicit outbox publishing requires an active transaction on " + typeof(TDbContext).Name + ". " +
                "Either wrap the work in Database.BeginTransactionAsync() / OutboxUnitOfWork<" + typeof(TDbContext).Name + ">, " +
                "or register the outbox with PublishMode = AutomaticCapture to have rows written by SaveChanges.");

        // Enlist the OutboxDbContext in the user's transaction so the INSERT is atomic with domain writes.
        var dbConnection = _userDbContext.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();
        if (_outboxDbContext.Database.GetDbConnection() != dbConnection)
            _outboxDbContext.Database.SetDbConnection(dbConnection, contextOwnsConnection: false);
        if (_outboxDbContext.Database.CurrentTransaction?.GetDbTransaction() != dbTransaction)
            await _outboxDbContext.Database.UseTransactionAsync(dbTransaction, cancellationToken);

        var messages = new List<OutboxMessage>(events.Count);
        foreach (var e in events)
        {
            var m = OutboxMessageFactory.Create(e, _serializer, _contextAccessor);
            _coordinator.Prepare(m);
            messages.Add(m);
        }

        _outboxDbContext.OutboxMessages.AddRange(messages);
        try
        {
            await _outboxDbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // Never keep rows tracked: a retried unit of work must not re-insert them.
            foreach (var m in messages)
                _outboxDbContext.Entry(m).State = EntityState.Detached;
        }

        foreach (var m in messages)
        {
            OutboxMetrics.MessagesPublished.Add(1, new KeyValuePair<string, object?>("event_type", m.EventType));
            // Post-commit wake-up (or none in Explicit dispatch mode), and scope tracking.
            _coordinator.Written(m.Id, dbTransaction);
        }

        _logger.LogDebug("Published {Count} outbox message(s)", messages.Count);
    }
}
