using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Veiled.Net.DiscordCompat;
using Xunit;

namespace Veiled.Net.Tests;

public sealed class ConformanceServerFixture : IAsyncLifetime
{
    public const string TestToken = "100001.test-secret";

    private Process? _nodeProcess;
    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/api/v10/";
    public string GatewayUrl => $"ws://127.0.0.1:{Port}/?v=10&encoding=json&compress=zlib-stream";
    public string ReportUrl => $"http://127.0.0.1:{Port}/__conformance/report";

    public async Task InitializeAsync()
    {
        var serverPath = ResolveServerPath();
        if (!File.Exists(serverPath))
            throw new FileNotFoundException($"Conformance server not found at '{serverPath}'.", serverPath);

        Port = GetFreeTcpPort();

        var serverUri = new Uri(serverPath).AbsoluteUri;
        var script = $"import {{ createConformanceServer }} from '{serverUri}'; const s = createConformanceServer({{ port: Number(process.env.PORT) }}); await s.start();";

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--input-type=module");
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        psi.Environment["PORT"] = Port.ToString();

        _nodeProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node conformance server.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (_nodeProcess.HasExited)
            {
                var err = await _nodeProcess.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"Conformance server exited prematurely ({_nodeProcess.ExitCode}): {err}");
            }

            try
            {
                using var res = await http.GetAsync($"http://127.0.0.1:{Port}/health");
                if (res.IsSuccessStatusCode)
                    return;
            }
            catch
            {

            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Conformance server did not become ready on port {Port}.");
    }

