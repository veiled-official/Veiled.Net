using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Veiled.Net;

public sealed class VeiledRestClient : IDisposable
{
    public const string DefaultApiBase = "https://api.veiled.lol/api/v10/";
    public const string DefaultGatewayUrl = "wss://gateway.veiled.lol/?v=10&encoding=json&compress=zlib-stream";
    public const string DefaultCdnBase = "https://cdn.veiled.lol/";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly int _maxRetries;

    public VeiledRestClient(
        string botToken,
        string apiBase = DefaultApiBase,
        HttpClient? httpClient = null,
        int maxRetries = 5)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new ArgumentException("Bot token is required.", nameof(botToken));
        if (maxRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries), "Max retries must be non-negative.");

        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient();
        _maxRetries = maxRetries;

        var normalizedBase = apiBase.EndsWith('/') ? apiBase : apiBase + "/";
        _http.BaseAddress = new Uri(normalizedBase);

        var raw = botToken.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase) ? botToken[4..] : botToken;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", raw);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Veiled.Net/1.0.0 (+https://github.com/veiled-official/Veiled.Net)");
        }
    }

    public async Task<JsonDocument?> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        Func<HttpContent>? contentFactory = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var path = relativePath.TrimStart('/');

        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, path);
            if (contentFactory is not null)
                req.Content = contentFactory();

            if (!string.IsNullOrEmpty(auditLogReason))
                req.Headers.TryAddWithoutValidation("X-Audit-Log-Reason", Uri.EscapeDataString(auditLogReason));

            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);

            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var body429 = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var retryAfterSeconds = ParseRetryAfterSeconds(res, body429);

                if (attempt < _maxRetries)
                {
                    var delayMs = Math.Max(10, (int)Math.Ceiling(retryAfterSeconds * 1000.0));
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    continue;
                }

                throw CreateApiException(res.StatusCode, body429, retryAfterSeconds);
            }

            if (res.StatusCode == HttpStatusCode.NoContent)
                return null;

            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                throw CreateApiException(res.StatusCode, body, null);

            if (string.IsNullOrWhiteSpace(body))
                return null;

            return JsonDocument.Parse(body);
        }
    }

    private async Task<JsonDocument> SendRequiredJsonAsync(
        HttpMethod method,
        string relativePath,
        Func<HttpContent>? contentFactory = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var doc = await SendJsonAsync(method, relativePath, contentFactory, auditLogReason, ct).ConfigureAwait(false);
        return doc ?? JsonDocument.Parse("{}");
    }

    private static Func<HttpContent> JsonBody(object payload) =>
        () => new StringContent(JsonSerializer.Serialize(payload, SerializerOptions), Encoding.UTF8, "application/json");

    private static double ParseRetryAfterSeconds(HttpResponseMessage res, string body)
    {
        if (res.Headers.TryGetValues("Retry-After", out var values))
        {
            foreach (var v in values)
            {
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                    return parsed;
            }
        }

        if (res.Headers.RetryAfter?.Delta is { } delta)
            return Math.Max(0, delta.TotalSeconds);

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("retry_after", out var prop) && prop.TryGetDouble(out var sec))
                    return Math.Max(0, sec);
            }
            catch (JsonException)
            {

            }
        }

        return 1.0;
    }

    private static VeiledApiException CreateApiException(HttpStatusCode statusCode, string body, double? retryAfter)
    {
        int? code = null;
        var message = $"Veiled API request failed with HTTP {(int)statusCode} ({statusCode}).";

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var c))
                        code = c;
                    if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.GetString() is { Length: > 0 } m)
                        message = $"{message} {m}";
                }
            }
            catch (JsonException)
            {

            }
        }

        return new VeiledApiException(statusCode, message, body, code, retryAfter);
    }

    private static string Esc(string segment) => Uri.EscapeDataString(segment);

    public Task<JsonDocument> GetAsync(string relativePath, string? auditLogReason = null, CancellationToken ct = default) =>
        SendRequiredJsonAsync(HttpMethod.Get, relativePath, null, auditLogReason, ct);

    public Task<JsonDocument> PostJsonAsync(string relativePath, object payload, string? auditLogReason = null, CancellationToken ct = default) =>
        SendRequiredJsonAsync(HttpMethod.Post, relativePath, JsonBody(payload), auditLogReason, ct);

    public Task<JsonDocument> PutJsonAsync(string relativePath, object payload, string? auditLogReason = null, CancellationToken ct = default) =>
        SendRequiredJsonAsync(HttpMethod.Put, relativePath, JsonBody(payload), auditLogReason, ct);

    public Task<JsonDocument> PatchJsonAsync(string relativePath, object payload, string? auditLogReason = null, CancellationToken ct = default) =>
        SendRequiredJsonAsync(HttpMethod.Patch, relativePath, JsonBody(payload), auditLogReason, ct);

    public async Task DeleteAsync(string relativePath, string? auditLogReason = null, CancellationToken ct = default)
    {
        using var _ = await SendJsonAsync(HttpMethod.Delete, relativePath, null, auditLogReason, ct).ConfigureAwait(false);
    }

    public Task<JsonDocument> PostMultipartAsync(
        string relativePath,
        object payloadJson,
        string fileName,
        byte[] fileBytes,
        string fileContentType = "application/octet-stream",
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var serializedPayload = JsonSerializer.Serialize(payloadJson, SerializerOptions);
        return SendRequiredJsonAsync(
            HttpMethod.Post,
            relativePath,
            () =>
            {
                var form = new MultipartFormDataContent();
                form.Add(new StringContent(serializedPayload, Encoding.UTF8, "application/json"), "payload_json");
                var fileContent = new ByteArrayContent(fileBytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(fileContentType);
                form.Add(fileContent, "files[0]", fileName);
                return form;
            },
            auditLogReason,
            ct);
    }

    public Task<JsonDocument> GetCurrentUserAsync(CancellationToken ct = default) =>
        GetAsync("users/@me", ct: ct);

    public Task<JsonDocument> ModifyCurrentUserAsync(
        string? username = null,
        string? avatarDataUri = null,
        string? bannerDataUri = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>();
        if (username is not null) payload["username"] = username;
        if (avatarDataUri is not null) payload["avatar"] = avatarDataUri;
        if (bannerDataUri is not null) payload["banner"] = bannerDataUri;
        return PatchJsonAsync("users/@me", payload, ct: ct);
    }

    public Task<JsonDocument> GetGuildAsync(string guildId, CancellationToken ct = default) =>
        GetAsync($"guilds/{Esc(guildId)}", ct: ct);

    public Task<JsonDocument> GetChannelAsync(string channelId, CancellationToken ct = default) =>
        GetAsync($"channels/{Esc(channelId)}", ct: ct);

    public Task<JsonDocument> CreateMessageAsync(string channelId, object payload, CancellationToken ct = default) =>
        PostJsonAsync($"channels/{Esc(channelId)}/messages", payload, ct: ct);

    public Task<JsonDocument> CreateMessageWithAttachmentAsync(
        string channelId,
        object payload,
        string fileName,
        byte[] fileBytes,
        string contentType = "application/octet-stream",
        CancellationToken ct = default) =>
        PostMultipartAsync($"channels/{Esc(channelId)}/messages", payload, fileName, fileBytes, contentType, ct: ct);

    public Task<JsonDocument> EditMessageAsync(string channelId, string messageId, object payload, CancellationToken ct = default) =>
        PatchJsonAsync($"channels/{Esc(channelId)}/messages/{Esc(messageId)}", payload, ct: ct);

    public Task DeleteMessageAsync(string channelId, string messageId, string? auditLogReason = null, CancellationToken ct = default) =>
        DeleteAsync($"channels/{Esc(channelId)}/messages/{Esc(messageId)}", auditLogReason, ct);

    public Task<JsonDocument> CreatePollMessageAsync(string channelId, object poll, string? content = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["poll"] = poll };
        if (content is not null) payload["content"] = content;
        return CreateMessageAsync(channelId, payload, ct);
    }

    public Task<JsonDocument> GetPollAnswerVotersAsync(string channelId, string messageId, int answerId, CancellationToken ct = default) =>
        GetAsync($"channels/{Esc(channelId)}/polls/{Esc(messageId)}/answers/{answerId}", ct: ct);

    public Task<JsonDocument> EndPollAsync(string channelId, string messageId, CancellationToken ct = default) =>
        PostJsonAsync($"channels/{Esc(channelId)}/polls/{Esc(messageId)}/expire", new { }, ct: ct);

    public Task<JsonDocument> CreateGlobalApplicationCommandAsync(string applicationId, object command, CancellationToken ct = default) =>
        PostJsonAsync($"applications/{Esc(applicationId)}/commands", command, ct: ct);

    public Task<JsonDocument> BulkOverwriteGlobalApplicationCommandsAsync(string applicationId, IEnumerable<object> commands, CancellationToken ct = default) =>
        PutJsonAsync($"applications/{Esc(applicationId)}/commands", commands, ct: ct);

    public Task<JsonDocument> EditApplicationCommandPermissionsAsync(
        string applicationId,
        string guildId,
        string commandId,
        IEnumerable<object> permissions,
        CancellationToken ct = default) =>
        PutJsonAsync(
            $"applications/{Esc(applicationId)}/guilds/{Esc(guildId)}/commands/{Esc(commandId)}/permissions",
            new { permissions },
            ct: ct);

    public Task<JsonDocument> AddGuildMemberAsync(
        string guildId,
        string userId,
        string accessToken,
        string? nick = null,
        IEnumerable<string>? roles = null,
        bool? mute = null,
        bool? deaf = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["access_token"] = accessToken };
        if (nick is not null) payload["nick"] = nick;
        if (roles is not null) payload["roles"] = roles;
        if (mute.HasValue) payload["mute"] = mute.Value;
        if (deaf.HasValue) payload["deaf"] = deaf.Value;
        return PutJsonAsync($"guilds/{Esc(guildId)}/members/{Esc(userId)}", payload, ct: ct);
    }

    public Task<JsonDocument> ModifyGuildMemberAsync(
        string guildId,
        string userId,
        string? nick = null,
        IEnumerable<string>? roles = null,
        int? flags = null,
        DateTimeOffset? communicationDisabledUntil = null,
        bool? mute = null,
        bool? deaf = null,
        string? channelId = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>();
        if (nick is not null) payload["nick"] = nick;
        if (roles is not null) payload["roles"] = roles;
        if (flags.HasValue) payload["flags"] = flags.Value;
        if (communicationDisabledUntil.HasValue)
            payload["communication_disabled_until"] = communicationDisabledUntil.Value.ToString("O", CultureInfo.InvariantCulture);
        if (mute.HasValue) payload["mute"] = mute.Value;
        if (deaf.HasValue) payload["deaf"] = deaf.Value;
        if (channelId is not null) payload["channel_id"] = channelId;

        return PatchJsonAsync($"guilds/{Esc(guildId)}/members/{Esc(userId)}", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> BulkGuildBanAsync(
        string guildId,
        IEnumerable<string> userIds,
        int? deleteMessageSeconds = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["user_ids"] = userIds };
        if (deleteMessageSeconds.HasValue) payload["delete_message_seconds"] = deleteMessageSeconds.Value;
        return PostJsonAsync($"guilds/{Esc(guildId)}/bulk-ban", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> GetGuildPruneCountAsync(
        string guildId,
        int days = 7,
        IEnumerable<string>? includeRoles = null,
        CancellationToken ct = default)
    {
        var qs = $"days={days}";
        if (includeRoles is not null)
        {
            var roles = string.Join(",", includeRoles.Select(Esc));
            if (roles.Length > 0) qs += $"&include_roles={roles}";
        }
        return GetAsync($"guilds/{Esc(guildId)}/prune?{qs}", ct: ct);
    }

    public Task<JsonDocument> BeginGuildPruneAsync(
        string guildId,
        int days = 7,
        bool computePruneCount = true,
        IEnumerable<string>? includeRoles = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["days"] = days,
            ["compute_prune_count"] = computePruneCount,
        };
        if (includeRoles is not null) payload["include_roles"] = includeRoles;
        return PostJsonAsync($"guilds/{Esc(guildId)}/prune", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> ListDefaultSoundboardSoundsAsync(CancellationToken ct = default) =>
        GetAsync("soundboard-default-sounds", ct: ct);

    public Task<JsonDocument> ListGuildSoundboardSoundsAsync(string guildId, CancellationToken ct = default) =>
        GetAsync($"guilds/{Esc(guildId)}/soundboard-sounds", ct: ct);

    public Task<JsonDocument> GetSoundboardSoundsAsync(string guildId, CancellationToken ct = default) =>
        ListGuildSoundboardSoundsAsync(guildId, ct);

    public Task<JsonDocument> CreateGuildSoundboardSoundAsync(
        string guildId,
        string name,
        string soundDataUri,
        double? volume = null,
        string? emojiId = null,
        string? emojiName = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["sound"] = soundDataUri,
        };
        if (volume.HasValue) payload["volume"] = volume.Value;
        if (emojiId is not null) payload["emoji_id"] = emojiId;
        if (emojiName is not null) payload["emoji_name"] = emojiName;
        return PostJsonAsync($"guilds/{Esc(guildId)}/soundboard-sounds", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> ModifyGuildSoundboardSoundAsync(
        string guildId,
        string soundId,
        string? name = null,
        double? volume = null,
        string? emojiId = null,
        string? emojiName = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>();
        if (name is not null) payload["name"] = name;
        if (volume.HasValue) payload["volume"] = volume.Value;
        if (emojiId is not null) payload["emoji_id"] = emojiId;
        if (emojiName is not null) payload["emoji_name"] = emojiName;
        return PatchJsonAsync($"guilds/{Esc(guildId)}/soundboard-sounds/{Esc(soundId)}", payload, auditLogReason, ct);
    }

    public Task DeleteGuildSoundboardSoundAsync(
        string guildId,
        string soundId,
        string? auditLogReason = null,
        CancellationToken ct = default) =>
        DeleteAsync($"guilds/{Esc(guildId)}/soundboard-sounds/{Esc(soundId)}", auditLogReason, ct);

    public async Task SendSoundboardSoundAsync(
        string channelId,
        string soundId,
        string? sourceGuildId = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["sound_id"] = soundId };
        if (sourceGuildId is not null) payload["source_guild_id"] = sourceGuildId;
        using var _ = await SendJsonAsync(
            HttpMethod.Post,
            $"channels/{Esc(channelId)}/send-soundboard-sound",
            JsonBody(payload),
            ct: ct).ConfigureAwait(false);
    }

    public Task<JsonDocument> ListAutoModRulesAsync(string guildId, CancellationToken ct = default) =>
        GetAsync($"guilds/{Esc(guildId)}/auto-moderation/rules", ct: ct);

    public Task<JsonDocument> GetAutoModRulesAsync(string guildId, CancellationToken ct = default) =>
        ListAutoModRulesAsync(guildId, ct);

    public Task<JsonDocument> GetAutoModRuleAsync(string guildId, string ruleId, CancellationToken ct = default) =>
        GetAsync($"guilds/{Esc(guildId)}/auto-moderation/rules/{Esc(ruleId)}", ct: ct);

    public Task<JsonDocument> CreateAutoModRuleAsync(
        string guildId,
        object rulePayload,
        string? auditLogReason = null,
        CancellationToken ct = default) =>
        PostJsonAsync($"guilds/{Esc(guildId)}/auto-moderation/rules", rulePayload, auditLogReason, ct);

    public Task<JsonDocument> ModifyAutoModRuleAsync(
        string guildId,
        string ruleId,
        object rulePayload,
        string? auditLogReason = null,
        CancellationToken ct = default) =>
        PatchJsonAsync($"guilds/{Esc(guildId)}/auto-moderation/rules/{Esc(ruleId)}", rulePayload, auditLogReason, ct);

    public Task DeleteAutoModRuleAsync(
        string guildId,
        string ruleId,
        string? auditLogReason = null,
        CancellationToken ct = default) =>
        DeleteAsync($"guilds/{Esc(guildId)}/auto-moderation/rules/{Esc(ruleId)}", auditLogReason, ct);

    public Task<JsonDocument> GetGuildAuditLogAsync(
        string guildId,
        string? userId = null,
        int? actionType = null,
        string? before = null,
        int? limit = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(userId)) query.Add($"user_id={Esc(userId)}");
        if (actionType.HasValue) query.Add($"action_type={actionType.Value}");
        if (!string.IsNullOrEmpty(before)) query.Add($"before={Esc(before)}");
        if (limit.HasValue) query.Add($"limit={limit.Value}");
        var qs = query.Count > 0 ? "?" + string.Join("&", query) : string.Empty;
        return GetAsync($"guilds/{Esc(guildId)}/audit-logs{qs}", ct: ct);
    }

    public Task<JsonDocument> CreateStageInstanceAsync(
        string channelId,
        string topic,
        int privacyLevel = 2,
        bool? sendStartNotification = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["channel_id"] = channelId,
            ["topic"] = topic,
            ["privacy_level"] = privacyLevel,
        };
        if (sendStartNotification.HasValue) payload["send_start_notification"] = sendStartNotification.Value;
        return PostJsonAsync("stage-instances", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> GetStageInstanceAsync(string channelId, CancellationToken ct = default) =>
        GetAsync($"stage-instances/{Esc(channelId)}", ct: ct);

    public Task<JsonDocument> ModifyStageInstanceAsync(
        string channelId,
        string? topic = null,
        int? privacyLevel = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>();
        if (topic is not null) payload["topic"] = topic;
        if (privacyLevel.HasValue) payload["privacy_level"] = privacyLevel.Value;
        return PatchJsonAsync($"stage-instances/{Esc(channelId)}", payload, auditLogReason, ct);
    }

    public Task DeleteStageInstanceAsync(string channelId, string? auditLogReason = null, CancellationToken ct = default) =>
        DeleteAsync($"stage-instances/{Esc(channelId)}", auditLogReason, ct);

    public Task<JsonDocument> CreateWebhookAsync(
        string channelId,
        string name,
        string? avatarDataUri = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["name"] = name };
        if (avatarDataUri is not null) payload["avatar"] = avatarDataUri;
        return PostJsonAsync($"channels/{Esc(channelId)}/webhooks", payload, auditLogReason, ct);
    }

    public Task<JsonDocument> GetChannelWebhooksAsync(string channelId, CancellationToken ct = default) =>
        GetAsync($"channels/{Esc(channelId)}/webhooks", ct: ct);

    public Task<JsonDocument> ModifyWebhookAsync(
        string webhookId,
        string? name = null,
        string? avatarDataUri = null,
        string? channelId = null,
        string? auditLogReason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>();
        if (name is not null) payload["name"] = name;
        if (avatarDataUri is not null) payload["avatar"] = avatarDataUri;
        if (channelId is not null) payload["channel_id"] = channelId;
        return PatchJsonAsync($"webhooks/{Esc(webhookId)}", payload, auditLogReason, ct);
    }

    public Task DeleteWebhookAsync(string webhookId, string? auditLogReason = null, CancellationToken ct = default) =>
        DeleteAsync($"webhooks/{Esc(webhookId)}", auditLogReason, ct);

    public Task<JsonDocument> ExecuteWebhookAsync(
        string webhookId,
        string webhookToken,
        object payload,
        bool wait = true,
        CancellationToken ct = default)
    {
        var path = wait
            ? $"webhooks/{Esc(webhookId)}/{Esc(webhookToken)}?wait=true"
            : $"webhooks/{Esc(webhookId)}/{Esc(webhookToken)}";
        return PostJsonAsync(path, payload, ct: ct);
    }

    public Task<JsonDocument> GetApplicationRoleConnectionMetadataRecordsAsync(string applicationId, CancellationToken ct = default) =>
        GetAsync($"applications/{Esc(applicationId)}/role-connections/metadata", ct: ct);

    public Task<JsonDocument> UpdateApplicationRoleConnectionMetadataRecordsAsync(
        string applicationId,
        IEnumerable<object> records,
        CancellationToken ct = default) =>
        PutJsonAsync($"applications/{Esc(applicationId)}/role-connections/metadata", records, ct: ct);

    public Task<JsonDocument> CreateTestEntitlementAsync(
        string applicationId,
        string skuId,
        string ownerId,
        int ownerType,
        CancellationToken ct = default) =>
        PostJsonAsync(
            $"applications/{Esc(applicationId)}/entitlements",
            new { sku_id = skuId, owner_id = ownerId, owner_type = ownerType },
            ct: ct);

    public Task DeleteTestEntitlementAsync(string applicationId, string entitlementId, CancellationToken ct = default) =>
        DeleteAsync($"applications/{Esc(applicationId)}/entitlements/{Esc(entitlementId)}", ct: ct);

    public Task<JsonDocument> ListEntitlementsAsync(string applicationId, CancellationToken ct = default) =>
        GetAsync($"applications/{Esc(applicationId)}/entitlements", ct: ct);

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
