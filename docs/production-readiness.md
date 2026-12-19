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

Version 1.2.0 uses the same migrations and stored event formats as v1.1.0.
If v1.1.0 is already deployed, keep the password hash and database settings.
The [host upgrade notes](../README.md#upgrading-an-existing-deployment) explain
how to enable and verify the link from Web to AdminConsole. The schema changes
below apply to installations coming from v1.0.0.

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
3. **Quiesce the deployment.** Drain traffic, stop old API, Web, Workers, AdminConsole and
   seeder instances, and take a coordinated recovery point. Allow time, disk and transaction
   log space for the SQL Server clustered key rebuild. Retain the old binaries with the backup.
4. **Run one upgraded Workers instance.** When upgrading from v1.0.0, configure the
   [operator password hash](../README.md#running-it) for Web and AdminConsole. Workers applies
   [PostgreSQL 0029](../migrations/0029_create_inventory_sku_registry.sql) and
   [0030](../migrations/0030_widen_customer_lifetime_value.sql) for every provider and
   [SQL Server 0007](../migrations/sqlserver/0007_exact_idempotency_keys.sql) for SQL Server
   event stores. Workers begins processing after migration. Review pending work before starting
   it. Check the migration logs and verify the next startup has nothing pending.
5. **Verify before reopening traffic.** Check the expected tenant, stream tail and read model
   for a known transaction. Retry the same logical command with its original key and verify a
   single effect. Confirm both scheduled work and the event feed make progress. Roll out the
   remaining upgraded instances together. If recovery requires the older schema, stop writes,
   preserve any new events and reconcile them against the recovery point before restoring.
   A binary downgrade alone can reintroduce key collisions.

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

* Alert on the age of the oldest pending event, overdue commands, quarantine counts and
  stalled consumers. Check progress against events that consumer handles. A global head can
  include work the consumer will never receive. In the ordered relational outbox one failed
  position can hold up other tenants. Follow [ADR 0055](adr/0055-command-and-workflow-recovery.md)
  to recover the original position after fixing the cause.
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

### What the December 2026 rehearsal covered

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

The upgrade checks started from populated databases at PostgreSQL 0029 and SQL Server
0006. The PostgreSQL recovery check interrupted both listeners on each worker, delayed
the workflow's follow-up writes, then ran all three scenarios twice. The feed drained
without quarantine, and restarting Workers left the event count unchanged. These
checks establish behavior under the exercised faults. Set throughput and recovery
targets against the real workload and deployment.

## Architecture priorities

These are proposed changes for deployments that need stronger guarantees. Each
has a test that an adopter can run before relying on it.

### 1. Detect conflicting retries

[Command deduplication](../src/Application/Pipelines/IdempotencyBehavior.cs) looks
up a tenant and key before invoking a handler. A caller can reuse a key with a
different target or amount and receive success for a change that never happened.
The [stream receipt](adr/0055-command-and-workflow-recovery.md) protects the
original aggregate during recovery. A different aggregate has its own stream.

For clients that cannot guarantee key reuse rules, bind each key to the actor,
command type, target and normalized business inputs. Decide who owns the key
before allowing concurrent work on different streams. Preserve the association
with the committed effect so cache repair can distinguish a retry from a conflict.
Exclude transport values such as the time of the retry.

**Acceptance test.** Submit the same adjustment twice, then change the quantity
and the target separately. The identical retry must have one effect. Each changed
request must return a conflict. Repeat with concurrent first submissions and
after an interruption between append and cache update. A second tenant can use
the same key independently.

### 2. Bound the work behind an inspector page

The [event list](../src/Hosts/AdminConsole/Components/Browser/StreamEvents.razor)
displays eight events at a time. The [inspector](../src/Hosts/AdminConsole/Browser/StreamInspector.cs)
reads from the start of the stream and serializes every payload before displaying
the first page. The 500-event limit applies to order reconstruction. It leaves
the initial read and serialization unbounded.

Add a version range and captured upper version to the inspection read path.
Load payloads on demand and keep full replay available to the aggregate repository.
The [bounded PostgreSQL history reader](../src/Infrastructure/EventStore.Postgres/PostgresBoundedEventStreamReader.cs)
already shows how to fetch one extra row to detect another page.

**Acceptance test.** Open the last page of a long stream, append an event, then
page backwards. Verify stable versions without omissions or repeats. Record rows
read, response bytes and peak memory at two different stream lengths. Check the
work per page stays within a fixed budget on each supported provider.

### 3. Distinguish a quiet system from a blocked worker

[Projection status](../src/Projections/Infrastructure/ProjectionLagReader.cs)
reports the distance between a checkpoint and the global head. A projection
can ignore events. Meanwhile, one [failed outbox event](../src/Infrastructure/EventStore.Postgres/OutboxProcessor.cs)
can hold up later positions for every tenant on that database.

Expose the oldest pending dispatch age, overdue scheduled work, quarantine
count and last successful consumer progress to operators. Keep the ordered
dispatch rule intact. Use the age of eligible work to decide when to alert.

**Acceptance test.** Leave an idle deployment running, then hold one eligible
event in retry while another tenant writes. Only the second case should alarm.
Recover the failed position and verify both tenants catch up without advancing
a checkpoint by hand.

### 4. Keep event readers in sync across hosts

[Api](../src/Hosts/Api/Program.cs), [Workers](../src/Hosts/Workers/WorkersHostFactory.cs)
and [AdminConsole](../src/Hosts/AdminConsole/Program.cs) each register aggregate
event types and upcasters. A schema change can reach one host before the other
two. A shared registration function for the aggregate schema would keep these
lists together while leaving transport, provider and process-manager choices
in the individual hosts.

**Acceptance test.** Load the same historical fixtures through each host's
registered pipeline. Compare storage names, current versions and interpreted
values, including the version 1 order draft. Keep process-manager events in
their separate registry.

## Decisions for another industry

**Which operation owns a retry key?** Generate one opaque key per logical request, unique
within the tenant. An ASCII UUID works for the HTTP `Idempotency-Key` header. Retain the
same actor, command, target, payload and key on retry. The cache matches tenant and key.
It does not compare the request body. Accidental reuse can silently skip a different
operation. If clients cannot enforce this contract, persist and compare a request fingerprint
and the result before accepting shared keys. Stream receipts alone do not cover an external
charge, a second aggregate or an email.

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
