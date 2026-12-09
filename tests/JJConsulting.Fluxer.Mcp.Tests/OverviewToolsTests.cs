using System.Net;
using System.Security.Claims;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Mcp.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class OverviewToolsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-11T00:00:00-03:00");
    private static readonly DateTimeOffset End = DateTimeOffset.Parse("2026-11-12T00:00:00-03:00");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-11-11T15:00:00Z");

    private sealed record FixtureMessage(long Id, DateTimeOffset Time, string Content, string Author = "789",
        string[]? Mentions = null, bool Everyone = false);

    // Synthetic Fluxer instance served through FakeFluxer.Routes: DMs, an optional guild override, messages and search.
    private sealed class Fixture
    {
        public readonly Dictionary<string, string?> Dms = new(); // channel ID -> last message ID
        public readonly Dictionary<string, List<FixtureMessage>> Messages = new();
        public readonly List<string> Reads = [];
        public readonly List<string> Searches = [];
        public object[]? GuildChannels;
        public string? FailChannel;
        public bool MentionData;

        public Fixture(McpFactory factory) => factory.Fluxer.Routes.Add(Route);

        public void Add(string channelId, FixtureMessage message)
        {
            if (!Messages.TryGetValue(channelId, out var list))
                Messages[channelId] = list = [];
            list.Add(message);
        }

        private HttpResponseMessage? Route(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path == "/api/v1/admin/users/456/dm-channels" && query["type"] == "group_dm")
                return FakeFluxer.Json(new { channels = Array.Empty<object>() });
            if (path == "/api/v1/admin/users/456/dm-channels")
            {
                var channels = Dms.Where(_ => !query.ContainsKey("before")).Select(dm => new
                {
                    channel_id = dm.Key, channel_type = 1, channel_nsfw = false, recipient_ids = new[] { "456", "789" },
                    recipients = new[]
                    {
                        new { id = "456", username = "me", global_name = "Authenticated User" },
                        new { id = "789", username = "gabriel", global_name = "Gabriel Test" }
                    },
                    last_message_id = dm.Value
                }).ToArray();
                return FakeFluxer.Json(new { channels });
            }

            if (path == "/api/v1/admin/guilds/3000" && GuildChannels is not null)
                return FakeFluxer.Json(new { guild = new { id = "3000", owner_id = "567", nsfw = false, channels = GuildChannels } });

            var searching = path == "/api/v1/admin/messages";
            if (!searching && !path.EndsWith("/messages"))
                return null;
            var channel = searching ? query["channel_id"].ToString() : path.Split('/')[5];
            (searching ? Searches : Reads).Add(channel);
            if (channel == FailChannel)
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("upstream-secret") };
            var limit = int.Parse(query["limit"]!);
            var all = Messages.GetValueOrDefault(channel) ?? [];
            var candidates = searching
                ? all.Where(m => m.Content.Contains(query["q"].ToString(), StringComparison.OrdinalIgnoreCase)).ToList()
                : all.Where(m => !query.ContainsKey("before") || m.Id < long.Parse(query["before"]!))
                    .OrderByDescending(m => m.Id).ToList();
            var page = candidates.Take(limit).ToArray();
            var messages = page.Select(m => new
            {
                id = m.Id.ToString(), channel_id = channel, author_id = m.Author, author_username = "user" + m.Author,
                author_global_name = (string?)null, content = m.Content, timestamp = m.Time
            }).ToArray();
            var responses = page.Select(m => new
            {
                id = m.Id.ToString(), mentions = (m.Mentions ?? []).Select(id => new { id }).ToArray(),
                mention_roles = Array.Empty<string>(), mention_everyone = m.Everyone
            }).ToArray();
            if (searching)
                return FakeFluxer.Json(new { messages, total = candidates.Count });
            return MentionData
                ? FakeFluxer.Json(new { messages, message_responses = responses, has_more = candidates.Count > limit })
                : FakeFluxer.Json(new { messages, has_more = candidates.Count > limit });
        }
    }

    private static long Snowflake(DateTimeOffset time, int sequence = 0) =>
        ((time.ToUnixTimeMilliseconds() - 1420070400000L) << 22) + sequence;

    private static FixtureMessage At(DateTimeOffset time, string content, int sequence = 0, string author = "789",
        string[]? mentions = null, bool everyone = false) =>
        new(Snowflake(time, sequence), time, content, author, mentions, everyone);

    private static OverviewTools Tools(McpFactory factory, int? maxPages = null)
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, "456"), new Claim("scope", "identify"),
                    new Claim("scope", "guilds")
                ], "test"))
            }
        };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer first-user-token";
        var admin = factory.Services.GetRequiredService<FluxerAdminClient>();
        var options = factory.Services.GetRequiredService<IOptions<FluxerClientOptions>>();
        if (maxPages is { } pages)
            options = Options.Create(new FluxerClientOptions
            {
                ApiBaseUrl = options.Value.ApiBaseUrl, AdminApiKey = options.Value.AdminApiKey, MaxDmPages = pages
            });
        return new OverviewTools(new ConversationAccess(accessor, options, admin), admin);
    }

    [Fact]
    public async Task Activity_Fans_Out_Over_Dms_And_Guild_Channels_Ordered_By_Latest_Message()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        fixture.Dms["1000"] = Snowflake(Noon).ToString();
        fixture.Dms["1001"] = Snowflake(Start.AddDays(-3)).ToString(); // provably idle: never read
        fixture.Add("1000", At(Noon, "dm in window"));
        fixture.Add("1000", At(Start.AddMinutes(-1), "dm before window"));
        fixture.Add("1000", At(End, "dm at exclusive end"));
        fixture.Add("4000", At(Noon.AddHours(2), "guild in window"));

        var result = await Tools(factory).ActivityAsync(Start, End);

        Assert.Equal(["guild", "dm"], result.Conversations.Select(c => c.Conversation.Kind));
        Assert.Equal("Fixture guild", result.Conversations[0].Conversation.GuildName);
        Assert.Equal("general", result.Conversations[0].Conversation.ChannelName);
        Assert.Equal("Gabriel Test", result.Conversations[1].Conversation.ParticipantName);
        Assert.Equal(["dm in window"], result.Conversations[1].Messages.Select(m => m.Text));
        Assert.Equal(2, result.ScannedChannels);
        Assert.Equal(1, result.SkippedChannels);
        Assert.True(result.Complete);
        Assert.Null(result.NextChannelCursor);
        Assert.DoesNotContain("1001", fixture.Reads);
    }

    [Fact]
    public async Task Activity_Continuation_Comes_From_Upstream_Page()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        fixture.Add("4000", At(Noon, "first"));
        fixture.Add("4000", At(Noon.AddHours(1), "second"));

        var result = await Tools(factory).ActivityAsync(Start, End, "guilds", messageLimit: 1);

        var conversation = Assert.Single(result.Conversations);
        Assert.Equal(["second"], conversation.Messages.Select(m => m.Text));
        Assert.True(conversation.HasMore);
        Assert.Equal(Snowflake(Noon.AddHours(1)).ToString(), conversation.NextBefore);
        Assert.False(result.Complete);
    }

    [Fact]
    public async Task Guild_Fan_Out_Applies_Cutoff_And_Never_Reads_Unauthorized_Channels()
    {
        using var factory = new McpFactory();
        factory.Fluxer.GuildPermissions = "1024"; // view without READ_MESSAGE_HISTORY
        factory.Fluxer.HistoryCutoff = Noon.AddHours(1);
        var fixture = new Fixture(factory)
        {
            GuildChannels =
            [
                new { id = "4000", name = "general", type = 0, nsfw = false },
                new { id = "4001", name = "secret", type = 0, nsfw = false },
                new { id = "4002", name = "spicy", type = 0, nsfw = true }
            ]
        };
        fixture.Add("4000", At(Noon, "hidden by cutoff"));
        fixture.Add("4000", At(Noon.AddHours(2), "visible after cutoff"));
        fixture.Add("4001", At(Noon, "secret text"));
        var tools = Tools(factory);

        var activity = await tools.ActivityAsync(Start, End, "guilds");
        var search = await tools.SearchAsync("text", scope: "guilds");
        fixture.Add("4000", At(Noon.AddMinutes(-5), "cutoff text"));
        var cutoffSearch = await tools.SearchAsync("cutoff", scope: "guilds");

        var conversation = Assert.Single(activity.Conversations);
        Assert.Equal(["visible after cutoff"], conversation.Messages.Select(m => m.Text));
        Assert.False(conversation.HasMore);
        Assert.True(activity.Complete);
        Assert.Empty(search.Matches);
        Assert.Equal(1, search.SearchedChannels);
        Assert.Contains(cutoffSearch.Matches, m => m.Message.Text == "visible after cutoff");
        Assert.DoesNotContain(cutoffSearch.Matches, m => m.Message.Text == "cutoff text");
        Assert.All(fixture.Reads.Concat(fixture.Searches), channel => Assert.Equal("4000", channel));
    }

    [Fact]
    public async Task Upstream_Channel_Failure_Is_An_Error_Not_An_Empty_Success()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory) { FailChannel = "4000" };
        fixture.Dms["1000"] = null;
        fixture.Add("1000", At(Noon, "dm text"));
        var tools = Tools(factory);

        var activity = await Assert.ThrowsAsync<McpException>(() => tools.ActivityAsync(Start, End));
        var search = await Assert.ThrowsAsync<McpException>(() => tools.SearchAsync("text"));
        var mentions = await Assert.ThrowsAsync<McpException>(() => tools.MentionsAsync(Start, End, "guilds"));

        Assert.All(new[] { activity, search, mentions }, e => Assert.DoesNotContain("upstream-secret", e.Message));
        Assert.Contains("1000", fixture.Reads);
    }

    [Fact]
    public async Task Search_Continues_With_Cursor_And_Reports_Completeness()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        foreach (var id in new[] { "1002", "1000", "1001" })
        {
            fixture.Dms[id] = null;
            fixture.Add(id, At(Noon, "needle in " + id));
        }
        fixture.Add("4000", At(Noon, "needle in guild"));
        var tools = Tools(factory);

        var first = await tools.SearchAsync("needle", channelLimit: 2);
        Assert.Equal(["1000", "1001"], fixture.Searches);
        Assert.Equal(2, first.SearchedChannels);
        Assert.Equal("dm.1001", first.NextChannelCursor);
        Assert.False(first.Complete);
        Assert.Null(first.TotalChannels);

        var second = await tools.SearchAsync("needle", channelLimit: 2, cursor: first.NextChannelCursor);
        Assert.Equal(["1000", "1001", "1002", "4000"], fixture.Searches);
        Assert.Equal(["dm", "guild"], second.Matches.Select(m => m.Conversation.Kind).Order());
        Assert.Null(second.NextChannelCursor);
        Assert.True(second.Complete);

        var all = await tools.SearchAsync("needle");
        Assert.Equal(4, all.TotalChannels);
        Assert.Equal(4, all.Matches.Count);
        Assert.True(all.Complete);

        var limited = await tools.SearchAsync("needle", limit: 1, scope: "dms");
        Assert.Equal(3, limited.Matches.Count);
        Assert.False(limited.Truncated);
        fixture.Add("1000", At(Noon.AddHours(1), "needle again"));
        var truncated = await tools.SearchAsync("needle", limit: 1, scope: "dms");
        Assert.True(truncated.Truncated);
        Assert.False(truncated.Complete);
    }

    [Fact]
    public async Task Truncated_Guild_Listing_Never_Claims_Completeness()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        fixture.Add("4000", At(Noon, "needle"));

        var result = await Tools(factory, maxPages: 1).SearchAsync("needle", scope: "guilds");

        Assert.Single(result.Matches);
        Assert.Null(result.NextChannelCursor);
        Assert.Null(result.TotalChannels);
        Assert.False(result.Complete);
    }

    [Fact]
    public async Task Mentions_Fail_When_Upstream_Omits_Mention_Data()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        fixture.Add("4000", At(Noon, "hello"));

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(factory).MentionsAsync(Start, End));

        Assert.Contains("Mention data is unavailable", error.Message);
    }

    [Fact]
    public async Task Mentions_Return_Direct_And_Everyone_Mentions_From_Others_In_Window()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory) { MentionData = true };
        fixture.Dms["1000"] = Snowflake(Noon).ToString();
        fixture.Add("1000", At(Noon, "hey @me", mentions: ["456"]));
        fixture.Add("1000", At(Noon, "talking about someone else", 1, mentions: ["111"]));
        fixture.Add("1000", At(Start.AddHours(-1), "old mention", mentions: ["456"]));
        fixture.Add("4000", At(Noon.AddHours(1), "@everyone meeting", everyone: true));
        fixture.Add("4000", At(Noon.AddHours(2), "self mention", author: "456", mentions: ["456"]));

        var result = await Tools(factory).MentionsAsync(Start, End);

        Assert.Equal(["@everyone meeting", "hey @me"], result.Mentions.Select(m => m.Message.Text));
        Assert.True(result.Mentions[0].MentionsEveryone);
        Assert.False(result.Mentions[0].MentionsYou);
        Assert.Equal("guild", result.Mentions[0].Conversation.Kind);
        Assert.True(result.Mentions[1].MentionsYou);
        Assert.False(result.Mentions[1].MentionsEveryone);
        Assert.Equal("dm", result.Mentions[1].Conversation.Kind);
        Assert.Empty(result.IncompleteChannels);
        Assert.True(result.Complete);
    }

    [Fact]
    public async Task Invalid_Arguments_Are_Rejected_Before_Upstream_Calls()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        var tools = Tools(factory);

        await Assert.ThrowsAsync<McpException>(() => tools.SearchAsync("x", scope: "everything"));
        await Assert.ThrowsAsync<McpException>(() => tools.SearchAsync("x", cursor: "dm.01"));
        await Assert.ThrowsAsync<McpException>(() => tools.SearchAsync("x", channelLimit: 26));
        await Assert.ThrowsAsync<McpException>(() => tools.SearchAsync("x", limit: 51));
        await Assert.ThrowsAsync<McpException>(() => tools.ActivityAsync(End, Start));
        await Assert.ThrowsAsync<McpException>(() => tools.MentionsAsync(Start, End, cursor: "guild.3000"));

        Assert.Empty(fixture.Reads);
        Assert.Empty(fixture.Searches);
        Assert.Empty(factory.Fluxer.DmUsers);
    }

    [Fact]
    public async Task Search_Tool_Is_Registered_At_Root_Endpoint()
    {
        using var factory = new McpFactory();
        var fixture = new Fixture(factory);
        fixture.Dms["1000"] = null;
        fixture.Add("1000", At(Noon, "needle text"));
        using var client = factory.Browser();

        using var response = await McpFactory.ToolAsync(client, "first-user-token", "search_my_messages",
            new { query = "needle", scope = "dms" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("\"isError\":true", body);
        Assert.Contains("needle text", body);
        Assert.Contains("\"complete\":true", body);
    }
}
