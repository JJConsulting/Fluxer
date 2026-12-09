namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerAttachment
{
    public required string Id { get; init; }
    public required string Filename { get; init; }
    public string? ContentType { get; init; }
    public long? Size { get; init; }
}
