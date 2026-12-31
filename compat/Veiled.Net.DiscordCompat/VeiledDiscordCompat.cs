namespace Veiled.Net.DiscordCompat;

public static class VeiledDiscordCompat
{
    public const string DefaultApiBase = VeiledRestClient.DefaultApiBase;
    public const string DefaultGatewayUrl = VeiledRestClient.DefaultGatewayUrl;
    public const string DefaultCdnBase = VeiledRestClient.DefaultCdnBase;

    public static VeiledDiscordHttpHandler CreateHandler(
        string apiBase = DefaultApiBase,
        HttpMessageHandler? innerHandler = null,
        string cdnBase = DefaultCdnBase) =>
        new(apiBase, innerHandler, cdnBase);

    public static HttpClient CreateHttpClient(
        string apiBase = DefaultApiBase,
        HttpMessageHandler? innerHandler = null,
        string cdnBase = DefaultCdnBase) =>
        new(new VeiledDiscordHttpHandler(apiBase, innerHandler, cdnBase), disposeHandler: true);

    public static string GetGatewayUrl(string gatewayBase = "wss://gateway.veiled.lol/", bool zlibStream = true)
    {
        var normalized = gatewayBase.EndsWith('/') ? gatewayBase : gatewayBase + "/";
        return zlibStream
            ? $"{normalized}?v=10&encoding=json&compress=zlib-stream"
            : $"{normalized}?v=10&encoding=json";
    }
}
