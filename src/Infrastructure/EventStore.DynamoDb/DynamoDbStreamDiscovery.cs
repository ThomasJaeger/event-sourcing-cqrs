using System.Runtime.CompilerServices;

namespace EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;

// Our page-walking policy, separate from the SDK call so pagination can be pinned without
// inventing engine responses or requiring a table with hundreds of live shards.
internal static class DynamoDbStreamDiscovery
{
    public static async Task<string?> FindEnabledAsync(
        Func<string?, CancellationToken, Task<DynamoDbStreamPage>> readPage,
        Func<string, CancellationToken, Task<bool>> isEnabled,
        CancellationToken ct = default)
    {
        await foreach (var arn in ReadAllAsync(readPage, ct))
        {
            if (await isEnabled(arn, ct))
                return arn;
        }

        return null;
    }

    public static async IAsyncEnumerable<string> ReadAllAsync(
        Func<string?, CancellationToken, Task<DynamoDbStreamPage>> readPage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        string? after = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await readPage(after, ct);
            foreach (var id in page.Ids)
            {
                ct.ThrowIfCancellationRequested();
                yield return id;
            }
            after = page.Continuation;
        }
        while (!string.IsNullOrEmpty(after));
    }
}

internal sealed record DynamoDbStreamPage(IReadOnlyList<string> Ids, string? Continuation);
