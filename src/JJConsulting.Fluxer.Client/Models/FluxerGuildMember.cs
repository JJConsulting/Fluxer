namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerGuildMember
{
    public required string UserId { get; init; }
    public string? Username { get; init; }
    public string? GlobalName { get; init; }
    public string? Nick { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
}
