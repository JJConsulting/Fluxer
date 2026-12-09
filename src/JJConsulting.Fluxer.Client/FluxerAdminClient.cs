using System.Globalization;
using JJConsulting.Fluxer.Client.Models;
using Microsoft.Extensions.Options;

// ReSharper disable ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract

namespace JJConsulting.Fluxer.Client;

// Server-side primitives only: the caller must authorize the represented user and channel.
public sealed class FluxerAdminClient
{
    private readonly FluxerHttpTransport _transport;
    private readonly FluxerClientOptions _options;

    public FluxerAdminClient(HttpClient client, IOptions<FluxerClientOptions> options)
    {
        _options = options.Value;
        _transport = new FluxerHttpTransport(client, _options);
    }

    public async Task<FluxerResult<FluxerGuildPage>> GetUserGuildPageAsync(string userId,
        FluxerPageRequest? page = null, CancellationToken cancellationToken = default)
    {
        ValidateId(userId);
        page ??= new FluxerPageRequest();
        var query = PageQuery(page, 200);
        var response = await _transport.GetAsync<FluxerGuildPage>(
            $"v1/admin/users/{userId}/guilds?{query}", "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerGuildPage result || result.Guilds is null || result.Guilds.Count > page.Limit)
            return InvalidResponse();
        if (result.Guilds.Any(g => g is null || !IsId(g.Id) || g.Name is null) ||
            !HasValidPageIds(result.Guilds.Select(g => g.Id), page))
            return InvalidResponse();
        return result;
    }

    public async Task<FluxerResult<FluxerGuild>> GetGuildAsync(string guildId,
        CancellationToken cancellationToken = default)
    {
        ValidateId(guildId);
        var response = await _transport.GetAsync<GuildResponse>(
            $"v1/admin/guilds/{guildId}", "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not GuildResponse { Guild: { } guild } || guild.Id != guildId ||
            !IsId(guild.OwnerId) || guild.Channels is null)
            return InvalidResponse();
        if (guild.Channels.Any(c => c is null || !IsId(c.Id) || c.Name is null) ||
            guild.Channels.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != guild.Channels.Count)
            return InvalidResponse();
        return guild;
    }

    public async Task<FluxerResult<FluxerGuildAccess>> GetReadableChannelsAsync(
        string guildId, string userId, string accessToken, CancellationToken cancellationToken = default)
    {
        if (!IsId(guildId)) throw new ArgumentException("Invalid Fluxer ID.", nameof(guildId));
        if (!IsId(userId)) throw new ArgumentException("Invalid Fluxer ID.", nameof(userId));
        var response = await _transport.GetAsync<FluxerGuildAccessResponse>(
            $"v1/guilds/{guildId}", "Bearer", accessToken, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerGuildAccessResponse guild || guild.Id != guildId || guild.Nsfw || guild.Visiting ||
            guild.Roles is null || guild.Channels is null ||
            guild.Roles.Any(r => r is null || !IsId(r.Id) || r.Permissions is null) ||
            guild.Channels.Any(c => c is null || !IsId(c.Id) || c.PermissionOverwrites is null ||
                                    c.PermissionOverwrites.Any(o =>
                                        o is null || !IsId(o.Id) || o.Allow is null || o.Deny is null)))
            return InvalidResponse();

        var memberRoles = new HashSet<string>();
        var found = false;
        for (var page = 0; page < _options.MaxDmPages; page++)
        {
            var membersResponse = await _transport.GetAsync<FluxerGuildMemberPage>(
                $"v1/admin/guilds/{guildId}/members?limit=200&offset={page * 200}",
                "Admin", _options.AdminApiKey, cancellationToken);
            if (membersResponse is FluxerError memberError) return memberError;
            if (membersResponse is not FluxerGuildMemberPage members || members.Members is null ||
                members.Members.Count > 200 || members.Members.Any(m => m?.User is null ||
                                                                        !IsId(m.User.Id) || m.Roles is null ||
                                                                        m.Roles.Any(id => !IsId(id))))
                return InvalidResponse();
            var member = members.Members.FirstOrDefault(m => m.User.Id == userId);
            if (member is not null)
            {
                memberRoles.UnionWith(member.Roles);
                found = true;
                break;
            }

            if (members.Members.Count < 200) break;
        }

        if (!found)
            return InvalidResponse();

        return FluxerGuildAccessHelper.Compute(guild, userId, memberRoles);
    }

    public async Task<FluxerResult<FluxerMemberPage>> GetGuildMembersPageAsync(string guildId,
        int limit = 200, int offset = 0, CancellationToken cancellationToken = default)
    {
        ValidateId(guildId);
        if (limit is < 1 or > 200)
            throw new ArgumentException("Member page limit must be 1-200.", nameof(limit));
        if (offset < 0)
            throw new ArgumentException("Member page offset must be nonnegative.", nameof(offset));

        var path = FormattableString.Invariant($"v1/admin/guilds/{guildId}/members?limit={limit}&offset={offset}");
        var response = await _transport.GetAsync<FluxerMemberPageResponse>(
            path, "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerMemberPageResponse { Members: { } members } result ||
            members.Count > limit || result.Total is < 0 ||
            (result.Total is int total && members.Count > Math.Max(0, total - offset)) ||
            (result.Limit is int responseLimit && responseLimit != limit) ||
            (result.Offset is int responseOffset && responseOffset != offset))
            return InvalidResponse();

        var userIds = new HashSet<string>(StringComparer.Ordinal);
        var page = new List<FluxerGuildMember>(members.Count);
        foreach (var member in members)
        {
            if (member?.User is not { } user || !IsId(user.Id) || !userIds.Add(user.Id) ||
                member.Roles is null || member.Roles.Any(id => !IsId(id)))
                return InvalidResponse();

            page.Add(new FluxerGuildMember
            {
                UserId = user.Id,
                Username = user.Username,
                GlobalName = user.GlobalName,
                Nick = member.Nick,
                Roles = member.Roles
            });
        }

        return new FluxerMemberPage { Members = page.AsReadOnly(), Total = result.Total };
    }

    private sealed class GuildResponse
    {
        public required FluxerGuild? Guild { get; init; }
    }

    public async Task<FluxerResult<FluxerDmPage>> GetIndividualDmPageAsync(string userId,
        FluxerPageRequest? page = null,
        CancellationToken cancellationToken = default)
    {
        ValidateId(userId);
        page ??= new FluxerPageRequest(_options.DmPageSize);
        var query = PageQuery(page, 200);
        var response = await _transport.GetAsync<FluxerDmPage>(
            $"v1/admin/users/{userId}/dm-channels?type=dm&{query}", "Admin", _options.AdminApiKey, cancellationToken);

        if (response is FluxerError error)
            return error;
        if (response is not FluxerDmPage result)
            return InvalidResponse();
        if (result.Channels is null || result.Channels.Count > page.Limit)
            return InvalidResponse();

        if (result.Channels.Any(channel => !IsValidDmChannel(channel, 1)) ||
            !HasValidPageIds(result.Channels.Select(channel => channel.ChannelId), page))
            return InvalidResponse();
        return result;
    }

    /// <summary>Returns all group DMs in a single response. Responses above 1,000 channels are rejected.</summary>
    public async Task<FluxerResult<IReadOnlyList<FluxerDmChannel>>> GetGroupDmsAsync(string userId,
        CancellationToken cancellationToken = default)
    {
        const int maxGroupDms = 1_000;
        ValidateId(userId);
        var response = await _transport.GetAsync<FluxerDmPage>(
            $"v1/admin/users/{userId}/dm-channels?type=group_dm", "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerDmPage { Channels: { } channels } || channels.Count > maxGroupDms)
            return InvalidResponse();

        var channelIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (!IsValidDmChannel(channel, 3) || !channelIds.Add(channel.ChannelId) ||
                channel.RecipientIds.Distinct(StringComparer.Ordinal).Count() != channel.RecipientIds.Count ||
                (channel.OwnerId is not null && !IsId(channel.OwnerId)))
                return InvalidResponse();
        }

        return new FluxerResult<IReadOnlyList<FluxerDmChannel>>(channels);
    }

    private static bool IsValidDmChannel(FluxerDmChannel channel, int channelType)
    {
        if (channel is null || !IsId(channel.ChannelId) || channel.ChannelType != channelType ||
            channel.RecipientIds is null || channel.RecipientIds.Count > 100 ||
            channel.RecipientIds.Any(id => !IsId(id)) ||
            channel.Recipients is null || channel.Recipients.Count > 100 ||
            (channel.LastMessageId is not null && !IsId(channel.LastMessageId)))
            return false;

        var recipientIds = new HashSet<string>(StringComparer.Ordinal);
        return channel.Recipients.All(recipient =>
            recipient is not null && IsId(recipient.Id) && recipient.Username is not null &&
            recipientIds.Add(recipient.Id) && channel.RecipientIds.Contains(recipient.Id));
    }

    // Returns only after pagination completes. Failures never produce a partial membership list.
    public async Task<FluxerResult<IReadOnlyList<FluxerDmChannel>>> GetAllIndividualDmsAsync(string userId,
        CancellationToken cancellationToken = default)
    {
        var channels = new List<FluxerDmChannel>();
        string? before = null;
        for (var index = 0; index < _options.MaxDmPages; index++)
        {
            var response = await GetIndividualDmPageAsync(userId,
                new FluxerPageRequest(_options.DmPageSize, before: before), cancellationToken);
            if (response is FluxerError error)
                return error;
            if (response is not FluxerDmPage page)
                return InvalidResponse();
            if (page.Channels.Count == 0)
                return channels.AsReadOnly();

            channels.AddRange(page.Channels);
            // Do not assume array ordering or that a short page proves completion.
            before = page.Channels.MinBy(channel => ParseId(channel.ChannelId))!.ChannelId;
        }

        return new FluxerError(new FluxerLocalError(FluxerFailure.PaginationLimitExceeded));
    }

    public async Task<FluxerResult<FluxerMessagePage>> GetMessagesAsync(string channelId,
        FluxerPageRequest? page = null,
        CancellationToken cancellationToken = default)
    {
        ValidateId(channelId);
        page ??= new FluxerPageRequest();
        var query = PageQuery(page, 100);
        var response = await _transport.GetAsync<FluxerAdminMessageResponse>(
            $"v1/admin/channels/{channelId}/messages?{query}", "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerAdminMessageResponse { HasMore: bool hasMore } result ||
            MergeMessages(result, channelId, page.Limit) is not { } messages ||
            (hasMore && messages.Count == 0) ||
            !HasValidPageIds(messages.Select(message => message.Id), page))
            return InvalidResponse();

        return new FluxerMessagePage { Messages = messages, HasMore = hasMore };
    }

    public async Task<FluxerResult<FluxerMessageSearch>> SearchMessagesAsync(
        string channelId,
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        ValidateId(channelId);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 200)
            throw new ArgumentException("Search text must contain 1-200 characters.", nameof(query));
        var paging = PageQuery(new FluxerPageRequest(limit), 100);
        var response = await _transport.GetAsync<FluxerAdminMessageResponse>(
            $"v1/admin/messages?channel_id={channelId}&q={Uri.EscapeDataString(query)}&{paging}",
            "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerAdminMessageResponse { Total: int total } result ||
            MergeMessages(result, channelId, limit) is not { } messages || total < messages.Count)
            return InvalidResponse();

        return new FluxerMessageSearch { Messages = messages, Total = total };
    }

