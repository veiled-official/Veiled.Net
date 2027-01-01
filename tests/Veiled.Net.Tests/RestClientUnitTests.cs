using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Veiled.Net.Tests;

public sealed class RestClientUnitTests
{
    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _calls);
            return handler(request, attempt, cancellationToken);
        }
    }

    private static VeiledRestClient CreateClient(StubHttpMessageHandler handler, int maxRetries = 5)
    {
        var http = new HttpClient(handler);
        return new VeiledRestClient("100001.test-secret", "http://127.0.0.1:4910/api/v10/", http, maxRetries);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 50035, "Invalid Form Body")]
    [InlineData(HttpStatusCode.Unauthorized, 0, "401: Unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, 50013, "Missing Permissions")]
    [InlineData(HttpStatusCode.NotFound, 10003, "Unknown Channel")]
    [InlineData(HttpStatusCode.InternalServerError, 0, "Internal Server Error")]
    [InlineData(HttpStatusCode.NotImplemented, 0, "Not Implemented")]
    public async Task ErrorResponses_NormalizeToVeiledApiException(
        HttpStatusCode statusCode,
        int errorCode,
        string errorMessage)
    {
        var payload = JsonSerializer.Serialize(new { code = errorCode, message = errorMessage });
        using var handler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            }));
        using var client = CreateClient(handler, maxRetries: 0);

        var ex = await Assert.ThrowsAsync<VeiledApiException>(() => client.GetAsync("channels/400001"));

        Assert.Equal(statusCode, ex.ApiStatusCode);
        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(errorCode, ex.ErrorCode);
        Assert.Contains(errorMessage, ex.Message);
        Assert.Equal(payload, ex.ResponseBody);
        Assert.Null(ex.RetryAfter);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task NonJsonErrorBody_StillNormalizesToVeiledApiException()
    {
        using var handler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("upstream gateway timeout", Encoding.UTF8, "text/plain"),
            }));
        using var client = CreateClient(handler, maxRetries: 0);

        var ex = await Assert.ThrowsAsync<VeiledApiException>(() => client.GetAsync("users/@me"));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.ApiStatusCode);
        Assert.Null(ex.ErrorCode);
        Assert.Equal("upstream gateway timeout", ex.ResponseBody);
        Assert.Contains("HTTP 500", ex.Message);
    }

    [Fact]
    public async Task RateLimit429_ExhaustsRetriesAndThrowsVeiledApiException()
    {
        const string body = "{\"message\":\"You are being rate limited.\",\"retry_after\":0.01}";
        using var handler = new StubHttpMessageHandler((_, _, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            res.Headers.TryAddWithoutValidation("Retry-After", "0.01");
            return Task.FromResult(res);
        });
        using var client = CreateClient(handler, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<VeiledApiException>(() => client.GetAsync("test/ratelimit"));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.ApiStatusCode);
        Assert.Equal(0.01, ex.RetryAfter!.Value, precision: 3);
        Assert.Contains("rate limited", ex.Message);
        Assert.Equal(3, handler.CallCount);
    }

    [Fact]
    public async Task RateLimit429_RetriesAndSucceedsBeforeExhaustion()
    {
        using var handler = new StubHttpMessageHandler((_, attempt, _) =>
        {
            if (attempt < 3)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"retry_after\":0.01}", Encoding.UTF8, "application/json"),
                };
                limited.Headers.TryAddWithoutValidation("Retry-After", "0.01");
                return Task.FromResult(limited);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
            });
        });
        using var client = CreateClient(handler, maxRetries: 3);

        using var doc = await client.GetAsync("test/ratelimit");

        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(3, handler.CallCount);
    }

    [Fact]
    public async Task CancellationToken_PreCancelled_ThrowsOperationCanceledException()
    {
        using var handler = new StubHttpMessageHandler((_, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var client = CreateClient(handler, maxRetries: 0);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("users/@me", ct: cts.Token));
    }

    [Fact]
    public async Task CancellationToken_TimeoutDuringInFlightRequest_CancelsPromptly()
    {
        using var handler = new StubHttpMessageHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = CreateClient(handler, maxRetries: 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("users/@me", ct: cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt cancellation, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task CancellationToken_CancelledDuring429Backoff_AbortsRetryDelay()
    {
        using var handler = new StubHttpMessageHandler((_, _, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{\"retry_after\":10.0}", Encoding.UTF8, "application/json"),
            };
            res.Headers.TryAddWithoutValidation("Retry-After", "10");
            return Task.FromResult(res);
        });
        using var client = CreateClient(handler, maxRetries: 3);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("test/ratelimit", ct: cts.Token));
        sw.Stop();

        Assert.Equal(1, handler.CallCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt backoff cancellation, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task AuditLogReason_IsPercentEncodedInHeader()
    {
        string? capturedHeader = null;
        using var handler = new StubHttpMessageHandler((req, _, _) =>
        {
            if (req.Headers.TryGetValues("X-Audit-Log-Reason", out var values))
                capturedHeader = values.SingleOrDefault();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        using var client = CreateClient(handler, maxRetries: 0);

        await client.DeleteMessageAsync("400001", "500001", auditLogReason: "Spam wave: café & cleanup");

        Assert.Equal("Spam%20wave%3A%20caf%C3%A9%20%26%20cleanup", capturedHeader);
    }

    [Fact]
    public async Task Bitfield64_PermissionAndFlagPrecision_PreservedWithoutTruncation()
    {
        const ulong administrator = 1UL << 3;
        const ulong moderateMembers = 1UL << 40;
        const ulong sendPolls = 1UL << 46;
        const ulong beyondJsSafeInt = (1UL << 53) + 1UL;
        const ulong highBit62 = 1UL << 62;
        const ulong combinedPermissions = administrator | moderateMembers | sendPolls | beyondJsSafeInt | highBit62;
        const ulong memberFlags = (1UL << 33) | (1UL << 54) | 1UL;

        string? sentBody = null;
        using var handler = new StubHttpMessageHandler(async (req, _, ct) =>
        {
            sentBody = await req.Content!.ReadAsStringAsync(ct);
            var responseJson = $"{{\"permissions\":\"{combinedPermissions}\",\"flags\":{memberFlags}}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        });
        using var client = CreateClient(handler, maxRetries: 0);

        using var doc = await client.PatchJsonAsync(
            "guilds/200001/roles/300001",
            new
            {
                permissions = combinedPermissions.ToString(),
                flags = memberFlags,
            });

        Assert.NotNull(sentBody);
        using (var sentDoc = JsonDocument.Parse(sentBody))
        {
            Assert.Equal(combinedPermissions.ToString(), sentDoc.RootElement.GetProperty("permissions").GetString());
            Assert.Equal(memberFlags, sentDoc.RootElement.GetProperty("flags").GetUInt64());
        }

        var parsedPermissions = ulong.Parse(doc.RootElement.GetProperty("permissions").GetString()!);
        var parsedFlags = doc.RootElement.GetProperty("flags").GetUInt64();

        Assert.Equal(combinedPermissions, parsedPermissions);
        Assert.True((parsedPermissions & moderateMembers) == moderateMembers);
        Assert.True((parsedPermissions & sendPolls) == sendPolls);
        Assert.True((parsedPermissions & highBit62) == highBit62);
        Assert.True((parsedPermissions & 1UL) == 1UL);
        Assert.Equal(memberFlags, parsedFlags);
        Assert.Equal(ulong.MaxValue, ulong.Parse(ulong.MaxValue.ToString()));
    }
}
