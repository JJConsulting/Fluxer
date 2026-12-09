namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerMessage
{
    public required string Id { get; init; }
    public required string ChannelId { get; init; }
    public required string AuthorId { get; init; }
    public string? AuthorUsername { get; init; }
    public string? AuthorGlobalName { get; init; }
    public required string Content { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public IReadOnlyList<FluxerAttachment> Attachments { get; init; } = [];
    public FluxerMessageReference? MessageReference { get; init; }
    public IReadOnlyList<string>? MentionUserIds { get; init; }
    public IReadOnlyList<string>? MentionRoleIds { get; init; }
    public bool? MentionEveryone { get; init; }
    public DateTimeOffset? EditedTimestamp { get; init; }
}
