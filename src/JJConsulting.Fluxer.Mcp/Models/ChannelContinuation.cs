namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class ChannelContinuation
{
    public required ConversationInfo Conversation { get; init; }
    public required string NextBefore { get; init; }

    /// <summary>Messages in this channel created before this instant were not scanned.</summary>
    public required DateTimeOffset NotScannedBefore { get; init; }
}
