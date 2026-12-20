using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.Signals;
using Dragonfire.Outbox.SqlServer.Stores;

namespace Dragonfire.Outbox.SqlServer;

/// <summary>
/// Inserts outbox rows on the caller's <see cref="Microsoft.Data.SqlClient.SqlConnection"/> /
/// <see cref="Microsoft.Data.SqlClient.SqlTransaction"/> (from <see cref="ISqlTransactionAccessor"/>).
/// For post-commit wake-ups call <see cref="OutboxCommitSignals.Track"/> after BeginTransaction and
/// <see cref="OutboxCommitSignals.CommitAsync"/> to commit.
/// </summary>
internal sealed class DirectSqlOutboxPublisher : IOutboxPublisher
{
    private readonly ISqlTransactionAccessor _transactionAccessor;
    private readonly IMessageSerializer _serializer;
    private readonly IOutboxContextAccessor _contextAccessor;
    private readonly OutboxPublishCoordinator _coordinator;
    private readonly OutboxOptions _options;
    private readonly ILogger<DirectSqlOutboxPublisher> _logger;

    public DirectSqlOutboxPublisher(
        ISqlTransactionAccessor transactionAccessor,
        IMessageSerializer serializer,
        IOutboxContextAccessor contextAccessor,
        OutboxPublishCoordinator coordinator,
        IOptions<OutboxOptions> options,
        ILogger<DirectSqlOutboxPublisher> logger)
    {
        _transactionAccessor = transactionAccessor;
        _serializer = serializer;
        _contextAccessor = contextAccessor;
        _coordinator = coordinator;
        _options = options.Value;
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

        var connection = _transactionAccessor.Connection;
        var transaction = _transactionAccessor.Transaction
            ?? throw new InvalidOperationException("ISqlTransactionAccessor.Transaction is null: outbox rows must be written inside the caller's transaction.");

        var messages = new List<OutboxMessage>(events.Count);
        foreach (var e in events)
        {
            var m = OutboxMessageFactory.Create(e, _serializer, _contextAccessor);
            _coordinator.Prepare(m);
            messages.Add(m);
        }

        foreach (var chunk in messages.Chunk(OutboxInsertCommand.MaxRowsPerCommand))
        {
            await using var command = OutboxInsertCommand.Build(connection, transaction, _options.SchemaName, chunk);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var m in messages)
        {
            OutboxMetrics.MessagesPublished.Add(1, new KeyValuePair<string, object?>("event_type", m.EventType));
            _coordinator.Written(m.Id, transaction);
        }

        _logger.LogDebug("Published {Count} outbox message(s)", messages.Count);
    }
}