    public Task DisposeAsync()
    {
        if (_nodeProcess is { HasExited: false })
        {
            try { _nodeProcess.Kill(entireProcessTree: true); } catch { }
        }
        _nodeProcess?.Dispose();
        return Task.CompletedTask;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ResolveServerPath()
    {
        var env = Environment.GetEnvironmentVariable("VEILED_CONFORMANCE_SERVER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        const string defaultPath = @"F:\Projects\veiled-sdks\veiled-sdk-conformance\server\conformance-server.mjs";
        if (File.Exists(defaultPath))
            return defaultPath;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "veiled-sdk-conformance", "server", "conformance-server.mjs");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return defaultPath;
    }
}

public sealed class ConformanceTests(ConformanceServerFixture server) : IClassFixture<ConformanceServerFixture>
{
    [Fact]
    public async Task RestV10_FullConformanceSuite_PassesAllEndpointsAndRetries429()
    {
        using var rest = new VeiledRestClient(ConformanceServerFixture.TestToken, server.BaseUrl);

        using (var me = await rest.GetCurrentUserAsync())
        {
            Assert.Equal("100001", me.RootElement.GetProperty("id").GetString());
        }
        using (var updated = await rest.ModifyCurrentUserAsync(username: "veiled_dotnet_bot", avatarDataUri: "data:image/png;base64,iVBORw0KGgo="))
        {
            Assert.Equal("avatar_hash_1", updated.RootElement.GetProperty("avatar").GetString());
        }

        using (var guild = await rest.GetGuildAsync("200001"))
        {
            Assert.Equal("Conformance Guild", guild.RootElement.GetProperty("name").GetString());
        }
        using (var ch = await rest.GetChannelAsync("400001"))
        {
            Assert.Equal("general", ch.RootElement.GetProperty("name").GetString());
        }

        string msgId;
        using (var msg = await rest.CreateMessageAsync("400001", new { content = "Hello from Veiled.Net" }))
        {
            msgId = msg.RootElement.GetProperty("id").GetString()!;
            Assert.Equal("Hello from Veiled.Net", msg.RootElement.GetProperty("content").GetString());
        }
        using (var edited = await rest.EditMessageAsync("400001", msgId, new { content = "Edited content" }))
        {
            Assert.Equal("Edited content", edited.RootElement.GetProperty("content").GetString());
        }
        await rest.DeleteMessageAsync("400001", msgId, auditLogReason: "Cleanup test message");

        using (var upload = await rest.CreateMessageWithAttachmentAsync(
            "400001",
            new { content = "With attachment" },
            "hello.txt",
            Encoding.UTF8.GetBytes("hello veiled"),
            "text/plain"))
        {
            Assert.False(string.IsNullOrEmpty(upload.RootElement.GetProperty("id").GetString()));
        }

        string pollMsgId;
        using (var pollMsg = await rest.CreatePollMessageAsync("400001", new
        {
            question = new { text = "Favorite SDK?" },
            answers = new[] { new { answer_id = 1, poll_media = new { text = "Veiled.Net" } } },
            duration = 24,
        }))
        {
            pollMsgId = pollMsg.RootElement.GetProperty("id").GetString()!;
        }
        using (var voters = await rest.GetPollAnswerVotersAsync("400001", pollMsgId, 1))
        {
            Assert.True(voters.RootElement.GetProperty("users").GetArrayLength() >= 1);
        }
        using (var expired = await rest.EndPollAsync("400001", pollMsgId))
        {
            Assert.True(expired.RootElement.GetProperty("poll").GetProperty("results").GetProperty("is_finalized").GetBoolean());
        }

        using (var cmds = await rest.BulkOverwriteGlobalApplicationCommandsAsync("100001", [new { name = "ping", description = "Ping" }]))
        {
            Assert.Equal(JsonValueKind.Array, cmds.RootElement.ValueKind);
        }
        using (var perms = await rest.EditApplicationCommandPermissionsAsync("100001", "200001", "600001", [new { id = "300001", type = 2, permission = true }]))
        {
            Assert.Equal("600001", perms.RootElement.GetProperty("id").GetString());
        }

        using (var joined = await rest.AddGuildMemberAsync("200001", "300002", "oauth_access_token", nick: "Joined"))
        {
            Assert.Equal("300002", joined.RootElement.GetProperty("user").GetProperty("id").GetString());
        }
        using (var patched = await rest.ModifyGuildMemberAsync("200001", "300002", flags: 4, communicationDisabledUntil: DateTimeOffset.UtcNow.AddMinutes(5), auditLogReason: "Moderation action"))
        {
            Assert.Equal(4, patched.RootElement.GetProperty("flags").GetInt32());
        }
        using (var ban = await rest.BulkGuildBanAsync("200001", ["300002"], deleteMessageSeconds: 60, auditLogReason: "Spam wave"))
        {
            Assert.Equal(1, ban.RootElement.GetProperty("banned_users").GetArrayLength());
        }
        using (var prune = await rest.BeginGuildPruneAsync("200001", days: 7, auditLogReason: "Inactive cleanup"))
        {
            Assert.Equal(2, prune.RootElement.GetProperty("pruned").GetInt32());
        }

        using (var defaults = await rest.ListDefaultSoundboardSoundsAsync())
        {
            Assert.True(defaults.RootElement.GetArrayLength() >= 1);
        }
        using (var createdSound = await rest.CreateGuildSoundboardSoundAsync("200001", "airhorn", "data:audio/ogg;base64,T2dnUw==", volume: 0.75))
        {
            Assert.Equal(0.75, createdSound.RootElement.GetProperty("volume").GetDouble(), precision: 2);
        }
        using (var listSounds = await rest.ListGuildSoundboardSoundsAsync("200001"))
        {
            Assert.True(listSounds.RootElement.GetProperty("items").GetArrayLength() >= 1);
        }
        await rest.SendSoundboardSoundAsync("400001", "700001", sourceGuildId: "200001");

        using (var rule = await rest.CreateAutoModRuleAsync("200001", new { name = "Block bad words", event_type = 1, trigger_type = 1 }))
        {
            Assert.Equal("800001", rule.RootElement.GetProperty("id").GetString());
        }
        using (var rules = await rest.ListAutoModRulesAsync("200001"))
        {
            Assert.True(rules.RootElement.GetArrayLength() >= 1);
        }

        using (var logs = await rest.GetGuildAuditLogAsync("200001", limit: 10))
        {
            Assert.Equal(JsonValueKind.Array, logs.RootElement.GetProperty("audit_log_entries").ValueKind);
        }

        using (var stage = await rest.CreateStageInstanceAsync("400002", "Town Hall"))
        {
            Assert.Equal("900001", stage.RootElement.GetProperty("id").GetString());
        }

        using (var wh = await rest.CreateWebhookAsync("400001", "VeiledHook"))
        {
            var whId = wh.RootElement.GetProperty("id").GetString()!;
            var whToken = wh.RootElement.GetProperty("token").GetString()!;
            using var exec = await rest.ExecuteWebhookAsync(whId, whToken, new { content = "Webhook hello!" });
            Assert.Equal("Webhook hello!", exec.RootElement.GetProperty("content").GetString());
        }

        using (var meta = await rest.UpdateApplicationRoleConnectionMetadataRecordsAsync("100001", [new { type = 2, key = "rank", name = "Rank", description = "Player rank" }]))
        {
            Assert.Equal(1, meta.RootElement.GetArrayLength());
        }
        using (var ent = await rest.CreateTestEntitlementAsync("100001", "990001", "200001", ownerType: 1))
        {
            Assert.Equal("950001", ent.RootElement.GetProperty("id").GetString());
        }

        var ex = await Assert.ThrowsAsync<VeiledApiException>(() => rest.GetGuildAsync("1234567890123456789012345"));
        Assert.Equal(HttpStatusCode.BadRequest, ex.ApiStatusCode);
        Assert.Equal(50035, ex.ErrorCode);

        using (var rl = await rest.GetAsync("test/ratelimit"))
        {
            Assert.True(rl.RootElement.GetProperty("ok").GetBoolean());
        }

        using (var compatClient = VeiledDiscordCompat.CreateHttpClient(server.BaseUrl))
        {
            compatClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", ConformanceServerFixture.TestToken);
            using var compatRes = await compatClient.GetAsync("https://discord.com/api/v10/users/@me");
            Assert.Equal(HttpStatusCode.OK, compatRes.StatusCode);
            var compatBody = await compatRes.Content.ReadAsStringAsync();
            Assert.Contains("veiled_dotnet_bot", compatBody);
        }
    }

