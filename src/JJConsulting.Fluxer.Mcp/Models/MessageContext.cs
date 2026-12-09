using JJConsulting.Fluxer.Client.Models;

namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class MessageContext
{
    public required string ChannelId { get; init; }
    public string? GuildId { get; init; }
    public required string MessageId { get; init; }
    public required IReadOnlyList<FluxerMessage> Messages { get; init; }
}
