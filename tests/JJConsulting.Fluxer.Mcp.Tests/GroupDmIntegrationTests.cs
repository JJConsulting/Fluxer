using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace JJConsulting.Fluxer.Mcp.Tests;

// Group DMs inside the cross-conversation tools and get_message_context.
public sealed class GroupDmIntegrationTests
{
    private const string GroupId = "6000";

    private sealed class Upstream
    {
        public string[] RecipientIds = ["456", "789", "790"];
        public bool? Nsfw = false;
        public int Contexts;
    }

    private static Upstream Serve(McpFactory factory)
    {
        var upstream = new Upstream();
        factory.Fluxer.Routes.Add(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path.EndsWith("/dm-channels") && query["type"] == "group_dm")
                return FakeFluxer.Json(new
                {
                    channels = new[]
                    {
                        new
                        {
                            channel_id = GroupId, channel_type = 3, channel_nsfw = upstream.Nsfw,
                            recipient_ids = upstream.RecipientIds, name = "Fixture group", owner_id = "789",
                            recipients = upstream.RecipientIds.Select(id => new { id, username = "user" + id })
                                .ToArray(),
                            last_message_id = (string?)null
                        }
                    }
                });
            if (path == $"/api/v1/admin/channels/{GroupId}/messages/2000")
            {
                upstream.Contexts++;
                return FakeFluxer.Json(new
                {
                    message_id = "2000",
                    messages = new[]
                    {
                        new
                        {
                            id = "2000", channel_id = GroupId, author_id = "790", author_username = "user790",
                            content = "group context", timestamp = factory.Fluxer.MessageTime
                        }
                    }
                });
            }

            return null;
        });
        return upstream;
    }

    private static async Task<string> Raw(McpFactory factory, string tool, object arguments)
    {
        using var client = factory.Browser();
        using var response = await McpFactory.ToolAsync(client, "first-user-token", tool, arguments);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<JsonElement> Content(McpFactory factory, string tool, object arguments)
    {
        var body = await Raw(factory, tool, arguments);
        var payload = body.StartsWith("data:") || body.StartsWith("event:")
            ? body.Split('\n').First(line => line.StartsWith("data:")).Substring(5).Trim()
            : body;
        var result = JsonDocument.Parse(payload).RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent").Clone();
    }

    [Fact]
    public async Task Activity_Includes_Authorized_Group_Dms()
    {
        using var factory = new McpFactory();
        Serve(factory);
        var content = await Content(factory, "get_my_activity", new
        {
            start = "2026-11-11T00:00:00Z", end = "2026-11-12T00:00:00Z", scope = "dms"
        });

        var group = content.GetProperty("conversations").EnumerateArray()
            .Single(c => c.GetProperty("conversation").GetProperty("kind").GetString() == "group_dm");
        Assert.Equal(GroupId, group.GetProperty("conversation").GetProperty("channelId").GetString());
        Assert.Equal("Fixture group", group.GetProperty("conversation").GetProperty("channelName").GetString());
        Assert.Contains(GroupId, factory.Fluxer.ReadChannels);
    }

    [Fact]
    public async Task Search_Covers_Group_Dms()
    {
        using var factory = new McpFactory();
        Serve(factory);
        var content = await Content(factory, "search_my_messages", new { query = "fixture", scope = "dms" });

        Assert.Contains(content.GetProperty("matches").EnumerateArray(),
            m => m.GetProperty("conversation").GetProperty("kind").GetString() == "group_dm");
        Assert.Contains(GroupId, factory.Fluxer.ReadChannels);
        Assert.True(content.GetProperty("complete").GetBoolean());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, null)]
    public async Task Unauthorized_Group_Dm_Denies_Without_Reading_Messages(bool notParticipant, bool? nsfw)
    {
        using var factory = new McpFactory();
        var upstream = Serve(factory);
        upstream.Nsfw = nsfw;
        if (notParticipant)
            upstream.RecipientIds = ["789", "790"];

        var body = await Raw(factory, "get_my_activity", new
        {
            start = "2026-11-11T00:00:00Z", end = "2026-11-12T00:00:00Z", scope = "dms"
        });

        Assert.Contains("\"isError\":true", body);
        Assert.Empty(factory.Fluxer.ReadChannels);
    }

    [Fact]
    public async Task Context_Accepts_Group_Dm_Without_Guild()
    {
        using var factory = new McpFactory();
        var upstream = Serve(factory);
        var content = await Content(factory, "get_message_context", new { channelId = GroupId, messageId = "2000" });

        Assert.Equal(1, upstream.Contexts);
        Assert.Equal("group context", content.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Context_Denies_Group_Dm_Without_Participation()
    {
        using var factory = new McpFactory();
        var upstream = Serve(factory);
        upstream.RecipientIds = ["789", "790"];

        var body = await Raw(factory, "get_message_context", new { channelId = GroupId, messageId = "2000" });

        Assert.Contains("\"isError\":true", body);
        Assert.DoesNotContain("group context", body);
        Assert.Equal(0, upstream.Contexts);
    }
}
