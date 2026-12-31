# Changelog

All notable changes to **Veiled.Net** will be documented in this file.

## [1.0.0] - 2026-12-31

### Added
- Multi-project .NET 8 solution (`Veiled.Net.sln`).
- `Veiled.Net`:
  - `VeiledRestClient`: Full Veiled Bot API v10 REST client (`users/@me`, guilds, channels, messages CRUD & multipart uploads, polls, application commands & permissions v2, members `guilds.join` / `flags` / `bulk-ban` / `prune`, soundboard CRUD + float volume + send, AutoMod CRUD, audit logs, stage instances, webhooks CRUD + execute, role-connections metadata, test entitlements, automatic `429 Retry-After` backoff, and `X-Audit-Log-Reason`).
  - `VeiledGatewayClient`: Raw Gateway v10 `ClientWebSocket` client with persistent `zlib-stream` decompression (`ZLibStream`), `HELLO`, `IDENTIFY`, `HEARTBEAT`/`HEARTBEAT_ACK`, `RESUME`, `REQUEST_GUILD_MEMBERS`, and `VOICE_STATE_UPDATE`.
  - `VeiledInteractionVerifier`: RFC 8032 Ed25519 HTTP interaction signature verifier (`X-Signature-Ed25519`, `X-Signature-Timestamp`).
- `Veiled.Net.DiscordCompat`:
  - Zero-code-change `Discord.Net` compatibility layer (`VeiledDiscordHttpHandler : DelegatingHandler`, `VeiledDiscordCompat.CreateHttpClient()`, and Gateway URL helper).
- `examples/ReferenceBot`: Complete runnable reference bot.
- `tests/Veiled.Net.Tests`: xUnit unit, compat, and live loopback conformance test suite.
- GitHub Actions workflows (`ci.yml`, `guide.yml`, `release.yml`) and static docs (`docs/index.html`).
