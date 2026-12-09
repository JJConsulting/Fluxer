using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Client.Models;
using Microsoft.Extensions.Options;

namespace JJConsulting.Fluxer.Client.Tests;

public class FluxerClientTests
{
    private const string UserId = "1570137904737419264";
    private const string ChannelId = "1502771119476146176";
    private const string AdminKey = "sentinel-admin-secret";
    private const string OAuthToken = "sentinel-oauth-secret";

    // Synthetic projections of the official Admin/OAuth schemas, never production captures.
    private static string Dms(params string[] ids)
    {
        return JsonSerializer.Serialize(new
        {
            channels = ids.Select(id => new
            {
                channel_id = id, channel_type = 1, recipient_ids = new[] { UserId },
                recipients = Array.Empty<object>(), last_message_id = (string?)null, is_open = true
            })
        });
    }

    private static string Messages(bool more, params string[] ids)
    {
        return JsonSerializer.Serialize(new
        {
            messages = ids.Select(id => new
            {
                id, channel_id = ChannelId, author_id = UserId, content = "sentinel-message-content",
                timestamp = "2026-11-11T12:00:00.000Z", attachments = Array.Empty<object>()
            }),
            has_more = more
        });
    }

    private static FluxerClientOptions Settings(int maxRetries = 2, int maxPages = 10,
        int maxBytes = 1_048_576, TimeSpan? timeout = null, TimeSpan? maxDelay = null)
    {
        return new FluxerClientOptions
        {
            ApiBaseUrl = "https://fluxer.example/api/prefix",
            AdminApiKey = AdminKey,
            DmPageSize = 2,
            MaxDmPages = maxPages,
            MaxRetries = maxRetries,
            MaxResponseBytes = maxBytes,
            RequestTimeout = timeout ?? TimeSpan.FromSeconds(5),
            MaxRetryDelay = maxDelay ?? TimeSpan.FromMilliseconds(500)
        };
    }

    private static FluxerAdminClient Admin(HttpClient http, FluxerClientOptions? options = null)
    {
        return new FluxerAdminClient(http, Options.Create(options ?? Settings()));
    }

