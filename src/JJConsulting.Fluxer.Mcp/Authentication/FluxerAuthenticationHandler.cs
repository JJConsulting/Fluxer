using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace JJConsulting.Fluxer.Mcp.Authentication;

public sealed class FluxerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemes,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IHttpClientFactory clients,
    IMemoryCache cache,
    IOptions<FluxerOptions> options) : AuthenticationHandler<AuthenticationSchemeOptions>(schemes, logger, encoder)
{
    private readonly FluxerOptions _fluxerOptions = options.Value;

    // Valid tokens are reused briefly so a flood of unknown tokens cannot lock out active sessions; revocation
    // therefore takes effect within this window. Unknown tokens share a bounded number of upstream calls.
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim Introspections = new(8);

    private sealed record ValidToken(string Subject, string[] Scopes, long ExpiresAt);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.ContainsKey("Authorization")) 
            return AuthenticateResult.NoResult();
        
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header))
            return AuthenticateResult.Fail("Invalid bearer token.");

        if (!string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.Fail("Invalid bearer token.");

        if (string.IsNullOrEmpty(header.Parameter) || !header.Parameter.All(c => c is >= '!' and <= '~'))
            return AuthenticateResult.Fail("Invalid bearer token.");

        var key = "introspection:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(header.Parameter)));
        if (!cache.TryGetValue<ValidToken>(key, out var valid) || valid is null)
        {
            var result = await IntrospectAsync(header.Parameter);
            if (result is not ValidToken introspected)
                return AuthenticateResult.Fail(result as string ?? "Invalid Fluxer access token.");
            valid = introspected;
            var lifetime = DateTimeOffset.FromUnixTimeSeconds(valid.ExpiresAt) - DateTimeOffset.UtcNow;
            cache.Set(key, valid, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = lifetime < CacheLifetime ? lifetime : CacheLifetime, Size = 1
            });
        }
        else if (valid.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return AuthenticateResult.Fail("Invalid Fluxer access token.");

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, valid.Subject)
        ], Scheme.Name);
        foreach (var scope in valid.Scopes)
            identity.AddClaim(new Claim("scope", scope));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    // Returns a ValidToken or a failure message.
    private async Task<object> IntrospectAsync(string accessToken)
    {
        var entered = false;
        try
        {
            entered = await Introspections.WaitAsync(TimeSpan.FromSeconds(5), Context.RequestAborted);
            if (!entered)
                return "Fluxer authentication unavailable.";
            using var client = clients.CreateClient(FluxerOptions.Scheme);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = accessToken, ["client_id"] = _fluxerOptions.ClientId,
                ["client_secret"] = _fluxerOptions.ClientSecret
            });
            using var response = await client.PostAsync(_fluxerOptions.ApiBaseUrl + "/v1/oauth2/introspect", form,
                Context.RequestAborted);
            if (!response.IsSuccessStatusCode)
                return "Fluxer authentication unavailable.";
            var token = JsonSerializer.Deserialize<FluxerTokenResponse>(await response.Content.ReadAsStringAsync(Context.RequestAborted));
            // Use an OAuth application dedicated to this MCP: its client_id binds tokens to this service.
            if (token is null || !token.Active)
                return "Invalid Fluxer access token.";

            if (token.ClientId != _fluxerOptions.ClientId || token.TokenType != "Bearer")
                return "Invalid Fluxer access token.";

            if (!FluxerOptions.IsId(token.Subject))
                return "Invalid Fluxer access token.";

            if (token.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return "Invalid Fluxer access token.";

            var scopes = token.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (!scopes.Contains(FluxerOptions.Scope))
                return "Invalid Fluxer access token.";
            return new ValidToken(token.Subject!, scopes, token.ExpiresAt);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return "Fluxer authentication could not be verified.";
        }
        finally
        {
            if (entered) 
                Introspections.Release();
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate =
            $"Bearer resource_metadata=\"{_fluxerOptions.GetPublicUrl(Request)}/.well-known/oauth-protected-resource\", scope=\"{FluxerOptions.Scope}\"";
        return Task.CompletedTask;
    }
}