    [Fact]
    public async Task GatewayV10_ZlibStream_HelloIdentifyReadyHeartbeatAckMembersVoiceResume()
    {
        var helloTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunkTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var gw = new VeiledGatewayClient(
            ConformanceServerFixture.TestToken,
            intents: 513,
            gatewayUrl: server.GatewayUrl,
            autoIdentify: true);

        gw.OnHello += interval =>
        {
            helloTcs.TrySetResult(interval);
            return Task.CompletedTask;
        };
        gw.OnReady += data =>
        {
            readyTcs.TrySetResult(data);
            return Task.CompletedTask;
        };
        gw.OnHeartbeatAck += () =>
        {
            ackTcs.TrySetResult(true);
            return Task.CompletedTask;
        };
        gw.OnDispatch += (evt, data) =>
        {
            if (evt == "GUILD_MEMBERS_CHUNK")
                chunkTcs.TrySetResult(data);
            return Task.CompletedTask;
        };
        gw.OnResumed += _ =>
        {
            resumedTcs.TrySetResult(true);
            return Task.CompletedTask;
        };

        await gw.ConnectAsync();

        var interval = await helloTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(45000, interval);

        var ready = await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("conformance-session-1", ready.GetProperty("session_id").GetString());
        Assert.Equal("conformance-session-1", gw.SessionId);

        await gw.SendHeartbeatAsync();
        Assert.True(await ackTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(gw.HeartbeatAckCount >= 1);

        await gw.RequestGuildMembersAsync("200001");
        var chunk = await chunkTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("200001", chunk.GetProperty("guild_id").GetString());

        await gw.UpdateVoiceStateAsync("200001", "400002", selfMute: true, selfDeaf: false);

        await gw.ResumeAsync(gw.SessionId!, gw.LastSequence ?? 1);
        Assert.True(await resumedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        using var http = new HttpClient();
        var reportJson = await http.GetStringAsync(server.ReportUrl);
        using var report = JsonDocument.Parse(reportJson);
        var scenarios = report.RootElement.GetProperty("scenarios").EnumerateArray().Select(e => e.GetString()).ToHashSet();

        Assert.Contains("gateway_zlib_stream", scenarios);
        Assert.Contains("gateway_identify", scenarios);
        Assert.Contains("gateway_heartbeat", scenarios);
        Assert.Contains("gateway_request_members", scenarios);
        Assert.Contains("gateway_voice_state", scenarios);
        Assert.Contains("gateway_resume", scenarios);
    }
}
