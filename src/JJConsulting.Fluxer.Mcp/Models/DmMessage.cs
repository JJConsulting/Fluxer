using System.Text.Json.Serialization;

namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class DmMessage
{
    public required string Id { get; init; }
    public required string AuthorId { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? AuthorName { get; init; }
    public string? ReplyToMessageId { get; init; }
    public IReadOnlyList<DmAttachment> Attachments { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool? MentionsMe { get; init; }
    public DateTimeOffset? EditedAt { get; init; }
}

public sealed record DmAttachment(string Filename, string? ContentType, long? Size);
