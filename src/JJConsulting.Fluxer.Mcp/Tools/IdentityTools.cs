using System.ComponentModel;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Serialization;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Client.Models;
using JJConsulting.Fluxer.Mcp.Authentication;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace JJConsulting.Fluxer.Mcp.Tools;

public sealed record FluxerProfile([property: JsonPropertyName("id")] string Id)
{
    [JsonPropertyName("username")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Username { get; init; }

    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? DisplayName { get; init; }
}

[McpServerToolType]
public sealed class IdentityTools
{
    [McpServerTool(Name = "get_profile", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [McpMeta("openai/profile", true)]
    [McpMeta("securitySchemes", JsonValue = """[{"type":"oauth2","scopes":["identify"]}]""")]
    [Description("Return the authenticated user's Fluxer account ID, username, and display name. Names may be null if absent or userinfo is temporarily unavailable.")]
    public static async Task<FluxerProfile> GetProfileAsync(IHttpContextAccessor accessor,
        FluxerIdentityClient identities, CancellationToken cancellationToken = default)
    {
        var profile = GetProfile(accessor);
        if (!AuthenticationHeaderValue.TryParse(accessor.HttpContext!.Request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(header.Parameter))
            throw new McpException("Authentication required.");

        var result = await identities.GetIdentityAsync(header.Parameter, cancellationToken);
        if (result is FluxerError { Failure: FluxerFailure.UpstreamUnavailable or FluxerFailure.Timeout
                or FluxerFailure.RateLimited })
            return profile;
        if (result is not FluxerIdentity identity || identity.Id != profile.Id)
            throw ConversationAccess.Unavailable();

        return profile with
        {
            Username = identity.Username,
            DisplayName = ConversationAccess.Name(identity.GlobalName, identity.Username)
        };
    }

    public static FluxerProfile GetProfile(IHttpContextAccessor accessor)
    {
        var user = accessor.HttpContext?.User;
        var id = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        
        if (user?.Identity?.IsAuthenticated != true || !FluxerOptions.IsId(id))
            throw new InvalidOperationException("Authentication required.");
        
        return new FluxerProfile(id!);
    }
}
