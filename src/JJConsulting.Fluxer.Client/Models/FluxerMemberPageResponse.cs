namespace JJConsulting.Fluxer.Client.Models;

internal sealed class FluxerMemberPageResponse
{
    public required IReadOnlyList<FluxerMemberResponse> Members { get; init; }
    public int? Total { get; init; }
    public int? Limit { get; init; }
    public int? Offset { get; init; }
}

internal sealed class FluxerMemberResponse
{
    public required FluxerMemberUserResponse User { get; init; }
    public string? Nick { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
}

internal sealed class FluxerMemberUserResponse
{
    public required string Id { get; init; }
    public string? Username { get; init; }
    public string? GlobalName { get; init; }
}
