# Taking the reference implementation into production

The reusable contract is a per-stream append, a durable receipt for a keyed aggregate write
and consumers that tolerate redelivery. A workflow can span several commits. Decide what
clients should see between those commits and how an operator will resolve an ambiguous outcome.

## What the review changed

| Failure reproduced | Consequence | Protection and regression tests |
| --- | --- | --- |
| A caller supplied a future expected version or inconsistent event metadata. | Replay could disagree with the stored head or route work to the wrong tenant. | [Event-store contract](../tests/EventStore.ContractTests/EventStoreContractTests.cs) exercises both append paths across the four engines. |
| A writer labelled a current payload with an earlier version. | An upcaster could replace a real value with its historical default. | [Schema tests](../tests/EventStore.ContractTests/UpcastOnReadContractTests.cs) cover current writes and old reads. [A renamed event](../tests/Infrastructure.Tests/Postgres/OrderDraftedChannelUpcastTests.cs) keeps its registered storage name. |
| An append failed after the repository drained the aggregate. A snapshot could also be ahead of the restored history. | A subsequent save could do nothing, or an order could contain lines absent from the log. | [Repository tests](../tests/Application.Tests/SnapshottingEventStoreRepositoryTests.cs) cover failed appends and cancellation. [PostgreSQL replay tests](../tests/Infrastructure.Tests/Postgres/SnapshottingRepositoryEndToEndTests.cs) check the snapshot boundary. |
| Two distinct Unicode retry keys collapsed into one SQL Server value. | A new command could appear to have succeeded without executing. | [Receipt](../tests/Infrastructure.Tests/SqlServer/SqlServerIdempotencyStoreTests.cs) and [scheduled command](../tests/Infrastructure.Tests/SqlServer/SqlServerDelayQueueTests.cs) tests exercise exact key round trips. |
| Two valid large purchases exceeded the customer summary column. | The projection failed and held up the ordered feed. | [Customer summary tests](../tests/Projections.Tests/PostgresCustomerSummaryStoreTests.cs) check cumulative precision. |
| Two order lines competed for one inventory stream. | An optimistic conflict could cancel an otherwise fulfillable order. | [Fulfillment](../tests/ProcessManagers.Tests/OrderFulfillmentProcessManagerHandlerTests.cs) and [returns](../tests/ProcessManagers.Tests/ReturnProcessManagerHandlerTests.cs) serialize by SKU and bound concurrent work. |
| A failed PostgreSQL subscription retained its connection. | Repeated starts could exhaust the pool. | [Outbox](../tests/Infrastructure.Tests/Postgres/OutboxNotificationTests.cs) and [delay queue](../tests/Infrastructure.Tests/Postgres/DelayQueueNotificationTests.cs) tests use a pool with a single connection. |
| A DynamoDB table accepted writes while its stream was unavailable. | Workers started, but the inventory view never caught up. | [Stream dispatch tests](../tests/Infrastructure.Tests/DynamoDb/DynamoDbStreamDispatchTests.cs) check recovery from a saved checkpoint and normal delivery on a healthy stream. |
| All projections reached the feed head before the workflow created a shipment. | The demo could fail on an absent shipment or claim success before completion. | [Seeder tests](../tests/Projections.Tests/DemoSeederScenarioTests.cs) delay shipment and completion independently and check each tenant's order. |

[ADR 0057](adr/0057-append-integrity-and-recovery.md) explains the tradeoffs. Guards apply
to new writes. Upgrading cannot reconstruct missing history or correct past decisions.

### Changes readers will see

* Use [EventEnvelope.ForAppend](../src/Domain.Abstractions/EventEnvelope.cs) with the
  configured schema provider when constructing an event outside a repository. This keeps
  the stored name and version aligned with the payload and takes identity and time from
  the metadata. Keep older serialized examples as historical read fixtures.
* New commands reject empty business IDs, unsupported text and amounts that would lose
  precision in the read models. Shipment lines must belong to one order and have distinct
  line IDs. Domain collections and role grants are protected from mutation by callers.
* A missing, null or unreadable command or query payload returns HTTP 400 with
  `MALFORMED_PAYLOAD`. Unexpected errors return a trace ID for the operator. Scoped
  handlers may now release resources asynchronously at the end of a dispatch.

## Upgrading a running system

