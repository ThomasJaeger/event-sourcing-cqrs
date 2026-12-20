# 0058. Command identity, bounded inspection and consumer progress

## Status

Implemented in v1.3.0. This decision extends ADRs 0016, 0021, 0047, 0049, 0050
and 0055. The [operator checklist](../production-readiness.md) covers rollout
and recovery.

## One logical command per tenant and key

Consider adjusting inventory by five units. If the response disappears, a second
request may be a retry, a correction to seven units or a change to a second SKU.
Checking a completion flag alone acknowledges all three. Looking for a receipt in
the first stream cannot protect a different stream.

After authorization, [the command pipeline](../../src/Application/Pipelines/IdempotencyBehavior.cs)
claims the tenant and exact key in `event_store.command_intents` before dispatch.
The first request fixes that association even if validation or execution fails.
PostgreSQL uses an insert with conflict handling followed by a fresh statement
snapshot. SQL Server protects the insert decision with a key-range lock. Each
claim finishes before workflow locks or handler calls. Another tenant can use
the same key independently.

[Fingerprint version 1](../../src/Application/Pipelines/CommandFingerprint.cs)
covers the effective actor, dispatch authorization mode, fully qualified command
type and bound inputs, including target IDs. It sorts object properties by ordinal
name, preserves array order, removes decimal scale and excludes derived currency
and amount properties. Authorized cancellation uses the authenticated actor.
Transport timestamps, correlation IDs and causation IDs are outside the input.
The stored value is a versioned SHA-256 digest. Treat the serialization and command
names as a persisted contract. When a command evolves, retain a compatible
representation or introduce a version-aware comparison. A digest only checks
equality and does not make low-entropy inputs confidential.

| Observation | Result |
| --- | --- |
| Same fingerprint and a completion record | Return success without running the handler. |
| Same fingerprint without a completion record | Run the normal path. A matching stream receipt short-circuits the write and repairs the completion record. |
| Different fingerprint | Reject with `IDEMPOTENCY_CONFLICT`. |
| Legacy receipt with unknown inputs | Reject with `IDEMPOTENCY_UNVERIFIED` and reconcile the original outcome. |

Both conflict codes use HTTP 409. The key and fingerprint travel in event metadata
with the effect. Concurrent identical attempts rely on expected stream versions and
the repository's receipt check after a conflict. Keep the durable claim even if
the completion cache is pruned. Budget for its growth. A claim without completion
may represent work in progress, an abandoned request or a lost acknowledgement.
Its age alone is insufficient to decide whether to delete it. No part of this
protocol commits an external effect or a second aggregate atomically.

## Seek to a captured version

[The new read port](../../src/Domain.Abstractions/IEventStreamPageReader.cs)
separates a one-based, inclusive version range from a complete repository replay.
The browser captures the head on open or refresh, aligns the target to a page of
eight and caps the final version at the capture. A missing version inside a page
fails the read. Pages stay stable during appends. These guarantees assume an
append-only stream and a consistent source of reads.

- PostgreSQL and SQL Server seek on stream and version, selecting only header fields.
- DynamoDB uses a strongly consistent sort-key range and a projection expression.
  The range also bounds continuation pages. Projection reduces bytes returned
  while read capacity still depends on the underlying item sizes.
- KurrentDB seeks to a zero-based revision and limits record count. Its protocol
  sends the record body even when only metadata is interpreted.

**JSON** reads one event through the normal upcaster chain. **Change** reconstructs
a requested order prefix separately and retains only the two states being compared.
A version link to an early order step can open directly in Change. The 500-event
comparison limit and eight-header page size serve different purposes. Individual
record sizes still matter. Operators can use PostgreSQL Audit to see stored JSON.

The [bounded history adapter](../../src/Infrastructure/Versioning/BoundedHistoryReader.cs)
uses the same head and range operations for SQL Server, KurrentDB and DynamoDB.
PostgreSQL keeps its single-query prefix reader with one extra row. A customer
ownership check requests only the draft before reading any later versions. The
history query is available on all four stores. Admin still has no SQL Server
provider. Its audit and cross-stream trace tools require PostgreSQL.

## Measure elapsed work and committed progress

The dashboard and `Workers --status` use the same [reader](../../src/Projections/Infrastructure/WorkerHealthReader.cs).
The status command builds the host graph and exits before migration or hosted
services run. It can be used with SQL Server even though Admin has no SQL Server
provider. Observations across databases are independent and can differ briefly
during catch-up.

- A relational outbox reports its first unsent position, including during backoff.
  Database enqueue time separates dispatch age from the event's business time.
  Migration time is the first known observation of existing rows. A quarantined
  event remains an ordering barrier. No change is made to delivery order.
- KurrentDB reads the first matching aggregate record past the subscription
  checkpoint, using server creation time. The server can also advance a filtered
  position without a delivery. Such progress leaves the last success time intact.
- DynamoDB records the producer's enqueue time on the log item and the last
  aggregate position in the existing counter transaction. A caught-up consumer
  can skip a process-manager tail. Other reads examine at most four pages of
  64 items, returning an incomplete observation when the bound prevents a decision
  or an older item lacks a timestamp.
- The delay queue counts active commands whose original due time has passed.
  Future, cancelled and completed commands do not age into an alert.
- Projection checkpoints record success in the transaction that advances the
  position. A duplicate, rollback or filtered skip cannot refresh that timestamp.
  A consumer can ignore events indefinitely, so an old success time alone never
  triggers the alert.

## One registration for aggregate event schemas

[The shared registration](../../src/Application/AggregateEventSchema.cs) supplies
the aggregate type providers and upcasters to API, Workers, Admin and the seeder.
The standalone migration demo uses the Sales subset. Hosts still select transport,
storage and process-manager types. The historical order draft reader honors a
channel written by an earlier migration demo under version 1 and otherwise uses
the existing fallback. New drafts use version 2. The
[parity tests](../../tests/IntegrationTests/Parity/AggregateEventSchemaTests.cs)
exercise the three host graphs and representative stored drafts.
