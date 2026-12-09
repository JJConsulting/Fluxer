namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class ActivityResults
{
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public required string Scope { get; init; }
    public required IReadOnlyList<ConversationWindow> Conversations { get; init; }
    public required int ScannedChannels { get; init; }
    public required int SkippedChannels { get; init; }
    public required bool Complete { get; init; }
    public string? NextChannelCursor { get; init; }
}
