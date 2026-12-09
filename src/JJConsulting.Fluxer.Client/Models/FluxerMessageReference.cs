namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerMessageReference
{
    public string? MessageId { get; init; }
    public required string ChannelId { get; init; }
    public required int Type { get; init; }
}
