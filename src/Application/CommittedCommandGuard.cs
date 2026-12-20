using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Application;

internal static class CommittedCommandGuard
{
    public static async Task CheckAsync(IEventStore store, StreamId stream, ICommandContext? context, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(context?.IdempotencyKey))
            CheckReceipt(await store.ReadCommandReceiptAsync(stream, context.IdempotencyKey, ct), context);
    }

    public static void Check(IEnumerable<EventMetadata> history, ICommandContext? context)
    {
        if (!string.IsNullOrWhiteSpace(context?.IdempotencyKey))
            CheckReceipt(history.FirstOrDefault(e => e.IdempotencyKey == context.IdempotencyKey), context);
    }

    private static void CheckReceipt(EventMetadata? receipt, ICommandContext context)
    {
        if (receipt is null) return;
        if (context.CommandFingerprint is { } requested)
            IdempotencyConflictException.EnsureMatch(receipt.CommandFingerprint, requested);
        throw new CommandAlreadyCommittedException();
    }
}
