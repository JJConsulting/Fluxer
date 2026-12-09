using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Client.Models;
using JJConsulting.Fluxer.Mcp.Authentication;
using JJConsulting.Fluxer.Mcp.Models;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace JJConsulting.Fluxer.Mcp.Tools;

/// <summary>
/// Shared MCP authorization for conversations. The Admin key can read beyond the user's rights, so every
/// conversation must be proven accessible to the authenticated user here before tools expose it.
/// </summary>
internal sealed class ConversationAccess(
    IHttpContextAccessor accessor,
    IOptions<FluxerClientOptions> clientOptions,
    FluxerAdminClient admin)
{
    private const long FluxerEpochMilliseconds = 1420070400000L;
    private const int GuildPageSize = 200;

    /// <summary>The authenticated user's ID from validated claims; never from tool arguments.</summary>
    public string UserId()
    {
        var user = accessor.HttpContext?.User;
        var id = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (user?.Identity?.IsAuthenticated != true || !user.HasClaim("scope", FluxerOptions.Scope) ||
            !FluxerOptions.IsId(id))
            throw new McpException("Authentication with identify scope is required.");
        return id!;
    }

    /// <summary>One page of the user's individual DMs; any unauthorized channel denies the whole page.</summary>
    public async Task<FluxerDmPage> AuthorizedDmPageAsync(FluxerPageRequest request, CancellationToken ct)
    {
        var userId = UserId();
        var result = await admin.GetIndividualDmPageAsync(userId, request, ct);
        if (result is not FluxerDmPage page)
            throw Unavailable();
        if (page.Channels.Any(channel => !IsAuthorizedDm(channel, userId)))
            throw DmDenied();
        return page;
    }

    /// <summary>All of the user's individual DMs, bounded by MaxDmPages in the Client.</summary>
    public async Task<IReadOnlyList<FluxerDmChannel>> AuthorizedDmsAsync(CancellationToken ct)
    {
        var userId = UserId();
        var result = await admin.GetAllIndividualDmsAsync(userId, ct);

        if (result is not IReadOnlyList<FluxerDmChannel> channels)
            throw Unavailable();
        if (channels.Any(c => !IsAuthorizedDm(c, userId)))
            throw DmDenied();
        return channels;
    }

    public async Task<FluxerDmChannel> AuthorizedDmAsync(string channelId, CancellationToken ct)
    {
        if (!FluxerOptions.IsId(channelId))
            throw DmDenied();

        return (await AuthorizedDmsAsync(ct)).SingleOrDefault(c => c.ChannelId == channelId) ?? throw DmDenied();
    }

    /// <summary>One page of the user's guilds as listed by the Admin API.</summary>
    public async Task<FluxerGuildPage> GuildPageAsync(int limit, string? after, CancellationToken ct)
    {
        var userId = UserId();
        var result = await admin.GetUserGuildPageAsync(userId, new FluxerPageRequest(limit, after: after), ct);
        if (result is not FluxerGuildPage page)
            throw Unavailable();
        return page;
    }

    /// <summary>
    /// The user's guilds, scanning at most MaxDmPages pages. Truncated is true when the bound was reached
    /// before an empty page proved completion.
    /// </summary>
    public async Task<UserGuilds> AllGuildsAsync(CancellationToken ct)
    {
        var guilds = new List<FluxerGuildSummary>();
        await foreach (var page in GuildPagesAsync(ct))
        {
            if (page is null)
                return new UserGuilds { Guilds = guilds, Truncated = true };
            guilds.AddRange(page.Guilds);
        }

        return new UserGuilds { Guilds = guilds, Truncated = false };
    }

    /// <summary>
    /// Verifies membership (bounded by MaxDmPages), rejects NSFW guilds, and returns the readable non-NSFW text
    /// channels with their history cutoff. Owners have full access; other members need the guilds scope and are
    /// checked with their own bearer token.
    /// </summary>
    public async Task<AuthorizedGuild> AuthorizedGuildAsync(string guildId, CancellationToken ct)
    {
        var userId = UserId();
        if (!FluxerOptions.IsId(guildId))
            throw GuildDenied();
        var found = false;
        await foreach (var page in GuildPagesAsync(ct))
        {
            if (page is null)
                break;
            if (page.Guilds.Any(s => s.Id == guildId))
            {
                found = true;
                break;
            }
        }

        if (!found)
            throw GuildDenied();
        return await MemberGuildAsync(guildId, ct) ?? throw GuildDenied();
    }

    /// <summary>
    /// Readable channels of a guild whose membership the caller already proved through the user's guild listing
    /// (AllGuildsAsync or GuildPageAsync). Returns null for NSFW guilds instead of throwing, so fan-out tools can
    /// skip them; upstream failures still throw.
    /// </summary>
    public async Task<AuthorizedGuild?> MemberGuildAsync(string guildId, CancellationToken ct)
    {
        var userId = UserId();
        if (!FluxerOptions.IsId(guildId))
            throw GuildDenied();
        var result = await admin.GetGuildAsync(guildId, ct);
        if (result is not FluxerGuild guild)
            throw Unavailable();
        if (guild.Nsfw != false)
            return null;
        if (guild.OwnerId == userId)
            return new AuthorizedGuild(guild, guild.Channels.ToDictionary(c => c.Id, _ => (DateTimeOffset?)null));
        var context = accessor.HttpContext!;
        if (!context.User.HasClaim("scope", "guilds"))
            throw new McpException("Reconnect your Fluxer account and grant the guilds scope to verify channel access.");
        var bearer = AuthenticationHeaderValue.Parse(context.Request.Headers.Authorization.ToString());
        var accessResult = await admin.GetReadableChannelsAsync(guildId, userId, bearer.Parameter!, ct);
        if (accessResult is not FluxerGuildAccess access)
            throw Unavailable();
        return new AuthorizedGuild(guild, access.ReadableChannels);
    }

    // Yields guild pages until an empty page; yields null when MaxDmPages is exhausted without completion.
    private async IAsyncEnumerable<FluxerGuildPage?> GuildPagesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? after = null;
        for (var index = 0; index < clientOptions.Value.MaxDmPages; index++)
        {
            var page = await GuildPageAsync(GuildPageSize, after, ct);
            yield return page;
            if (page.Guilds.Count == 0)
                yield break;
            after = page.Guilds.MaxBy(s => long.Parse(s.Id))!.Id;
        }

        yield return null;
    }

    public static bool IsAuthorizedDm(FluxerDmChannel channel, string userId)
    {
        if (channel is not { ChannelType: 1, ChannelNsfw: false, RecipientIds.Count: 2 })
            return false;

        if (channel.RecipientIds.Distinct(StringComparer.Ordinal).Count() != 2)
            return false;

        return channel.RecipientIds.Contains(userId);
    }

    public static DmChannel ProjectDmChannel(FluxerDmChannel channel, string userId)
    {
        var otherId = channel.RecipientIds.Single(id => id != userId);
        var other = channel.Recipients.SingleOrDefault(r => r.Id == otherId);
        return new DmChannel
        {
            Id = channel.ChannelId,
            OtherUserId = otherId,
            Username = other?.Username,
            DisplayName = Name(other?.GlobalName, other?.Username),
            LastMessageAt = channel.LastMessageId is null ? null : SnowflakeTime(channel.LastMessageId)
        };
    }

    public static DmMessage ProjectDmMessage(FluxerMessage message, FluxerDmChannel channel, string userId)
    {
        var author = channel.Recipients.SingleOrDefault(r => r.Id == message.AuthorId);
        return new DmMessage
        {
            Id = message.Id,
            AuthorId = message.AuthorId,
            Text = message.Content,
            Timestamp = message.Timestamp,
            AuthorName = Name(message.AuthorGlobalName, message.AuthorUsername) ??
                         Name(author?.GlobalName, author?.Username),
            ReplyToMessageId = message.MessageReference is { Type: 0 } reply && reply.ChannelId == channel.ChannelId
                ? reply.MessageId : null,
            Attachments = message.Attachments.Select(a => new DmAttachment(a.Filename, a.ContentType, a.Size)).ToArray(),
            MentionsMe = message.MentionUserIds?.Contains(userId),
            EditedAt = message.EditedTimestamp
        };
    }

    /// <summary>
    /// A message safe to return from <paramref name="channelId"/>: its reference is kept only when it points to the
    /// same channel and, for guild channels, to a message inside the user's readable history. References to other
    /// channels or to messages before the history cutoff would expose IDs the user cannot read.
    /// </summary>
    public static FluxerMessage Expose(FluxerMessage message, string channelId, ReadableGuildChannel? channel)
    {
        var reference = message.MessageReference;
        if (reference is null ||
            reference.ChannelId == channelId && FluxerOptions.IsId(reference.MessageId) &&
            channel?.IsVisible(SnowflakeTime(reference.MessageId!)) != false)
            return message;

        return new FluxerMessage
        {
            Id = message.Id,
            ChannelId = message.ChannelId,
            AuthorId = message.AuthorId,
            AuthorUsername = message.AuthorUsername,
            AuthorGlobalName = message.AuthorGlobalName,
            Content = message.Content,
            Timestamp = message.Timestamp,
            Attachments = message.Attachments,
            MessageReference = null,
            MentionUserIds = message.MentionUserIds,
            MentionRoleIds = message.MentionRoleIds,
            MentionEveryone = message.MentionEveryone,
            EditedTimestamp = message.EditedTimestamp
        };
    }

    public static string? Name(string? displayName, string? username) =>
        string.IsNullOrWhiteSpace(displayName) ? username : displayName;

    /// <summary>Creation instant encoded in a validated Fluxer snowflake.</summary>
    public static DateTimeOffset SnowflakeTime(string id) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long.Parse(id, CultureInfo.InvariantCulture) >> 22) +
                                                FluxerEpochMilliseconds);

    public static void ValidateQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 200)
            throw new McpException("Search text must contain 1-200 characters.");
    }

    /// <summary>Validates an optional inclusive start / exclusive end pair; both or neither must be supplied.</summary>
    public static void ValidateRange(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start is null && end is null)
            return;
        if (start is null || end is null)
            throw new McpException("Supply start before end, both with UTC offsets, from 2015 onward.");

        if (start >= end || start < DateTimeOffset.FromUnixTimeMilliseconds(FluxerEpochMilliseconds))
            throw new McpException("Supply start before end, both with UTC offsets, from 2015 onward.");
        TimeCursor(end.Value);
    }

    /// <summary>A "before" cursor that excludes messages at or after <paramref name="end"/>.</summary>
    public static string TimeCursor(DateTimeOffset end)
    {
        var milliseconds = end.ToUnixTimeMilliseconds() - FluxerEpochMilliseconds;
        if (end.UtcTicks % TimeSpan.TicksPerMillisecond != 0)
            milliseconds++;
        if (milliseconds is < 0 or > long.MaxValue >> 22)
            throw new McpException("Date is outside the Fluxer ID range.");
        return (milliseconds << 22).ToString(CultureInfo.InvariantCulture);
    }

    public static McpException Unavailable() => new("Fluxer data could not be verified. Try again later.");

    public static McpException DmDenied() => new("Channel access could not be verified.");

    public static McpException GuildDenied() => new("Guild or channel access could not be verified.");

    /// <summary>All of the user's group DMs; any unauthorized or malformed channel denies the whole list.</summary>
    public async Task<IReadOnlyList<FluxerDmChannel>> AuthorizedGroupDmsAsync(CancellationToken ct)
    {
        var userId = UserId();
        var result = await admin.GetGroupDmsAsync(userId, ct);
        if (result is not IReadOnlyList<FluxerDmChannel> channels)
            throw Unavailable();
        if (channels.Any(c => !IsAuthorizedGroupDm(c, userId)))
            throw DmDenied();
        return channels;
    }

    public async Task<FluxerDmChannel> AuthorizedGroupDmAsync(string channelId, CancellationToken ct)
    {
        if (!FluxerOptions.IsId(channelId))
            throw DmDenied();

        return (await AuthorizedGroupDmsAsync(ct)).SingleOrDefault(c => c.ChannelId == channelId) ??
               throw DmDenied();
    }

    /// <summary>An authorized individual DM or, failing that, an authorized group DM the user participates in.</summary>
    public async Task<FluxerDmChannel> AuthorizedAnyDmAsync(string channelId, CancellationToken ct)
    {
        if (!FluxerOptions.IsId(channelId))
            throw DmDenied();

        return (await AuthorizedDmsAsync(ct)).SingleOrDefault(c => c.ChannelId == channelId) ??
               await AuthorizedGroupDmAsync(channelId, ct);
    }

    /// <summary>
    /// Group DM (type 3), explicitly non-NSFW, with 2-100 distinct recipients that include the user. Fluxer lists
    /// the caller among recipient_ids (as for individual DMs); a list without the user is never authorized.
    /// </summary>
    public static bool IsAuthorizedGroupDm(FluxerDmChannel channel, string userId)
    {
        if (channel is not { ChannelType: 3, ChannelNsfw: false, RecipientIds.Count: >= 2 and <= 100 })
            return false;

        if (channel.RecipientIds.Distinct(StringComparer.Ordinal).Count() != channel.RecipientIds.Count)
            return false;

        return channel.RecipientIds.Contains(userId);
    }

    /// <summary>
    /// Reads one page of an already authorized DM or group DM, applying an optional inclusive start / exclusive
    /// end. The cursor comes from the upstream page so an empty filtered page may still continue.
    /// </summary>
    public async Task<DmMessages> ReadChannelMessagesAsync(FluxerDmChannel channel, int limit, string? before,
        DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        var userId = UserId();
        if (end is not null)
        {
            var boundary = TimeCursor(end.Value);
            if (before is null || long.Parse(boundary) < long.Parse(before)) before = boundary;
        }

        var result = await admin.GetMessagesAsync(channel.ChannelId, new FluxerPageRequest(limit, before: before), ct);
        if (result is not FluxerMessagePage page)
            throw Unavailable();
        var messages = page.Messages
            .Where(m => (start is null || m.Timestamp >= start) && (end is null || m.Timestamp < end))
            .OrderBy(m => m.Timestamp).ThenBy(m => long.Parse(m.Id)).Select(m => ProjectDmMessage(m, channel, userId))
            .ToArray();
        var more = page.HasMore && (start is null || page.Messages.All(m => m.Timestamp >= start));
        return new DmMessages
        {
            Messages = messages,
            HasMore = more,
            NextBefore = !more || page.Messages.Count == 0 ? null : page.Messages.MinBy(m => long.Parse(m.Id))!.Id
        };
    }
}

