using Bunit;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Hosts.AdminConsole.Browser;
using EventSourcingCqrs.Hosts.AdminConsole.Components.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Hosts.AdminConsole.Tests.Components;

// The Event Store Browser page (/streams) lets an operator inspect one aggregate stream for display
// (Phase 12). The page depends on the narrow IStreamInspector seam; these specs drive the page over
// bUnit with an instrumented inspector. They enter a stream
// id, inspect, and assert the rendered outcome. The page is read-only (no destructive action, no
// confirmation), so the specs are render-plus-inspect. Authorization is the host fallback gate (ADR 0040),
// upstream of render, so the page carries no denied branch.
//
// The selected event exposes metadata and a correlation link. Loading its payload is a separate action.
public class EventStoreBrowserTests : BunitContext
{
    public EventStoreBrowserTests() => Services.AddUnavailableCatalog();

    private const string AnyStreamId = "order:0f8fad5b07d04015b9d063e8e9e7d6f8";

    [Fact]
    public void The_page_renders_the_stream_id_input_and_an_inspect_control()
    {
        Services.AddSingleton<IStreamInspector>(new StubInspector(Outcome(StreamInspectionOutcome.Empty)));

        var cut = Render<EventStoreBrowser>();

        cut.FindAll("input").Should().NotBeEmpty();
        cut.Find("button").TextContent.Should().Contain("Inspect");
    }

    [Fact]
    public void Inspecting_a_found_stream_reads_only_the_selected_payload_on_demand()
    {
        const string payloadToken = "payload-visible-marker";
        var inspector = new StubInspector(Found(), $$"""{"marker":"{{payloadToken}}"}""");
        Services.AddSingleton<IStreamInspector>(inspector);

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.Markup.Should().Contain("OrderPlaced").And.NotContain(payloadToken);
        inspector.PayloadReads.Should().BeEmpty();
        cut.FindAll(".detail-views button").Single(b => b.TextContent == "JSON").Click();
        cut.Markup.Should().Contain(payloadToken);
        cut.FindAll(".detail-views button").First(b => b.TextContent.Contains("metadata")).Click();
        cut.FindAll(".detail-views button").Single(b => b.TextContent == "JSON").Click();
        inspector.PayloadReads.Should().Equal(1);
    }

    [Fact]
    public void Inspecting_a_found_stream_renders_the_stream_version()
    {
        // Stream version 37, a value that collides with nothing else the row renders: not the schema
        // version, not the global position, and not a hex guid. A match on "v37" is the version or nothing.
        Services.AddSingleton<IStreamInspector>(new StubInspector(Found(37)));

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.Markup.Should().Contain("v37");
        // Razor's email-address heuristic swallows an at-sign flanked by word characters, so a version
        // written as v@evt.StreamVersion never parses and the raw source text reaches the operator. The
        // suite had no assertion here, which is how it shipped.
        cut.Markup.Should().NotContain("v@evt.StreamVersion");
    }

    [Fact]
    public void Inspecting_an_empty_stream_renders_the_guidance_empty_state()
    {
        Services.AddSingleton<IStreamInspector>(new StubInspector(Outcome(StreamInspectionOutcome.Empty)));

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        // Not a bare "no events": the empty state guides the operator to check the kind, the id, the tenant.
        cut.Markup.Should().Contain("aggregate id");
        cut.Markup.Should().Contain("tenant");
    }

    [Fact]
    public void Inspecting_a_process_manager_stream_renders_the_unsupported_message()
    {
        Services.AddSingleton<IStreamInspector>(
            new StubInspector(Outcome(StreamInspectionOutcome.ProcessManagerUnsupported)));

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.Markup.Should().Contain("Process-manager streams are not supported");
    }

    [Fact]
    public void Inspecting_a_malformed_input_renders_the_invalid_format_message()
    {
        Services.AddSingleton<IStreamInspector>(
            new StubInspector(Outcome(StreamInspectionOutcome.InvalidFormat)));

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change("not-a-valid-stream-id");
        cut.Find("button").Click();

        cut.Markup.Should().Contain("valid stream id");
    }

    [Fact]
    public void Event_metadata_and_correlation_link_are_available_before_loading_the_payload()
    {
        var correlationId = Guid.NewGuid();
        Services.AddSingleton<IStreamInspector>(new StubInspector(Found(correlationId: correlationId)));

        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.Find($"a[href='/correlations?correlationId={correlationId}']").Should().NotBeNull();

        cut.Find(".metadata-fields").TextContent.Should().Contain(correlationId.ToString());
    }

