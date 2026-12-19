using System.Globalization;

namespace EventSourcingCqrs.Hosts.Web;

public sealed class AdminConsoleLinks
{
    private readonly Uri? _baseUrl;

    public AdminConsoleLinks(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0
            || url.Query.Length != 0 || url.Fragment.Length != 0 || url.Host.Length == 0)
        {
            throw new InvalidOperationException(
                "ADMIN_CONSOLE_BASE_URL must be an absolute HTTPS URL without credentials, query or fragment.");
        }
        _baseUrl = url;
    }

    public Uri? Inspect(string? streamId, int version)
    {
        if (_baseUrl is null || string.IsNullOrEmpty(streamId)) return null;
        var path = $"streams?streamId={Uri.EscapeDataString(streamId)}&version={version.ToString(CultureInfo.InvariantCulture)}";
        return new Uri(_baseUrl, path);
    }
}
