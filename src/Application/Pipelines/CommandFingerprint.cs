using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.SharedKernel;

namespace EventSourcingCqrs.Application.Pipelines;

// Fingerprint the bound command, never the transport envelope. Request time,
// causation, correlation, JSON member order and decimal scale can change on retry.
// This representation is a storage contract. Preserve v1 when evolving a command.
internal static class CommandFingerprint
{
    private static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { RemoveDerivedValues },
        },
        Converters = { new CanonicalDecimal() },
    };

    // Amount and currency code are inputs. Derived flags and display precision
    // must stay out of the persisted contract, even if currency rules change.
    private static void RemoveDerivedValues(JsonTypeInfo type)
    {
        if (type.Type != typeof(Money) && type.Type != typeof(Currency)) return;
        foreach (var property in type.Properties.ToArray())
        {
            if (property.Name is nameof(Money.IsNegative) or nameof(Money.IsZero) or nameof(Currency.DecimalPlaces))
                type.Properties.Remove(property);
        }
    }

    private sealed class CanonicalDecimal : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => reader.GetDecimal();

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
            => writer.WriteRawValue(value.ToString("G29", CultureInfo.InvariantCulture));
    }

    public static string Create(ICommand command, ICommandContext context)
    {
        if (command is CancelOrder cancel && context.AuthorizationMode != DispatchAuthorizationMode.None)
            command = cancel with { IssuedByUserId = context.ActorId };

        var bytes = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartArray();
            json.WriteStringValue(context.ActorId);
            json.WriteNumberValue((int)context.AuthorizationMode);
            json.WriteStringValue(command.GetType().FullName);
            WriteValue(json, JsonSerializer.SerializeToElement(command, command.GetType(), Options));
            json.WriteEndArray();
        }

        return "v1:" + Convert.ToHexString(SHA256.HashData(bytes.WrittenSpan));
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteValue(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray()) WriteValue(writer, element);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
