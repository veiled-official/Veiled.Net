using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Veiled.Net;

public sealed class VeiledGatewayClient : IAsyncDisposable, IDisposable
{
    private static readonly byte[] ZlibSyncFlushSuffix = [0x00, 0x00, 0xFF, 0xFF];

    private readonly string _token;
    private readonly int _intents;
    private readonly string _gatewayUrl;
    private readonly bool _autoIdentify;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _runCts;
    private Task? _receiveLoopTask;
    private Task? _heartbeatLoopTask;
    private ZlibStreamFrameInflater? _zlibInflater;

    public long? LastSequence { get; private set; }
    public string? SessionId { get; private set; }
    public string? ResumeGatewayUrl { get; private set; }
    public int HeartbeatIntervalMs { get; private set; }
    public int HeartbeatAckCount { get; private set; }

    public event Func<int, Task>? OnHello;
    public event Func<Task>? OnHeartbeatAck;
    public event Func<JsonElement, Task>? OnReady;
    public event Func<JsonElement, Task>? OnResumed;
    public event Func<string, JsonElement, Task>? OnDispatch;
    public event Func<JsonElement, Task>? OnRawPayload;

    public VeiledGatewayClient(
        string botToken,
        int intents = 513,
        string gatewayUrl = VeiledRestClient.DefaultGatewayUrl,
        bool autoIdentify = true)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new ArgumentException("Bot token is required.", nameof(botToken));

