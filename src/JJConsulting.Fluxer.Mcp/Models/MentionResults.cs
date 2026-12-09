namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class MentionResults
{
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public required string Scope { get; init; }
    public required IReadOnlyList<MentionMatch> Mentions { get; init; }
    public required IReadOnlyList<ChannelContinuation> IncompleteChannels { get; init; }
    public required int ScannedChannels { get; init; }
    public required int SkippedChannels { get; init; }
    public required bool Complete { get; init; }
    public string? NextChannelCursor { get; init; }
}
