using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Infrastructure.Versioning;

// Maps storage-side event type names to CLR types and back. Two ordinal
// dictionaries because the storage name is an identifier, not natural
// language. Duplicate registration throws at the registration site so a
// composition-root misconfiguration surfaces at startup rather than as a
// silent overwrite at first use. Unknown lookups throw rather than return
// null so callers do not pass a null Type to a JSON deserializer.
//
// Pattern from Chapter 11. Consolidated here from the PostgreSQL, SQL Server,
// and KurrentDB adapters, which each carried a byte-identical copy until the
// third one fired ADR 0004's three-adapter revisit trigger (ADR 0048). The name
// a type is stored under is a versioning decision, not an engine decision: every
// engine has to agree on it or a payload written on one cannot be read on
// another. Phase 15's upcaster pipeline lands in this project beside it, reading
// the same storage names.
public sealed class EventTypeRegistry
{
    private readonly Dictionary<string, Type> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> _byType = [];

    public EventTypeRegistry Register<TEvent>() where TEvent : IDomainEvent
        => Register(typeof(TEvent));

    public EventTypeRegistry Register<TEvent>(string typeName) where TEvent : IDomainEvent
        => Register(typeof(TEvent), typeName);

    public EventTypeRegistry Register(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        return Register(eventType, eventType.Name);
    }

    public EventTypeRegistry Register(Type eventType, string typeName)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentException.ThrowIfNullOrEmpty(typeName);

        // The generic overloads enforce IDomainEvent at compile time; the
        // non-generic path that IEventTypeProvider walks needs the same
        // guarantee at runtime, otherwise a typo in a provider would land
        // a non-event type in the registry and surface much later.
        if (!typeof(IDomainEvent).IsAssignableFrom(eventType))
        {
            throw new ArgumentException(
                $"Type '{eventType.FullName}' does not implement IDomainEvent.",
                nameof(eventType));
        }

        if (_byName.TryGetValue(typeName, out var existingType))
        {
            throw new InvalidOperationException(
                $"Event type name '{typeName}' is already registered to '{existingType.FullName}'. " +
                $"Conflicting registration: '{eventType.FullName}'.");
        }
        if (_byType.TryGetValue(eventType, out var existingName))
        {
            throw new InvalidOperationException(
                $"CLR type '{eventType.FullName}' is already registered under name '{existingName}'. " +
                $"Conflicting registration: '{typeName}'.");
        }

        _byName.Add(typeName, eventType);
        _byType.Add(eventType, typeName);
        return this;
    }

    public string NameFor(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        if (!_byType.TryGetValue(eventType, out var name))
        {
            throw new UnknownEventTypeException(eventType.FullName ?? eventType.Name);
        }
        return name;
    }

    // Only the terminal CLR shape is registered. Labelling it with an older
    // version would invite an upcaster to replace fields on the next read.
    public string NameForAppend(EventEnvelope envelope, ICurrentEventSchemaVersions versions)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(versions);
        var name = NameFor(envelope.Payload.GetType());
        var current = versions.CurrentVersionFor(name);
        if (envelope.EventVersion != current)
            throw new ArgumentException(
                $"A new {name} event requires schema version {current}, received {envelope.EventVersion}.",
                nameof(envelope));
        return name;
    }

    public Type TypeFor(string typeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        if (!_byName.TryGetValue(typeName, out var type))
        {
            throw new UnknownEventTypeException(typeName);
        }
        return type;
    }
}
