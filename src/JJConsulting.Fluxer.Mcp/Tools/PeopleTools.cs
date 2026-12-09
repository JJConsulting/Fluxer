using System.ComponentModel;
using System.Globalization;
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Client.Models;
using JJConsulting.Fluxer.Mcp.Models;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace JJConsulting.Fluxer.Mcp.Tools;

[McpServerToolType]
internal sealed class PeopleTools(ConversationAccess access, FluxerAdminClient admin,
    IOptions<FluxerClientOptions> options) : FluxerToolBase(access)
{
    private const int MemberPageSize = 200;

    [McpServerTool(Name = "find_people", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [McpMeta("securitySchemes", JsonValue = """[{"type":"oauth2","scopes":["identify"]}]""")]
    [Description(
        "Find people among your authorized individual DMs and members of your non-NSFW guilds. Match an exact user ID or part of a username, global name, or guild nickname, ignoring case for names. Truncated means the scan or result limit omitted possible results.")]
    public async Task<PeopleSearch> FindAsync(
        [Description("User ID or name text, 1-100 characters.")] string query,
        [Description("Maximum people to return, 1-50.")] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var userId = UserId();
        if (string.IsNullOrWhiteSpace(query) || query.Length > 100)
            throw new McpException("Search text must contain 1-100 characters.");
        ValidatePage(limit, 50, null);

        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var dms = await Access.AuthorizedDmsAsync(cancellationToken);
        foreach (var channel in dms.OrderByDescending(c => long.Parse(c.ChannelId, CultureInfo.InvariantCulture)))
        {
            var otherId = channel.RecipientIds.Single(id => id != userId);
            var other = channel.Recipients.SingleOrDefault(r => r.Id == otherId);
            var candidate = Observe(otherId, other?.Username, other?.GlobalName);
            candidate.DmChannelId ??= channel.ChannelId;
        }

        var guilds = await Access.AllGuildsAsync(cancellationToken);
        var truncated = guilds.Truncated;
        var pagesRemaining = options.Value.MaxDmPages;
        foreach (var summary in guilds.Guilds)
        {
            if (pagesRemaining == 0)
            {
                truncated = true;
                break;
            }

            var result = await admin.GetGuildAsync(summary.Id, cancellationToken);
            if (result is not FluxerGuild { Nsfw: bool nsfw })
                throw Unavailable();
            if (nsfw)
                continue;

            var guild = new GuildSummary { Id = summary.Id, Name = summary.Name };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var offset = 0;
            while (pagesRemaining > 0)
            {
                pagesRemaining--;
                var response = await admin.GetGuildMembersPageAsync(guild.Id, MemberPageSize, offset, cancellationToken);
                if (response is not FluxerMemberPage page)
                    throw Unavailable();

                foreach (var member in page.Members)
                {
                    if (!seen.Add(member.UserId))
                        throw Unavailable();
                    if (member.UserId == userId)
                        continue;

                    var candidate = Observe(member.UserId, member.Username, member.GlobalName, member.Nick);
                    candidate.SharedGuilds.Add(guild);
                    if (!string.IsNullOrWhiteSpace(member.Nick))
                        candidate.Nicknames.Add(new GuildNickname(guild.Id, member.Nick));
                }

                offset += page.Members.Count;
                if (page.Members.Count == 0 && page.Total > offset)
                    throw Unavailable();
                if (page.Members.Count == 0 || offset == page.Total)
                    break;
                if (pagesRemaining == 0)
                    truncated = true;
            }
        }

        var matches = candidates.Values.Where(c => c.Matches)
            .OrderBy(c => long.Parse(c.UserId, CultureInfo.InvariantCulture)).Take(limit + 1).ToArray();
        return new PeopleSearch
        {
            People = matches.Take(limit).Select(c => new FluxerPerson
            {
                UserId = c.UserId,
                Username = c.Username,
                DisplayName = ConversationAccess.Name(c.GlobalName, c.Username),
                Nicknames = c.Nicknames,
                SharedGuilds = c.SharedGuilds,
                DmChannelId = c.DmChannelId
            }).ToArray(),
            Truncated = truncated || matches.Length > limit
        };

        Candidate Observe(string id, string? username, string? globalName, string? nick = null)
        {
            if (!candidates.TryGetValue(id, out var candidate))
                candidates.Add(id, candidate = new Candidate(id));

            candidate.Username ??= username;
            candidate.GlobalName ??= globalName;
            candidate.Matches |= id == query || Matches(username) || Matches(globalName) || Matches(nick);
            return candidate;
        }

        bool Matches(string? name) => name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private sealed class Candidate(string userId)
    {
        public string UserId { get; } = userId;
        public string? Username { get; set; }
        public string? GlobalName { get; set; }
        public string? DmChannelId { get; set; }
        public bool Matches { get; set; }
        public List<GuildNickname> Nicknames { get; } = [];
        public List<GuildSummary> SharedGuilds { get; } = [];
    }
}
