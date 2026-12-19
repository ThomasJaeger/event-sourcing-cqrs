# 0057. Append integrity and recovery

## Status

Implemented in the reference code (December 2026). Amends ADRs 0012, 0015, 0016, 0049, 0050, 0051,
0055 and 0056 where the behavior below differs.

## A stream has one next version

Uniqueness of a stream and version catches two writers trying to write version 4. It lets a
writer insert version 8 after version 3. Replay would then count four events while the store
would report a head of 8. Every subsequent write based on that replay would be suspect.

Both append methods take a copy of the batch and validate it before writing. Each envelope
must name the requested stream, belong to the right event family, and carry the next version.
The event ID must be nonempty and agree with metadata. The tenant must agree with the stream,
including the two-segment form for the default tenant. A payload and a positive schema
version that fits the relational `SMALLINT` columns are required. These are port invariants,
so [EventAppend](../../src/Domain.Abstractions/EventAppend.cs) owns them. Storage and
concurrency control remain local to each adapter.

For a well-formed, nonempty batch the engine must also confirm the expected version.

* PostgreSQL and SQL Server read the head under the same transaction lock that establishes
  commit order. An empty stream has version zero.
* KurrentDB enforces the expected revision through its native append operation.
* DynamoDB checks a positive predecessor with a strongly consistent read. The predecessor is
  immutable. A concurrent advance still loses the conditional write at the next version.
  This costs one extra read without consuming another transaction item, preserving the
  33-event limit. This reasoning depends on append-only history. It fails if individual
  stream rows can expire or be deleted.
* The in-memory store protects the head, event list and position allocation with one lock.

DynamoDB retries contention within its attempt budget. A conditional failure on a stream
version is a concurrency error. A transaction conflict can be transient even on that row.
Duplicate IDs, throttling, validation failures and incomplete or unfamiliar cancellation
details propagate to the caller. The adapter interprets positions only for recognized
[transaction cancellation reasons](https://docs.aws.amazon.com/amazondynamodb/latest/APIReference/API_TransactWriteItems.html).

## Stream discovery can fail before dispatch starts

DynamoDB can accept writes while its stream is still enabling. Workers follows the
continuations for streams and shards, then acquires iterators before its first drain.
If discovery or iterator acquisition fails at startup, it gives the stream one reconnect
interval to become ready. On each failed reconnect it logs the outage and drains the
ordered log from the saved checkpoint. A failed dispatch leaves that event unacknowledged.
The next successful connection acquires fresh iterators, drains once more and resumes
stream-triggered delivery. A quiet healthy feed still incurs no event-table polling.

## The registry owns the storage name

The aggregate repository asks the schema provider for the registered storage name before
looking up the current version. A renamed CLR type can keep its historical name. The four
persistent stores derive the name from the registered payload type and require the current
schema version on new aggregate writes. DynamoDB writes the same name into both its
envelope and hydration attributes. The upcaster pipeline caches the lineage for each
resolved name. An unknown name fails before it can enter that cache.

Historical versions remain readable. Writing a current payload labelled as version 1 of
a two-version lineage could silently discard a new field when the upcaster supplied its
default on read. The [contract tests](../../tests/EventStore.ContractTests/UpcastOnReadContractTests.cs)
exercise a valid historical read, an invalid write in a batch and a current round trip.

## Acknowledgement follows persistence

The aggregate and process-manager repositories both copy pending events and remove only
that prefix after a successful append. Reading a mutable buffer or clearing it before I/O
could lose work on failure. The public dequeue operation remains available to callers
that explicitly want to drain an aggregate. Concurrent use of a single instance is unsupported.

After a timeout the write may already be durable. Redispatch the original keyed command
through the pipeline so the repository can consult the receipt and load authoritative state.
Do not retry a stale object blindly. A snapshot can hide a receipt, so a load checks both
the stored receipt and the events arriving in the tail.

An unreadable snapshot, an invalid version or a restored identity mismatch falls back to
full replay. A nonempty tail still costs one stream read. When the tail is empty, the
repository checks for the snapshot's last event with a second read. This keeps a cache
restored ahead of the event database from inventing state or resurrecting a missing stream.
It applies only newer events that arrived between reads. A missing boundary forces a full
replay. Cancellation and failures reading authoritative events or receipts propagate.
Capture runs only if the instance still represents the version just saved. This checks
structural mistakes. It cannot establish the provenance of an otherwise plausible snapshot.

## A conflict can be retried

Two lines of an order may reserve the same SKU. Sending both commands concurrently could
make a successful reservation cause a conflict on the second line and trigger compensation.
Fulfillment and returns now process windows of eight lines. Each SKU has one sequential
group within a window. Different groups can progress together. Outcomes are consumed in
input order, independently of the bounded saves in ADR 0056.

A business rejection is an outcome. An optimistic conflict on a reservation or restock
escapes for redelivery with the original step keys. Other uses of `TrySendAsync` retain
their existing contract. Fulfillment checks the payment identifier and money value before
cancelling the timeout. Delivery can finish an order already completed by an operator
without a second completion event. This exception applies only to system dispatch.

## Storage boundaries

SQL Server migration 0007 gives the tenant and original UTF-8 key bytes a unique clustered
key. Unicode parameters protect both receipts and scheduled commands from conversion
through the connection's code page. Case, trailing spaces and Unicode normalization remain
significant. Direct storage calls and keyed dispatch share the 200-byte limit. PostgreSQL
migration 0030 gives a customer's lifetime value ten more integer digits, enough to sum
the supported order amounts up to the limit of the integer order count.

See the [production readiness guide](../production-readiness.md) for upgrade and recovery
steps. Historical events, snapshots and previously converted key text are unchanged.

## Manuscript reconciliation

The book's discussions of append validation, process-manager failures, idempotency,
snapshots and cumulative projections should reflect these boundaries. The examples in the
tagged release retain their original behavior. This change leaves the manuscript untouched.
