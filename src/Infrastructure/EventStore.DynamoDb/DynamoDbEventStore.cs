using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Infrastructure.Versioning;
using Microsoft.Extensions.Options;

namespace EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;

// The DynamoDB event store (ADR 0049). One table holds everything: aggregate rows, PM
// rows, the position counter, and the log partition that carries global ordering. DynamoDB has no
// cheap cross-table transaction, and an append has to move all of them at once, so they share a
// table by necessity rather than by preference.
//
// The trade-offs ADR 0049 asks to be written down, in present tense, because they are what this
// engine costs today rather than what it might cost later.
//
// The counter is a serialization point, and it is the design's price. ADR 0044 binds every adapter
// to commit-ordered visibility of a single global position. The relational adapters get that from
// an append lock, KurrentDB from its single-writer $all log, and DynamoDB has nothing of the kind:
// no engine-assigned global sequence exists, so this adapter draws positions by reading one
// counter row and conditionally advancing it inside the append's own transaction. Every writer in
// the deployment contends for that row no matter which stream it writes. A spike against the live
// engine measured 12 writers on distinct streams landing 300 appends in 1667 attempts, 82% of them
// cancelled, one writer retrying 42 times, at roughly 19 appends/s. That is not a tuning problem
// to be optimized away later; it is what one global position costs on this engine, and a
// deployment that needs more write throughput than this needs a different ordering guarantee, not
// a bigger table.
//
// The log partition is hot by construction. Every event writes a row under one partition key, so
// the whole deployment's write traffic lands on one DynamoDB partition, which is the shape the
// engine's own guidance tells you to avoid. It is here because the alternative does not work: see
// the GSI note below. Reading the feed is a single Query, which is the compensation.
//
// Every read this adapter issues is a ConsistentRead. The port's readers are projections and
// replays resuming from a checkpoint, and an eventually-consistent read can miss a row below its
// own high-water mark, which would silently break the resume contract (ADR 0044). Consistent reads
// cost twice as much and cannot be served from a GSI, and both of those follow from the same
// choice.
//
// The GSI the plan proposed is dead, and the refutation is the reason the log partition exists.
// ADR 0049's rejected GSI option proposed a Global Secondary Index for global ordering and replay. DynamoDB rejects
// ConsistentRead against a GSI outright: "Consistent reads are not supported on global secondary
// indexes" (ValidationException), measured against the live engine. A GSI-backed global position
// therefore cannot serve the strongly-consistent ordered read ADR 0044 requires, so ordering rides
// a log partition on the base table, which ConsistentRead does serve. ADR 0049 records the
// refutation, the substrate, and the hot-partition cost it buys.
public sealed class DynamoDbEventStore : IEventStore, IEventStreamPageReader
{
    private readonly IAmazonDynamoDB _client;
    private readonly EventTypeRegistry _registry;
    private readonly ProcessManagerEventTypeRegistry _pmRegistry;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly DynamoDbEventStoreOptions _options;
    private readonly EventUpcasterPipeline _pipeline;

