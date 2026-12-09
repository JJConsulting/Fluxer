namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class MentionMatch
{
    public required ConversationInfo Conversation { get; init; }
    public required ConversationMessage Message { get; init; }
    public required bool MentionsYou { get; init; }
    public required bool MentionsEveryone { get; init; }
}
