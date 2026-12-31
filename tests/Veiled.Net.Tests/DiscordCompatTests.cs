using System.Net;
using Veiled.Net.DiscordCompat;
using Xunit;

namespace Veiled.Net.Tests;

public sealed class DiscordCompatTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}"),
            });
        }
    }

    [Theory]
    [InlineData("https://discord.com/api/v10/users/@me", "https://api.veiled.lol/api/v10/users/@me")]
    [InlineData("https://discordapp.com/api/v10/guilds/123/channels?limit=5", "https://api.veiled.lol/api/v10/guilds/123/channels?limit=5")]
    [InlineData("https://canary.discord.com/api/v9/channels/456/messages", "https://api.veiled.lol/api/v10/channels/456/messages")]
    [InlineData("https://ptb.discord.com/api/users/@me", "https://api.veiled.lol/api/v10/users/@me")]
    [InlineData("https://cdn.discordapp.com/avatars/1/abc.png?size=256", "https://cdn.veiled.lol/avatars/1/abc.png?size=256")]
    [InlineData("https://example.com/api/v10/users/@me", "https://example.com/api/v10/users/@me")]
    public void RewriteUri_RewritesDiscordHostsAndPreservesOthers(string input, string expected)
    {
        using var handler = VeiledDiscordCompat.CreateHandler();
        var actual = handler.RewriteUri(new Uri(input));
        Assert.Equal(expected, actual.ToString());
    }

    [Fact]
    public async Task CreateHttpClient_RewritesRequestsThroughDelegatingHandler()
    {
        var recorder = new RecordingHandler();
        using var client = VeiledDiscordCompat.CreateHttpClient(
            apiBase: "http://127.0.0.1:4910/api/v10/",
            innerHandler: recorder);

        using var res = await client.GetAsync("https://discord.com/api/v10/guilds/200001/soundboard-sounds?foo=bar");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("http://127.0.0.1:4910/api/v10/guilds/200001/soundboard-sounds?foo=bar", recorder.LastUri?.ToString());
    }

    [Fact]
    public void GetGatewayUrl_FormatsCorrectly()
    {
        Assert.Equal(
            "wss://gateway.veiled.lol/?v=10&encoding=json&compress=zlib-stream",
            VeiledDiscordCompat.GetGatewayUrl());
        Assert.Equal(
            "wss://gateway.veiled.lol/?v=10&encoding=json",
            VeiledDiscordCompat.GetGatewayUrl(zlibStream: false));
    }
}
