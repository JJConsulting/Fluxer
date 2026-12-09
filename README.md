# JJConsulting.Fluxer

This repository contains **two separate products** for [Fluxer](https://fluxer.com/):

| Product | Project | What it is |
| --- | --- | --- |
| **1. .NET Client** | `JJConsulting.Fluxer.Client` | NuGet library for Fluxer's identity and Admin REST APIs. Use it in any .NET app; it does not depend on MCP. |
| **2. MCP Server** | `JJConsulting.Fluxer.Mcp` | ASP.NET Core server (Docker image) that lets AI assistants such as ChatGPT read the signed-in user's Fluxer DMs and guild channels. Uses the Client internally. |

> **Fluxer version:** both products target the latest Fluxer release. The Admin message and DM payloads they rely on were checked against the [`fluxerapp/fluxer`](https://github.com/fluxerapp/fluxer) source at commit `b366c98` (2026-12-09). Older instances may return different payloads and are not supported.

---

## 1. .NET Client

```bash
dotnet add package JJConsulting.Fluxer.Client --version 0.2.0
```

```json
{
  "Fluxer": {
    "ApiBaseUrl": "https://your-fluxer-instance.com/api",
    "AdminApiKey": "YOUR_ADMIN_API_KEY"
  }
}
```

```csharp
using JJConsulting.Fluxer.Client;
using JJConsulting.Fluxer.Client.Configuration;
using JJConsulting.Fluxer.Client.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddFluxerClient(builder.Configuration.GetSection("Fluxer"));
using var host = builder.Build();

var identityClient = host.Services.GetRequiredService<FluxerIdentityClient>();
if (await identityClient.GetIdentityAsync("USER_OAUTH_ACCESS_TOKEN") is not FluxerIdentity identity)
    return;

var adminClient = host.Services.GetRequiredService<FluxerAdminClient>();
if (await adminClient.GetIndividualDmPageAsync(identity.Id) is FluxerDmPage page)
    foreach (var channel in page.Channels)
        Console.WriteLine(channel.ChannelId);
```

Results are `FluxerResult<T>`: either the value or a `FluxerError`.

- `ApiBaseUrl` must be HTTPS, without `/v1` and without a trailing slash.
- Keep the Admin API key on the server. **Your app is responsible for authorizing each user and channel**: the Admin key can read more than the user can.
- `FluxerAdminClient` exposes `GetMessagesAsync`, `SearchMessagesAsync`, and `GetMessageContextAsync` (require the `message:lookup` ACL), `GetGroupDmsAsync` (requires `user:list:dm_channels` and rejects responses above 1,000 channels), and `GetGuildMembersPageAsync` (requires `guild:list:members`). It also exposes `GetUserGuildPageAsync`, `GetGuildAsync`, and `GetReadableChannelsAsync(guildId, userId, accessToken)`. The readable-channel query needs the user's `guilds` OAuth scope and the `guild:list:members` ACL. Bind `userId` to the token owner yourself.

---

## 2. MCP Server

```mermaid
flowchart LR
    chatgpt["ChatGPT"] -->|OAuth| mcp["Fluxer MCP<br/>mcp.example.com"]
    mcp -->|OAuth login| fluxer["Fluxer<br/>fluxer.example.com"]
    mcp -->|Admin API| fluxer
```

The MCP server is its **own OAuth authorization server** for ChatGPT. It forwards the user's login to Fluxer, then reads data with the Admin key after checking the user's access.

### Requirements

- A public HTTPS hostname for the MCP (e.g. `mcp.example.com`), **different from the Fluxer host**, behind your reverse proxy / platform of choice.
- A dedicated Fluxer OAuth application with redirect URI `https://mcp.example.com/auth/fluxer/callback`.
- A Fluxer Admin API key. Key **and** key owner need `user:list:dm_channels` and `message:lookup`; for guild tools also `user:list:guilds`, `guild:lookup`, `guild:list:members`. The owner also needs `admin:authenticate`.

### Configuration

| Variable | Example | Notes |
| --- | --- | --- |
| `AllowedHosts` | `localhost;127.0.0.1;[::1];mcp.example.com` | Must include the MCP hostname. |
| `Fluxer__ApiBaseUrl` | `https://fluxer.example.com/api` | The **Fluxer** API. HTTPS, no `/v1`, no trailing slash. |
| `Fluxer__ClientId` / `Fluxer__ClientSecret` | | From the Fluxer OAuth application. |
| `Fluxer__AdminApiKey` | | Fluxer Admin key. |
| `Fluxer__McpPublicUrl` | `https://mcp.example.com` | The **MCP server's** own public origin. Not the Fluxer URL. No path, no trailing slash. |
| `Fluxer__AllowedClientRedirectUris__0` | `https://chatgpt.com/connector_platform_oauth_redirect` | Exact callback of the AI client (ChatGPT). Add `__1`, `__2`… for more clients. |
| `HOST_PORT` | `8080` | Compose only: loopback host port. The container always listens on `8080`. |

### Run with Docker Compose

```bash
git clone https://github.com/JJConsulting/JJConsulting.Fluxer.git
cd JJConsulting.Fluxer
cp .env.example .env && chmod 600 .env   # fill in the table above
docker compose up -d --build
curl --fail http://127.0.0.1:8080/health
```

To use the published image instead of building, replace `build: .` in `compose.yaml` with `image: ghcr.io/jjconsulting/fluxer-mcp:<version>` (release tags `v*`, without the `v`).

Compose publishes the port only on `127.0.0.1`: point your HTTPS reverse proxy at it (streaming responses must not be buffered). Run **one instance**: pending logins, code markers and a 30-second token cache live in memory, and restarts discard in-progress logins.

### Run on Coolify

1. **New Resource → Repository**, branch `main`, build pack **Docker Compose** (`/compose.yaml`), or **Dockerfile** / image `ghcr.io/jjconsulting/fluxer-mcp:<version>` with **Ports Exposes** `8080`.
2. **Domain**: `https://mcp.example.com` (Compose: on service `fluxer-mcp`, `https://mcp.example.com:8080`).
3. Set the environment variables from the table. Keep health check disabled (no `curl` in the image) and **1 replica**.

```dotenv
ASPNETCORE_ENVIRONMENT=Production
AllowedHosts=localhost;127.0.0.1;[::1];mcp.example.com
Fluxer__ApiBaseUrl=https://your-fluxer-instance.com/api
Fluxer__ClientId=YOUR_CLIENT_ID
Fluxer__ClientSecret=YOUR_CLIENT_SECRET
Fluxer__AdminApiKey=YOUR_ADMIN_API_KEY
Fluxer__McpPublicUrl=https://mcp.example.com
Fluxer__AllowedClientRedirectUris__0=https://chatgpt.com/connector_platform_oauth_redirect
```

### Run locally

Requires .NET SDK 11.0.100. Put the same settings in `src/JJConsulting.Fluxer.Mcp/appsettings.Development.json` (git-ignored, section `Fluxer`), then:

```bash
dotnet run --project src/JJConsulting.Fluxer.Mcp --launch-profile https
ngrok http https://localhost:7042   # use the tunnel host in AllowedHosts and McpPublicUrl
```

### Verify

```bash
curl https://mcp.example.com/.well-known/oauth-authorization-server
```

`issuer` and `authorization_endpoint` must start with `https://mcp.example.com`. If they show the Fluxer host, `Fluxer__McpPublicUrl` is wrong.

### Connect ChatGPT

**Settings → Apps & Connectors → Advanced settings → Developer mode → Create**:

| Setting | Value |
| --- | --- |
| MCP server URL | `https://mcp.example.com` (root, no `/mcp`) |
| Authentication | OAuth, client mode **Pre-defined** |
| Client ID | Same as `Fluxer__ClientId` |
| Client Secret / Registration URL | Empty |
| Token endpoint authentication | None |
| Scope | `identify` |

Make sure the callback ChatGPT shows is in `Fluxer__AllowedClientRedirectUris__*`, then connect and sign in.

### Tools

| Tool | Purpose |
| --- | --- |
| `get_profile` | Your Fluxer user ID, username and display name. Names may be null when absent or when Fluxer userinfo is temporarily unavailable. |
| `list_my_dm_channels` | Page through your DMs. |
| `get_my_recent_conversations` | Recently active DMs with previews. |
| `find_my_dm_contacts` | Find a DM by name, username or ID. |
| `find_people` | Find people in your individual DMs and non-NSFW guilds by exact ID or partial name. Supply `query` (1–100 characters) and optionally `limit` (1–50, default 20). `truncated` flags a scan or result limit. |
| `get_my_dm_messages` | Read a DM, optionally by date, with attachment metadata, mentions, and reply IDs and edit timestamps when the message has them. |
| `get_my_dm_activity` | Messages across your DMs in a period. |
| `search_my_dm_messages` | Search text in one DM (max 100, see `Truncated`). |
| `list_my_guilds` | Guilds you belong to (`NextAfter`). |
| `list_my_guild_channels` | Non-NSFW text channels you can read. |
| `get_my_guild_messages` | Read a guild channel, optionally by date (`NextBefore` while `HasMore`). |
| `search_my_guild_messages` | Search text in one readable guild channel (max 100, see `Truncated`). |
| `get_message_context` | Messages around one message in a DM or group DM, or in a guild channel with `guildId`. `limit` (1–100) is the whole window, including the target message: about half newer, the rest older. A deleted target is simply absent. |
| `search_my_messages` | Search text across your DMs, group DMs and readable guild channels (`scope`: `all`, `dms`, `guilds`; max 25 channels per call, follow `NextChannelCursor`; check `Complete`). |
| `get_my_activity` | Messages across your DMs, group DMs and readable guild channels in a period, ordered by latest message (max 25 channels per call, `NextChannelCursor`; per-channel `NextBefore`). |
| `get_my_mentions` | Messages from others mentioning you or everyone in a period (max 25 channels and 500 messages per channel per call; see `IncompleteChannels`). Uses the `message_responses` mention data current Fluxer Admin message endpoints return; it fails instead of guessing if a response omits it. |
| `list_my_group_dms` | Your non-NSFW group DMs with participants, by recent activity. |
| `get_my_group_dm_messages` | Read a group DM, optionally by date. |
| `search_my_group_dm_messages` | Search text in one group DM (max 100, see `Truncated`). |

- Dates are ISO-8601 with offset; start inclusive, end exclusive. Example day in São Paulo: `2026-11-11T00:00:00-03:00` → `2026-11-12T00:00:00-03:00`.
- Only individual or group non-NSFW DMs you participate in and non-NSFW guild text channels are exposed. Guild access follows the user's roles, overwrites and history cutoff.
- `find_people` uses the existing guild ACLs, including `guild:list:members`. Guild discovery and member paging are each bounded by `Fluxer__MaxDmPages`.
- Filtered pages may be empty and still have more: keep following the cursor while `HasMore` is true.
- Group DM tools expose only non-NSFW group DMs you participate in, checked against the group's `recipient_ids` (the Admin API lists every member, including you). They need no extra ACL: `user:list:dm_channels` and `message:lookup` already cover them.

---

## Known issues

| Symptom | Cause | Fix |
| --- | --- | --- |
| **Fluxer returns 404 after a successful login**, and the authorize URL in the browser is on the Fluxer host (`fluxer.example.com/oauth/authorize?...&resource=https://fluxer.example.com`). | `Fluxer__McpPublicUrl` was set to the Fluxer URL, so the MCP advertised Fluxer as its OAuth server and ChatGPT skipped the MCP bridge. | Set `Fluxer__McpPublicUrl=https://mcp.example.com`, redeploy, check `/.well-known/oauth-authorization-server`, then **delete and re-create** the ChatGPT connector (it caches the old metadata). |
| **"Authorization failed – The provided redirect_uri is not registered for this application"** on the Fluxer page. | The Fluxer OAuth application does not list the MCP callback. | Register exactly `https://mcp.example.com/auth/fluxer/callback` (HTTPS, no trailing slash, no `/mcp`). The ChatGPT callback does **not** go in Fluxer; it goes in `Fluxer__AllowedClientRedirectUris__*`. |
| `/.well-known/oauth-authorization-server` on the MCP shows the Fluxer host in `issuer` / `authorization_endpoint`. | The Fluxer URL was put in `Fluxer__McpPublicUrl` by mistake. It must be the MCP's own origin; the Fluxer URL only goes in `Fluxer__ApiBaseUrl`. | Set `Fluxer__McpPublicUrl=https://mcp.example.com`, redeploy and re-create the ChatGPT connector. |
| Port `8080` already used on the host. | Compose published a fixed port. | Set `HOST_PORT` in `.env`; update your proxy upstream to match. |
| Sign-in in progress fails after a restart. | Pending logins are kept in memory. | Retry the connection. Run a single instance. |
| Search returns nothing. | The Fluxer instance may have no search index. | Read messages by date instead. |

## Disclaimer

[Fluxer](https://fluxer.com/) is an independent project and is not developed or owned by JJ Consulting. This repository provides third-party integrations and is not affiliated with or endorsed by Fluxer.
