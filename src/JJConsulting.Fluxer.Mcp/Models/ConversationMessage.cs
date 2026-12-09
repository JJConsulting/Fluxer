namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class ConversationMessage
{
    public required string Id { get; init; }
    public required string AuthorId { get; init; }
    public string? AuthorName { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
}