        _token = botToken.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase) ? botToken[4..] : botToken;
        _intents = intents;
        _gatewayUrl = gatewayUrl;
        _autoIdentify = autoIdentify;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_ws is not null)
            throw new InvalidOperationException("Gateway client is already connected.");

        _ws = new ClientWebSocket();
        _runCts = new CancellationTokenSource();
        _zlibInflater = new ZlibStreamFrameInflater();

        await _ws.ConnectAsync(new Uri(_gatewayUrl), ct).ConfigureAwait(false);
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_runCts.Token), CancellationToken.None);
    }

    public Task IdentifyAsync(CancellationToken ct = default)
    {
        var payload = new
        {
            op = 2,
            d = new
            {
                token = _token,
                intents = _intents,
                properties = new
                {
                    os = Environment.OSVersion.Platform.ToString().ToLowerInvariant(),
                    browser = "Veiled.Net",
                    device = "Veiled.Net",
                },
            },
        };
        return SendJsonAsync(payload, ct);
    }

    public Task SendHeartbeatAsync(CancellationToken ct = default) =>
        SendJsonAsync(new { op = 1, d = LastSequence }, ct);

    public Task ResumeAsync(string sessionId, long sequence, CancellationToken ct = default)
    {
        var payload = new
        {
            op = 6,
            d = new
            {
                token = _token,
                session_id = sessionId,
                seq = sequence,
            },
        };
        return SendJsonAsync(payload, ct);
    }

    public Task RequestGuildMembersAsync(
        string guildId,
        string query = "",
        int limit = 0,
        bool presences = false,
        string? nonce = null,
        CancellationToken ct = default)
    {
        var d = new Dictionary<string, object?>
        {
            ["guild_id"] = guildId,
            ["query"] = query,
            ["limit"] = limit,
            ["presences"] = presences,
        };
        if (nonce is not null) d["nonce"] = nonce;
        return SendJsonAsync(new { op = 8, d }, ct);
    }

    public Task UpdateVoiceStateAsync(
        string guildId,
        string? channelId,
        bool selfMute = false,
        bool selfDeaf = false,
        CancellationToken ct = default)
    {
        var payload = new
        {
            op = 4,
            d = new
            {
                guild_id = guildId,
                channel_id = channelId,
                self_mute = selfMute,
                self_deaf = selfDeaf,
            },
        };
        return SendJsonAsync(payload, ct);
    }

    public async Task SendJsonAsync(object payload, CancellationToken ct = default)
    {
        if (_ws is null || _ws.State != WebSocketState.Open)
            throw new InvalidOperationException("Gateway WebSocket is not open.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        if (_runCts is not null)
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }

        if (_ws is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client closing", ct).ConfigureAwait(false);
            }
            catch
            {

            }
        }

        if (_receiveLoopTask is not null)
        {
            try { await _receiveLoopTask.ConfigureAwait(false); } catch { }
        }
        if (_heartbeatLoopTask is not null)
        {
            try { await _heartbeatLoopTask.ConfigureAwait(false); } catch { }
        }

        _zlibInflater?.Dispose();
        _zlibInflater = null;
        _ws?.Dispose();
        _ws = null;
        _runCts?.Dispose();
        _runCts = null;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var messageBuffer = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
            {
                messageBuffer.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    if (result.Count > 0)
                        messageBuffer.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                string? jsonText;
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    var compressed = messageBuffer.ToArray();
                    if (_zlibInflater is null)
                        continue;

                    _zlibInflater.Feed(compressed);
                    if (!EndsWithSyncFlush(compressed))
                        continue;

                    jsonText = _zlibInflater.DrainUtf8();
                }
                else
                {
                    jsonText = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, (int)messageBuffer.Length);
                }

                if (!string.IsNullOrWhiteSpace(jsonText))
                {
                    await HandlePayloadAsync(jsonText, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (WebSocketException)
        {

        }
    }

    private async Task HandlePayloadAsync(string jsonText, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement.Clone();

        if (OnRawPayload is not null)
            await OnRawPayload.Invoke(root).ConfigureAwait(false);

        if (root.TryGetProperty("s", out var seqProp) && seqProp.ValueKind == JsonValueKind.Number && seqProp.TryGetInt64(out var seq))
            LastSequence = seq;

        if (!root.TryGetProperty("op", out var opProp) || !opProp.TryGetInt32(out var op))
            return;

        switch (op)
        {
            case 10:
                if (root.TryGetProperty("d", out var dHello) &&
                    dHello.TryGetProperty("heartbeat_interval", out var hbProp) &&
                    hbProp.TryGetInt32(out var intervalMs))
                {
                    HeartbeatIntervalMs = intervalMs;
                    StartHeartbeatLoop(intervalMs, ct);
                    if (OnHello is not null)
                        await OnHello.Invoke(intervalMs).ConfigureAwait(false);
                    if (_autoIdentify)
                        await IdentifyAsync(ct).ConfigureAwait(false);
                }
                break;

            case 1:
                await SendHeartbeatAsync(ct).ConfigureAwait(false);
                break;

            case 11:
                HeartbeatAckCount++;
                if (OnHeartbeatAck is not null)
                    await OnHeartbeatAck.Invoke().ConfigureAwait(false);
                break;

            case 0:
                var eventName = root.TryGetProperty("t", out var tProp) ? tProp.GetString() ?? string.Empty : string.Empty;
                var data = root.TryGetProperty("d", out var dProp) ? dProp : default;

                if (eventName == "READY" && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("session_id", out var sidProp))
                        SessionId = sidProp.GetString();
                    if (data.TryGetProperty("resume_gateway_url", out var rurlProp))
                        ResumeGatewayUrl = rurlProp.GetString();
                    if (OnReady is not null)
                        await OnReady.Invoke(data).ConfigureAwait(false);
                }
                else if (eventName == "RESUMED")
                {
                    if (OnResumed is not null)
                        await OnResumed.Invoke(data).ConfigureAwait(false);
                }

                if (OnDispatch is not null)
                    await OnDispatch.Invoke(eventName, data).ConfigureAwait(false);
                break;
        }
    }

    private void StartHeartbeatLoop(int intervalMs, CancellationToken ct)
    {
        if (intervalMs <= 0) return;
        _heartbeatLoopTask = Task.Run(async () =>
        {
            try
            {
                var jitter = (int)(intervalMs * Random.Shared.NextDouble());
                await Task.Delay(Math.Max(50, jitter), ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
                {
                    await SendHeartbeatAsync(ct).ConfigureAwait(false);
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {

            }
            catch
            {

            }
        }, CancellationToken.None);
    }

    private static bool EndsWithSyncFlush(ReadOnlySpan<byte> data)
    {
        if (data.Length < ZlibSyncFlushSuffix.Length)
            return false;
        return data[^4..].SequenceEqual(ZlibSyncFlushSuffix);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    public void Dispose()
    {
        CloseAsync().GetAwaiter().GetResult();
        _sendLock.Dispose();
    }

    private sealed class ZlibStreamFrameInflater : IDisposable
    {
        private readonly FeedableBufferStream _input = new();
        private readonly ZLibStream _zlib;

        public ZlibStreamFrameInflater()
        {
            _zlib = new ZLibStream(_input, CompressionMode.Decompress, leaveOpen: true);
        }

        public void Feed(byte[] compressedChunk) => _input.Append(compressedChunk);

        public string DrainUtf8()
        {
            using var output = new MemoryStream();
            var buf = new byte[8192];
            while (true)
            {
                var read = _zlib.Read(buf, 0, buf.Length);
                if (read <= 0)
                    break;
                output.Write(buf, 0, read);
            }
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }

        public void Dispose()
        {
            _zlib.Dispose();
            _input.Dispose();
        }
    }

    private sealed class FeedableBufferStream : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private int _offset;

        public void Append(byte[] data)
        {
            if (data.Length > 0)
                _chunks.Enqueue(data);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_chunks.Count == 0 || count == 0)
                return 0;

            var total = 0;
            while (total < count && _chunks.Count > 0)
            {
                var current = _chunks.Peek();
                var available = current.Length - _offset;
                var toCopy = Math.Min(available, count - total);
                Buffer.BlockCopy(current, _offset, buffer, offset + total, toCopy);
                _offset += toCopy;
                total += toCopy;

                if (_offset >= current.Length)
                {
                    _chunks.Dequeue();
                    _offset = 0;
                }
            }
            return total;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
