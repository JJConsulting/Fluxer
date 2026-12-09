namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class ConversationWindow
{
    public required ConversationInfo Conversation { get; init; }
    public required IReadOnlyList<ConversationMessage> Messages { get; init; }
    public required bool HasMore { get; init; }
    public string? NextBefore { get; init; }
}
