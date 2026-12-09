using JJConsulting.Fluxer.Client.Models;

namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class GuildSearch
{
    public required string GuildId { get; init; }
    public required string ChannelId { get; init; }
    public required IReadOnlyList<FluxerMessage> Messages { get; init; }
    public required int Total { get; init; }
    public required bool Truncated { get; init; }
}
