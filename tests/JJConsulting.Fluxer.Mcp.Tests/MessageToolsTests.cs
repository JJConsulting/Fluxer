using System.Net;
using System.Text.Json;
using JJConsulting.Fluxer.Mcp.Tools;
using Microsoft.AspNetCore.WebUtilities;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class MessageToolsTests
{
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-11-11T10:00:00Z");
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-11T00:00:00-03:00");
    private static readonly DateTimeOffset End = Start.AddDays(1);

    private sealed class Upstream
    {
        public int Searches;
        public int Contexts;
        public int Reads;
        public string? Query;
        public string? ContextLimit;
        public readonly List<string?> Befores = [];
    }

    // Snowflake whose creation time is the given instant, so IDs and timestamps stay consistent.
    private static string Id(DateTimeOffset time) => ConversationAccess.TimeCursor(time);

    private static object Message(DateTimeOffset time, string channelId = "4000", string author = "789",
        string content = "fixture message") => new
    {
        id = Id(time), channel_id = channelId, author_id = author, content, timestamp = time
    };

    private static (McpFactory Factory, Upstream Upstream) Create(object[]? search = null, int total = 0,
        object[]? context = null, Func<string?, (object[] Messages, bool HasMore)>? page = null)
    {
        var factory = new McpFactory();
        var upstream = new Upstream();
        factory.Fluxer.Routes.Add(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path == "/api/v1/admin/messages" && search is not null)
            {
                upstream.Searches++;
                upstream.Query = query["q"];
                return FakeFluxer.Json(new { messages = search, total });
            }
            if (path.StartsWith("/api/v1/admin/channels/") && path.Split('/').Length == 8 && context is not null)
            {
                upstream.Contexts++;
                upstream.ContextLimit = query["context_limit"];
                return FakeFluxer.Json(new { messages = context, message_id = path.Split('/')[7] });
            }
            if (path == "/api/v1/admin/channels/4000/messages" && page is not null)
            {
                upstream.Reads++;
                var before = query.TryGetValue("before", out var value) ? value.ToString() : null;
                upstream.Befores.Add(before);
                var (messages, hasMore) = page(before);
                return FakeFluxer.Json(new { messages, has_more = hasMore });
            }
            return null;
        });
        return (factory, upstream);
    }

    private static void RestrictHistory(McpFactory factory)
    {
        factory.Fluxer.GuildOwner = "567";
        factory.Fluxer.Claims["scope"] = "identify guilds";
        factory.Fluxer.GuildPermissions = "1024";
        factory.Fluxer.HistoryCutoff = Cutoff;
    }

    private static async Task<JsonElement> Call(McpFactory factory, string tool, object arguments)
    {
        using var client = factory.Browser();
        using var response = await McpFactory.ToolAsync(client, "first-user-token", tool, arguments);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var payload = body.StartsWith("data:") || body.StartsWith("event:")
            ? body.Split('\n').First(line => line.StartsWith("data:")).Substring(5).Trim() : body;
        using var json = JsonDocument.Parse(payload);
        return json.RootElement.GetProperty("result").Clone();
    }

    private static JsonElement Content(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent");
    }

    private static void AssertError(JsonElement result) =>
        Assert.True(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());

    private static string[] Ids(JsonElement content) =>
        content.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public async Task Search_Returns_All_Authors_With_Fluxer_Total_For_Full_History()
    {
        var newer = Cutoff.AddHours(1);
        var (factory, upstream) = Create(search: [Message(newer, author: "456"), Message(Cutoff, author: "789")],
            total: 5);
        using var _ = factory;
        var content = Content(await Call(factory, "search_my_guild_messages",
            new { guildId = "3000", channelId = "4000", query = "fixture & more", limit = 2 }));
        Assert.Equal([Id(Cutoff), Id(newer)], Ids(content));
        Assert.Equal(5, content.GetProperty("total").GetInt32());
        Assert.True(content.GetProperty("truncated").GetBoolean());
        Assert.Equal("3000", content.GetProperty("guildId").GetString());
        Assert.Equal("fixture & more", upstream.Query);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public async Task Search_Hides_Matches_Before_History_Cutoff_Without_Counting_Them(int total)
    {
        var (factory, upstream) = Create(
            search: [Message(Cutoff.AddMinutes(-1), content: "hidden secret"), Message(Cutoff.AddMinutes(1))],
            total: total);
        using var _ = factory;
        RestrictHistory(factory);
        var result = await Call(factory, "search_my_guild_messages",
            new { guildId = "3000", channelId = "4000", query = "fixture" });
        var content = Content(result);
        Assert.Equal([Id(Cutoff.AddMinutes(1))], Ids(content));
        Assert.Equal(1, content.GetProperty("total").GetInt32());
        // Under a cutoff Truncated is always true, so Fluxer's total cannot reveal hidden matches.
        Assert.True(content.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("hidden secret", result.ToString());
        Assert.Equal(1, upstream.Searches);
    }

    [Theory]
    [InlineData("non_member")]
    [InlineData("wrong_channel")]
    [InlineData("channel_nsfw")]
    [InlineData("guild_nsfw")]
    [InlineData("hidden_channel")]
    [InlineData("empty_query")]
    [InlineData("long_query")]
    [InlineData("invalid_limit")]
    [InlineData("invalid_channel")]
    public async Task Search_Denials_And_Invalid_Arguments_Never_Read_Messages(string scenario)
    {
        var (factory, upstream) = Create(search: [Message(Cutoff)], total: 1);
        using var _ = factory;
        switch (scenario)
        {
            case "channel_nsfw": factory.Fluxer.GuildChannelNsfw = true; break;
            case "guild_nsfw": factory.Fluxer.GuildNsfw = true; break;
            case "hidden_channel":
                RestrictHistory(factory);
                factory.Fluxer.HiddenGuildChannel = true;
                break;
        }
        AssertError(await Call(factory, "search_my_guild_messages", new
        {
            guildId = scenario == "non_member" ? "9999" : "3000",
            channelId = scenario switch { "wrong_channel" => "9999", "invalid_channel" => "../4000", _ => "4000" },
            query = scenario switch { "empty_query" => " ", "long_query" => new string('a', 201), _ => "fixture" },
            limit = scenario == "invalid_limit" ? 101 : 25
        }));
        Assert.Equal(0, upstream.Searches);
        Assert.Empty(factory.Fluxer.ReadChannels);
    }

    [Fact]
    public async Task Guild_Context_Returns_Ordered_Messages_And_Forwards_Limit()
    {
        var target = Cutoff.AddMinutes(1);
        var (factory, upstream) = Create(context:
            [Message(target.AddMinutes(1)), Message(target, author: "456"), Message(target.AddMinutes(-1))]);
        using var _ = factory;
        var content = Content(await Call(factory, "get_message_context",
            new { channelId = "4000", messageId = Id(target), guildId = "3000", limit = 3 }));
        Assert.Equal([Id(target.AddMinutes(-1)), Id(target), Id(target.AddMinutes(1))], Ids(content));
        Assert.Equal("3000", content.GetProperty("guildId").GetString());
        Assert.Equal(Id(target), content.GetProperty("messageId").GetString());
        Assert.Equal("3", upstream.ContextLimit);
    }

    [Fact]
    public async Task Guild_Context_Hides_Messages_Before_History_Cutoff()
    {
        var (factory, _) = Create(context:
            [Message(Cutoff.AddMinutes(1)), Message(Cutoff.AddMinutes(-1), content: "hidden secret")]);
        using var __ = factory;
        RestrictHistory(factory);
        var result = await Call(factory, "get_message_context",
            new { channelId = "4000", messageId = Id(Cutoff.AddMinutes(1)), guildId = "3000" });
        Assert.Equal([Id(Cutoff.AddMinutes(1))], Ids(Content(result)));
        Assert.DoesNotContain("hidden secret", result.ToString());
    }

    [Fact]
    public async Task Dm_Context_Uses_Dm_Authorization()
    {
        var (factory, upstream) = Create(context: [Message(Cutoff, channelId: "1000", author: "456")]);
        using var _ = factory;
        var content = Content(await Call(factory, "get_message_context",
            new { channelId = "1000", messageId = Id(Cutoff) }));
        Assert.Equal([Id(Cutoff)], Ids(content));
        Assert.Equal("1000", content.GetProperty("channelId").GetString());
        Assert.True(!content.TryGetProperty("guildId", out var guild) || guild.ValueKind == JsonValueKind.Null);
        Assert.Equal(1, upstream.Contexts);
        Assert.NotEmpty(factory.Fluxer.DmUsers);
        Assert.All(factory.Fluxer.DmUsers, id => Assert.Equal("456", id));
    }

    [Theory]
    [InlineData("dm_not_mine")]
    [InlineData("dm_nsfw")]
    [InlineData("dm_group")]
    [InlineData("guild_channel_as_dm")]
    [InlineData("dm_as_guild_channel")]
    [InlineData("non_member")]
    [InlineData("guild_nsfw")]
    [InlineData("invalid_message")]
    [InlineData("invalid_limit")]
    [InlineData("zero_limit")]
    public async Task Context_Denials_And_Invalid_Arguments_Never_Read_Messages(string scenario)
    {
        var (factory, upstream) = Create(context: [Message(Cutoff)]);
        using var _ = factory;
        switch (scenario)
        {
            case "dm_nsfw": factory.Fluxer.Nsfw = true; break;
            case "dm_group": factory.Fluxer.Recipients = ["456", "789", "790"]; break;
            case "guild_nsfw": factory.Fluxer.GuildNsfw = true; break;
        }
        var dm = scenario.StartsWith("dm_") && scenario != "dm_as_guild_channel" || scenario == "guild_channel_as_dm";
        AssertError(await Call(factory, "get_message_context", new
        {
            channelId = scenario switch
            {
                "dm_not_mine" => "9999", "guild_channel_as_dm" => "4000", "dm_as_guild_channel" => "1000",
                _ => dm ? "1000" : "4000"
            },
            messageId = scenario == "invalid_message" ? "../2000" : Id(Cutoff),
            guildId = dm ? null : scenario == "non_member" ? "9999" : "3000",
            limit = scenario switch { "invalid_limit" => 101, "zero_limit" => 0, _ => 21 }
        }));
        Assert.Equal(0, upstream.Contexts);
        Assert.Empty(factory.Fluxer.ReadChannels);
    }

    [Fact]
    public async Task Context_Rejects_Messages_From_Another_Channel()
    {
        var (factory, upstream) = Create(context: [Message(Cutoff, channelId: "8888", content: "foreign secret")]);
        using var _ = factory;
        var result = await Call(factory, "get_message_context",
            new { channelId = "4000", messageId = Id(Cutoff), guildId = "3000" });
        AssertError(result);
        Assert.DoesNotContain("foreign secret", result.ToString());
        Assert.Equal(1, upstream.Contexts);
    }

    [Fact]
    public async Task Guild_Messages_Filter_By_Range_And_Continue_Until_Start()
    {
        var (factory, upstream) = Create(page: before => before == Id(End)
            ? ([Message(Start.AddHours(3)), Message(Start.AddHours(2))], true)
            : ([Message(Start.AddMinutes(30)), Message(Start.AddHours(-1), content: "too old")], true));
        using var _ = factory;
        var first = Content(await Call(factory, "get_my_guild_messages",
            new { guildId = "3000", channelId = "4000", limit = 2, start = Start, end = End }));
        Assert.Equal([Id(Start.AddHours(2)), Id(Start.AddHours(3))], Ids(first));
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        Assert.Equal(Id(Start.AddHours(2)), first.GetProperty("nextBefore").GetString());
        Assert.Equal(Id(End), upstream.Befores[0]);

        var second = Content(await Call(factory, "get_my_guild_messages", new
        {
            guildId = "3000", channelId = "4000", limit = 2, start = Start, end = End,
            before = first.GetProperty("nextBefore").GetString()
        }));
        Assert.Equal([Id(Start.AddMinutes(30))], Ids(second));
        Assert.False(second.GetProperty("hasMore").GetBoolean());
        Assert.True(!second.TryGetProperty("nextBefore", out var next) || next.ValueKind == JsonValueKind.Null);
        Assert.Equal(Id(Start.AddHours(2)), upstream.Befores[1]);
    }

    [Fact]
    public async Task Guild_Messages_Use_End_Cursor_When_Before_Is_Later()
    {
        var (factory, upstream) = Create(page: _ => ([Message(Start.AddHours(1))], false));
        using var _ = factory;
        var content = Content(await Call(factory, "get_my_guild_messages", new
        {
            guildId = "3000", channelId = "4000", start = Start, end = End, before = Id(End.AddDays(3))
        }));
        Assert.Equal([Id(Start.AddHours(1))], Ids(content));
        Assert.False(content.GetProperty("hasMore").GetBoolean());
        Assert.Equal(Id(End), upstream.Befores.Single());
    }

    [Fact]
    public async Task Guild_Messages_Stop_At_History_Cutoff_Without_Exposing_Hidden_Ids()
    {
        var hidden = Cutoff.AddHours(-1);
        var (factory, _) = Create(page: _ => ([Message(hidden, content: "hidden secret")], true));
        using var __ = factory;
        RestrictHistory(factory);
        var result = await Call(factory, "get_my_guild_messages", new
        {
            guildId = "3000", channelId = "4000", start = hidden.AddHours(-1), end = Cutoff.AddHours(1)
        });
        var content = Content(result);
        Assert.Empty(Ids(content));
        Assert.False(content.GetProperty("hasMore").GetBoolean());
        Assert.False(content.TryGetProperty("nextBefore", out var next) && next.ValueKind != JsonValueKind.Null);
        Assert.DoesNotContain(Id(hidden), result.ToString());
        Assert.DoesNotContain("hidden secret", result.ToString());
    }

    [Theory]
    [InlineData("start_only")]
    [InlineData("end_only")]
    [InlineData("reversed")]
    [InlineData("before_epoch")]
    public async Task Guild_Messages_Reject_Invalid_Ranges_Before_Reading(string scenario)
    {
        var (factory, upstream) = Create(page: _ => ([Message(Start)], false));
        using var _ = factory;
        AssertError(await Call(factory, "get_my_guild_messages", new
        {
            guildId = "3000", channelId = "4000",
            start = scenario switch
            {
                "end_only" => (DateTimeOffset?)null, "reversed" => End, "before_epoch" => DateTimeOffset.Parse("2014-01-01T00:00:00Z"),
                _ => Start
            },
            end = scenario switch { "start_only" => (DateTimeOffset?)null, "reversed" => Start, _ => End }
        }));
        Assert.Equal(0, upstream.Reads);
        Assert.Empty(factory.Fluxer.ReadChannels);
    }

    [Fact]
    public async Task Guild_Context_Rejects_Anchor_Before_History_Cutoff_Without_Reading()
    {
        var (factory, upstream) = Create(context: [Message(Cutoff.AddMinutes(1))]);
        using var _ = factory;
        RestrictHistory(factory);
        var result = await Call(factory, "get_message_context",
            new { channelId = "4000", messageId = Id(Cutoff.AddMinutes(-1)), guildId = "3000" });
        AssertError(result);
        Assert.Equal(0, upstream.Contexts);
    }

    [Fact]
    public async Task Guild_Messages_Drop_References_To_Hidden_Or_Other_Channel_Messages()
    {
        using var factory = new McpFactory();
        RestrictHistory(factory);
        var hidden = Id(Cutoff.AddMinutes(-1));
        var visible = Id(Cutoff.AddSeconds(30));
        var times = new[] { Cutoff.AddMinutes(1), Cutoff.AddMinutes(2), Cutoff.AddMinutes(3) };
        var references = new object[]
        {
            new { channel_id = "4000", message_id = hidden, type = 0 },
            new { channel_id = "4999", message_id = visible, type = 1 },
            new { channel_id = "4000", message_id = visible, type = 0 }
        };
        factory.Fluxer.Routes.Add(request => request.RequestUri!.AbsolutePath != "/api/v1/admin/channels/4000/messages"
            ? null
            : FakeFluxer.Json(new
            {
                messages = times.Select(t => Message(t)).ToArray(),
                message_responses = times.Select((t, i) => new
                {
                    id = Id(t), mentions = Array.Empty<object>(), mention_roles = Array.Empty<string>(),
                    mention_everyone = false, message_reference = references[i]
                }).ToArray(),
                has_more = false
            }));

        var content = Content(await Call(factory, "get_my_guild_messages", new { guildId = "3000", channelId = "4000" }));
        var kept = content.GetProperty("messages").EnumerateArray()
            .Where(m => m.TryGetProperty("messageReference", out var r) && r.ValueKind != JsonValueKind.Null)
            .Select(m => m.GetProperty("messageReference").GetProperty("messageId").GetString()!).ToArray();
        Assert.Equal([visible], kept);
        Assert.DoesNotContain(hidden, content.ToString());
    }
}
