namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class PeopleSearch
{
    public required IReadOnlyList<FluxerPerson> People { get; init; }
    public required bool Truncated { get; init; }
}

public sealed class FluxerPerson
{
    public required string UserId { get; init; }
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
    public required IReadOnlyList<GuildNickname> Nicknames { get; init; }
    public required IReadOnlyList<GuildSummary> SharedGuilds { get; init; }
    public string? DmChannelId { get; init; }
}

public sealed record GuildNickname(string GuildId, string Nickname);
