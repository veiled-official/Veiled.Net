using System.Text.Json;
using Veiled.Net;
using Veiled.Net.DiscordCompat;

var token = Environment.GetEnvironmentVariable("VEILED_BOT_TOKEN");
var apiBase = Environment.GetEnvironmentVariable("VEILED_API_BASE") ?? VeiledRestClient.DefaultApiBase;
var gatewayUrl = Environment.GetEnvironmentVariable("VEILED_GATEWAY_URL") ?? VeiledDiscordCompat.GetGatewayUrl();

if (string.IsNullOrWhiteSpace(token))
{
    Console.WriteLine("Veiled.Net ReferenceBot");
    Console.WriteLine("Set VEILED_BOT_TOKEN (and optionally VEILED_API_BASE / VEILED_GATEWAY_URL) to connect.");
    Console.WriteLine($"Default REST API: {VeiledRestClient.DefaultApiBase}");
    Console.WriteLine($"Default Gateway : {VeiledDiscordCompat.GetGatewayUrl()}");
    return;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

using var rest = new VeiledRestClient(token, apiBase);
using var me = await rest.GetCurrentUserAsync(cts.Token);
var botId = me.RootElement.GetProperty("id").GetString() ?? "unknown";
var botName = me.RootElement.GetProperty("username").GetString() ?? "bot";
Console.WriteLine($"Authenticated as {botName} ({botId})");

using var cmd = await rest.CreateGlobalApplicationCommandAsync(
    botId,
    new { name = "ping", description = "Check bot latency", type = 1 },
    cts.Token);
Console.WriteLine($"Registered command: {cmd.RootElement.GetProperty("name").GetString()}");

await using var gateway = new VeiledGatewayClient(token, intents: 513, gatewayUrl: gatewayUrl);

gateway.OnReady += data =>
{
    var session = data.TryGetProperty("session_id", out var s) ? s.GetString() : "n/a";
    Console.WriteLine($"[Gateway] READY (session={session})");
    return Task.CompletedTask;
};

gateway.OnDispatch += async (eventName, data) =>
{
    if (eventName == "MESSAGE_CREATE" &&
        data.TryGetProperty("content", out var contentProp) &&
        contentProp.GetString() == "!ping" &&
        data.TryGetProperty("channel_id", out var chProp) &&
        chProp.GetString() is { } channelId)
    {
        using var reply = await rest.CreateMessageAsync(channelId, new { content = "Pong from Veiled.Net!" }, cts.Token);
        Console.WriteLine($"Replied with message {reply.RootElement.GetProperty("id").GetString()}");
    }
};

await gateway.ConnectAsync(cts.Token);
Console.WriteLine("Gateway connected. Press Ctrl+C to exit.");

try
{
    await Task.Delay(Timeout.Infinite, cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Shutting down...");
}
