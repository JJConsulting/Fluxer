namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class GroupDmChannel
{
    public required string Id { get; init; }
    public string? Name { get; init; }

    /// <summary>The other participants; the authenticated user is omitted.</summary>
    public required IReadOnlyList<GroupDmParticipant> Participants { get; init; }

    public string? OwnerId { get; init; }
    public required bool IsOwner { get; init; }
    public DateTimeOffset? LastMessageAt { get; init; }
}
