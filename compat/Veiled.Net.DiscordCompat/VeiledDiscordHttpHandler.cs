using System.Text.RegularExpressions;

namespace Veiled.Net.DiscordCompat;

public sealed partial class VeiledDiscordHttpHandler : DelegatingHandler
{
    private static readonly HashSet<string> DiscordApiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord.com",
        "www.discord.com",
        "discordapp.com",
        "www.discordapp.com",
        "ptb.discord.com",
        "canary.discord.com",
    };

    private static readonly HashSet<string> DiscordCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.discordapp.com",
        "media.discordapp.net",
    };

    private readonly Uri _apiBaseUri;
    private readonly Uri _cdnBaseUri;

    public VeiledDiscordHttpHandler(
        string apiBase = VeiledRestClient.DefaultApiBase,
        HttpMessageHandler? innerHandler = null,
        string cdnBase = VeiledRestClient.DefaultCdnBase)
        : base(innerHandler ?? new HttpClientHandler())
    {
        if (string.IsNullOrWhiteSpace(apiBase))
            throw new ArgumentException("API base URL is required.", nameof(apiBase));

        _apiBaseUri = new Uri(apiBase.EndsWith('/') ? apiBase : apiBase + "/");
        _cdnBaseUri = new Uri(cdnBase.EndsWith('/') ? cdnBase : cdnBase + "/");
    }

    public Uri RewriteUri(Uri original)
    {
        ArgumentNullException.ThrowIfNull(original);

        if (DiscordApiHosts.Contains(original.Host))
        {
            var path = original.AbsolutePath;
            var stripped = ApiPrefixRegex().Replace(path, string.Empty, count: 1).TrimStart('/');
            var target = new Uri(_apiBaseUri, stripped);
            if (!string.IsNullOrEmpty(original.Query))
            {
                var builder = new UriBuilder(target) { Query = original.Query.TrimStart('?') };
                return builder.Uri;
            }
            return target;
        }

        if (DiscordCdnHosts.Contains(original.Host))
        {
            var stripped = original.AbsolutePath.TrimStart('/');
            var target = new Uri(_cdnBaseUri, stripped);
            if (!string.IsNullOrEmpty(original.Query))
            {
                var builder = new UriBuilder(target) { Query = original.Query.TrimStart('?') };
                return builder.Uri;
            }
            return target;
        }

        return original;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not null)
        {
            var rewritten = RewriteUri(request.RequestUri);
            if (!ReferenceEquals(rewritten, request.RequestUri))
            {
                request.RequestUri = rewritten;
                request.Headers.Host = rewritten.IsDefaultPort ? rewritten.Host : $"{rewritten.Host}:{rewritten.Port}";
            }
        }

        return base.SendAsync(request, cancellationToken);
    }

    [GeneratedRegex(@"^/api(?:/v\d+)?/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiPrefixRegex();
}
