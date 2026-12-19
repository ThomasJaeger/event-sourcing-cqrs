using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EventSourcingCqrs.Application.Authentication;
using EventSourcingCqrs.IntegrationTests.Authentication;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.IntegrationTests.Endpoints;

public sealed class DispatchEnvelopeTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    [Theory]
    [InlineData("/commands", "CreateInventory", "missing")]
    [InlineData("/queries", "GetOrderDetail", "missing")]
    [InlineData("/commands", "CreateInventory", "null")]
    [InlineData("/queries", "GetOrderDetail", "null")]
    [InlineData("/commands", "CreateInventory", "invalid")]
    [InlineData("/queries", "GetOrderDetail", "invalid")]
    public async Task Unreadable_payloads_return_a_stable_400_without_serializer_details(
        string endpoint, string type, string shape)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = shape switch
            {
                "missing" => JsonContent.Create(new { type }),
                "null" => JsonContent.Create(new { type, payload = (object?)null }),
                _ => JsonContent.Create(new { type, payload = new { inventoryId = "bad", orderId = "bad" } })
            }
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add(ForwardedIdentityHeaders.HeaderName, ForwardedIdentityTestHeader.Default);
        request.Headers.Add(ForwardedIdentityHeaders.SignatureHeaderName,
            ForwardedIdentityTestHeader.SignatureFor(ForwardedIdentityTestHeader.Default));

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("MALFORMED_PAYLOAD");
        body.GetProperty("message").GetString().Should().Be($"The payload could not be read as '{type}'.");
    }
}
