using System.Runtime.CompilerServices;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.Domain.Fulfillment.ReadModels;

namespace EventSourcingCqrs.ProcessManagers;

// Chapter 10. A tenant has one inventory stream per SKU. Serialize lines that
// share it and limit the number of simultaneous lookups and writes per workflow.
internal static class InventoryLineDispatch
{
    private const int BatchSize = 8;

    internal readonly record struct Result(ShipmentLine Line, Guid? InventoryId, DomainException? Rejection);

    public static async IAsyncEnumerable<Result> RunAsync(
        IEnumerable<ShipmentLine> lines, ISkuToInventoryIdStore lookup,
        Func<ShipmentLine, Guid, Task> send, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var batch in lines.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var results = new Result[batch.Length];
            var groups = batch.Index().GroupBy(pair => pair.Item.Sku, StringComparer.Ordinal);
            await Task.WhenAll(groups.Select(async group =>
            {
                var inventoryId = await lookup.GetInventoryIdAsync(group.Key, ct);
                foreach (var (index, line) in group)
                {
                    ct.ThrowIfCancellationRequested();
                    results[index] = await DispatchAsync(line, inventoryId, send);
                }
            }));

            // Record outcomes in order even when different SKUs finish out of order.
            foreach (var result in results)
                yield return result;
        }
    }

    private static async Task<Result> DispatchAsync(
        ShipmentLine line, Guid? inventoryId, Func<ShipmentLine, Guid, Task> send)
    {
        if (inventoryId is null)
            return new Result(line, null, null);
        try
        {
            await send(line, inventoryId.Value);
            return new Result(line, inventoryId, null);
        }
        catch (DomainException rejection)
        {
            // Only a business rejection is final. A concurrency conflict escapes
            // for redelivery with the same per-line command receipts.
            return new Result(line, inventoryId, rejection);
        }
    }
}
