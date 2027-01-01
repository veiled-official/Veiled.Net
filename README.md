# Veiled.Net

Official **.NET 8** SDK and zero-code-change **Discord.Net** compatibility adapter for the [Veiled](https://veiled.lol) Bot API v10.

## Features

- **Full REST v10 Client (`VeiledRestClient`)**: `HttpClient` + `System.Text.Json` covering `users/@me` (including data-URI avatars), guilds, channels, messages CRUD & multipart attachments, polls, application commands & permissions v2, members (`guilds.join`, `flags`, timeouts, `bulk-ban`, `prune`), soundboard CRUD + float volume + send, AutoMod CRUD, audit logs, stage instances, webhooks CRUD + execute, role-connections metadata, and test entitlements.
- **Automatic Rate-Limit Backoff**: Transparently honors HTTP `429 Too Many Requests` with `Retry-After` headers / JSON `retry_after` payloads, plus `X-Audit-Log-Reason` header support.
- **Raw Gateway v10 (`VeiledGatewayClient`)**: `ClientWebSocket` + persistent `ZLibStream` (`zlib-stream`) handling `HELLO`, `IDENTIFY`, `HEARTBEAT`/`HEARTBEAT_ACK`, `RESUME`, `REQUEST_GUILD_MEMBERS`, and `VOICE_STATE_UPDATE`.
- **Ed25519 Interaction Verification (`VeiledInteractionVerifier`)**: Pure managed RFC 8032 Ed25519 verifier for `X-Signature-Ed25519` and `X-Signature-Timestamp`.
- **Zero-Code-Change Discord.Net Compat (`Veiled.Net.DiscordCompat`)**: `VeiledDiscordHttpHandler` (`DelegatingHandler`) transparently rewrites `discord.com/api/v10` (and `discordapp.com`, `ptb`, `canary`, `cdn.discordapp.com`) to `api.veiled.lol/api/v10`.

## Installation

Once published to NuGet, install the core SDK and optional Discord.Net compatibility package via the .NET CLI:

```bash
dotnet add package Veiled.Net
dotnet add package Veiled.Net.DiscordCompat
```

You can also download `.nupkg` / `.snupkg` packages (with `SHA256SUMS.txt`) directly from [GitHub Releases](https://github.com/veiled-official/Veiled.Net/releases) and reference them via a local NuGet source.

## Quick Start

### REST + Gateway

```csharp
using Veiled.Net;

using var rest = new VeiledRestClient(Environment.GetEnvironmentVariable("VEILED_BOT_TOKEN")!);
using var me = await rest.GetCurrentUserAsync();
Console.WriteLine($"Logged in as {me.RootElement.GetProperty("username").GetString()}");

await using var gateway = new VeiledGatewayClient(Environment.GetEnvironmentVariable("VEILED_BOT_TOKEN")!, intents: 513);
gateway.OnReady += data =>
{
    Console.WriteLine($"READY: session={data.GetProperty("session_id").GetString()}");
    return Task.CompletedTask;
};
await gateway.ConnectAsync();
```

### Discord.Net Compatibility

```csharp
using Veiled.Net.DiscordCompat;

using var http = VeiledDiscordCompat.CreateHttpClient();
var gatewayUrl = VeiledDiscordCompat.GetGatewayUrl();
```

`Discord.Net`'s built-in `DefaultRestClient` is `internal`, so wiring `DiscordRestClient` or `DiscordSocketClient` to Veiled requires supplying a custom `Discord.Net.Rest.IRestClient` via `DiscordRestConfig.RestClientProvider` / `DiscordSocketConfig.RestClientProvider` backed by `VeiledDiscordCompat.CreateHttpClient(apiBase)`. If your Veiled bot token is shorter than Discord's 58-character validation check, pass `validateToken: false` to `LoginAsync(TokenType.Bot, token, validateToken: false)`.

### Verify HTTP Interactions (Ed25519)

```csharp
using Veiled.Net;

bool valid = VeiledInteractionVerifier.Verify(publicKeyHex, signatureHeader, timestampHeader, rawBodyBytes);
```

## Solution Layout

```text
Veiled.Net.sln
├── src/Veiled.Net/                    # Core REST v10, Gateway v10 (zlib-stream), Ed25519 verifier
├── compat/Veiled.Net.DiscordCompat/   # Zero-code-change Discord.Net HTTP/Gateway adapter
├── examples/ReferenceBot/             # Complete runnable reference bot
├── tests/Veiled.Net.Tests/            # xUnit unit, compat, and live conformance tests
└── docs/index.html                    # Interactive getting-started guide
```

## Building & Testing

```bash
dotnet build Veiled.Net.sln -c Release -warnaserror
dotnet test Veiled.Net.sln --no-build -c Release --filter "FullyQualifiedName!~ConformanceTests"
```

Use `--filter "FullyQualifiedName!~ConformanceTests"` for standalone unit and compatibility tests (excluding live conformance tests that require a running Veiled backend).

## License

MIT — see [LICENSE](LICENSE).
