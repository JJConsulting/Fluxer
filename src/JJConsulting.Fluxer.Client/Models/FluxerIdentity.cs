namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerIdentity
{
    public required string Sub { get; init; }
    public required string Id { get; init; }
    public string? Username { get; init; }
    public string? GlobalName { get; init; }
}
