using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class GroupDmToolsTests
{
    private const string GroupId = "6000";

    private sealed class Group
    {
        public int ChannelType = 3;
        public bool? Nsfw = false;
        public string[] RecipientIds = ["456", "789", "790"];
        public string? OwnerId = "456";
        public bool Fail;
        public readonly List<string> Users = [];
    }

    // Serves the user's group DMs (type=group_dm) through the FakeFluxer route hook.
    private static Group Serve(McpFactory factory)
    {
        var group = new Group();
        factory.Fluxer.Routes.Add(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (!path.EndsWith("/dm-channels") || query["type"] != "group_dm")
                return null;
            group.Users.Add(path.Split('/')[5]);
            if (group.Fail)
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("upstream-secret")
                };
            return FakeFluxer.Json(new
            {
                channels = new[]
                {
                    new
                    {
                        channel_id = GroupId, channel_type = group.ChannelType, channel_nsfw = group.Nsfw,
                        recipient_ids = group.RecipientIds, name = "Fixture group", owner_id = group.OwnerId,
                        recipients = group.RecipientIds.Select(id => new
                        {
                            id, username = "user" + id, global_name = id == "789" ? "Gabriel Test" : null
                        }).ToArray(),
                        last_message_id = "2000"
                    }
                }
            });
        });
        return group;
    }

    private static async Task<string> Raw(HttpClient client, string tool, object arguments)
    {
        using var response = await McpFactory.ToolAsync(client, "first-user-token", tool, arguments);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<JsonElement> Content(HttpClient client, string tool, object arguments)
    {
        var body = await Raw(client, tool, arguments);
        var payload = body.StartsWith("data:") || body.StartsWith("event:")
            ? body.Split('\n').First(line => line.StartsWith("data:")).Substring(5).Trim() : body;
        var result = JsonDocument.Parse(payload).RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent").Clone();
    }

    private static async Task AssertDenied(HttpClient client, string tool, object arguments)
    {
        var body = await Raw(client, tool, arguments);
        Assert.Contains("\"isError\":true", body);
        Assert.DoesNotContain("upstream-secret", body);
        Assert.DoesNotContain("fixture message", body);
    }

    [Fact]
    public async Task Listing_Shows_Name_Other_Participants_Owner_And_Last_Activity()
    {
        using var factory = new McpFactory();
        var group = Serve(factory);
        using var client = factory.Browser();
        var content = await Content(client, "list_my_group_dms", new { });
        Assert.Equal(1, content.GetProperty("total").GetInt32());
        Assert.False(content.GetProperty("truncated").GetBoolean());
        var channel = content.GetProperty("channels")[0];
        Assert.Equal(GroupId, channel.GetProperty("id").GetString());
        Assert.Equal("Fixture group", channel.GetProperty("name").GetString());
        Assert.True(channel.GetProperty("isOwner").GetBoolean());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds((2000L >> 22) + 1420070400000L),
            channel.GetProperty("lastMessageAt").GetDateTimeOffset());
        var participants = channel.GetProperty("participants").EnumerateArray().ToArray();
        Assert.Equal(["789", "790"], participants.Select(p => p.GetProperty("userId").GetString()));
        Assert.Equal("Gabriel Test", participants[0].GetProperty("displayName").GetString());
        Assert.Equal("user790", participants[1].GetProperty("displayName").GetString());
        Assert.Equal("456", Assert.Single(group.Users));
        Assert.Equal(0, factory.Fluxer.MessageReads);
    }

    [Fact]
    public async Task Messages_From_Other_Authors_Are_Returned_With_Names()
    {
        using var factory = new McpFactory();
        var group = Serve(factory);
        group.OwnerId = "789";
        using var client = factory.Browser();
        var content = await Content(client, "get_my_group_dm_messages", new { channelId = GroupId });
        var message = Assert.Single(content.GetProperty("messages").EnumerateArray());
        Assert.Equal("789", message.GetProperty("authorId").GetString());
        Assert.Equal("Gabriel Test", message.GetProperty("authorName").GetString());
        Assert.Equal(GroupId, Assert.Single(factory.Fluxer.ReadChannels));
        var listing = await Content(client, "list_my_group_dms", new { });
        Assert.False(listing.GetProperty("channels")[0].GetProperty("isOwner").GetBoolean());
    }

    [Theory]
    [InlineData("nsfw")]
    [InlineData("unknown_nsfw")]
    [InlineData("not_participant")]
    [InlineData("only_user")]
    [InlineData("individual_type")]
    public async Task Unauthorized_Groups_Are_Denied_Before_Message_Reads(string scenario)
    {
        using var factory = new McpFactory();
        var group = Serve(factory);
        switch (scenario)
        {
            case "nsfw": group.Nsfw = true; break;
            case "unknown_nsfw": group.Nsfw = null; break;
            case "not_participant": group.RecipientIds = ["777", "789", "790"]; break;
            case "only_user": group.RecipientIds = ["456"]; break;
            case "individual_type": group.ChannelType = 1; break;
        }
        using var client = factory.Browser();
        await AssertDenied(client, "list_my_group_dms", new { });
        await AssertDenied(client, "get_my_group_dm_messages", new { channelId = GroupId });
        await AssertDenied(client, "search_my_group_dm_messages", new { channelId = GroupId, query = "fixture" });
        Assert.Equal(0, factory.Fluxer.MessageReads);
        Assert.Equal(0, factory.Fluxer.SearchReads);
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("7000")]
    [InlineData("abc")]
    [InlineData("0")]
    public async Task Channels_Outside_The_Users_Group_Dms_Are_Denied(string channelId)
    {
        using var factory = new McpFactory();
        Serve(factory);
        using var client = factory.Browser();
        await AssertDenied(client, "get_my_group_dm_messages", new { channelId });
        await AssertDenied(client, "search_my_group_dm_messages", new { channelId, query = "fixture" });
        Assert.Equal(0, factory.Fluxer.MessageReads);
        Assert.Equal(0, factory.Fluxer.SearchReads);
    }

    [Fact]
    public async Task Date_Range_Is_Start_Inclusive_End_Exclusive_And_Bounds_The_Cursor()
    {
        using var factory = new McpFactory();
        Serve(factory);
        factory.Fluxer.MoreMessages = true;
        using var client = factory.Browser();
        var time = factory.Fluxer.MessageTime;
        var inside = await Content(client, "get_my_group_dm_messages",
            new { channelId = GroupId, start = time, end = time.AddHours(1) });
        Assert.Single(inside.GetProperty("messages").EnumerateArray());
        Assert.True(inside.GetProperty("hasMore").GetBoolean());
        Assert.Equal("2000", inside.GetProperty("nextBefore").GetString());
        Assert.Equal(((time.AddHours(1).ToUnixTimeMilliseconds() - 1420070400000L) << 22).ToString(),
            factory.Fluxer.LastMessageBefore);

        var excluded = await Content(client, "get_my_group_dm_messages",
            new { channelId = GroupId, start = time.AddHours(-1), end = time });
        Assert.Empty(excluded.GetProperty("messages").EnumerateArray());

        var before = await Content(client, "get_my_group_dm_messages",
            new { channelId = GroupId, start = time.AddMinutes(1), end = time.AddHours(1) });
        Assert.Empty(before.GetProperty("messages").EnumerateArray());
        Assert.False(before.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task Search_Reports_Truncation()
    {
        using var factory = new McpFactory();
        Serve(factory);
        factory.Fluxer.SearchTotal = 5;
        using var client = factory.Browser();
        var content = await Content(client, "search_my_group_dm_messages",
            new { channelId = GroupId, query = "fixture", limit = 1 });
        Assert.Equal(GroupId, content.GetProperty("channelId").GetString());
        Assert.Equal(5, content.GetProperty("total").GetInt32());
        Assert.True(content.GetProperty("truncated").GetBoolean());
        Assert.Equal("Gabriel Test", content.GetProperty("messages")[0].GetProperty("authorName").GetString());
        Assert.Equal("fixture", factory.Fluxer.SearchQuery);
        Assert.Equal(GroupId, Assert.Single(factory.Fluxer.ReadChannels));
    }

    [Fact]
    public async Task Upstream_Failures_Return_Errors_Without_Leaking_Bodies()
    {
        using var factory = new McpFactory();
        var group = Serve(factory);
        using var client = factory.Browser();
        factory.Fluxer.FailMessages = true;
        await AssertDenied(client, "get_my_group_dm_messages", new { channelId = GroupId });
        await AssertDenied(client, "search_my_group_dm_messages", new { channelId = GroupId, query = "fixture" });

        group.Fail = true;
        var reads = factory.Fluxer.MessageReads;
        await AssertDenied(client, "list_my_group_dms", new { });
        await AssertDenied(client, "get_my_group_dm_messages", new { channelId = GroupId });
        Assert.Equal(reads, factory.Fluxer.MessageReads);
        Assert.DoesNotContain(factory.Logs, entry => entry.Contains("upstream-secret"));
    }
}
