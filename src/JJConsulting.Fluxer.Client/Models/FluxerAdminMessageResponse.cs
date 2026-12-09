using System.Text.Json;

namespace JJConsulting.Fluxer.Client.Models;

internal sealed class FluxerAdminMessageResponse
{
    public required IReadOnlyList<FluxerAdminMessage> Messages { get; init; }
    public IReadOnlyList<FluxerPublicMessage>? MessageResponses
    {
        get;
        init => field = value ?? throw new JsonException();
    }

    public bool? HasMore { get; init; }
    public int? Total { get; init; }
    public string? MessageId { get; init; }
}

internal sealed class FluxerAdminMessage
{
    public required string Id { get; init; }
    public required string ChannelId { get; init; }
    public required string AuthorId { get; init; }
    public string? AuthorUsername { get; init; }
    public string? AuthorGlobalName { get; init; }
    public required string Content { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public IReadOnlyList<FluxerAttachment> Attachments { get; init; } = [];
}

internal sealed class FluxerPublicMessage
{
    public required string Id { get; init; }
    public required IReadOnlyList<FluxerMessageMention> Mentions { get; init; }
    public required IReadOnlyList<string> MentionRoles { get; init; }
    public required bool MentionEveryone { get; init; }
    public FluxerMessageReference? MessageReference { get; init; }
    public DateTimeOffset? EditedTimestamp { get; init; }
}

internal sealed class FluxerMessageMention
{
    public required string Id { get; init; }
}
