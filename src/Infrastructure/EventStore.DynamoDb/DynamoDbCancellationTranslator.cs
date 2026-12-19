using Amazon.DynamoDBv2.Model;

namespace EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;

// What an append does about a cancelled transaction.
//
// Public while the translator that returns it stays internal, which is the narrowest shape that
// works: xUnit needs a public test class, and a public method cannot take an internal parameter, so
// the facts that pin the mapping cannot name a verdict the assembly hides. Nothing outside the
// adapter can produce one of these, because the only thing that returns them is internal.
public enum CancellationVerdict
{
    // A transaction is in progress or another writer took the position. Re-read and retry.
    Contention,

    // The stream version is taken. Terminal: retrying re-reads the counter and fails the same way.
    VersionConflict,

    // A reused event id, or a shape this translator does not recognize. Propagate untranslated.
    Propagate,
}

// The positional mapping from a cancelled transaction to what the append does next. Pure: a reason
// array and the append's event count in, a verdict out. No client, no I/O, no throwing.
//
// It is a seam of its own because the mapping is the adapter's most consequential branch and its
// least reachable one. Getting it wrong is silent: a version conflict read as contention retries
// forever, and a duplicate event id read as a version conflict arrives dressed as the concurrency
// contract, which a handler would retry as though the bug were a race. The live engine cannot
// produce these shapes on demand, so the facts that pin them construct reason arrays directly
// against this method, which is a pure function and needs no engine at all.
internal static class DynamoDbCancellationTranslator
{
    // DynamoDB reports one reason per item. Only ConditionalCheckFailed
    // identifies a taken key. A TransactionConflict can occur at any index.
    // Preserve the original exception on incomplete responses, throttling,
    // validation errors, or an unknown code, even alongside a failed condition.
    public static CancellationVerdict Translate(
        IReadOnlyList<CancellationReason>? reasons, int eventCount)
    {
        if (eventCount < 1 || reasons?.Count != 1 + DynamoDbSchema.ItemsPerEvent * eventCount)
            return CancellationVerdict.Propagate;

        var contention = false;
        var versionConflict = false;
        for (var i = 0; i < reasons.Count; i++)
        {
            switch (reasons[i]?.Code)
            {
                case "None":
                    break;
                case "TransactionConflict":
                    contention = true;
                    break;
                case "ConditionalCheckFailed":
                    if (DynamoDbSchema.IsEventIdRowIndex(i, eventCount))
                        return CancellationVerdict.Propagate;
                    if (DynamoDbSchema.IsEventRowIndex(i, eventCount))
                        versionConflict = true;
                    else if (i == DynamoDbSchema.CounterIndex || DynamoDbSchema.IsLogRowIndex(i, eventCount))
                        contention = true;
                    break;
                default:
                    return CancellationVerdict.Propagate;
            }
        }

        // A taken version is terminal even when the counter lost its race too.
        if (versionConflict) return CancellationVerdict.VersionConflict;
        return contention ? CancellationVerdict.Contention : CancellationVerdict.Propagate;
    }
}