Version 1.3.0 changes command receipts, worker observations and aggregate schema
registration. The [migration table](../README.md#upgrading-an-existing-deployment)
lists the scripts in each provider's upgrade path. Plan one cutover for all writers.
An older process can bypass request binding and write receipts with unknown inputs.

1. **Rehearse on a restored copy.** Back up the event store and its companion state together.
   Include the PostgreSQL `write_side` SKU registry, read models and checkpoints, command
   receipts, scheduled commands, outbox and quarantine tables where applicable. KurrentDB and
   DynamoDB use PostgreSQL for receipts and timeouts. All hosts must agree on the same
   PostgreSQL companion database for the workflow locks and SKU registry.
2. **Check the history.** Verify stream versions, event identity and tenant routing before
   enabling writers. Review pending retries and existing quarantine rows. For SQL Server,
   compare suspect receipt and scheduled-command keys with original requests and event
   metadata. If an old client substituted characters, the original key cannot be inferred
   from the converted value. Reconcile the effect before submitting that request again.
3. **Drain and stop writers.** Finish active workflows where possible. Reconcile uncertain
   acknowledgements, missing completion rows, in-flight timeouts and quarantines against
   the stored effects. Stop Web, API, Workers, AdminConsole and seeders. Take a coordinated
   recovery point. Keep the old binaries with the backup. Allow disk and transaction log
   space for the key backfill and new index.
4. **Start one upgraded Workers instance.** It applies PostgreSQL 0031 and 0032, plus
   SQL Server 0008 and 0009 on a SQL Server event store. Earlier installations also
   receive the preceding migrations. Workers starts processing immediately afterward.
   Confirm that a second startup sees no pending scripts. Use the
   [operator password settings](../README.md#running-it) when upgrading from v1.0.0.
5. **Verify before reopening traffic.** Compare a known order, stream tail and tenant
   with the backup. Send a new keyed adjustment twice on a test tenant. Verify one
   adjustment and an HTTP 409 for changed inputs. Check `Workers --status`, schedule
   delivery and consumer progress. Roll out the remaining hosts together. If a rollback
   is necessary, stop writes, preserve new events and reconcile them against the
   recovery point before restoring.

A pre-upgrade completion row has no verifiable request body. The migration reserves
its tenant and key with a null fingerprint. A retry returns `IDEMPOTENCY_UNVERIFIED`.
Check the original stream and any external effect before deciding whether a new
operation is necessary. Never recycle older keys. An older event without a completion
row requires special care, particularly when the event store and companion database
are restored separately. A stream receipt alone cannot prevent reuse on a different
target. Preserve `event_store.command_intents` with the event store across restores
and retention jobs.

For a PostgreSQL event store the following read-only query identifies streams to inspect.
It scans history, so run it on the restored copy first. It relies on the existing unique
constraint on stream and version. A legacy metadata shape can also produce a finding.

```sql
SELECT stream_id
FROM event_store.events
GROUP BY stream_id
HAVING min(stream_version) <> 1 OR max(stream_version) <> count(*)
    OR bool_or(event_version < 1
        OR event_id = '00000000-0000-0000-0000-000000000000'::uuid
        OR event_id::text IS DISTINCT FROM lower(metadata->>'event_id')
        OR replace(tenant_id::text, '-', '') <> CASE
            WHEN split_part(stream_id, ':', 3) = '' THEN '00000000000000000000000000000001'
            ELSE lower(split_part(stream_id, ':', 2))
        END);
```

For other engines, check the same invariants on each stream, including process-manager
streams. Gaps in **global positions** can be legitimate. Never renumber events, delete a
receipt or advance a checkpoint to make a discrepancy disappear.

## Operating the system

Open **Projections** in Admin and choose **Refresh status**, or run
[Workers in status mode](../README.md#checking-worker-health) from a monitoring process.
These are point-in-time observations across stores. Poll at a cadence appropriate for
the service and alert separately if the check itself fails.

| Observation | Action |
| --- | --- |
| Idle with old success times | Check for eligible work before intervening. Future timers and unrelated events can leave checkpoints unchanged. |
| Dispatch age at or above the alert threshold | Inspect the first pending position, attempt count and retry time. Check consumer errors and dependencies. The oldest unsent event keeps aging through retry backoff. |
| Overdue commands | Inspect the oldest due time, the delay processor and its dependencies. Cancelled, completed and future commands are excluded. |
| Quarantined event | Ordered dispatch can block later positions across tenants. Correct the cause and recover the original position as described in [ADR 0055](adr/0055-command-and-workflow-recovery.md). |
| Quarantined command | Reconcile its side effects before recovery. Other scheduled commands may continue. |
| Unknown feed age | Inspect the native subscription and checkpoint. A legacy DynamoDB log item may lack an arrival time. A long filtered stretch may exhaust the bounded read. |
| No record of success | The consumer may have no deliveries yet. Pre-upgrade checkpoints have no recorded success time until a new delivery commits. |

Set `WorkerHealth__AlertAfterSeconds` to a positive integer on Workers and Admin.
The default is 60 seconds. Quarantines always need attention. A failed observation
cannot establish that the worker is healthy. Use synchronized clocks across hosts,
especially for the DynamoDB producer timestamp. Avoid using backlog status as a
restart policy. A dependency outage can affect every worker at once.

* A newly created DynamoDB stream may still be enabling at startup. Repeated
  `DynamoDB Streams unavailable` errors signal degraded delivery. Check that the table
  has a stream enabled and Workers can list, describe and read it. Verify that the
  `dynamodb-stream-dispatch` checkpoint advances after a known aggregate write.
  Expect additional reads and delivery latency until the stream recovers.
* Budget database connections for listeners, workflow locks, dispatch and the commands they
  invoke. A single inventory step can work on eight lines concurrently. Measure pool wait,
  lock wait, retries, dispatch lag and tail latency under skewed tenant and SKU traffic.
  The command pipeline logs version conflicts at Information with the expected version and
  correlation ID. Track their rate separately from application errors. Caller cancellations
  also log at Information. An unexpected cancellation still logs as an error.
  Measure cold replay as histories grow. Relational appends serialize for global ordering.
  DynamoDB has a shared counter, a 33-event batch ceiling and separate item-size limits.
* Exercise lost acknowledgements, concurrent writers, restarts and database failover.
  Rehearse a restore and compare rebuilt views with known balances and order histories.
  Snapshots are disposable. Discard suspect snapshots even when they deserialize successfully.
  A tenant rebuild can expose partial state and must be rerun if interrupted
  ([ADR 0041](adr/0041-replay-tool-destructive-operation-safety-posture.md)).
* Install current .NET and ASP.NET Core servicing releases on every host. Updating NuGet
  dependencies alone leaves the shared runtime unchanged. For the validation issue covered
  by [GHSA-rqwp-67g9-2w53](https://github.com/advisories/GHSA-rqwp-67g9-2w53), the .NET 10
  servicing floor is 10.0.16. Keep Compose credentials and insecure local services confined
  to development.

### A workflow to repeat on each provider

The [Workers integration test](../tests/Workers.Tests/WorkersHostProcessManagerTests.cs)
exercises the following sequence on PostgreSQL. Repeat it on the target provider with
an isolated database and a fresh tenant. Stock one SKU with 20 units. Retry that same
adjustment with its original key, then add five with a different key. Expect 25 on hand.
Place an order with ten separate lines of one unit each for that SKU. Repeat each line
command with its original key. Wait for one authorization, ten reservations and a single
scheduled shipment. Check that a second tenant cannot read the order.

Cancel before shipment dispatch, then repeat the cancellation with its original key.
Expect one cancellation, one void, ten releases, zero reserved and 25 on hand. Check the
event streams and the read models independently. This exercise crosses a dispatch window
and checks recovery from retries at several stages of a workflow.

### What the v1.3.0 rehearsal covered

The Linux rehearsal used .NET SDK 10.0.405 and runtime 10.0.16 with disposable
PostgreSQL 16.6, SQL Server 2019, KurrentDB 26.0.2 and LocalStack 4.14.0 databases.
Two published Workers instances ran the order workflow together on each provider.
The DynamoDB workflow also completed with its stream disabled.

A separate contention check used two writers and two tenants. Both tenants reused
the same inventory ID, SKU and set of twelve keys. Each adjustment was submitted
three times. Clients retried optimistic conflicts with their original keys. Each
provider recorded 24 adjustments from the 72 submissions, and the projected totals
matched the two histories. Simulating a lost command-cache entry on disposable data
let two overlapping retries repair it without another event.

The upgrade checks started with populated v1.2.0 databases at PostgreSQL 0030 and
SQL Server 0007. Both retained the original events and reserved existing command
receipts. A fresh adjustment succeeded once. Changing its quantity on retry returned
HTTP 409. Both listeners on each PostgreSQL worker reconnected after interruption.
The feed drained without quarantine and restarting Workers left the event count
unchanged.

On PostgreSQL, KurrentDB and DynamoDB, a browser followed a cancelled order from
Orders to Admin and compared versions four and five. While a worker was stopped,
version 20 of another stream arrived. Paging kept the capture at 19 until refresh.
Admin and `Workers --status` reported the pending work after the test threshold
of one second. Restarting the worker cleared both alerts.

See the [verification report](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/download/v1.3.0/verification-v1.3.0.json)
for test counts, environments and memory observations. Set throughput, alerting and
recovery targets against the real workload and deployment.

## Architecture priorities

Version 1.3.0 implements the four changes below. [ADR 0058](adr/0058-command-identity-inspection-and-progress.md)
describes their guarantees, limits and extension points.

### 1. Detect conflicting retries

The first authorized request binds its exact tenant and key to its effective actor,
authorization mode, command type and normalized inputs. A changed target, amount or
actor conflicts before the handler can run. A matching retry can recover from a
missing completion row using the fingerprint stored in the event.

The [HTTP tests](../tests/IntegrationTests/Commands/Fulfillment/CommandIntentTests.cs)
cover concurrent first submissions, changed inputs, lost completion, repair and
tenant isolation. The [storage tests](../tests/Infrastructure.Tests/CommandClaimContract.cs)
race 24 different first claims against both relational stores.

### 2. Bound the work behind an inspector page

The [inspector](../src/Hosts/AdminConsole/Browser/StreamInspector.cs) captures the
stream head and requests a range of at most eight headers. Paging preserves the
captured head. Selecting **JSON** loads a single interpreted event. **Change**
separately reconstructs a bounded order prefix. Full aggregate replay continues
to read the complete stream.

The [provider contract](../tests/EventStore.ContractTests/EventStoreContractTests.cs)
compares 32 and 2,048 events. It records header count, serialized header bytes and
managed allocations for a warmed page read. It also appends between pages.
[Navigation tests](../tests/Hosts.AdminConsole.Tests/Components/StreamInspectorPageTests.cs)
check every version in a capture, refresh, missing rows and the maximum version.
A [bounded prefix](../src/Infrastructure/Versioning/BoundedHistoryReader.cs) gives
SQL Server, KurrentDB and DynamoDB the same order-history limit as PostgreSQL.
The [history tests](../tests/Infrastructure.Tests/Versioning/BoundedHistoryReaderTests.cs)
verify ownership checks, missing rows and cancellation.

### 3. Distinguish a quiet system from a blocked worker

[Worker health](../src/Projections/Infrastructure/WorkerHealthReader.cs) uses pending
and overdue ages, plus quarantine counts. The
[two-tenant recovery test](../tests/Workers.Tests/WorkerHealthIntegrationTests.cs)
starts a real worker with separate PostgreSQL databases, interrupts a projection,
appends for a second tenant and verifies ordered recovery without changing a checkpoint.
[Checkpoint tests](../tests/Projections.Tests/PostgresCheckpointStoreTests.cs) cover
duplicates, filtered positions and a rolled-back transaction.

### 4. Keep event readers in sync across hosts

[AggregateEventSchema](../src/Application/AggregateEventSchema.cs) registers aggregate
event types and upcasters. API, Workers, Admin and the seeder share it. The standalone
migration demo uses its Sales subset. Process-manager registrations stay separate.
The [host parity tests](../tests/IntegrationTests/Parity/AggregateEventSchemaTests.cs)
compare storage names, versions and interpreted drafts, including legacy channel data.

## Decisions for another industry

**Which operation owns a retry key?** Generate one opaque key per logical request, unique
within its tenant. An ASCII UUID works for the HTTP `Idempotency-Key` header. Retain
the same actor, command, target, inputs and key on retry. Use a fresh key when correcting
a rejected input. Plan retention and ownership of command bindings as durable business
data. An external charge, a second aggregate or an email needs its own recovery strategy.

**What makes a business action final?** Sales uses USD. The fulfillment example supplies
a placeholder payment method, and returns void an authorization. Define rounding, capture,
refunds, stock consumption and the authority to complete an order manually before adopting
these workflows. Give external providers stable operation IDs and reconcile ambiguous
responses. A database lock can be lost with its connection and cannot fence a remote effect.

**Whose identity and data are trusted?** The configured operator sign-in is a starting point
for a controlled deployment. Establish individual identity, tenant membership, revocation
and audit requirements for the target service. Restrict access to the forwarded-identity
signer and the API. Decide which personal fields may enter permanent event history, backups
and logs before accepting real data.

**Which histories must stay readable?** Keep representative historical payloads and old
versions in replay tests. Preserve the registered storage name across CLR renames and
add [upcasters](adr/0050-event-versioning-and-the-upcaster-seam.md) for incompatible
changes. Run the [full suite](../README.md#build-and-test) and the
[three demo scenarios](../README.md#seeding-the-demo-scenarios) on disposable data.
The DynamoDB suite uses LocalStack. Qualify the actual managed service, capacity limits,
latency targets and recovery objectives in the intended deployment.
