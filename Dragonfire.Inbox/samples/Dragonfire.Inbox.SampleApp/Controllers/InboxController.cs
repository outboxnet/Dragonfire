using Microsoft.AspNetCore.Mvc;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.SampleApp.Controllers;

/// <summary>
/// Operator API over <see cref="IInboxAdminStore"/> (works with every storage provider):
/// statistics, recent messages with their per-handler attempts, dead letters and redrive, and
/// the handler registrations the dispatcher knows about. Protect it with authorization in a
/// real deployment.
/// </summary>
[ApiController]
[Route("inbox")]
public sealed class InboxController : ControllerBase
{
    private readonly IInboxAdminStore _admin;

    public InboxController(IInboxAdminStore admin) => _admin = admin;

    /// <summary>GET /inbox/stats — counts by status, backlog age, dead letters.</summary>
    [HttpGet("stats")]
    public async Task<IActionResult> Stats(CancellationToken ct) => Ok(await _admin.GetStatisticsAsync(ct));

    /// <summary>GET /inbox/messages?status=DeadLettered&amp;take=50&amp;before=... — newest first.</summary>
    [HttpGet("messages")]
    public async Task<IActionResult> Recent(
        [FromQuery] InboxMessageStatus? status = null,
        [FromQuery] int take = 50,
        [FromQuery] DateTimeOffset? before = null,
        CancellationToken ct = default)
    {
        var messages = await _admin.GetMessagesAsync(status, Math.Clamp(take, 1, 500), before, ct);
        return Ok(messages.Select(Summary));
    }

    /// <summary>GET /inbox/dead-letters — shortcut for <c>messages?status=DeadLettered</c>.</summary>
    [HttpGet("dead-letters")]
    public Task<IActionResult> DeadLetters([FromQuery] int take = 50, [FromQuery] DateTimeOffset? before = null, CancellationToken ct = default) =>
        Recent(InboxMessageStatus.DeadLettered, take, before, ct);

    [HttpGet("messages/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var message = await _admin.GetMessageAsync(id, ct);
        if (message is null) return NotFound();
        var attempts = await _admin.GetAttemptsAsync(id, ct);
        return Ok(new
        {
            Message = Summary(message),
            Attempts = attempts.Select(a => new
            {
                a.HandlerName, a.AttemptNumber, Status = a.Status.ToString(), a.DurationMs, a.ErrorMessage, a.AttemptedAt
            })
        });
    }

    /// <summary>
    /// POST /inbox/messages/{id}/requeue — redrive one dead-lettered/failed message. Handlers
    /// that already succeeded are not re-run; failed handlers get a fresh retry budget.
    /// </summary>
    [HttpPost("messages/{id:guid}/requeue")]
    public async Task<IActionResult> RequeueOne(Guid id, CancellationToken ct) =>
        await _admin.RequeueAsync(new[] { id }, ct) == 1
            ? Ok(new { Requeued = 1 })
            : Conflict(new { Error = "Message not found or not dead-lettered/failed." });

    /// <summary>POST /inbox/requeue with a JSON array of ids — bulk redrive (atomic).</summary>
    [HttpPost("requeue")]
    public async Task<IActionResult> Requeue([FromBody] Guid[] ids, CancellationToken ct) =>
        Ok(new { Requeued = await _admin.RequeueAsync(ids, ct) });

    [HttpGet("handlers")]
    public IActionResult Handlers([FromServices] IInboxHandlerRegistry registry) =>
        Ok(registry.All.Select(r => new
        {
            r.HandlerName,
            Routes = r.GetSubscriptions().Select(s => s.ToString()),
            r.Order,
            MaxRetries = r.UseDefaultMaxRetries ? (int?)null : r.MaxRetries,
            r.Timeout,
            r.MaxConcurrency,
            Payload = r.PayloadType?.Name,
            HasFilter = r.Filter is not null,
            Middleware = r.Middleware.Count
        }));

    private static object Summary(InboxMessage m) => new
    {
        m.Id, m.ProviderKey, m.EventType, m.ProviderEventId, m.TenantId, m.EntityId,
        Status = m.Status.ToString(), m.RetryCount, m.ReceivedAt, m.ProcessedAt, m.NextRetryAt, m.LastError
    };
}
