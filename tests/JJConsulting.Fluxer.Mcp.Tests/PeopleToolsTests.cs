using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class PeopleToolsTests
{
    private const string MembersPath = "/api/v1/admin/guilds/3000/members";

    [Fact]
    public async Task Finds_And_Merges_Dm_And_Guild_People_Without_Returning_Self()
    {
        using var factory = new McpFactory();
        factory.Fluxer.Routes.Add(request => request.RequestUri!.AbsolutePath == MembersPath
            ? FakeFluxer.Json(new
            {
                total = 3,
                members = new[]
                {
                    Member("456", "gabriel-self"),
                    Member("789", "pal", nick: "Friend"),
                    Member("1001", "tester", "Test User", "Gabriel")
                }
            })
            : null);
        using var client = factory.Browser();

        var result = await McpFactory.ToolResultAsync(client, "find_people", new { query = "GABRIEL" });
        var content = result.GetProperty("structuredContent");
        Assert.False(content.GetProperty("truncated").GetBoolean());
        var people = content.GetProperty("people");
        Assert.Equal(["789", "1001"], people.EnumerateArray().Select(person => person.GetProperty("userId").GetString()));

        var contact = people[0];
        Assert.Equal("1000", contact.GetProperty("dmChannelId").GetString());
        Assert.Equal("gabriel", contact.GetProperty("username").GetString());
        Assert.Equal("Gabriel Test", contact.GetProperty("displayName").GetString());
        var guild = Assert.Single(contact.GetProperty("sharedGuilds").EnumerateArray());
        Assert.Equal("3000", guild.GetProperty("id").GetString());
        Assert.Equal("Fixture guild", guild.GetProperty("name").GetString());
        var nickname = Assert.Single(people[1].GetProperty("nicknames").EnumerateArray());
        Assert.Equal("3000", nickname.GetProperty("guildId").GetString());
        Assert.Equal("Gabriel", nickname.GetProperty("nickname").GetString());

        var limited = await McpFactory.ToolResultAsync(client, "find_people", new { query = "GABRIEL", limit = 1 });
        Assert.True(limited.GetProperty("structuredContent").GetProperty("truncated").GetBoolean());
        Assert.Single(limited.GetProperty("structuredContent").GetProperty("people").EnumerateArray());
        var exactId = await McpFactory.ToolResultAsync(client, "find_people", new { query = "1001" });
        Assert.Single(exactId.GetProperty("structuredContent").GetProperty("people").EnumerateArray());
        var partialId = await McpFactory.ToolResultAsync(client, "find_people", new { query = "100" });
        Assert.Empty(partialId.GetProperty("structuredContent").GetProperty("people").EnumerateArray());
    }

    [Fact]
    public async Task Nsfw_Guilds_Are_Excluded_Before_Reading_Members()
    {
        using var factory = new McpFactory();
        factory.Fluxer.GuildNsfw = true;
        var memberReads = 0;
        factory.Fluxer.Routes.Add(request =>
        {
            if (request.RequestUri!.AbsolutePath == MembersPath) memberReads++;
            return null;
        });
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "find_people", new { query = "Gabriel" });
        var content = result.GetProperty("structuredContent");
        var person = Assert.Single(content.GetProperty("people").EnumerateArray());
        Assert.Empty(person.GetProperty("sharedGuilds").EnumerateArray());
        Assert.False(content.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, memberReads);
    }

    [Fact]
    public async Task Member_Page_Budget_Is_Shared_Across_Guilds()
    {
        using var factory = new McpFactory();
        using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("Fluxer:MaxDmPages", "2"));
        var offsets = new List<string>();
        factory.Fluxer.Routes.Add(request =>
        {
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath.EndsWith("/users/456/guilds"))
                return FakeFluxer.Json(new
                {
                    guilds = query.ContainsKey("after") ? [] : new[]
                    {
                        new { id = "3000", name = "First guild" },
                        new { id = "3001", name = "Second guild" }
                    }
                });
            if (uri.AbsolutePath == MembersPath)
            {
                var offset = query["offset"].ToString();
                offsets.Add(offset);
                return FakeFluxer.Json(new { total = 2, members = new[] { Member(offset == "0" ? "789" : "999", "Gabriel") } });
            }
            Assert.DoesNotContain("/guilds/3001", uri.AbsolutePath);
            return null;
        });
        using var client = limited.CreateClient(new() { BaseAddress = new Uri(McpFactory.Origin) });
        var result = await McpFactory.ToolResultAsync(client, "find_people", new { query = "Gabriel" });
        var content = result.GetProperty("structuredContent");
        Assert.Equal(["0", "1"], offsets);
        Assert.True(content.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, content.GetProperty("people").GetArrayLength());
    }

    [Fact]
    public async Task Member_Query_Failure_Returns_An_Error_Without_Upstream_Content()
    {
        using var factory = new McpFactory();
        factory.Fluxer.Routes.Add(request => request.RequestUri!.AbsolutePath == MembersPath
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("upstream-private") }
            : null);
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "find_people", new { query = "Gabriel" });
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("upstream-private", result.GetRawText());
        Assert.False(result.TryGetProperty("structuredContent", out _));
    }

    private static object Member(string id, string username, string? globalName = null, string? nick = null) =>
        new { user = new { id, username, global_name = globalName }, nick, roles = Array.Empty<string>() };
}
