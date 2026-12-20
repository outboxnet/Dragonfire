using Dragonfire.Inbox.Attributes;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Tests;

public sealed record InvoicePaid(string InvoiceId, long Amount);

/// <summary>Fails <c>FailTimes</c> times per message (configured per handler name in <see cref="FailurePlan"/>).</summary>
public sealed class FailurePlan
{
    private readonly Dictionary<string, int> _remaining = new();
    private readonly object _gate = new();

    public FailurePlan Fail(string handler, int times)
    {
        lock (_gate) _remaining[handler] = times;
        return this;
    }

    public bool ShouldFail(string handler, Guid messageId)
    {
        lock (_gate)
        {
            var key = handler + "|" + messageId;
            if (!_remaining.TryGetValue(key, out var left))
            {
                left = _remaining.TryGetValue(handler, out var t) ? t : 0;
            }
            if (left <= 0) return false;
            _remaining[key] = left - 1;
            return true;
        }
    }
}

public abstract class RecordingHandler : IInboxHandler
{
    private readonly CallLog _log;
    private readonly FailurePlan? _plan;

    protected RecordingHandler(CallLog log, FailurePlan? plan)
    {
        _log = log;
        _plan = plan;
    }

    protected abstract string Name { get; }

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _log.Add(Name);
        _log.Add(Name + ":" + message.EventType);
        if (_plan?.ShouldFail(Name, message.Id) == true)
            throw new InvalidOperationException(Name + " failed");
        return Task.CompletedTask;
    }
}

public sealed class HandlerA : RecordingHandler
{
    public HandlerA(CallLog log, FailurePlan? plan = null) : base(log, plan) { }
    protected override string Name => "A";
}

public sealed class HandlerB : RecordingHandler
{
    public HandlerB(CallLog log, FailurePlan? plan = null) : base(log, plan) { }
    protected override string Name => "B";
}

public sealed class HandlerC : RecordingHandler
{
    public HandlerC(CallLog log, FailurePlan? plan = null) : base(log, plan) { }
    protected override string Name => "C";
}

public sealed class PermanentFailureHandler : IInboxHandler
{
    private readonly CallLog _log;
    public PermanentFailureHandler(CallLog log) => _log = log;

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _log.Add("permanent");
        throw new InboxPermanentFailureException("business rule: unknown customer");
    }
}

[InboxEvent("stripe", "invoice.paid")]
[InboxHandler(Name = "billing.invoice-paid", MaxRetries = 7)]
public sealed class InvoicePaidHandler : IInboxHandler<InvoicePaid>
{
    private readonly CallLog _log;
    public InvoicePaidHandler(CallLog log) => _log = log;

    public Task HandleAsync(InvoicePaid payload, InboxHandlerContext context, CancellationToken ct)
    {
        _log.Add($"invoice:{payload.InvoiceId}:{payload.Amount}:attempt{context.AttemptNumber}");
        return Task.CompletedTask;
    }
}

[InboxEvent("stripe", "invoice.*")]
[InboxEvent("github", "push")]
public sealed class MultiRouteHandler : IInboxHandler
{
    private readonly CallLog _log;
    public MultiRouteHandler(CallLog log) => _log = log;

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _log.Add($"multi:{message.ProviderKey}/{message.EventType}");
        return Task.CompletedTask;
    }
}

/// <summary>Scoped dependency used to prove middleware and handler share one DI scope.</summary>
public sealed class ScopedUnitOfWork
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed class ScopeProbeHandler : IInboxHandler
{
    private readonly CallLog _log;
    private readonly ScopedUnitOfWork _uow;

    public ScopeProbeHandler(CallLog log, ScopedUnitOfWork uow)
    {
        _log = log;
        _uow = uow;
    }

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _log.Add("handler-uow:" + _uow.Id);
        return Task.CompletedTask;
    }
}

public sealed class ScopeProbeHandler2 : IInboxHandler
{
    private readonly CallLog _log;
    private readonly ScopedUnitOfWork _uow;

    public ScopeProbeHandler2(CallLog log, ScopedUnitOfWork uow)
    {
        _log = log;
        _uow = uow;
    }

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _log.Add("handler2-uow:" + _uow.Id);
        return Task.CompletedTask;
    }
}

public sealed class OuterMiddleware : IInboxHandlerMiddleware
{
    private readonly CallLog _log;
    private readonly ScopedUnitOfWork _uow;

    public OuterMiddleware(CallLog log, ScopedUnitOfWork uow)
    {
        _log = log;
        _uow = uow;
    }

    public async Task InvokeAsync(InboxHandlerContext context, InboxHandlerDelegate next)
    {
        _log.Add("outer>");
        _log.Add("middleware-uow:" + _uow.Id);
        context.Items["tenant"] = context.Message.TenantId;
        await next(context);
        _log.Add("outer<");
    }
}

public sealed class InnerMiddleware : IInboxHandlerMiddleware
{
    private readonly CallLog _log;
    public InnerMiddleware(CallLog log) => _log = log;

    public async Task InvokeAsync(InboxHandlerContext context, InboxHandlerDelegate next)
    {
        _log.Add("inner>");
        await next(context);
        _log.Add("inner<");
    }
}

public sealed class SlowHandler : IInboxHandler
{
    private readonly CallLog _log;
    public SlowHandler(CallLog log) => _log = log;

    public async Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        using (_log.Enter())
        {
            _log.Add("slow");
            await Task.Delay(30, ct);
        }
    }
}