    public async Task<FluxerResult<FluxerMessageContext>> GetMessageContextAsync(string channelId, string messageId,
        int contextLimit = 50, CancellationToken cancellationToken = default)
    {
        ValidateId(channelId);
        ValidateId(messageId);
        if (contextLimit is < 1 or > 100)
            throw new ArgumentException("Message context limit must be 1-100.", nameof(contextLimit));

        var path = FormattableString.Invariant(
            $"v1/admin/channels/{channelId}/messages/{messageId}?context_limit={contextLimit}");
        var response = await _transport.GetAsync<FluxerAdminMessageResponse>(
            path, "Admin", _options.AdminApiKey, cancellationToken);
        if (response is FluxerError error) return error;
        if (response is not FluxerAdminMessageResponse result ||
            (result.MessageId is not null && !IsId(result.MessageId)) ||
            MergeMessages(result, channelId, contextLimit) is not { } messages)
            return InvalidResponse();

        return new FluxerMessageContext { Messages = messages, MessageId = result.MessageId };
    }

    private static IReadOnlyList<FluxerMessage>? MergeMessages(FluxerAdminMessageResponse result, string channelId,
        int limit)
    {
        if (result.Messages is null || result.Messages.Count > limit)
            return null;

        var publicMessages = new Dictionary<string, FluxerPublicMessage>(StringComparer.Ordinal);
        if (result.MessageResponses is { } responses)
        {
            if (responses.Count != result.Messages.Count)
                return null;

            foreach (var message in responses)
            {
                if (message is null || !IsId(message.Id) || !publicMessages.TryAdd(message.Id, message) ||
                    message.Mentions is null || message.Mentions.Any(mention => mention is null || !IsId(mention.Id)) ||
                    message.Mentions.Select(mention => mention.Id).Distinct(StringComparer.Ordinal).Count() !=
                    message.Mentions.Count ||
                    message.MentionRoles is null || message.MentionRoles.Any(id => !IsId(id)) ||
                    message.MentionRoles.Distinct(StringComparer.Ordinal).Count() != message.MentionRoles.Count)
                    return null;

                if (message.MessageReference is { } reference &&
                    (!IsId(reference.ChannelId) || (reference.MessageId is not null && !IsId(reference.MessageId)) ||
                     reference.Type is not (0 or 1)))
                    return null;
            }
        }

        var messageIds = new HashSet<string>(StringComparer.Ordinal);
        var messages = new List<FluxerMessage>(result.Messages.Count);
        foreach (var message in result.Messages)
        {
            if (message is null || !IsId(message.Id) || message.ChannelId != channelId || !IsId(message.AuthorId) ||
                !messageIds.Add(message.Id) || message.Content is null || message.Timestamp == default ||
                message.Attachments is null ||
                message.Attachments.Any(attachment => attachment is null || !IsId(attachment.Id) ||
                                                      attachment.Filename is null))
                return null;

            if (!publicMessages.TryGetValue(message.Id, out var publicMessage) && result.MessageResponses is not null)
                return null;

            messages.Add(new FluxerMessage
            {
                Id = message.Id,
                ChannelId = message.ChannelId,
                AuthorId = message.AuthorId,
                AuthorUsername = message.AuthorUsername,
                AuthorGlobalName = message.AuthorGlobalName,
                Content = message.Content,
                Timestamp = message.Timestamp,
                Attachments = message.Attachments,
                MessageReference = publicMessage?.MessageReference,
                MentionUserIds = publicMessage?.Mentions.Select(mention => mention.Id).ToArray(),
                MentionRoleIds = publicMessage?.MentionRoles,
                MentionEveryone = publicMessage?.MentionEveryone,
                EditedTimestamp = publicMessage?.EditedTimestamp
            });
        }

        return messages.AsReadOnly();
    }

