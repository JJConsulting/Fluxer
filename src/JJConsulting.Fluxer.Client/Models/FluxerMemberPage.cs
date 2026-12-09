namespace JJConsulting.Fluxer.Client.Models;

public sealed class FluxerMemberPage
{
    public required IReadOnlyList<FluxerGuildMember> Members { get; init; }
    public int? Total { get; init; }
}
