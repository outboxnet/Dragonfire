# Correctness contract

This page states exactly what Dragonfire.Outbox promises, what it does not, and what you must do in
return. Each guarantee names the integration tests that check it against a real database. For setup and
options, see the [README](../README.md); for internals, see [architecture.md](architecture.md).

Terms used here:

* **Message**: one row in `OutboxMessages`, written for one published event.
* **Target**: one place a message goes. A webhook endpoint (config or database subscription), an
  in-process handler, or, in queue-mediated mode, the queue. A message usually has several targets.
* **Lease**: a worker's temporary claim on a message: `Status = Processing`, `LockedBy = <token>`,
  `LockedUntil = now + DefaultVisibilityTimeout`. Only the lease holder may change the message.
* **Partition**: the ordering key (TenantId, EntityId). Only messages with an EntityId have one.

## 1. Guarantees

| # | Guarantee | How |
|---|---|---|
| G1 | **Atomic publish.** A message is stored if and only if your transaction commits. | The row is written on your connection and transaction (explicit mode, ADO.NET) or by your own `SaveChanges` (automatic capture). Explicit publishing without a transaction throws. |
| G2 | **At-least-once delivery** to every target. A committed message is delivered to each target, or dead-lettered, even if processes crash. | The row is durable. A lease that is not completed expires, and any instance can take the message again. Transient failures are retried with back-off. |
| G3 | **No re-run after a recorded success**, per target. When one of N targets fails, only that target is retried. | One `DeliveryAttempts` row per (message, target, attempt). Targets with a recorded success are skipped on every later round. |
| G4 | **Fencing.** A worker whose lease expired cannot change the message, even if the same instance took it again. | Each lease gets a fresh token `{InstanceId}#{guid}` in `LockedBy`. Every status change is `WHERE LockedBy = @token AND Status = Processing`. |
| G5 | **Strict FIFO per partition.** Messages with the same (TenantId, EntityId) are delivered in publish order, across instances, users, retries and back-off. Messages without an EntityId are never held back. | A keyed message can be leased only when no earlier message of its partition is `Pending` or `Processing` ([details](#5-ordering-rules)). |
| G6 | **Poison isolation.** A message that keeps failing blocks only its own partition, and only until it is dead-lettered. | Unkeyed messages are not ordered at all. Dead-lettered predecessors do not block. Permanent errors close a target at once. |
| G7 | **Redrive runs only unfinished targets.** | `IOutboxAdminStore.RequeueAsync` deletes failed attempt rows, keeps successful ones, and resets the retry budget. |
| G8 | **No double run between explicit dispatch and the background processor.** | Both take the same lease. Explicit dispatch may skip only the initial grace hold, never a retry back-off. |

### Tests

Integration tests live in `tests/Dragonfire.Outbox.IntegrationTests`. EF Core tests are in
`GuaranteeTests.cs`, `HandlerTests.cs` and `OrderingScopeTests.cs`; the raw ADO.NET provider in
`DirectSqlTests.cs`; SQLite in `SqliteTests.cs`.

| # | EF Core (SQL Server) | ADO.NET (SQL Server) | SQLite |
|---|---|---|---|
| G1 | `AutomaticCapture_WritesEntityEvents_InTheSameSaveChanges_WithoutExplicitTransaction`, `AutomaticCapture_FailedSaveChanges_WritesNoEvents`, `Explicit_WithoutTransaction_Throws_AndRollbackWritesNothing`, `Explicit_UnitOfWork_CommitsAtomically_AndSignalsOnlyAfterCommit` | `Publish_IsAtomicWithTheCallersTransaction_AndRequiresOne`, `PublishMany_ChunksLargeBatches_InOneTransaction` | `AutomaticCapture_WritesEntityEvents_InTheSameSaveChanges_AndFailedSaveWritesNothing`, `Explicit_RequiresTransaction_UnitOfWorkCommits_RollbackWritesNothing` |
| G2 | `CompetingProcessors_DeliverEveryMessageExactlyOnce_OnTheHappyPath` | `CompetingProcessors_DeliverEachMessageOnce_InOrderPerEntity`, `ExpiredLocks_AreReleased_WithoutConsumingARetry_AndTryLockByIdHonoursOrdering` | `CompetingProcessors_DeliverEachMessageOnce_InOrderPerEntity` |
| G3 | `Handlers_AreTrackedIndependently_AndRetriedOnlyWhereTheyFailed` | `PermanentFailure_DeadLetters_RequeueRunsOnlyUnfinishedTargets` | `PermanentFailure_DeadLetters_RedriveDeliversOnlyToUnfinishedTargets` |
| G4 | `StaleLeaseHolder_CannotChangeState_AfterReacquisition` | `StaleLeaseHolder_CannotChangeState` | `StaleLeaseHolder_CannotChangeState` |
| G5 | `Ordering_IsStrictPerPartition_EvenWhenTheHeadIsRetrying`, `SameEntity_IsOrdered_AcrossDifferentUsers_ButNotAcrossTenants`, `UnkeyedEvents_AreNotHeldBack_ByARetryingUnkeyedEventOfTheSameTenant` | `Ordering_StrictPerEntity_WhileHeadRetries_AndUnkeyedNotBlocked` | `Ordering_StrictPerEntity_WhileHeadRetries_AndUnkeyedNotBlocked` |
| G6 | `PermanentHandlerFailure_DeadLetters`, `UnkeyedEvents_AreNotHeldBack_ByARetryingUnkeyedEventOfTheSameTenant` | `PermanentFailure_DeadLetters_RequeueRunsOnlyUnfinishedTargets` | `PermanentFailure_DeadLetters_RedriveDeliversOnlyToUnfinishedTargets` |
| G7 | `PermanentFailure_DeadLetters_AndRequeue_DeliversAgain` | `PermanentFailure_DeadLetters_RequeueRunsOnlyUnfinishedTargets` | `PermanentFailure_DeadLetters_RedriveDeliversOnlyToUnfinishedTargets` |
| G8 | `ExplicitMode_DispatchesInline_AndHidesFromBackgroundDuringGrace`, `ExplicitMode_BackgroundProcessorIsTheFallback` | `ExplicitDispatch_IsHeldFromBackground_AndDispatchPendingDelivers_ViaDbSubscriptions` | `ExplicitDispatch_RunsInline_AndDbSubscriptionsRoute` |

The SQL Server tests need LocalDB or `OUTBOX_TEST_SQL` (see the README); without a server they are skipped.

## 2. Not guaranteed

* **Exactly-once side effects.** If a process stops after a target succeeded but before the success was
  stored, that target runs again. The library never re-runs a target whose success *was* stored (G3).
* **Global order.** Different partitions, and messages without an EntityId, are delivered in any order
  and in parallel.
* **Order between concurrent writers of one partition.** "Publish order" is the order of `CreatedAt`,
  taken from the publishing process's clock when the event is published (ties broken by the sequential
  message ID). If two transactions publish for the same entity at the same time, or two servers' clocks
  differ, the order is the order of those timestamps, not of the commits. A message that commits after a
  later-stamped one was already delivered is delivered after it. Serialize writers per entity when this
  matters (the row lock your update takes usually does).
* **Order after redrive.** A redriven message is delivered after newer messages of its partition that
  went out while it was dead-lettered.
* **Delivery while dead-lettered.** A dead-lettered message stays put until someone redrives it.
* **A specific delivery time.** Delivery is as soon as possible, subject to back-off, ordering,
  `ExplicitDispatchGrace` and processor capacity.

## 3. What you must do

| Responsibility | How |
|---|---|
| Make every target idempotent | Webhooks: dedupe on `X-Outbox-Message-Id` + `X-Outbox-Subscription-Id` (both stable across retries; `X-Outbox-Delivery-Id` changes per attempt). Handlers: `OutboxHandlerContext.IdempotencyKey` (`{MessageId}:{HandlerName}`). Queue consumers: `MessageId` in the envelope. |
| Keep the lease longer than your slowest message | Size `DefaultVisibilityTimeout` as in the README ([Sizing the visibility timeout](../README.md#sizing-the-visibility-timeout)). A lease that expires mid-delivery lets a second worker run the same targets. |
| Give events an EntityId when order matters | `entityId:` argument, `IEntityEvent`, or automatic capture (defaults to `"{EntityClassName}:{PrimaryKey}"`). |
| Keep handler names stable | A handler's `Name` is its identity in `DeliveryAttempts`. Renaming it makes in-flight messages run it again. Set `OutboxHandlerOptions.Name` explicitly before refactoring. |
| Watch and redrive dead letters | Health check `MaxDeadLettered`, metric `outbox.messages.dead_lettered`, then `IOutboxAdminStore.RequeueAsync`. |
| Purge carefully | `PurgeOldAttemptsAsync` must not delete attempts of messages that are still retrying, or their succeeded targets run again. |

## 4. Retries and dead-lettering

A message is processed in *rounds*. Each round runs every target that has not succeeded and is still
open, then decides what happens to the message.

**Two budgets apply.**

1. **Per target.** A target is closed for the message after `MaxRetries + 1` attempts. The limit comes from
   the webhook endpoint (`MaxRetries`, default 5) or the handler (`OutboxHandlerOptions.MaxRetries`, default 5).
2. **Per message.** The `IRetryPolicy` decides whether the message gets another round, based on its
   `RetryCount`. The default policy allows `Retry.MaxRetries` (5) retries with exponential back-off:
   `BaseDelay × 2^RetryCount`, capped at `MaxDelay`, ±`JitterFactor`. It is configured with
   `AddWebhookDelivery(o => o.Retry...)`, or `RetryPolicyOptions` when you use handlers only.

**Permanent failures** close a target immediately, without using its budget:

* an HTTP status in `NonRetryableStatusCodes` (default 400, 410, 413, 415, 422; 408, 429 and 5xx are always transient),
* an invalid webhook URL, a non-HTTP(S) URL, or `http://` when `RequireHttps` is on,
* `OutboxPermanentException` thrown by a handler,
* a payload that cannot be deserialized to the typed handler's event type.

Timeouts, network errors, other status codes and other exceptions are transient.

**End of a round:**

| Result of the round | Message becomes |
|---|---|
| Every target has succeeded (in this or an earlier round), or the message has no targets | `Delivered` |
| At least one target failed transiently, and the message budget allows another round | `Pending`, `RetryCount + 1`, `NextRetryAt = now + max(back-off, Retry-After)` |
| At least one target failed transiently, and the message budget is used up | `DeadLettered` |
| No transient failures, but at least one target is closed (permanent error or budget used up) | `DeadLettered` |

So a message is dead-lettered by whichever budget runs out first, and one failing target dead-letters
the whole message even when the others succeeded. Redrive then runs only the unfinished targets (G7).

**Expired leases do not count.** A lease that runs out because a process crashed or was stopped puts the
message back to `Pending` without touching `RetryCount`. Infrastructure failures do not dead-letter
healthy messages.

**Queue-mediated mode** has a single target, the queue. A failed queue send is retried with the
message budget.

## 5. Ordering rules

When `EnableOrderedProcessing` is `true` (default):

* The partition is (TenantId, EntityId), for messages whose EntityId is not null. A null TenantId is its
  own value: (null, "Order:1") and ("acme", "Order:1") are different partitions. UserId plays no part.
* A keyed message can be leased only if no **earlier** message of its partition is `Pending` or
  `Processing`. Earlier means smaller `CreatedAt`, or equal `CreatedAt` and smaller `Id` (IDs are
  sequential within a process).
* This covers a predecessor in flight on any instance, a predecessor waiting for a retry, and two
  messages of one partition in the same batch (only the first qualifies).
* `Delivered`, `DeadLettered` and `Failed` predecessors do not block.
* The rule is applied by every way of taking a lease: the hot path, the cold path and explicit dispatch.
  `DispatchPendingAsync` therefore dispatches in publish order; a successor whose predecessor is not
  finished is left for the processor.

With `EnableOrderedProcessing = false`, no message waits for another.

## 6. Leases and fencing

* A lease is taken by a single SQL statement (SQL Server: `UPDATE … OUTPUT` with `UPDLOCK, READPAST`;
  SQLite: `UPDATE … RETURNING`), so two workers cannot take the same message.
* A message can be leased when it is `Pending` and due (`NextRetryAt` empty or past), or `Processing` with
  an expired `LockedUntil`.
* Each lease gets a new token. Every status change (`Delivered`, retry, `DeadLettered`) requires the
  current token and `Status = Processing`. A worker that lost its lease gets "0 rows changed", logs it,
  and increments `outbox.locks.lost`. It cannot overwrite the new holder's work.
* Fencing protects the message's state, not the outside world. A worker whose lease expired may still
  finish an HTTP call. That is why the lease must outlast the slowest message, and why targets must be
  idempotent.
* A cold-path batch shares one lease, taken when the batch is locked.

## 7. Explicit dispatch rules

In `DispatchMode = Explicit`:

* New messages are written with `NextRetryAt = CreatedAt + ExplicitDispatchGrace`, which hides them from
  the background processor for the grace period (10 s by default).
* `IOutboxDispatcher.DispatchAsync(id)` and `DispatchPendingAsync()` may lease a message during that
  initial hold (`RetryCount = 0`), but never one waiting for a real retry.
* Dispatch runs the same pipeline as the processor: same lease, same per-target tracking, same retry
  rules. A failure inside an explicit dispatch schedules a normal retry for the processor.
* If your code never dispatches, the processor delivers the message once the grace period ends.
* `app.UseOutboxDispatch()` dispatches what the request published after the rest of the pipeline ran.
  Failures are logged and never fail the request.

In `Background` mode, explicit dispatch still works and races the processor for the lease; whichever
gets it runs the message, the other does nothing.

## 8. What happens when things fail

| Failure | Outcome |
|---|---|
| Crash or rollback before commit | No message (G1). |
| Crash after commit, before processing | The cold path finds the message on its next poll, on any instance. |
| Crash during delivery | The lease expires after `DefaultVisibilityTimeout`; another instance takes the message. Targets whose success was stored are skipped; the others run again. No retry is consumed. |
| A target succeeded, then the process stopped before the attempt row was written | That target runs again (not exactly-once; dedupe on the receiver). |
| The attempt rows could not be written after a success | The message is left leased and is retried after the lease expires; the target may run again. Logged as critical. |
| Lease expired while the worker was still running | The new holder runs unfinished targets; the old worker's status change is rejected (G4). The side effect may happen twice. |
| Database unavailable | Publishing fails with your transaction. Processing pauses and resumes when the database returns. The health check reports Unhealthy. |
| Target unavailable for a long time | Retries with back-off until the budget is used up, then `DeadLettered`. Keyed messages behind it in the same partition wait until then. |
| SQL Server deadlock between competing processors (errors 1205, 1222) | The lock statement is retried automatically, up to 10 times with jittered back-off. |
| Graceful shutdown | No new work; in-flight work gets `ShutdownGracePeriod`, then is cancelled and recovered after its lease expires. |
| In-process wake-up signal lost (more than 10,000 queued, or published from another instance) | The cold path finds the message within `ColdPollingInterval`. Signals only speed things up. |
