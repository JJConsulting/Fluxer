using System.Text.Json;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class MessageProjectionTests
{
    private const string PrivateUrl = "https://cdn.example/private";
    private static readonly DateTimeOffset EditedAt = new(2026, 11, 11, 11, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Dm_Returns_Safe_Attachments_And_Optional_Reply_Mention_And_Edit_Fields(bool? mentionsMe)
    {
        using var factory = new McpFactory();
        AddMessageRoute(factory, "1000", mentionsMe);
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "get_my_dm_messages", new { channelId = "1000" });
        var message = Assert.Single(result.GetProperty("structuredContent").GetProperty("messages").EnumerateArray());
        var attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray());
        Assert.Equal("photo.jpg", attachment.GetProperty("filename").GetString());
        Assert.Equal("image/jpeg", attachment.GetProperty("contentType").GetString());
        Assert.Equal(123, attachment.GetProperty("size").GetInt64());
        Assert.False(attachment.TryGetProperty("id", out _));
        Assert.DoesNotContain(PrivateUrl, result.GetRawText());

        if (mentionsMe is bool expected)
        {
            Assert.Equal(expected, message.GetProperty("mentionsMe").GetBoolean());
            Assert.Equal("1999", message.GetProperty("replyToMessageId").GetString());
            Assert.Equal(EditedAt, message.GetProperty("editedAt").GetDateTimeOffset());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, message.GetProperty("mentionsMe").ValueKind);
            Assert.False(message.TryGetProperty("replyToMessageId", out _));
            Assert.False(message.TryGetProperty("editedAt", out _));
        }
    }

    [Fact]
    public async Task Guild_Message_Serialization_Drops_Upstream_Attachment_Urls()
    {
        using var factory = new McpFactory();
        AddMessageRoute(factory, "4000", true);
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "get_my_guild_messages",
            new { guildId = "3000", channelId = "4000" });
        var message = Assert.Single(result.GetProperty("structuredContent").GetProperty("messages").EnumerateArray());
        var attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray());
        Assert.Equal("31", attachment.GetProperty("id").GetString());
        Assert.Equal("photo.jpg", attachment.GetProperty("filename").GetString());
        Assert.Equal("1999", message.GetProperty("messageReference").GetProperty("messageId").GetString());
        Assert.Equal("456", Assert.Single(message.GetProperty("mentionUserIds").EnumerateArray()).GetString());
        Assert.Equal(EditedAt, message.GetProperty("editedTimestamp").GetDateTimeOffset());
        Assert.DoesNotContain(PrivateUrl, result.GetRawText());
    }

    private static void AddMessageRoute(McpFactory factory, string channelId, bool? mentionsMe)
    {
        factory.Fluxer.Routes.Add(request =>
        {
            if (request.RequestUri!.AbsolutePath != $"/api/v1/admin/channels/{channelId}/messages")
                return null;

            var messages = new[]
            {
                new
                {
                    id = "2000", channel_id = channelId, author_id = "789", content = "fixture message",
                    timestamp = factory.Fluxer.MessageTime,
                    attachments = new[]
                    {
                        new { id = "31", filename = "photo.jpg", content_type = "image/jpeg", size = 123, url = PrivateUrl }
                    }
                }
            };
            if (mentionsMe is null)
                return FakeFluxer.Json(new { messages, has_more = false });

            var message_responses = new[]
            {
                new
                {
                    id = "2000", mentions = mentionsMe.Value ? new[] { new { id = "456" } } : [],
                    mention_roles = Array.Empty<string>(), mention_everyone = false,
                    message_reference = new { channel_id = channelId, message_id = "1999", type = 0 },
                    edited_timestamp = EditedAt
                }
            };
            return FakeFluxer.Json(new { messages, has_more = false, message_responses });
        });
    }
}