    [Fact]
    public async Task A_version_link_selects_the_requested_page_and_back_navigation_updates_the_same_stream()
    {
        var result = Found();
        var events = Enumerable.Range(1, 17).Select(i => result.Events[0] with
        {
            StreamVersion = i, EventType = $"Event{i}", GlobalPosition = i + 200
        }).ToArray();
        var inspector = new StubInspector(result with { Events = events, UpperVersion = 17 });
        Services.AddSingleton<IStreamInspector>(inspector);
        var nav = Services.GetRequiredService<NavigationManager>();
        var link = $"/streams?streamId={Uri.EscapeDataString(AnyStreamId)}&version=";
        nav.NavigateTo(link + "9");
        var cut = Render<EventStoreBrowser>();

        cut.Find("#event-detail h3").TextContent.Should().Be("Event9");
        cut.Find("[data-event-version='9']").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find(".event-pagination button").Click();
        cut.Find("#event-detail h3").TextContent.Should().Be("Event8");
        cut.FindAll(".event-pagination button").Last().Click();
        cut.Find("#event-detail h3").TextContent.Should().Be("Event9");

        inspector.Captures.Should().Equal(new int?[] { null, 17, 17 });
        inspector.PayloadReads.Should().BeEmpty();
        await cut.InvokeAsync(() => nav.NavigateTo(link + "3"));
        cut.WaitForAssertion(() => cut.Find("#event-detail h3").TextContent.Should().Be("Event3"));
        await cut.InvokeAsync(() => nav.NavigateTo(link + "123"));
        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("absent"));
        cut.Find("#event-detail h3").TextContent.Should().Be("Event17");
        cut.Find(".permalink").GetAttribute("href").Should().EndWith("version=17");
    }

    [Fact]
    public void The_payload_view_toggles_between_readable_json_and_the_exact_source_and_omits_empty_traces()
    {
        const string raw = """{"sku":"NOTEBOOK","quantity":2}""";
        Services.AddSingleton<IStreamInspector>(new StubInspector(Found(correlationId: Guid.Empty), raw));
        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.FindAll(".detail-views button").Single(b => b.TextContent == "JSON").Click();
        cut.Find("pre").TextContent.Should().Contain("\n").And.Contain("NOTEBOOK");
        cut.Find(".payload-block button").Click();
        cut.Find("pre").TextContent.Should().Be(raw);
        cut.FindAll("a[href^='/correlations?']").Should().BeEmpty();
        cut.Find(".payload-block button").Click();
        cut.Find("pre").TextContent.Should().Contain("\n");
    }

    [Fact]
    public void An_unusable_document_preserves_the_source_text_and_keeps_metadata_available()
    {
        const string raw = "Unexpected <data> & text";
        Services.AddSingleton<IStreamInspector>(new StubInspector(Found(), raw));
        var cut = Render<EventStoreBrowser>();
        cut.Find("input").Change(AnyStreamId);
        cut.Find("button").Click();

        cut.FindAll(".detail-views button").Single(b => b.TextContent == "Change").Click();
        cut.Markup.Should().Contain("could not be reconstructed");
        cut.FindAll(".detail-views button").Single(b => b.TextContent == "JSON").Click();
        cut.Find("pre").TextContent.Should().Be(raw);
        cut.FindAll(".payload-block button, pre data").Should().BeEmpty();
        cut.FindAll(".detail-views button").First(b => b.TextContent.Contains("metadata")).Click();
        cut.Find(".metadata-fields").TextContent.Should().Contain("test");
    }

    private static StreamInspectionResult Found(int version = 1, Guid? correlationId = null)
    {
        var time = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var metadata = new EventMetadata(Guid.NewGuid(), correlationId ?? Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), "test", time, TenantId.From(Guid.NewGuid()));
        return new(StreamInspectionOutcome.Found, [new(version, "OrderPlaced", 1, time, 42, metadata)], version, version);
    }

    private static StreamInspectionResult Outcome(StreamInspectionOutcome outcome) => new(outcome, []);

    private sealed class StubInspector(StreamInspectionResult result, string payload = "{}") : InspectorTestDouble
    {
        public List<int> PayloadReads { get; } = [];
        public List<int?> Captures { get; } = [];

        public override Task<StreamInspectionResult> InspectStreamAsync(
            string id, string? requestedVersion, int? upperVersion, CancellationToken ct)
        {
            Captures.Add(upperVersion);
            if (result.Outcome != StreamInspectionOutcome.Found) return Task.FromResult(result);
            var upper = upperVersion ?? result.UpperVersion;
            var found = int.TryParse(requestedVersion, out var version) && version > 0 && version <= upper;
            if (!found) version = upper;
            var first = 1 + (version - 1) / 8 * 8;
            return Task.FromResult(result with
            {
                SelectedVersion = version,
                MissingVersion = requestedVersion is not null && !found,
                Events = result.Events.Where(e => e.StreamVersion >= first && e.StreamVersion <= upper).Take(8).ToArray(),
            });
        }

        public override Task<string> ReadPayloadAsync(string streamId, int version, CancellationToken ct)
        {
            PayloadReads.Add(version);
            return Task.FromResult(payload);
        }
    }
}