    public DynamoDbEventStore(
        IAmazonDynamoDB client,
        EventTypeRegistry registry,
        ProcessManagerEventTypeRegistry pmRegistry,
        JsonSerializerOptions jsonOptions,
        IOptions<DynamoDbEventStoreOptions> options,
        EventUpcasterPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(pmRegistry);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pipeline);
        _client = client;
        _registry = registry;
        _pmRegistry = pmRegistry;
        _jsonOptions = jsonOptions;
        _options = options.Value;
        _pipeline = pipeline;
    }

    public Task AppendAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<EventEnvelope> events,
        CancellationToken ct)
    {
        var batch = EventAppend.Prepare(streamId, expectedVersion, events);

        var rows = batch
            .Select(e => new AppendRow(
                e.StreamId, e.StreamVersion, e.EventId, e.EventVersion,
                _registry.NameForAppend(e, _pipeline), e.Payload, e.Metadata, e.OccurredUtc))
            .ToList();

        return AppendRowsAsync(streamId, expectedVersion, rows, ct);
    }

    public Task AppendProcessManagerEventsAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<ProcessManagerEventEnvelope> events,
        CancellationToken ct)
    {
        var batch = EventAppend.Prepare(streamId, expectedVersion, events);

        // PM events land in the same table and draw from the same counter as aggregate events, so
        // one global sequence spans both append paths (ADR 0013 keeps them apart at the type level,
        // not at the storage level). They skip no outbox because this engine has none.
        var rows = batch
            .Select(e => new AppendRow(
                e.StreamId, e.StreamVersion, e.EventId, e.EventVersion,
                _pmRegistry.NameFor(e.Payload.GetType()), e.Payload, e.Metadata, e.OccurredUtc))
            .ToList();

        return AppendRowsAsync(streamId, expectedVersion, rows, ct);
    }

    private async Task AppendRowsAsync(
        StreamId streamId, int expectedVersion, IReadOnlyList<AppendRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        GuardItemBudget(rows.Count);
        if (expectedVersion > 0)
            await RequirePredecessorAsync(streamId, expectedVersion, ct);

        // The cap makes a writer that keeps losing the counter race fail loudly rather than spin
        // forever. Contention is this engine's normal case, so the default is generous.
        var cap = _options.MaxAppendAttempts;
        TransactionCanceledException? lastContention = null;
        for (var attempt = 1; attempt <= cap; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var counter = await ReadCounterAsync(ct);
            var items = BuildTransactionItems(counter, rows);

            try
            {
                await _client.TransactWriteItemsAsync(
                    new TransactWriteItemsRequest { TransactItems = items }, ct);
                return;
            }
            catch (TransactionCanceledException cancelled)
            {
                // The mapping lives in DynamoDbCancellationTranslator, which is pure and pinned
                // directly. This is the only place a verdict turns into control flow.
                switch (DynamoDbCancellationTranslator.Translate(
                    cancelled.CancellationReasons, rows.Count))
                {
                    case CancellationVerdict.VersionConflict:
                        throw new ConcurrencyException(streamId, expectedVersion);
                    case CancellationVerdict.Contention:
                        lastContention = cancelled;
                        if (attempt < cap)
                            await Task.Delay(BackoffFor(attempt), ct);
                        break;
                    default:
                        throw;
                }
            }
        }

        throw new DynamoDbPositionContentionException(cap, lastContention!);
    }

    // An existing predecessor is immutable. A consistent read can prove it once,
    // outside the retry loop, without spending a 101st transaction item on a full
    // batch. The conditional put of version N+1 still decides concurrent writes.
    private async Task RequirePredecessorAsync(StreamId streamId, int expectedVersion, CancellationToken ct)
    {
        var previous = await _client.GetItemAsync(new GetItemRequest
        {
            TableName = _options.TableName,
            Key = new()
            {
                [DynamoDbSchema.PartitionKeyAttribute] = new AttributeValue { S = streamId.Value },
                [DynamoDbSchema.SortKeyAttribute] = Number(expectedVersion),
            },
            ProjectionExpression = DynamoDbSchema.SortKeyAttribute,
            ConsistentRead = true
        }, ct);
        if (previous.Item is not { Count: > 0 })
            throw new ConcurrencyException(streamId, expectedVersion);
    }

    private static void GuardItemBudget(int eventCount)
    {
        var itemCount = 1 + (eventCount * DynamoDbSchema.ItemsPerEvent);
        if (itemCount > DynamoDbSchema.TransactionItemLimit)
        {
            throw new DynamoDbAppendTooLargeException(
                eventCount, itemCount, DynamoDbSchema.TransactionItemLimit);
        }
    }

    // Full-jitter exponential, the shape OutboxRetryPolicy carries, at durations an append path can
    // afford: milliseconds where the outbox spends seconds. The spread matters more than the curve,
    // and the spread is what this fixes. The previous policy was linear and saturated every writer
    // into a 25ms to 39ms band by the thirteenth attempt, so twelve writers that collided once
    // retried inside the same 14ms window and collided again; a policy whose whole job is to pull
    // contenders apart was holding them together. Full jitter draws from the entire interval below
    // the ceiling, which is what separates them.
    //
    // Base and ceiling are private constants rather than options. No host has a reason to tune an
    // append's retry rhythm, and the cap above is the knob that carries the design decision.
    private const double BackoffBaseMilliseconds = 2;
    private const double BackoffCeilingMilliseconds = 50;

    private static TimeSpan BackoffFor(int attempt)
    {
        var ceiling = Math.Min(
            Math.Pow(2, attempt - 1) * BackoffBaseMilliseconds, BackoffCeilingMilliseconds);
        return TimeSpan.FromMilliseconds(ceiling * Random.Shared.NextDouble());
    }

    private async Task<long> ReadCounterAsync(CancellationToken ct)
    {
        var read = await _client.GetItemAsync(
            new GetItemRequest
            {
                TableName = _options.TableName,
                Key = CounterKey(),
                ConsistentRead = true,
            },
            ct);

        if (read.Item is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"The position counter row is missing from table '{_options.TableName}'. " +
                $"DynamoDbTableProvisioner seeds it; the table was not provisioned.");
        }

        return long.Parse(
            read.Item[DynamoDbSchema.CounterValueAttribute].N, CultureInfo.InvariantCulture);
    }

    // The layout here is the invariant DynamoDbSchema documents and the cancellation translator
    // reads back.
    private List<TransactWriteItem> BuildTransactionItems(long counter, IReadOnlyList<AppendRow> rows)
    {
        // Update the aggregate high-water mark in the existing counter write.
        // An idle status check can then skip an arbitrarily long PM-only tail.
        var aggregate = !rows[0].StreamId.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal);
        var items = new List<TransactWriteItem>(1 + (rows.Count * DynamoDbSchema.ItemsPerEvent))
        {
            new()
            {
                Update = new Update
                {
                    TableName = _options.TableName,
                    Key = CounterKey(),
                    UpdateExpression = aggregate
                        ? $"SET #c = :next, {DynamoDbSchema.LastAggregateAttribute} = :next"
                        : "SET #c = :next",
                    ConditionExpression = "#c = :current",
                    ExpressionAttributeNames = new() { ["#c"] = DynamoDbSchema.CounterValueAttribute },
                    ExpressionAttributeValues = new()
                    {
                        [":current"] = Number(counter),
                        [":next"] = Number(counter + rows.Count),
                    },
                },
            },
        };

        items.AddRange(rows.Select((row, i) => new TransactWriteItem
        {
            Put = new Put
            {
                TableName = _options.TableName,
                Item = EventRow(row, counter + 1 + i),
                ConditionExpression = $"attribute_not_exists({DynamoDbSchema.SortKeyAttribute})",
            },
        }));

        items.AddRange(rows.Select((row, i) => new TransactWriteItem
        {
            Put = new Put
            {
                TableName = _options.TableName,
                Item = LogRow(row, counter + 1 + i),
                ConditionExpression = $"attribute_not_exists({DynamoDbSchema.SortKeyAttribute})",
            },
        }));

        items.AddRange(rows.Select(row => new TransactWriteItem
        {
            Put = new Put
            {
                TableName = _options.TableName,
                Item = new()
                {
                    [DynamoDbSchema.PartitionKeyAttribute] =
                        new AttributeValue { S = DynamoDbSchema.EventIdPartitionKeyPrefix + row.EventId },
                    [DynamoDbSchema.SortKeyAttribute] = Number(0),
                },
                ConditionExpression = $"attribute_not_exists({DynamoDbSchema.PartitionKeyAttribute})",
            },
        }));

        return items;
    }

    private Dictionary<string, AttributeValue> EventRow(AppendRow row, long position)
    {
        var item = Envelope(row, position);
        item[DynamoDbSchema.PartitionKeyAttribute] = new AttributeValue { S = row.StreamId.Value };
        item[DynamoDbSchema.SortKeyAttribute] = Number(row.Version);
        return item;
    }

    // The log row carries the whole envelope, not a pointer to it. ReadAllAsync is then one Query
    // on one partition rather than a fan-out of per-stream reads, which is what makes the hot
    // partition worth its cost. The duplication is the trade.
    private Dictionary<string, AttributeValue> LogRow(AppendRow row, long position)
    {
        var item = Envelope(row, position);
        item[DynamoDbSchema.PartitionKeyAttribute] =
            new AttributeValue { S = DynamoDbSchema.LogPartitionKey };
        item[DynamoDbSchema.SortKeyAttribute] = Number(position);
        item[DynamoDbSchema.EnqueuedUtcAttribute] = Number(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return item;
    }

    private Dictionary<string, AttributeValue> Envelope(AppendRow row, long position)
        => new()
        {
            [DynamoDbSchema.StreamIdAttribute] = new AttributeValue { S = row.StreamId.Value },
            [DynamoDbSchema.VersionAttribute] = Number(row.Version),
            [DynamoDbSchema.EventIdAttribute] = new AttributeValue { S = row.EventId.ToString() },
            // Preserve both stored attributes for existing readers. Resolve the
            // envelope label and hydration type from the same registration.
            [DynamoDbSchema.EventTypeAttribute] = new AttributeValue { S = row.TypeName },
            [DynamoDbSchema.EventVersionAttribute] = Number(row.EventVersion),
            [DynamoDbSchema.PayloadAttribute] =
                new AttributeValue { S = JsonSerializer.Serialize(row.Payload, row.Payload.GetType(), _jsonOptions) },
            [DynamoDbSchema.MetadataAttribute] =
                new AttributeValue { S = JsonSerializer.Serialize(row.Metadata, _jsonOptions) },
            [DynamoDbSchema.OccurredUtcAttribute] =
                new AttributeValue { S = row.OccurredUtc.ToString("O", CultureInfo.InvariantCulture) },
            [DynamoDbSchema.PositionAttribute] = Number(position),
            [DynamoDbSchema.TypeNameAttribute] = new AttributeValue { S = row.TypeName },
            // Lifted out of the metadata JSON so ReadAllForTenantAsync can filter on it
            // server-side. Written from the same metadata value hydration reads back, so the
            // top-level copy and the document copy come from one source and cannot drift.
            [DynamoDbSchema.TenantAttribute] =
                new AttributeValue { S = row.Metadata.Tenant.Value.ToString("N") },
        };

    public async Task<int> ReadHeadVersionAsync(StreamId stream, CancellationToken ct)
    {
        var result = await _client.QueryAsync(new QueryRequest
        {
            TableName = _options.TableName,
            KeyConditionExpression = $"{DynamoDbSchema.PartitionKeyAttribute} = :pk",
            ExpressionAttributeValues = new() { [":pk"] = new AttributeValue { S = stream.Value } },
            ProjectionExpression = DynamoDbSchema.SortKeyAttribute,
            ConsistentRead = true,
            ScanIndexForward = false,
            Limit = 1,
        }, ct);
        return result.Items.Count == 0 ? 0
            : int.Parse(result.Items[0][DynamoDbSchema.SortKeyAttribute].N, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<EventHeader>> ReadHeadersAsync(
        StreamId stream, StreamVersionRange range, CancellationToken ct)
    {
        var headers = new List<EventHeader>(range.Count);
        await foreach (var row in VersionRows(stream, range, headersOnly: true, ct))
        {
            headers.Add(new EventHeader(
                int.Parse(row[DynamoDbSchema.SortKeyAttribute].N, CultureInfo.InvariantCulture),
                row[DynamoDbSchema.EventTypeAttribute].S,
                _pipeline.CurrentVersionFor(row[DynamoDbSchema.TypeNameAttribute].S),
                ReadOccurredUtc(row), long.Parse(row[DynamoDbSchema.PositionAttribute].N, CultureInfo.InvariantCulture),
                ReadMetadata(row)));
        }
        return headers;
    }

    public async Task<IReadOnlyList<EventEnvelope>> ReadRangeAsync(
        StreamId stream, StreamVersionRange range, CancellationToken ct)
    {
        var events = new List<EventEnvelope>(range.Count);
        await foreach (var row in VersionRows(stream, range, headersOnly: false, ct))
            events.Add(HydrateAggregate(row));
        return events;
    }

    // The sort key is the stream version. BETWEEN bounds the entire query,
    // including any continuation pages caused by DynamoDB's response limit.
    private IAsyncEnumerable<Dictionary<string, AttributeValue>> VersionRows(
        StreamId stream, StreamVersionRange range, bool headersOnly, CancellationToken ct)
        => QueryPartitionAsync(
            $"{DynamoDbSchema.PartitionKeyAttribute} = :pk AND {DynamoDbSchema.SortKeyAttribute} BETWEEN :first AND :last",
            new()
            {
                [":pk"] = new AttributeValue { S = stream.Value },
                [":first"] = Number(range.First),
                [":last"] = Number(range.Last),
            },
            ct, headerProjection: headersOnly);

    public async Task<IReadOnlyList<EventEnvelope>> ReadStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);

        var rows = QueryPartitionAsync(
            $"{DynamoDbSchema.PartitionKeyAttribute} = :pk AND {DynamoDbSchema.SortKeyAttribute} > :from",
            new() { [":pk"] = new AttributeValue { S = streamId.Value }, [":from"] = Number(fromVersion) },
            ct);

        var events = new List<EventEnvelope>();
        await foreach (var row in rows)
            events.Add(HydrateAggregate(row));
        return events;
    }

    public async Task<IReadOnlyList<ProcessManagerEventEnvelope>> ReadProcessManagerStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);

        // The guard is on the shape of the id, not on whether the stream exists: PM payloads
        // resolve through a separate registry (ADR 0013), so a caller reaching for one with an
        // aggregate id has a bug and gets told (ADR 0011). Matching the relational adapters'
        // ArgumentException keeps the shipped stores raising one type, which the contract suite
        // pins loosely on purpose.
        if (!streamId.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "ReadProcessManagerStreamAsync requires a process-manager stream id " +
                $"(pm- prefix); got '{streamId}'.",
                nameof(streamId));
        }

        var rows = QueryPartitionAsync(
            $"{DynamoDbSchema.PartitionKeyAttribute} = :pk AND {DynamoDbSchema.SortKeyAttribute} > :from",
            new() { [":pk"] = new AttributeValue { S = streamId.Value }, [":from"] = Number(fromVersion) },
            ct);

        var events = new List<ProcessManagerEventEnvelope>();
        await foreach (var row in rows)
            events.Add(HydrateProcessManager(row));
        return events;
    }

    public async IAsyncEnumerable<EventEnvelope> ReadAllAsync(
        long fromPosition,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var rows = QueryPartitionAsync(
            $"{DynamoDbSchema.PartitionKeyAttribute} = :pk AND {DynamoDbSchema.SortKeyAttribute} > :from",
            new()
            {
                [":pk"] = new AttributeValue { S = DynamoDbSchema.LogPartitionKey },
                [":from"] = Number(fromPosition),
            },
            ct);

        await foreach (var row in rows)
        {
            if (IsAggregateRow(row))
                yield return HydrateAggregate(row);
        }
    }

    public async IAsyncEnumerable<EventEnvelope> ReadAllForTenantAsync(
        TenantId tenant,
        long fromPosition,
        long toPositionInclusive,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // The tenant predicate runs server-side on the log partition's own Query. It is a
        // FilterExpression rather than a key condition, so DynamoDB still reads every row in the
        // position window and then drops the ones that do not match: the read capacity is the
        // window's, not the tenant's. What it buys is that other tenants' payloads never cross the
        // wire or get deserialized, which is the part that matters on a partition carrying every
        // tenant's traffic. Narrowing the capacity too would need the tenant in a key, and no key
        // on this table can carry it without giving up the single ordered feed.
        var rows = QueryPartitionAsync(
            $"{DynamoDbSchema.PartitionKeyAttribute} = :pk " +
            $"AND {DynamoDbSchema.SortKeyAttribute} BETWEEN :from AND :to",
            new()
            {
                [":pk"] = new AttributeValue { S = DynamoDbSchema.LogPartitionKey },
                // fromPosition is exclusive and BETWEEN is inclusive on both ends, so the floor
                // moves up one. Positions are integers, so this is exact rather than approximate.
                [":from"] = Number(fromPosition + 1),
                [":to"] = Number(toPositionInclusive),
                [":tenant"] = new AttributeValue { S = tenant.Value.ToString("N") },
            },
            ct,
            filterExpression: $"{DynamoDbSchema.TenantAttribute} = :tenant");

        await foreach (var row in rows)
        {
            if (IsAggregateRow(row))
                yield return HydrateAggregate(row);
        }
    }

    // The feed excludes PM streams (ADR 0013): projections derive workflow state from aggregate
    // events and never from PM streams. The log carries both, because the committed-position
    // sequence spans both append paths, so the exclusion is a read-side filter rather than a
    // write-side one.
    private static bool IsAggregateRow(Dictionary<string, AttributeValue> row)
        => !row[DynamoDbSchema.StreamIdAttribute].S
            .StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal);

    // A filtered page can come back empty with a continuation key, because the filter runs after
    // the page is read: the loop keys on LastEvaluatedKey and never on the item count.
    // Yield each page before fetching its successor so catch-up and rebuild keep bounded memory.
    private async IAsyncEnumerable<Dictionary<string, AttributeValue>> QueryPartitionAsync(
        string keyCondition,
        Dictionary<string, AttributeValue> values,
        [EnumeratorCancellation] CancellationToken ct,
        string? filterExpression = null,
        bool headerProjection = false)
    {
        Dictionary<string, AttributeValue>? start = null;

        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await _client.QueryAsync(
                new QueryRequest
                {
                    TableName = _options.TableName,
                    KeyConditionExpression = keyCondition,
                    FilterExpression = filterExpression,
                    ProjectionExpression = headerProjection ? "#sk, #event, #type, #time, #pos, #meta" : null,
                    ExpressionAttributeNames = headerProjection ? new()
                    {
                        ["#sk"] = DynamoDbSchema.SortKeyAttribute,
                        ["#event"] = DynamoDbSchema.EventTypeAttribute,
                        ["#type"] = DynamoDbSchema.TypeNameAttribute,
                        ["#time"] = DynamoDbSchema.OccurredUtcAttribute,
                        ["#pos"] = DynamoDbSchema.PositionAttribute,
                        ["#meta"] = DynamoDbSchema.MetadataAttribute,
                    } : null,
                    ExpressionAttributeValues = values,
                    ConsistentRead = true,
                    ScanIndexForward = true,
                    ExclusiveStartKey = start,
                },
                ct);

            foreach (var row in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                yield return row;
            }
            start = page.LastEvaluatedKey is { Count: > 0 } ? page.LastEvaluatedKey : null;
        }
        while (start is not null);
    }

    private EventEnvelope HydrateAggregate(Dictionary<string, AttributeValue> row)
    {
        var streamId = StreamId.Parse(row[DynamoDbSchema.StreamIdAttribute].S);
        var typeName = row[DynamoDbSchema.TypeNameAttribute].S;
        var storedVersion = int.Parse(
            row[DynamoDbSchema.EventVersionAttribute].N, CultureInfo.InvariantCulture);
        Type clrType;
        try
        {
            clrType = _pipeline.ResolveType(typeName, storedVersion);
        }
        catch (UnknownEventTypeException ex)
        {
            throw new UnknownEventTypeException(typeName, streamId, ex);
        }

        var payload = (IDomainEvent)JsonSerializer.Deserialize(
            row[DynamoDbSchema.PayloadAttribute].S, clrType, _jsonOptions)!;
        payload = _pipeline.Upcast(typeName, storedVersion, payload);

        return new EventEnvelope(
            StreamId: streamId,
            StreamVersion: int.Parse(row[DynamoDbSchema.VersionAttribute].N, CultureInfo.InvariantCulture),
            EventId: Guid.Parse(row[DynamoDbSchema.EventIdAttribute].S),
            EventType: row[DynamoDbSchema.EventTypeAttribute].S,
            EventVersion: _pipeline.CurrentVersionFor(typeName),
            Payload: payload,
            Metadata: ReadMetadata(row),
            OccurredUtc: ReadOccurredUtc(row),
            GlobalPosition: long.Parse(row[DynamoDbSchema.PositionAttribute].N, CultureInfo.InvariantCulture));
    }

    private ProcessManagerEventEnvelope HydrateProcessManager(Dictionary<string, AttributeValue> row)
    {
        var streamId = StreamId.Parse(row[DynamoDbSchema.StreamIdAttribute].S);
        var typeName = row[DynamoDbSchema.TypeNameAttribute].S;
        Type clrType;
        try
        {
            clrType = _pmRegistry.TypeFor(typeName);
        }
        catch (UnknownEventTypeException ex)
        {
            throw new UnknownEventTypeException(typeName, streamId, ex);
        }

        var payload = (IProcessManagerEvent)JsonSerializer.Deserialize(
            row[DynamoDbSchema.PayloadAttribute].S, clrType, _jsonOptions)!;

        return new ProcessManagerEventEnvelope(
            StreamId: streamId,
            StreamVersion: int.Parse(row[DynamoDbSchema.VersionAttribute].N, CultureInfo.InvariantCulture),
            EventId: Guid.Parse(row[DynamoDbSchema.EventIdAttribute].S),
            EventType: row[DynamoDbSchema.EventTypeAttribute].S,
            EventVersion: int.Parse(row[DynamoDbSchema.EventVersionAttribute].N, CultureInfo.InvariantCulture),
            Payload: payload,
            Metadata: ReadMetadata(row),
            OccurredUtc: ReadOccurredUtc(row),
            GlobalPosition: long.Parse(row[DynamoDbSchema.PositionAttribute].N, CultureInfo.InvariantCulture));
    }

    // The shared tolerant read (ADR 0048): a pre-tenancy row carries no tenant, and the coalesce
    // maps it to the default rather than handing a null tenant downstream.
    private EventMetadata ReadMetadata(Dictionary<string, AttributeValue> row)
        => EventMetadataReader.Read(row[DynamoDbSchema.MetadataAttribute].S, _jsonOptions);

    private static DateTime ReadOccurredUtc(Dictionary<string, AttributeValue> row)
        => DateTime.Parse(
            row[DynamoDbSchema.OccurredUtcAttribute].S,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

    private static AttributeValue Number(long value)
        => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    internal static Dictionary<string, AttributeValue> CounterKey()
        => new()
        {
            [DynamoDbSchema.PartitionKeyAttribute] =
                new AttributeValue { S = DynamoDbSchema.CounterPartitionKey },
            [DynamoDbSchema.SortKeyAttribute] = Number(0),
        };

    // One append's worth of one event, flattened out of whichever envelope type it arrived in, so
    // the two append paths share the transaction builder rather than duplicating it.
    private sealed record AppendRow(
        StreamId StreamId,
        int Version,
        Guid EventId,
        int EventVersion,
        string TypeName,
        object Payload,
        EventMetadata Metadata,
        DateTime OccurredUtc);
}
