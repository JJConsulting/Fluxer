using System.Net;
using System.Text.Json;

namespace JJConsulting.Fluxer.Mcp.Tests;

public sealed class ProfileToolsTests
{
    [Fact]
    public async Task Profile_Returns_Authenticated_Id_And_Userinfo_Names()
    {
        using var factory = new McpFactory();
        factory.Fluxer.UserInfo = token =>
        {
            Assert.Equal("first-user-token", token);
            return FakeFluxer.Json(new { sub = "456", id = "456", username = "tester", global_name = "Test User" });
        };
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "get_profile");
        var profile = result.GetProperty("structuredContent");
        Assert.Equal("456", profile.GetProperty("id").GetString());
        Assert.Equal("tester", profile.GetProperty("username").GetString());
        Assert.Equal("Test User", profile.GetProperty("display_name").GetString());
    }

    [Theory]
    [InlineData("567")]
    [InlineData("456")]
    public async Task Profile_Rejects_A_Different_Userinfo_Id(string subject)
    {
        using var factory = new McpFactory();
        factory.Fluxer.UserInfo = _ => FakeFluxer.Json(new { sub = subject, id = "567", username = "upstream-private" });
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "get_profile");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("upstream-private", result.GetRawText());
    }

    [Fact]
    public async Task Profile_Keeps_Id_When_Userinfo_Is_Rate_Limited()
    {
        using var factory = new McpFactory();
        factory.Fluxer.UserInfo = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(1)) },
            Content = new StringContent("upstream-private")
        };
        using var client = factory.Browser();
        var result = await McpFactory.ToolResultAsync(client, "get_profile");
        var profile = result.GetProperty("structuredContent");
        Assert.Equal("456", profile.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("username").ValueKind);
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("display_name").ValueKind);
        Assert.DoesNotContain("upstream-private", result.GetRawText());
    }
}
