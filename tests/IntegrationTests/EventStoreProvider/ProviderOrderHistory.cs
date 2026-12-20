using System.Net.Http.Json;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.IntegrationTests.Commands.Sales;
using FluentAssertions;

namespace EventSourcingCqrs.IntegrationTests.EventStoreProvider;

internal static class ProviderOrderHistory
{
    // These API fixtures have no Workers process. History must come directly
    // from the selected event store, even with an empty order projection.
    public static async Task VerifyAsync(HttpClient client)
    {
        using (client)
        {
            var id = Guid.NewGuid();
            await OrderSetup.DraftWithLineAndAddressAsync(client, id);

            using var response = await client.PostQueryAsync("GetOrderHistory", new { orderId = id });
            response.EnsureSuccessStatusCode();
            var history = await response.Content.ReadFromJsonAsync<OrderHistoryView>();
            history!.OrderId.Should().Be(id);
            history.Steps.Select(s => s.Version).Should().Equal(1, 2, 3);
            history.Steps.Select(s => s.Total.Amount).Should().Equal(0m, 10m, 10m);
            history.Steps[2].Snapshot.ShippingAddress!.City.Should().Be("Reno");
        }
    }
}
