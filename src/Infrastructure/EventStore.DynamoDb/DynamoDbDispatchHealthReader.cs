using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using EventSourcingCqrs.Domain.Abstractions;
using Microsoft.Extensions.Options;

namespace EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;

public sealed class DynamoDbDispatchHealthReader(
    IAmazonDynamoDB client, IOptions<DynamoDbEventStoreOptions> options) : IDispatchHealthReader
{
    public string CheckpointName => DynamoDbStreamDispatchService.CheckpointName;

    public async Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct)
    {
        var position = checkpoint?.Position ?? 0;
        var idle = new DispatchHealth("DynamoDB stream", null, null, checkpoint?.LastSuccessUtc, null);
        var table = options.Value.TableName;
        var counter = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table, Key = DynamoDbEventStore.CounterKey(), ConsistentRead = true,
        }, ct);
        if (counter.Item is not { Count: > 0 })
            throw new InvalidOperationException("The DynamoDB event counter is missing.");

        var head = Parse(counter.Item[DynamoDbSchema.CounterValueAttribute]);
        if (position >= head || (counter.Item.TryGetValue(DynamoDbSchema.LastAggregateAttribute, out var last)
            && position >= Parse(last)))
            return idle;

        // A filter runs after DynamoDB has read a page. Bound the investigation
        // even when process-manager events fill several consecutive pages.
        var query = new QueryRequest
        {
            TableName = table,
            KeyConditionExpression = "pk = :log AND sk BETWEEN :first AND :last",
            FilterExpression = "NOT begins_with(#stream, :prefix)",
            ProjectionExpression = "sk, #enqueued",
            ExpressionAttributeNames = new()
            {
                ["#stream"] = DynamoDbSchema.StreamIdAttribute,
                ["#enqueued"] = DynamoDbSchema.EnqueuedUtcAttribute,
            },
            ExpressionAttributeValues = new()
            {
                [":log"] = new AttributeValue { S = DynamoDbSchema.LogPartitionKey },
                [":prefix"] = new AttributeValue { S = StreamPrefixes.ProcessManagerPrefix },
                [":first"] = new AttributeValue { N = (position + 1).ToString(CultureInfo.InvariantCulture) },
                [":last"] = new AttributeValue { N = head.ToString(CultureInfo.InvariantCulture) },
            },
            ConsistentRead = true,
            ScanIndexForward = true,
            Limit = 64,
        };
        for (var i = 0; i < 4; i++)
        {
            var page = await client.QueryAsync(query, ct);
            if (page.Items is { Count: > 0 })
            {
                var first = page.Items[0];
                var timed = first.TryGetValue(DynamoDbSchema.EnqueuedUtcAttribute, out var since);
                return idle with
                {
                    PendingPosition = Parse(first[DynamoDbSchema.SortKeyAttribute]),
                    PendingSinceUtc = timed ? DateTimeOffset.FromUnixTimeMilliseconds(Parse(since!)) : null,
                    Incomplete = !timed,
                };
            }
            if (page.LastEvaluatedKey is not { Count: > 0 }) return idle;
            query.ExclusiveStartKey = page.LastEvaluatedKey;
        }

        return idle with { Incomplete = true };
    }

    private static long Parse(AttributeValue attribute)
        => long.Parse(attribute.N, CultureInfo.InvariantCulture);
}