    private static FluxerIdentityClient Identity(HttpClient http, FluxerClientOptions? options = null)
    {
        return new FluxerIdentityClient(http, Options.Create(options ?? Settings()));
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task Guild_Queries_Use_Admin_Transport_And_Return_Typed_Data()
    {
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json("""{"guilds":[{"id":"3000","name":"Example"}]}""")),
            (_, _) => Task.FromResult(Json("""{"guild":{"id":"3000","owner_id":"456","nsfw":false,"channels":[{"id":"4000","name":"general","type":0,"nsfw":false}]}}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);
        var page = Success(await client.GetUserGuildPageAsync(UserId, new FluxerPageRequest(2, after: "2000")));
        Assert.Equal("Example", Assert.Single(page.Guilds).Name);
        var guild = Success(await client.GetGuildAsync("3000"));
        Assert.Equal("456", guild.OwnerId);
        Assert.False(guild.Nsfw);
        Assert.Equal("4000", Assert.Single(guild.Channels).Id);
        Assert.EndsWith($"/v1/admin/users/{UserId}/guilds?limit=2&after=2000", handler.Requests[0].Url);
        Assert.EndsWith("/v1/admin/guilds/3000", handler.Requests[1].Url);
        Assert.All(handler.Requests, r => Assert.Equal($"Admin {AdminKey}", r.Authorization));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"guilds\":null}")]
    [InlineData("{\"guilds\":[{\"id\":\"../3000\",\"name\":\"Example\"}]}")]
    [InlineData("{\"guilds\":[{\"id\":\"2000\",\"name\":\"Example\"}]}")]
    [InlineData("{\"guilds\":[{\"id\":\"3000\",\"name\":\"Example\"},{\"id\":\"3000\",\"name\":\"Duplicate\"}]}")]
    public async Task Guild_Pages_Reject_Unverifiable_Responses(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var result = await Admin(http).GetUserGuildPageAsync(UserId, new FluxerPageRequest(2, after: "2000"));
        Assert.True(result is FluxerError { Failure: FluxerFailure.InvalidResponse });
    }

    [Theory]
    [InlineData("{\"guild\":null}")]
    [InlineData("{\"guild\":{\"id\":\"9999\",\"owner_id\":\"456\",\"channels\":[]}}")]
    [InlineData("{\"guild\":{\"id\":\"3000\",\"owner_id\":\"invalid\",\"channels\":[]}}")]
    [InlineData("{\"guild\":{\"id\":\"3000\",\"owner_id\":\"456\",\"channels\":null}}")]
    public async Task Guild_Lookup_Rejects_Unverifiable_Responses(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var result = await Admin(http).GetGuildAsync("3000");
        Assert.True(result is FluxerError { Failure: FluxerFailure.InvalidResponse });
    }

    [Fact]
    public async Task Complete_Dm_Listing_Follows_Numeric_Cursor_Until_Empty_Even_After_A_Short_Page()
    {
        // Numeric min is 9, not the lexicographic min 100.
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Dms("100", "9"))),
            (_, _) => Task.FromResult(Json(Dms("8"))),
            (_, _) => Task.FromResult(Json(Dms())));
        using var http = new HttpClient(handler);
        var result = Success(await Admin(http).GetAllIndividualDmsAsync(UserId));

        Assert.Equal(new[] { "100", "9", "8" }, result.Select(c => c.ChannelId));
        Assert.EndsWith($"/api/prefix/v1/admin/users/{UserId}/dm-channels?type=dm&limit=2", handler.Requests[0].Url);
        Assert.EndsWith("&before=9", handler.Requests[1].Url);
        Assert.EndsWith("&before=8", handler.Requests[2].Url);
        Assert.All(handler.Requests, r => Assert.Equal($"Admin {AdminKey}", r.Authorization));
    }

    [Fact]
    public async Task Message_Pages_Preserve_Order_And_Large_String_Ids_And_Allow_Empty_Continuation()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Messages(true, "9007199254740993", "9007199254740994"))),
            (_, _) => Task.FromResult(Json(Messages(false))));
        using var http = new HttpClient(handler);
        var client = Admin(http);
        var first = Success(await client.GetMessagesAsync(ChannelId, new FluxerPageRequest(2)));
        Assert.True(first.HasMore);
        Assert.Equal("9007199254740993", first.Messages[0].Id);
        Assert.Equal("sentinel-message-content", first.Messages[0].Content);
        Assert.Equal(TimeSpan.Zero, first.Messages[0].Timestamp.Offset);
        var last = Success(await client.GetMessagesAsync(ChannelId, new FluxerPageRequest(2, before: first.Messages[0].Id)));
        Assert.Empty(last.Messages);
        Assert.False(last.HasMore);
        Assert.EndsWith("&before=9007199254740993", handler.Requests[1].Url);
    }

    [Fact]
    public async Task After_Cursor_And_Unknown_Channel_Empty_Page_Follow_Documented_Contract()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Messages(false, "12", "11"))),
            (_, _) => Task.FromResult(Json(Messages(false))));
        using var http = new HttpClient(handler);
        var first = Success(await Admin(http).GetMessagesAsync(ChannelId, new FluxerPageRequest(50, after: "10")));
        Assert.Equal(new[] { "12", "11" }, first.Messages.Select(m => m.Id));
        Assert.EndsWith("limit=50&after=10", handler.Requests[0].Url);
        var missing = Success(await Admin(http).GetMessagesAsync("123"));
        Assert.Empty(missing.Messages);
        Assert.False(missing.HasMore);
    }

    [Fact]
    public async Task An_Empty_Dm_Page_Is_A_Valid_Complete_Result()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Dms())));
        using var http = new HttpClient(handler);
        Assert.Empty(Success(await Admin(http).GetAllIndividualDmsAsync(UserId)));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"channels\":null}")]
    [InlineData("{\"channels\":[null]}")]
    [InlineData("{\"channels\":[{\"channel_id\":123,\"channel_type\":1,\"recipient_ids\":[]}]}")]
    [InlineData("{\"channels\":[{\"channel_id\":\"123\",\"channel_type\":3,\"recipient_ids\":[]}]}")]
    [InlineData("{\"channels\":[{\"channel_id\":\"123\",\"channel_type\":null,\"recipient_ids\":[]}]}")]
    [InlineData("{\"channels\":[{\"channel_id\":\"123\",\"channel_type\":999,\"recipient_ids\":[]}]}")]
    [InlineData("{\"channels\":[{\"channel_id\":\"123\",\"channel_type\":1,\"recipient_ids\":[null]}]}")]
    public async Task Invalid_Or_Non_Individual_Dm_Response_Fails_Closed(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetAllIndividualDmsAsync(UserId)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"messages\":[],\"has_more\":true}")]
    [InlineData("{\"messages\":[null],\"has_more\":false}")]
    [InlineData("{\"messages\":null,\"has_more\":false}")]
    public async Task Invalid_Message_Page_Is_Not_Treated_As_Empty(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public async Task Message_From_Another_Channel_Is_Rejected()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Messages(false, "11").Replace(ChannelId, "123"))));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public async Task Missing_Message_Fields_Or_Bad_Timestamp_Fail_Without_Content_In_Errors()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Messages(false, "11").Replace("2026-11-11T12:00:00.000Z", "sentinel-message-content"))));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
        Assert.DoesNotContain("sentinel-message-content", error.ToString());
    }

    [Fact]
    public async Task Incomplete_Dm_Enumeration_Returns_Failure_Instead_Of_Membership()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Dms("100"))));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http, Settings(maxPages: 1)).GetAllIndividualDmsAsync(UserId)).Value);
        Assert.Equal(FluxerFailure.PaginationLimitExceeded, error.Failure);
    }

    [Fact]
    public async Task A_Repeated_Or_Non_Progressing_Dm_Page_Is_Rejected()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Dms("100"))),
            (_, _) => Task.FromResult(Json(Dms("100"))));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetAllIndividualDmsAsync(UserId)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(401, FluxerFailure.Unauthorized)]
    [InlineData(403, FluxerFailure.Forbidden)]
    [InlineData(404, FluxerFailure.NotFound)]
    public async Task Authentication_And_Not_Found_Errors_Are_Not_Retried_Or_Treated_As_Empty(int status, FluxerFailure expected)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(
            $"{{\"code\":\"MISSING_ACL\",\"message\":\"{AdminKey}\"}}", (HttpStatusCode)status)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetAllIndividualDmsAsync(UserId)).Value);
        Assert.Equal(expected, error.Failure);
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.DoesNotContain(AdminKey, error.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Transient_Get_Errors_Have_A_Bounded_Retry_Count()
    {
        using var handler = new ScriptedHandler(Enumerable.Range(0, 3).Select<int, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>(_ =>
            (_, _) => Task.FromResult(Json("{}", HttpStatusCode.ServiceUnavailable))).ToArray());
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http, Settings(maxDelay: TimeSpan.Zero)).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.UpstreamUnavailable, error.Failure);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Connection_Errors_Can_Retry_But_Tls_Errors_Do_Not()
    {
        using var handler = new ScriptedHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, OAuthToken),
            (_, _) => Task.FromResult(Json(Messages(false))));
        using var http = new HttpClient(handler);
        Assert.Empty(Success(await Admin(http, Settings(maxDelay: TimeSpan.Zero)).GetMessagesAsync(ChannelId)).Messages);
        Assert.Equal(2, handler.Requests.Count);

        using var tlsHandler = new ScriptedHandler((_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError, AdminKey));
        using var tlsHttp = new HttpClient(tlsHandler);
        var error = Assert.IsType<FluxerError>((await Admin(tlsHttp).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.UpstreamUnavailable, error.Failure);
        Assert.DoesNotContain(AdminKey, error.ToString());
        Assert.Single(tlsHandler.Requests);
    }

    [Fact]
    public async Task Fractional_Rate_Limit_Delay_Is_Respected_Before_Retry()
    {
        var watch = Stopwatch.StartNew();
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(
            "{\"code\":\"RATE_LIMITED\",\"message\":\"limited\",\"global\":false,\"retry_after\":0.03}", HttpStatusCode.TooManyRequests)),
            (_, _) =>
            {
                Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(25));
                return Task.FromResult(Json(Messages(false)));
            });
        using var http = new HttpClient(handler);
        Assert.Empty(Success(await Admin(http).GetMessagesAsync(ChannelId)).Messages);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_After_Delta_Or_Date_Beyond_Budget_Is_Not_Shortened(bool date)
    {
        using var handler = new ScriptedHandler((_, _) =>
        {
            var response = Json("{\"retry_after\":0.001}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = date
                ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(1))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.RateLimited, error.Failure);
        Assert.True(error.RetryAfter > TimeSpan.FromSeconds(30));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Retry_After_Header_With_Non_Json_503_Body_Is_Respected()
    {
        using var handler = new ScriptedHandler((_, _) =>
        {
            var response = Json("service unavailable", HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.UpstreamUnavailable, error.Failure);
        Assert.Equal(TimeSpan.FromSeconds(60), error.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Rate_Limit_Without_A_Wait_Is_Not_Blindly_Retried()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json("{}", HttpStatusCode.TooManyRequests)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.RateLimited, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Redirects_Never_Trigger_Another_Request(int status)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Headers = { Location = new Uri("https://attacker.example/collect") }
        }));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.RedirectRejected, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Caller_Cancellation_Stops_The_Request_And_Is_Not_A_Retry()
    {
        using var source = new CancellationTokenSource();
        using var handler = new ScriptedHandler(async (_, token) =>
        {
            source.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Admin(http).GetMessagesAsync(ChannelId, cancellationToken: source.Token));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Request_Timeout_Is_Distinct_From_Caller_Cancellation()
    {
        using var handler = new ScriptedHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http, Settings(timeout: TimeSpan.FromMilliseconds(50))).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.Timeout, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Timeout_Also_Covers_Response_Streaming()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ReadStream(async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return 0;
            }))
        }));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http, Settings(timeout: TimeSpan.FromMilliseconds(50))).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.Timeout, error.Failure);
    }

    [Fact]
    public async Task Cancellation_Interrupts_Retry_Wait()
    {
        using var source = new CancellationTokenSource();
        using var handler = new ScriptedHandler((_, _) =>
        {
            source.CancelAfter(TimeSpan.FromMilliseconds(30));
            return Task.FromResult(Json("{\"retry_after\":5}", HttpStatusCode.TooManyRequests));
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Admin(http, Settings(maxDelay: TimeSpan.FromSeconds(5)))
            .GetMessagesAsync(ChannelId, cancellationToken: source.Token));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Response_Size_Is_Bounded_With_Or_Without_Content_Length(bool unknownLength)
    {
        using var handler = new ScriptedHandler((_, _) =>
        {
            var response = Json(Messages(false));
            if (unknownLength)
                response.Content = new StreamContent(new ReadStream((buffer, _) =>
                {
                    buffer.Span.Fill((byte)'x');
                    return ValueTask.FromResult(buffer.Length);
                }));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http, Settings(maxBytes: 8)).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.ResponseTooLarge, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Identity_Uses_Only_The_Per_Request_Oauth_Token_And_Requires_Matching_String_Subject()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json($"{{\"id\":\"{UserId}\",\"sub\":\"{UserId}\"}}")));
        using var http = new HttpClient(handler);
        var result = Success(await Identity(http).GetIdentityAsync(OAuthToken));
        Assert.Equal(UserId, result.Id);
        Assert.Equal(result.Id, result.Sub);
        Assert.EndsWith("/api/prefix/v1/oauth2/userinfo", handler.Requests[0].Url);
        Assert.Equal($"Bearer {OAuthToken}", handler.Requests[0].Authorization);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":\"123\",\"sub\":\"456\"}")]
    [InlineData("{\"id\":123,\"sub\":123}")]
    [InlineData("{\"id\":null,\"sub\":null}")]
    public async Task Malformed_Identity_Never_Establishes_A_Subject(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Identity(http).GetIdentityAsync(OAuthToken)).Value);
        Assert.Equal(FluxerFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public async Task Credentials_Do_Not_Leak_Between_Admin_Oauth_Users_Or_Unrelated_Requests()
    {
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(Dms())),
            (_, _) => Task.FromResult(Json($"{{\"id\":\"{UserId}\",\"sub\":\"{UserId}\"}}")),
            (_, _) => Task.FromResult(Json("{\"id\":\"123\",\"sub\":\"123\"}")),
            (_, _) => Task.FromResult(Json("{}")));
        // Sharing even this HttpClient must not leave any default Authorization behind.
        using var http = new HttpClient(handler);
        http.BaseAddress = new Uri("https://attacker.example/");
        await Admin(http).GetIndividualDmPageAsync(UserId);
        await Identity(http).GetIdentityAsync(OAuthToken);
        await Identity(http).GetIdentityAsync("another-user-token");
        using var unrelated = await http.GetAsync("https://unrelated.example/");
        Assert.Equal(new[] { $"Admin {AdminKey}", $"Bearer {OAuthToken}", "Bearer another-user-token", null },
            handler.Requests.Select(r => r.Authorization));
        Assert.All(handler.Requests.Take(3), request => Assert.StartsWith("https://fluxer.example/api/prefix/", request.Url));
    }

    [Theory]
    [InlineData("https://attacker.example")]
    [InlineData("1/../../other")]
    [InlineData("1?x=2")]
    [InlineData("01")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("18446744073709551616")]
    public async Task Invalid_Ids_Cannot_Change_The_Destination(string id)
    {
        using var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => Admin(http).GetIndividualDmPageAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => Admin(http).GetMessagesAsync(id));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(101, null, null)]
    [InlineData(1, "1", "2")]
    [InlineData(1, "https://attacker.example", null)]
    public async Task Invalid_Paging_Is_Rejected_Before_Http(int limit, string? before, string? after)
    {
        using var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => Admin(http).GetMessagesAsync(ChannelId, new FluxerPageRequest(limit, before, after)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Zero_Is_Allowed_As_A_Cursor_But_Not_As_An_Identity()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Messages(false, "11"))));
        using var http = new HttpClient(handler);
        Assert.Single(Success(await Admin(http).GetMessagesAsync(ChannelId, new FluxerPageRequest(after: "0"))).Messages);
        Assert.EndsWith("&after=0", handler.Requests[0].Url);
    }

    [Fact]
    public async Task Failure_On_A_Later_Membership_Page_Never_Returns_Partial_Results()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(Dms("100"))),
            (_, _) => Task.FromResult(Json("{\"code\":\"MISSING_ACL\",\"message\":\"denied\"}", HttpStatusCode.Forbidden)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetAllIndividualDmsAsync(UserId)).Value);
        Assert.Equal(FluxerFailure.Forbidden, error.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Persistent_Rate_Limits_Exhaust_The_Retry_Budget()
    {
        using var handler = new ScriptedHandler(Enumerable.Range(0, 3).Select<int, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>(_ =>
            (_, _) => Task.FromResult(Json("{\"retry_after\":0.001}", HttpStatusCode.TooManyRequests))).ToArray());
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.RateLimited, error.Failure);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Timeout_Budget_Also_Covers_Retry_Waits()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json("{\"retry_after\":5}", HttpStatusCode.TooManyRequests)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Admin(http,
            Settings(timeout: TimeSpan.FromMilliseconds(50), maxDelay: TimeSpan.FromSeconds(5))).GetMessagesAsync(ChannelId)).Value);
        Assert.Equal(FluxerFailure.Timeout, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(401, FluxerFailure.Unauthorized)]
    [InlineData(403, FluxerFailure.Forbidden)]
    public async Task Identity_Authentication_Errors_Never_Return_An_Identity(int status, FluxerFailure expected)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json("{\"code\":\"MISSING_OAUTH_SCOPE\",\"message\":\"denied\"}", (HttpStatusCode)status)));
        using var http = new HttpClient(handler);
        var error = Assert.IsType<FluxerError>((await Identity(http).GetIdentityAsync(OAuthToken)).Value);
        Assert.Equal(expected, error.Failure);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("token with spaces")]
    [InlineData("token\r\nInjected: value")]
    public async Task Invalid_Oauth_Credentials_Are_Rejected_Before_Http(string token)
    {
        using var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Identity(http).GetIdentityAsync(token));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("66560", "0", true)]
    [InlineData("66560", "1024", false)]
    [InlineData("invalid", "0", false)]
    public async Task Guild_Access_Uses_Typed_Responses_And_Separate_Credentials(string permissions, string deny, bool readable)
    {
        var guild = JsonSerializer.Serialize(new
        {
            id = "3000", nsfw = false, message_history_cutoff = (string?)null,
            roles = new[] { new { id = "3000", permissions } },
            channels = new[] { new { id = ChannelId, permission_overwrites = new[] {
                new { id = UserId, type = 1, allow = "0", deny } } } }
        });
        var members = JsonSerializer.Serialize(new
        {
            members = new[] { new { user = new { id = UserId }, roles = Array.Empty<string>() } }
        });
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(guild)), (_, _) => Task.FromResult(Json(members)));
        using var http = new HttpClient(handler);
        var client = Admin(http);
        var result = await client.GetReadableChannelsAsync("3000", UserId, OAuthToken);
        if (permissions == "invalid")
            Assert.Equal(FluxerFailure.InvalidResponse, Assert.IsType<FluxerError>(result.Value).Failure);
        else
            Assert.Equal(readable, Success(result).ReadableChannels.ContainsKey(ChannelId));
        Assert.Equal("Bearer " + OAuthToken, handler.Requests[0].Authorization);
        Assert.Equal("Admin " + AdminKey, handler.Requests[1].Authorization);
        Assert.EndsWith("/v1/guilds/3000", handler.Requests[0].Url);
        Assert.EndsWith("/v1/admin/guilds/3000/members?limit=200&offset=0", handler.Requests[1].Url);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"id\":\"3000\",\"nsfw\":false,\"message_history_cutoff\":null,\"roles\":null,\"channels\":[]}")]
    public async Task Invalid_Guild_Access_Response_Does_Not_Read_Members(string payload)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(payload)));
        using var http = new HttpClient(handler);
        var client = Admin(http);
        var result = await client.GetReadableChannelsAsync("3000", UserId, OAuthToken);
        Assert.Equal(FluxerFailure.InvalidResponse, Assert.IsType<FluxerError>(result.Value).Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Message_Pages_And_Search_Merge_Public_Fields_By_Id_And_Omit_Attachment_Urls()
    {
        const string publicMessages = """
            [
              {"id":"12","mentions":[],"mention_roles":[],"mention_everyone":false,"edited_timestamp":null},
              {"id":"11","mentions":[{"id":"21","username":"user"}],"mention_roles":["22"],
               "mention_everyone":true,"message_reference":{"channel_id":"23","message_id":"24","type":1},
               "edited_timestamp":"2026-11-11T13:00:00Z"}
            ]
            """;
        const string attachments = """
            [{"id":"31","filename":"photo.jpg","content_type":"image/jpeg","size":123,
              "url":"https://cdn.example/private"},
             {"id":"32","filename":"file","content_type":null,"size":null}]
            """;
        var messages = $"[{AdminMessage("11", attachments)},{AdminMessage("12")}]";
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json($$"""{"messages":{{messages}},"has_more":true,"message_responses":{{publicMessages}}}""")),
            (_, _) => Task.FromResult(Json($$"""{"messages":{{messages}},"total":3,"message_responses":{{publicMessages}}}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);

        var page = Success(await client.GetMessagesAsync(ChannelId));
        var search = Success(await client.SearchMessagesAsync(ChannelId, "two words"));
        Assert.True(page.HasMore);
        Assert.Equal(3, search.Total);
        Assert.Equal($"https://fluxer.example/api/prefix/v1/admin/messages?channel_id={ChannelId}&q=two%20words&limit=25",
            handler.Requests[1].Url);
        foreach (var result in new[] { page.Messages, search.Messages })
        {
            Assert.Equal(["11", "12"], result.Select(message => message.Id));
            var first = result[0];
            Assert.Equal(["21"], first.MentionUserIds);
            Assert.Equal(["22"], first.MentionRoleIds);
            Assert.True(first.MentionEveryone);
            Assert.Equal(new DateTimeOffset(2026, 11, 11, 13, 0, 0, TimeSpan.Zero), first.EditedTimestamp);
            var reference = Assert.IsType<FluxerMessageReference>(first.MessageReference);
            Assert.Equal(("24", "23", 1), (reference.MessageId, reference.ChannelId, reference.Type));
            Assert.Equal(("31", "photo.jpg", "image/jpeg", 123L),
                (first.Attachments[0].Id, first.Attachments[0].Filename, first.Attachments[0].ContentType,
                    first.Attachments[0].Size));
            Assert.Null(first.Attachments[1].ContentType);
            Assert.Null(first.Attachments[1].Size);
            Assert.DoesNotContain("cdn.example", JsonSerializer.Serialize(first));
            Assert.Null(typeof(FluxerAttachment).GetProperty("Url"));

            Assert.Empty(result[1].MentionUserIds!);
            Assert.Empty(result[1].MentionRoleIds!);
            Assert.False(result[1].MentionEveryone);
            Assert.Null(result[1].EditedTimestamp);
            Assert.Null(result[1].MessageReference);
        }
    }

    [Fact]
    public async Task Absent_Public_Message_Responses_Leave_Mentions_Unknown()
    {
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(Messages(false, "11"))),
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{AdminMessage("11")}}],"total":1}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);
        var page = Success(await client.GetMessagesAsync(ChannelId));
        var search = Success(await client.SearchMessagesAsync(ChannelId, "text"));

        foreach (var message in page.Messages.Concat(search.Messages))
        {
            Assert.Null(message.MentionUserIds);
            Assert.Null(message.MentionRoleIds);
            Assert.Null(message.MentionEveryone);
            Assert.Null(message.MessageReference);
            Assert.Null(message.EditedTimestamp);
            Assert.Empty(message.Attachments);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[null,null]")]
    [InlineData("""[{"id":"11","mentions":[],"mention_roles":[],"mention_everyone":false},{"id":"11","mentions":[],"mention_roles":[],"mention_everyone":false}]""")]
    [InlineData("""[{"id":"11","mentions":[],"mention_roles":[],"mention_everyone":false},{"id":"13","mentions":[],"mention_roles":[],"mention_everyone":false}]""")]
    [InlineData("""[{"id":"11","mentions":[{"id":"0"}],"mention_roles":[],"mention_everyone":false},{"id":"12","mentions":[],"mention_roles":[],"mention_everyone":false}]""")]
    [InlineData("""[{"id":"11","mentions":[],"mention_roles":["01"],"mention_everyone":false},{"id":"12","mentions":[],"mention_roles":[],"mention_everyone":false}]""")]
    [InlineData("""[{"id":"11","mentions":[],"mention_roles":[],"mention_everyone":false,"message_reference":{"channel_id":"0","type":0}},{"id":"12","mentions":[],"mention_roles":[],"mention_everyone":false}]""")]
    public async Task Malformed_Public_Message_Responses_Are_Rejected(string publicMessages)
    {
        var body = $$"""
            {"messages":[{{AdminMessage("11")}},{{AdminMessage("12")}}],"has_more":false,"total":2,
             "message_responses":{{publicMessages}}}
            """;
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(body)), (_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);
        var client = Admin(http);

        AssertInvalidResponse(await client.GetMessagesAsync(ChannelId));
        AssertInvalidResponse(await client.SearchMessagesAsync(ChannelId, "text"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("""[{"id":"0","filename":"file"}]""")]
    [InlineData("""[{"id":"10","filename":null}]""")]
    public async Task Malformed_Attachments_Are_Rejected(string attachments)
    {
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{AdminMessage("11", attachments)}}],"has_more":false}""")));
        using var http = new HttpClient(handler);

        AssertInvalidResponse(await Admin(http).GetMessagesAsync(ChannelId));
    }

    [Fact]
    public async Task Message_Context_Uses_Context_Limit_And_Allows_A_Window_Without_The_Requested_Message()
    {
        var body = $$"""
            {"messages":[{{AdminMessage("11")}},{{AdminMessage("13")}}],"message_id":null,
             "message_responses":[
               {"id":"11","mentions":[],"mention_roles":[],"mention_everyone":false},
               {"id":"13","mentions":[{"id":"15"}],"mention_roles":[],"mention_everyone":true}]}
            """;
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(body)),
            (_, _) => Task.FromResult(Json("""{"messages":[],"message_id":null}""")),
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{AdminMessage("13")}}],"message_id":"13"}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);

        var window = Success(await client.GetMessageContextAsync(ChannelId, "12", 2));
        Assert.Equal(($"https://fluxer.example/api/prefix/v1/admin/channels/{ChannelId}/messages/12?context_limit=2",
            $"Admin {AdminKey}"), handler.Requests[0]);
        Assert.Null(window.MessageId);
        Assert.Equal(["11", "13"], window.Messages.Select(message => message.Id));
        Assert.Equal(["15"], window.Messages[1].MentionUserIds);
        Assert.Empty(Success(await client.GetMessageContextAsync("123", "12")).Messages);
        Assert.EndsWith("/123/messages/12?context_limit=50", handler.Requests[1].Url);
        Assert.Equal("13", Success(await client.GetMessageContextAsync(ChannelId, "13")).MessageId);
    }

    [Fact]
    public async Task Message_Context_Rejects_Another_Channel_Duplicate_Messages_And_Excess_Messages()
    {
        var message = AdminMessage("11");
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{AdminMessage("11", channelId: "123")}}]}""")),
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{message}},{{message}}]}""")),
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{message}},{{AdminMessage("12")}}]}""")),
            (_, _) => Task.FromResult(Json($$"""{"messages":[{{message}}],"message_id":"0"}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);

        AssertInvalidResponse(await client.GetMessageContextAsync(ChannelId, "11"));
        AssertInvalidResponse(await client.GetMessageContextAsync(ChannelId, "11"));
        AssertInvalidResponse(await client.GetMessageContextAsync(ChannelId, "11", 1));
        AssertInvalidResponse(await client.GetMessageContextAsync(ChannelId, "11"));
    }

    [Fact]
    public async Task Group_Dms_Use_An_Unpaged_Request_And_Can_Omit_The_Queried_User_From_Recipients()
    {
        const string body = """
            {"channels":[{"channel_id":"11","channel_type":3,"channel_nsfw":false,"recipient_ids":["22","23"],
                          "recipients":[{"id":"22","username":"other","global_name":"Other"}],
                          "last_message_id":"33","name":"Group name","owner_id":"22"}]}
            """;
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);

        var channel = Assert.Single(Success(await Admin(http).GetGroupDmsAsync(UserId)));
        Assert.Equal(($"https://fluxer.example/api/prefix/v1/admin/users/{UserId}/dm-channels?type=group_dm",
            $"Admin {AdminKey}"), Assert.Single(handler.Requests));
        Assert.Equal("Group name", channel.Name);
        Assert.Equal("22", channel.OwnerId);
        Assert.DoesNotContain(UserId, channel.RecipientIds);
    }

    [Theory]
    [InlineData("""{"channel_id":"11","channel_type":1,"recipient_ids":["22"]}""")]
    [InlineData("""{"channel_id":"11","channel_type":3,"recipient_ids":["22","22"]}""")]
    [InlineData("""{"channel_id":"11","channel_type":3,"recipient_ids":["22"],"recipients":[{"id":"23","username":"other"}]}""")]
    [InlineData("""{"channel_id":"11","channel_type":3,"recipient_ids":[],"owner_id":"0"}""")]
    [InlineData("""{"channel_id":"11","channel_type":3,"recipient_ids":[]},{"channel_id":"11","channel_type":3,"recipient_ids":[]}""")]
    public async Task Invalid_Group_Dms_Are_Rejected(string channels)
    {
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json($$"""{"channels":[{{channels}}]}""")));
        using var http = new HttpClient(handler);

        AssertInvalidResponse(await Admin(http).GetGroupDmsAsync(UserId));
    }

    [Fact]
    public async Task Group_Dm_List_Rejects_More_Than_One_Thousand_Channels()
    {
        var channels = JsonSerializer.Serialize(Enumerable.Range(1, 1_001).Select(id => new
        {
            channel_id = id.ToString(),
            channel_type = 3,
            recipient_ids = Array.Empty<string>()
        }));
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json($$"""{"channels":{{channels}}}""")));
        using var http = new HttpClient(handler);

        AssertInvalidResponse(await Admin(http).GetGroupDmsAsync(UserId));
    }

    [Fact]
    public async Task Guild_Members_Page_Maps_Users_And_Uses_The_Requested_Limit_And_Offset()
    {
        const string body = """
            {"members":[{"user":{"id":"41","username":"user","global_name":"Display"},"nick":"Nick","roles":["42"]}],
             "total":5,"limit":2,"offset":3}
            """;
        using var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Json(body)),
            (_, _) => Task.FromResult(Json("""{"members":[{"user":{"id":"43"},"roles":[]}]}""")));
        using var http = new HttpClient(handler);
        var client = Admin(http);

        var page = Success(await client.GetGuildMembersPageAsync("40", limit: 2, offset: 3));
        Assert.Equal(("https://fluxer.example/api/prefix/v1/admin/guilds/40/members?limit=2&offset=3",
            $"Admin {AdminKey}"), handler.Requests[0]);
        Assert.Equal(5, page.Total);
        var member = Assert.Single(page.Members);
        Assert.Equal(("41", "user", "Display", "Nick"), (member.UserId, member.Username, member.GlobalName, member.Nick));
        Assert.Equal(["42"], member.Roles);

        var defaultPage = Success(await client.GetGuildMembersPageAsync("40"));
        Assert.EndsWith("/40/members?limit=200&offset=0", handler.Requests[1].Url);
        Assert.Null(defaultPage.Total);
        Assert.Null(Assert.Single(defaultPage.Members).Username);
    }

    [Theory]
    [InlineData("""{"members":[{"user":{"id":"0"},"roles":[]}]}""")]
    [InlineData("""{"members":[{"user":{"id":"41"},"roles":["0"]}]}""")]
    [InlineData("""{"members":[{"user":{"id":"41"},"roles":null}]}""")]
    [InlineData("""{"members":[{"user":{"id":"41"},"roles":[]}],"total":3}""")]
    [InlineData("""{"members":[],"limit":1,"offset":0}""")]
    [InlineData("""{"members":[{"user":{"id":"41"},"roles":[]},{"user":{"id":"41"},"roles":[]}]}""")]
    [InlineData("""{"members":[{"user":{"id":"41"},"roles":[]},{"user":{"id":"42"},"roles":[]},{"user":{"id":"43"},"roles":[]}]}""")]
    public async Task Invalid_Guild_Member_Pages_Are_Rejected(string body)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Json(body)));
        using var http = new HttpClient(handler);

        AssertInvalidResponse(await Admin(http).GetGuildMembersPageAsync("40", limit: 2, offset: 3));
    }

    [Fact]
    public async Task New_Admin_Operations_Reject_Invalid_Arguments_Before_Http()
    {
        using var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        var client = Admin(http);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageContextAsync("01", "11"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageContextAsync(ChannelId, "1/2"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageContextAsync(ChannelId, "11", 0));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageContextAsync(ChannelId, "11", 101));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGroupDmsAsync("0"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGuildMembersPageAsync("0"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGuildMembersPageAsync("40", limit: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGuildMembersPageAsync("40", limit: 201));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGuildMembersPageAsync("40", offset: -1));

        Assert.Empty(handler.Requests);
    }

    private static string AdminMessage(string id, string attachments = "[]", string channelId = ChannelId)
    {
        return $$"""
            {"id":"{{id}}","channel_id":"{{channelId}}","author_id":"{{UserId}}","content":"fixture",
             "timestamp":"2026-11-11T12:00:00Z","attachments":{{attachments}}}
            """;
    }

    private static void AssertInvalidResponse<T>(FluxerResult<T> result)
    {
        var error = Assert.IsType<FluxerError>(result.Value);
        Assert.Equal(FluxerFailure.InvalidResponse, Assert.IsType<FluxerLocalError>(error.Value).Failure);
    }

    private static T Success<T>(FluxerResult<T> result)
    {
        return Assert.IsAssignableFrom<T>(result.Value);
    }

    private sealed class ScriptedHandler(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] steps)
        : HttpMessageHandler
    {
        public List<(string Url, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            Assert.True(Requests.Count <= steps.Length, "Unexpected extra HTTP request.");
            return steps[Requests.Count - 1](request, token);
        }
    }

    private sealed class ReadStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read) : Stream
    {
        public override bool CanRead
        {
            get { return true; }
        }

        public override bool CanSeek
        {
            get { return false; }
        }

        public override bool CanWrite
        {
            get { return false; }
        }

        public override long Length
        {
            get { throw new NotSupportedException(); }
        }

        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return read(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }
}
