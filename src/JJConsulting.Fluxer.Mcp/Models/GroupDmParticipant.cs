namespace JJConsulting.Fluxer.Mcp.Models;

public sealed class GroupDmParticipant
{
    public required string UserId { get; init; }
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
}
