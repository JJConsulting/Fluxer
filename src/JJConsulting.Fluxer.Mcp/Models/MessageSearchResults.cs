namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class MessageSearchResults
{
    public required string Query { get; init; }
    public required string Scope { get; init; }
    public required IReadOnlyList<SearchMatch> Matches { get; init; }
    public required int SearchedChannels { get; init; }
    public int? TotalChannels { get; init; }
    public required bool Truncated { get; init; }
    public required bool Complete { get; init; }
    public string? NextChannelCursor { get; init; }
}
