# llm-gateway

A small gateway that lets several people share one OpenAI-compatible model server, such as Radiance,
vLLM or llama.cpp. Each person gets their own key, limits and usage record. The model server's own key
and admin functions stay out of reach.

It's meant for a home or a small team: one .NET program, one SQLite file, and no admin website.
Its only package beyond ASP.NET Core is Microsoft's SQLite library.

## What it does

- **Two endpoints:** `POST /v1/chat/completions` (streaming included) and `GET /v1/models`. Nothing else
  on the model server can be reached. `GET /health` answers without a key.
- **A key per person**, stored only as a hash, with an optional expiry date and an off switch that works at once.
- **Limits:** requests at once and tokens per day for each person, and requests at once overall.
  Extra requests wait briefly, and people take turns.
- **Usage:** when, how long, which model, and prompt, cached and reply tokens. **Prompts and replies are
  never stored or logged.**

## Start it

You need Docker. Copy `.env.example` to `.env`, fill it in, then:

    docker compose up -d --build
    docker compose exec gateway dotnet LlmGateway.dll user add ann --expires 2027-06-30

The second command shows Ann's key once. She uses it with the gateway's address, ending in `/v1`, in any
app that takes an OpenAI-compatible server.

The gateway speaks plain HTTP and listens only on this machine, so put something that adds HTTPS in front.
With Tailscale, `tailscale serve --bg 4000` does that for your tailnet and for people you've shared the
machine with. Check your access rules first: a rule that allows `*` also covers people you share with, on every port.

## Manage it

Put `docker compose exec gateway dotnet LlmGateway.dll` before each command. They take effect at once.

| Command | |
|---|---|
| `user add <name> [options]` | Add a user and show their key |
| `user set <name> <options>` | Change expiry or limits |
| `user rotate <name>` | Replace the key; the old one stops working |
| `user disable <name>`, `user enable <name>` | Refuse the key, or accept it again |
| `user list` | Show every user |
| `usage [--days 30]`, `usage --month 2027-01` | Tokens by user |

Options: `--expires <yyyy-MM-dd or never>`, `--concurrent <n>` (default 2) and `--daily-tokens <n>`
(default no limit). For both limits, 0 means no limit. Days and months are in UTC.

## Settings

Environment variables, or `appsettings.json` with a `Gateway` section.

| Setting | Default | |
|---|---|---|
| `Gateway__UpstreamUrl` | required | The model server's address, ending in `/v1` |
| `Gateway__UpstreamApiKey` | none | The model server's key |
| `Gateway__Models__0`, `__1`, ... | required | Models users may name |
| `Gateway__MaxConcurrentRequests` | 0, no limit | Requests at once over all users |
| `Gateway__MaxWaitSeconds` | 15 | How long a request over a limit waits for its turn; 0 refuses it at once |
| `Gateway__MaxWaitingPerUser` | 4 | How many of one person's requests may wait |
| `Gateway__MaxOutputTokens` | 0, no limit | The most tokens one reply may have |
| `Gateway__MaxRequestMegabytes` | 64 | The largest request, with its images and files |
| `Gateway__UsageRetentionDays` | 90 | Older usage records are deleted; 0 keeps them |
| `Gateway__Database` | `gateway.db` | The SQLite file; `/data/gateway.db` in the container |

## Good to know

- **A request over the limit on requests at once waits up to 15 seconds**, then is refused with a 429. Most apps
  try again by themselves. A free place goes to whoever has gone longest without one, so nobody can fill the queue.
  An app shows nothing while it waits. `usage` says how many waited, for how long on average, and how many timed out.
- **Images and files must be inside the request**, as `data:` URLs. Links are refused, because some model servers
  would fetch them, and that would let a user reach your network.
- **Only standard request fields go through.** Engine-specific ones, such as priorities or adapters, are
  dropped, and a request may ask for one reply only (`n` must be 1).
- **A request stopped partway is counted by estimate**, at about four characters to a token, because the
  server never reports its counts. Images and files aren't in the estimate. `usage` says how many were estimated.
- **The daily token limit is checked before a request starts**, so the last one can go over.
- **Everyone shares the model server's prompt cache.** Someone could in theory learn from response times that
  another person sent the same text. Share only with people you trust that far.
- **Run one copy.** Requests at once are counted, and wait, in memory.

## Develop

    dotnet test LlmGateway.slnx

MIT licensed.
