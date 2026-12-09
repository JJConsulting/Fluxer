namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerMessageContext
{
    public required IReadOnlyList<FluxerMessage> Messages { get; init; }
    public string? MessageId { get; init; }
}
