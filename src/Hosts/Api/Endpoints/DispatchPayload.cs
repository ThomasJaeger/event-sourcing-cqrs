using System.Text.Json;

namespace EventSourcingCqrs.Hosts.Api.Endpoints;

internal static class DispatchPayload
{
    // A missing JsonElement is Undefined. Deserializing it throws an
    // InvalidOperationException rather than the JsonException for malformed
    // content. Both are input errors with the same public response.
    public static object? Read(JsonElement payload, Type type, JsonSerializerOptions options)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;

        try
        {
            return payload.Deserialize(type, options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
