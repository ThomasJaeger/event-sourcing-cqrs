using Bunit;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.ReadModels;
using EventSourcingCqrs.Domain.SharedKernel;
using EventSourcingCqrs.Hosts.Web;
using EventSourcingCqrs.Hosts.Web.Components;
using EventSourcingCqrs.Hosts.Web.Components.Pages;
using EventSourcingCqrs.Hosts.Web.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Hosts.Web.Tests.Components;

public class OrdersPageTests : BunitContext
{
    private readonly StubApiClient stubApiClient = new();

    public OrdersPageTests()
    {
        Services.AddSingleton<IApiClient>(stubApiClient);
    }

    [Fact]
    public void Orders_page_renders_table_header_with_expected_columns()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(
            new[] { SampleRow(Guid.NewGuid(), Guid.NewGuid()) });

        var cut = Render<Orders>();

        var headers = cut.FindAll("th").Select(th => th.TextContent.Trim()).ToList();
        headers.Should().Equal(
            "Order ID", "Status", "Total", "Customer ID",
            "Placed", "Last Updated", "Returned", "History");
    }

    [Fact]
    public void Orders_page_renders_one_row_per_order_returned()
    {
        var rows = new List<OrderListRow>
        {
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
        };
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(rows);

        var cut = Render<Orders>();

        cut.FindAll("tbody tr").Should().HaveCount(3);
    }

    [Fact]
    public void Orders_page_renders_empty_state_when_no_orders()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(Array.Empty<OrderListRow>());

        var cut = Render<Orders>();

        cut.Markup.Should().Contain("No orders yet");
    }

    [Fact]
    public void Orders_page_queries_ListOrders_on_initialization()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(Array.Empty<OrderListRow>());

        Render<Orders>();

        stubApiClient.CapturedQueries.Should().HaveCount(1);
        stubApiClient.CapturedQueries[0].Should().BeOfType<ListOrders>();
    }

    [Fact]
    public void Orders_page_passes_default_offset_and_limit()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(Array.Empty<OrderListRow>());

        Render<Orders>();

        var captured = stubApiClient.CapturedQueries[0].Should().BeOfType<ListOrders>().Subject;
        captured.Offset.Should().Be(0);
        captured.Limit.Should().Be(50);
    }

    [Fact]
    public void Orders_page_renders_order_id_in_first_column()
    {
        var orderId = Guid.NewGuid();
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(
            new[] { SampleRow(orderId, Guid.NewGuid()) });

        var cut = Render<Orders>();

        var firstCell = cut.Find("tbody tr td:nth-child(1)");
        firstCell.TextContent.Trim().Should().Be(orderId.ToString());
    }

    [Fact]
    public void Orders_page_renders_customer_id_in_fourth_column()
    {
        var customerId = Guid.NewGuid();
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(
            new[] { SampleRow(Guid.NewGuid(), customerId) });

        var cut = Render<Orders>();

        var customerCell = cut.Find("tbody tr td:nth-child(4)");
        customerCell.TextContent.Trim().Should().Be(customerId.ToString());
    }

    [Fact]
    public void Orders_page_renders_status_in_second_column()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(
            new[] { SampleRow(Guid.NewGuid(), Guid.NewGuid(), status: OrderStatus.Placed) });

        var cut = Render<Orders>();

        var statusCell = cut.Find("tbody tr td:nth-child(2)");
        statusCell.TextContent.Trim().Should().Be("Placed");
    }

    [Fact]
    public void Orders_page_renders_total_in_third_column()
    {
        var row = SampleRow(Guid.NewGuid(), Guid.NewGuid());
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(new[] { row });

        var cut = Render<Orders>();

        cut.Find("tbody tr td:nth-child(3)").TextContent.Trim().Should().Be(row.Total.ToString());
    }

    [Fact]
    public void Orders_page_renders_returned_indicator_before_history()
    {
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(
            new[] { SampleRow(Guid.NewGuid(), Guid.NewGuid(), isReturned: true) });

        var cut = Render<Orders>();

        var lastCell = cut.Find("tbody tr td:nth-child(7)");
        lastCell.TextContent.Trim().Should().Be("Yes");
    }

    [Fact]
    public void Order_identifiers_link_to_each_orders_detail_page()
    {
        var rows = new[]
        {
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
        };
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(rows);

        var cut = Render<Orders>();

        cut.FindAll("tbody tr td:first-child a")
            .Select(link => link.GetAttribute("href"))
            .Should().Equal(rows.Select(row => $"/orders/{row.OrderId}"));
    }

    [Fact]
    public void Customer_identifiers_link_to_each_customers_summary_page()
    {
        var rows = new[]
        {
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
            SampleRow(Guid.NewGuid(), Guid.NewGuid()),
        };
        stubApiClient.EnqueueQueryResult<ListOrders, IReadOnlyList<OrderListRow>>(rows);

        var cut = Render<Orders>();

        cut.FindAll("tbody tr td:nth-child(4) a")
            .Select(link => link.GetAttribute("href"))
            .Should().Equal(rows.Select(row => $"/customers/{row.CustomerId}"));
    }

    [Fact]
    public void Status_and_return_filters_overlap_and_search_accepts_full_and_compact_ids()
    {
        var returned = SampleRow(Guid.NewGuid(), Guid.NewGuid(), OrderStatus.Completed, isReturned: true);
        var other = SampleRow(Guid.NewGuid(), Guid.NewGuid(), OrderStatus.Completed);
        var cut = Render<OrderList>(p => p.Add(x => x.Rows, new[] { returned, other }).Add(x => x.ShowCustomers, true));
        cut.Find("select").Change("Returned");
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain(returned.OrderId.ToString());
        cut.FindAll(".filters button").Single(b => b.TextContent.Contains("Completed")).Click();
        cut.FindAll("tbody tr").Should().HaveCount(2);
        cut.Find("input").Input(other.CustomerId.ToString("N").ToUpperInvariant());
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain(other.OrderId.ToString());
        cut.Find("input").Input(returned.OrderId.ToString());
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain(returned.OrderId.ToString());
        stubApiClient.CapturedQueries.Should().BeEmpty();
    }

    [Fact]
    public void The_personal_list_does_not_display_or_match_customer_ids()
    {
        var row = SampleRow(Guid.NewGuid(), Guid.NewGuid());
        var cut = Render<OrderList>(p => p.Add(x => x.Rows, new[] { row }));
        cut.Markup.Should().NotContain(row.CustomerId.ToString());
        cut.Find("input").Input(row.CustomerId.ToString());
        cut.FindAll("tbody tr").Should().BeEmpty();
    }

    private static OrderListRow SampleRow(
        Guid orderId,
        Guid customerId,
        OrderStatus status = OrderStatus.Draft,
        bool isReturned = false)
    {
        return new OrderListRow(
            OrderId: orderId,
            CustomerId: customerId,
            Status: status,
            Total: new Money(100m, Currency.USD),
            PlacedUtc: new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            LastUpdatedUtc: new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            IsReturned: isReturned,
            ReturnedUtc: isReturned ? new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc) : null);
    }
}
