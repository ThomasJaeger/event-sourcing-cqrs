namespace EventSourcingCqrs.Domain.Abstractions;

// Process managers record their own transitions in a dedicated stream (ADR 0012).
// A repository snapshots the pending batch and acknowledges exactly that batch
// after persistence, just as it does for aggregates.
public abstract class ProcessManager
{
    private readonly List<IProcessManagerEvent> _uncommitted = [];

    protected ProcessManager(StreamId streamId)
    {
        StreamId = streamId;
    }

    public StreamId StreamId { get; }

    public int Version { get; private set; }

    protected void RecordTransition(IProcessManagerEvent @event)
    {
        Apply(@event);
        _uncommitted.Add(@event);
        Version++;
    }

    public void LoadFromHistory(IEnumerable<IProcessManagerEvent> history)
    {
        foreach (var @event in history)
        {
            Apply(@event);
            Version++;
        }
    }

    public IReadOnlyList<IProcessManagerEvent> GetUncommittedEvents() => _uncommitted.ToArray();

    internal void MarkCommitted(int count) => _uncommitted.RemoveRange(0, count);

    // Explicitly acknowledge the whole buffer for callers managing their own persistence.
    public void MarkCommitted() => _uncommitted.Clear();

    protected abstract void Apply(IProcessManagerEvent @event);
}
