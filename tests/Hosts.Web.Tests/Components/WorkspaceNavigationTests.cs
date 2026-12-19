using Bunit;
using EventSourcingCqrs.Hosts.Web.Components.Layout;
using EventSourcingCqrs.Hosts.Web.Components.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Hosts.Web.Tests.Components;

public class WorkspaceNavigationTests : BunitContext
{
    [Fact]
    public void Layout_offers_the_workspace_routes_and_a_skip_target()
    {
        var cut = Render<MainLayout>(parameters => parameters
            .Add(layout => layout.Body, builder => builder.AddMarkupContent(0, "<h1>Current page</h1>")));

        cut.FindAll("nav[aria-label='Primary'] a").Select(link => link.GetAttribute("href"))
            .Should().Equal("/orders", "/my-orders", "/inventory", "/admin/throughput", "/");
        cut.Find("a[href='#main-content']").TextContent.Trim().Should().Be("Skip to content");
        cut.Find("main#main-content").GetAttribute("tabindex").Should().Be("-1");
        cut.Find("main h1").TextContent.Should().Be("Current page");
        cut.FindAll("header a[href='/orders/new']").Should().BeEmpty("the worklist owns the New order action");
        cut.Find("header a[href='/login']").Should().NotBeNull();
    }

    [Fact]
    public void A_failed_page_keeps_navigation_and_offers_a_reload_without_showing_the_exception()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/orders?test=1");
        var cut = Render<MainLayout>(parameters => parameters
            .Add(layout => layout.Body, builder =>
            {
                builder.OpenComponent<BrokenPage>(0);
                builder.CloseComponent();
            }));

        cut.Find("main [role=alert] h1").TextContent.Should().Contain("unavailable");
        cut.Markup.Should().NotContain("internal exception detail");
        cut.Find("main a").GetAttribute("href").Should().Be(navigation.Uri);
        cut.Find("nav a[href='/inventory']").Should().NotBeNull();

        navigation.NavigateTo("/inventory");
        cut.Render(parameters => parameters
            .Add(layout => layout.Body, builder => builder.AddMarkupContent(0, "<h1>Inventory</h1>")));
        cut.Find("main h1").TextContent.Should().Be("Inventory");
        cut.FindAll("main [role=alert]").Should().BeEmpty();
    }

    private sealed class BrokenPage : ComponentBase
    {
        protected override void OnInitialized() => throw new InvalidOperationException("internal exception detail");
    }

    [Fact]
    public void The_mobile_menu_closes_on_escape_and_on_navigation()
    {
        var cut = Render<MainLayout>();
        cut.Find("button.menu-button").Click();
        cut.Find("button.menu-button").GetAttribute("aria-expanded").Should().Be("true");
        cut.Find("header").KeyDown("Escape");
        cut.Find("button.menu-button").GetAttribute("aria-expanded").Should().Be("false");
        cut.Find("button.menu-button").Click();
        cut.Find("nav").Click();
        cut.Find("button.menu-button").GetAttribute("aria-expanded").Should().Be("false");
    }

    [Fact]
    public void Navigation_marks_orders_active_on_an_order_page_without_marking_overview_active()
    {
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/orders/6f1eb5d7-86bb-49ba-9c58-c03a582204a7");

        var cut = Render<MainLayout>();

        cut.Find("nav a[href='/orders']").ClassList.Should().Contain("font-semibold");
        cut.Find("nav a[href='/']").ClassList.Should().NotContain("font-semibold");
    }

    [Fact]
    public void Home_guides_a_real_order_workflow_without_hardcoded_order_links()
    {
        var cut = Render<Home>();
        var guide = cut.Find("section#order-walkthrough");
        guide.QuerySelectorAll("ol li").Should().HaveCount(4);
        guide.TextContent.Should().Contain("Place").And.Contain("Cancel").And.Contain("history");
        guide.QuerySelectorAll("a").Select(a => a.GetAttribute("href"))
            .Should().OnlyContain(href => href == "/orders/new" || href == "/orders");
    }

    [Fact]
    public void Home_tasks_lead_to_existing_workspace_pages()
    {
        var cut = Render<Home>();

        cut.FindAll("a").Select(link => link.GetAttribute("href")).Distinct()
            .Should().BeEquivalentTo("/orders/new", "/orders", "/my-orders", "/inventory", "/admin/throughput");
        cut.FindAll("h1").Should().ContainSingle();
    }
}