internal sealed class UserGuilds
{
    public required IReadOnlyList<FluxerGuildSummary> Guilds { get; init; }
    public required bool Truncated { get; init; }
}

/// <summary>A guild proven accessible to the user, with readable channel IDs mapped to their history cutoff.</summary>
internal sealed record AuthorizedGuild(FluxerGuild Guild, IReadOnlyDictionary<string, DateTimeOffset?> Access)
{
    /// <summary>Readable non-NSFW text channels (type 0), in guild order.</summary>
    public IReadOnlyList<ReadableGuildChannel> Channels { get; } = Guild.Channels
        .Where(c => c is { Type: 0, Nsfw: false } && Access.ContainsKey(c.Id))
        .Select(c => new ReadableGuildChannel(c.Id, c.Name, Access[c.Id]))
        .ToArray();

    public ReadableGuildChannel? Channel(string channelId) => Channels.SingleOrDefault(c => c.Id == channelId);
}

internal sealed record ReadableGuildChannel(string Id, string Name, DateTimeOffset? HistoryCutoff)
{
    /// <summary>Applies message_history_cutoff; messages before it must not be exposed.</summary>
    public bool IsVisible(DateTimeOffset timestamp) => HistoryCutoff is not { } cutoff || timestamp >= cutoff;
}
