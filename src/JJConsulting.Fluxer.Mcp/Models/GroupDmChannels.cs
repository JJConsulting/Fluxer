namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class GroupDmChannels
{
    public required IReadOnlyList<GroupDmChannel> Channels { get; init; }
    public required int Total { get; init; }
    public required bool Truncated { get; init; }
}
