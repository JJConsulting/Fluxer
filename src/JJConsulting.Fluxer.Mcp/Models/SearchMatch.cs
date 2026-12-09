namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class SearchMatch
{
    public required ConversationInfo Conversation { get; init; }
    public required ConversationMessage Message { get; init; }
}
