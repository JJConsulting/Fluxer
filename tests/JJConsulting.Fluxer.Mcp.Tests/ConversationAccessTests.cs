using System.Security.Claims;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Mcp.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class ConversationAccessTests
{
    // Serves the user's guilds as pages [1000], [3000], [] through the FakeFluxer route hook.
    private static void PagedGuilds(McpFactory factory, List<string?> cursors) => factory.Fluxer.Routes.Add(request =>
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/users/456/guilds"))
            return null;
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        var after = query.TryGetValue("after", out var value) ? value.ToString() : null;
        cursors.Add(after);
        object[] guilds = after switch
        {
            null => [new { id = "1000", name = "First guild" }],
            "1000" => [new { id = "3000", name = "Fixture guild" }],
            _ => []
        };
        return FakeFluxer.Json(new { guilds });
    });

    private static ConversationAccess Access(McpFactory factory, int maxPages)
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "456"), new Claim("scope", "identify")], "test"))
            }
        };
        var options = factory.Services.GetRequiredService<IOptions<FluxerClientOptions>>().Value;
        return new ConversationAccess(accessor, Options.Create(new FluxerClientOptions
        {
            ApiBaseUrl = options.ApiBaseUrl, AdminApiKey = options.AdminApiKey, MaxDmPages = maxPages
        }), factory.Services.GetRequiredService<FluxerAdminClient>());
    }

    [Fact]
    public async Task Membership_On_Later_Guild_Page_Authorizes_Channels_Through_Route_Hook()
    {
        using var factory = new McpFactory();
        var cursors = new List<string?>();
        PagedGuilds(factory, cursors);
        using var client = factory.Browser();
        using var channels = await McpFactory.ToolAsync(client, "first-user-token", "list_my_guild_channels",
            new { guildId = "3000" });
        var body = await channels.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"isError\":true", body);
        Assert.Contains("general", body);
        Assert.Equal([null, "1000"], cursors);
        Assert.Equal(0, factory.Fluxer.MessageReads);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public async Task All_Guilds_Is_Bounded_And_Reports_Truncation(int maxPages, bool truncated)
    {
        using var factory = new McpFactory();
        var cursors = new List<string?>();
        PagedGuilds(factory, cursors);
        var result = await Access(factory, maxPages).AllGuildsAsync(CancellationToken.None);
        Assert.Equal(["1000", "3000"], result.Guilds.Select(g => g.Id));
        Assert.Equal(truncated, result.Truncated);
        Assert.Equal(maxPages, cursors.Count);
    }

    [Fact]
    public async Task Guild_Beyond_Page_Bound_Is_Denied()
    {
        using var factory = new McpFactory();
        PagedGuilds(factory, []);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            Access(factory, 1).AuthorizedGuildAsync("3000", CancellationToken.None));
    }
}
