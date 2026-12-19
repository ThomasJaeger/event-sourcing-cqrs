using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Hosts.Web.Tests;

public class AdminConsoleLinksTests
{
    [Theory]
    [InlineData("http://console.example")]
    [InlineData("https://user@console.example")]
    [InlineData("https://console.example/console?value=1")]
    [InlineData("https://console.example/#page")]
    [InlineData("/relative")]
    public void A_configured_address_must_be_an_https_base_url(string value)
    {
        var configure = () => new AdminConsoleLinks(value);
        configure.Should().Throw<InvalidOperationException>().WithMessage("*ADMIN_CONSOLE_BASE_URL*");
    }

    [Fact]
    public void Both_the_deployment_address_and_authorized_stream_id_are_required()
    {
        new AdminConsoleLinks(null).Inspect("order:demo", 1).Should().BeNull();
        new AdminConsoleLinks("https://example.org/").Inspect(null, 1).Should().BeNull();
    }
}
