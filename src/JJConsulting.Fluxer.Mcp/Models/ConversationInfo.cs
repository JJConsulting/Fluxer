namespace JJConsulting.Fluxer.Mcp.Models;

/// <summary>Where a message lives: an individual DM ("dm"), a group DM ("group_dm") or a guild text channel ("guild").</summary>
public sealed class ConversationInfo
{
    public required string Kind { get; init; }
    public required string ChannelId { get; init; }
    public string? ChannelName { get; init; }
    public string? GuildId { get; init; }
    public string? GuildName { get; init; }
    public string? ParticipantId { get; init; }
    public string? ParticipantName { get; init; }
}