    private static string PageQuery(FluxerPageRequest page, int maximum)
    {
        if (page.Limit < 1 || page.Limit > maximum)
            throw new ArgumentException("Invalid Fluxer pagination.", nameof(page));

        if (page.Before is not null && page.After is not null)
            throw new ArgumentException("Invalid Fluxer pagination.", nameof(page));
        if (page.Before is not null) ValidateId(page.Before, allowZero: true);
        if (page.After is not null) ValidateId(page.After, allowZero: true);
        return $"limit={page.Limit.ToString(CultureInfo.InvariantCulture)}" +
               (page.Before is null ? "" : $"&before={page.Before}") +
               (page.After is null ? "" : $"&after={page.After}");
    }

    private static bool HasValidPageIds(IEnumerable<string> ids, FluxerPageRequest page)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!seen.Add(id))
                return false;

            if (page.Before is not null && ParseId(id) >= ParseId(page.Before))
                return false;

            if (page.After is not null && ParseId(id) <= ParseId(page.After))
                return false;
        }

        return true;
    }

    internal static bool IsId(string? id)
    {
        return id is { Length: > 0 and <= 19 } &&
               id[0] != '0' && id.All(c => c is >= '0' and <= '9') &&
               long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static long ParseId(string id)
    {
        return long.Parse(id, CultureInfo.InvariantCulture);
    }

    private static void ValidateId(string id, bool allowZero = false)
    {
        if (!IsId(id) && !(allowZero && id == "0"))
            throw new ArgumentException("Invalid Fluxer ID.", nameof(id));
    }

    private static FluxerError InvalidResponse()
    {
        return new FluxerError(new FluxerLocalError(FluxerFailure.InvalidResponse));
    }
}