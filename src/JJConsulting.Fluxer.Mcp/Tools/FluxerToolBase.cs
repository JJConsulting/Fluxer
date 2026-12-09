using JJConsulting.Fluxer.Mcp.Authentication;
using ModelContextProtocol;

namespace JJConsulting.Fluxer.Mcp.Tools;

internal abstract class FluxerToolBase(ConversationAccess access)
{
    protected ConversationAccess Access { get; } = access;

    protected string UserId() => Access.UserId();

    protected static void ValidatePage(int limit, int maximum, string? cursor, bool allowZero = true)
    {
        if (limit < 1 || limit > maximum ||
            cursor is not null && !(allowZero && cursor == "0") && !FluxerOptions.IsId(cursor))
            throw new McpException("Invalid pagination.");
    }

    protected static McpException Unavailable() => ConversationAccess.Unavailable();
}
