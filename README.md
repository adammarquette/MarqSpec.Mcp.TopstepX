# MarqSpec.Mcp.TopstepX

An **MCP server over the ProjectX / TopstepX gateway** — cached market data, pre-computed indicators, detected
key levels, and account reads, exposed as tools an AI agent can call. Point Claude Cowork (or Claude Code, or
any MCP client) at it and ask what a market has been doing.

Order tools exist, and they are off unless you turn them on. `place_order`, `modify_order`, `cancel_order`,
`close_position` and `partial_close_position` (`Tools/TradingOrderTools.cs`, named in `TradingMcpTools.cs`)
reach the venue only through `TradingRiskGate`. `Trading__Enabled` defaults to **false**, so a normal
configuration does not list or send those calls. When the gate is enabled it is **practice-account only**:
non-practice accounts are refused (ADR-0024, which supersedes
[ADR-0002](documentation/adr/0002-read-only-venue-boundary.md)). The CI tripwire checks that orders stay
behind that seam. It does not mean the repository has no order path.

Its second property is that it is **quiet**. Bars are served from a local TimescaleDB store and fetched from the
vendor only for the buckets genuinely missing — where "genuinely" means the session calendar says the venue was
open and should have published one. A weekend is not a gap.

> ### ⚠️ Order tools (practice accounts only). Use at your own risk. Not financial advice.
> This software can **place, modify and cancel orders** and **close positions** once `Trading__Enabled` is
> explicitly set to `true`. That switch defaults to **false**. When it is true, `Trading__AllowedAccountIds`
> must be non-empty or startup refuses. Practice is decided from the account **name**, not from the allowlist:
> the first `-` segment is `PRAC`, or the whole name matches the legacy `PRACTICE<MON><n>` family (three
> letters then digits, for example `PRACTICEJUL3`). Evaluation, funded, and unknown names are refused. The
> allowlist does not turn a non-practice name into a practice account. Leave trading disabled unless you
> intend to send orders. Enabling it is your decision: you accept the risk of practice-account fills,
> including losses, rejected or unknown outcomes, and any breach of your broker's or prop firm's rules.
> Nothing in this repository is financial, investment, or trading advice. The software is provided
> **as-is, without warranty of any kind**. You alone are responsible for your trading decisions, for how you
> configure and operate your deployment, and for complying with your broker's and prop firm's terms. An
> indicator this server computes is a number, not a recommendation — and a number that is subtly wrong looks
> exactly like one that is right.

> **Status: pre-release.** The ProjectX adapter is `MarqSpec.Client.ProjectX` 3.0.1, so the venue is live.
> The tree is past Phase 0: contract rolls, on-read indicator projection, session levels, observations and
> embeddings are in the product. The documentation layer is the source of truth and the code is written
> against it. See the [project board](https://github.com/users/adammarquette/projects/5) for what is next.

---

## Run it

Requires Docker and the .NET 10 SDK.

```bash
cp .env.example .env       # then fill in ProjectX__ApiKey / ProjectX__ApiSecret / ProjectX__DataTier
```

**Read this before running the next block — it changes your machine, not just this directory.** The composed
endpoint is HTTPS, so it needs a certificate your host trusts, and the only way to get one locally is to
trust a **local certificate authority**. `mkcert -install` **writes a new root CA into your operating
system's trust store**. Until it is removed, anything that CA signs is trusted by every application reading
that store, and whoever holds its private key — `mkcert -CAROOT` prints the directory, so guard it — can
mint a certificate for **any** name. It is the standard tool for this and the change is reversible:
**`mkcert -uninstall`** removes the CA again. It is a decision, not a step.

`mkcert` ships with nothing here and is not part of the .NET SDK, so install it first:

```bash
winget install FiloSottile.mkcert     # Windows.  macOS: brew install mkcert.  Linux: see the mkcert README
```

```bash
# TLS, once per host.
mkcert -install            # <-- writes a root CA to the OS trust store; `mkcert -uninstall` reverses it
mkcert -cert-file ./certs/localhost.crt -key-file ./certs/localhost.key localhost 127.0.0.1 ::1
openssl rand -hex 24       # put it in .env as Kestrel__Certificates__Default__Password
openssl pkcs12 -export -out ./certs/localhost.pfx \
  -inkey ./certs/localhost.key -in ./certs/localhost.crt \
  -certfile "$(mkcert -CAROOT)/rootCA.pem" -passout "pass:<that value>"
rm ./certs/localhost.key   # the PFX carries the key, encrypted

docker compose up -d       # Postgres (TimescaleDB + pgvector) and the HTTPS server on :8443
```

If the server is up but venue login fails because `api.topstepx.com` does not resolve inside the
container, that is Docker's user-defined-network DNS, not a missing credential — see
[vendor DNS on a custom Docker network](documentation/deployment.md#vendor-dns-on-a-custom-docker-network-gh697)
(gh#697).

**Only the server needs any of that.** `docker compose up -d postgres` and the containerised test loop under
[Local development](CONTRIBUTING.md#local-development) render and run with **no `.env` and no certificate** —
verified, because compose interpolates the whole file before it picks a service and an earlier draft of this
change broke both.

`docker compose up` is the **HTTPS** transport on `:8443`, not stdio and **not plaintext**: a client that
requires HTTPS could not connect at all before, and a bearer token sent in clear is a credential anyone on the
path can replay (gh#416). *The maintainer reports that Claude Cowork is such a client and refuses to register
a non-TLS endpoint as a connector; that report is **not** independently verified here, and nothing above
depends on it.* There is no HTTP port beside it. Calls need
`Authorization: Bearer <Mcp__HttpBearerToken>`; TLS is confidentiality on the wire and the token is still what
authorises the call. That is **`Mcp__Auth__Mode=StaticToken`**, the default and the only mode this stack runs
in — the OAuth mode is the remote instance's, and switching compose to it is refused at startup rather than
being a `.env` edit (see [the OAuth mode](#the-oauth-mode-a-resource-server-for-the-remote-instance) below).
Compose defaults that token to `changeme-local`, the same local convenience as
`POSTGRES_PASSWORD` and `ProjectX__DataTier:-Simulated`. **Compose binds that port to `127.0.0.1`**, which is
the only reason the default token is tolerable; publish it wider and you set a real token in the same change
(gh#415) — TLS does not license widening it. The certificate covers `localhost`, `127.0.0.1` and `::1`, so
either literal works where the name does not. All of that is the **same-machine** shape, and it is the only
one compose produces; an instance reachable from anywhere else — Claude's cloud included — is a different
artefact with all three of bind, token and certificate replaced at once, decided in
[ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md), never this stack with a wider
port.

**Postgres's own port carries the identical shape** (gh#421): `5432` also binds `127.0.0.1` only, and
`POSTGRES_PASSWORD` keeps its `changeme-local` default for the same reason — the bind, not the value, is what
makes it tolerable. The asymmetry worth naming: the bearer token authenticates nothing at the venue and has
never had a value worth rotating, while a database password **owns the schema** — the bar cache, the trade
tape, coverage ledgers and indicator projections. Widening either bind means setting a real credential in the
same change.

`Kestrel__Certificates__Default__Password` is the one setting that ships with **no value** — it unlocks a
private key, and this repository is public. It is **not** enforced by compose, and that is deliberate:
compose interpolates the whole file before it picks a service, so a hard requirement here broke
`docker compose up -d postgres` and the containerised test loop, neither of which needs a certificate.
The server fails at its own startup instead, and one of the two messages is misleading, so it is worth
knowing which is which:

| What is wrong | What the server says |
|---|---|
| no certificate at `certs/localhost.pfx`, under `docker compose up` | `FileNotFoundException: Could not find file '/https/localhost.pfx'` — clear: the container's mount is empty, so make the certificate. |
| `Kestrel__Certificates__Default__Path=/https/localhost.pfx` reused **outside** compose | `/https/localhost.pfx` is a path inside the container's read-only mount, not a path on your machine, so this is never "no certificate" — it is the wrong kind of path. The message even looks identical on Linux/macOS; on Windows it is `DirectoryNotFoundException: Could not find a part of the path 'C:\https\localhost.pfx'`, because `/https/...` resolves against the current drive. Either way, point `Kestrel__Certificates__Default__Path` at a certificate on **this host** instead — see [below](#the-http-transport-without-compose). |
| certificate present, password unset or wrong | `The certificate data cannot be read with the provided password, the password may be incorrect` — an **unset** password arrives as an empty one, so *"may be incorrect"* also means *"may be missing"*. Check `.env` before you suspect the PFX. |

`certs/` and `.env` are gitignored. Nothing rotates the certificate; mkcert's leaf lasts about two years.

**`dotnet dev-certs` is not a substitute**, and the reason is measured rather than stylistic: it issues a
self-signed *leaf*, which OpenSSL cannot use as a trust anchor, so an OpenSSL-based client rejects it with
`UNABLE_TO_VERIFY_LEAF_SIGNATURE` and no client-side setting fixes that. See
[ADR-0007](documentation/adr/0007-dual-transport.md).

Register a **stdio** client against a locally launched process:

```bash
claude mcp add topstepx -- dotnet run --project MarqSpec.Mcp.TopstepX
```

Or drive it directly to see the tool list:

```bash
npx @modelcontextprotocol/inspector dotnet run --project MarqSpec.Mcp.TopstepX
```

**It starts even when nothing is configured yet**, which is deliberate. With no database the tool list is
still real and `list_instruments` / `get_market_session` answer normally; with no credentials the venue tools
say so. Each absent dependency produces a refusal naming the fix, rather than a dead process an MCP client
would report as a bare transport failure ([ADR-0007](documentation/adr/0007-dual-transport.md)). So you can
register it first and configure it after.

**Footprint and volume profile under stdio read a tape this process does not record.** stdio never
subscribes: two subscribers on one tape would double every volume
([ADR-0016](documentation/adr/0016-subscribe-to-the-market-hub.md)). Run a separate HTTP process
against the **same database** with `MarketData__RecordTape=true` (HTTP alone is not enough; the
switch defaults off). `get_footprint` and `get_volume_profile` then aggregate that recorder's
**closed** tape in memory and set `live` to false, with `reason`. `live` true means this process
is listening, not that the cells are current. A gap at the start or a cut at the end sets
`covered.narrowed`, and `covered.end` is when the data ends. An ask that starts inside a bar
is floored to that bar's open when the tape covers it, and `covered.start` is that open.
An ask that ends inside a bar is aligned up to that bar's close when the tape covers it,
and `covered.end` is that close.
The read does not write cells. A still-open listen is not reported as history. A window
with no closed tape still refuses and names the fix: run that separate HTTP recorder.
The sentence does not say to stop one. There is no backfill for
the period before that recorder started.

### The stdio transport in the container

The image's own entrypoint speaks **stdio**. [`Dockerfile`](Dockerfile) pins no transport, and it is
`docker-compose.yml` setting `Mcp__Transport: "Http"` that makes the composed stack the exception — so the
published image is already the thing an MCP client launches, and it needs neither compose nor the SDK — the
`docker pull` below is there on purpose, front-loading the ~362 MB fetch so an MCP client's first launch does
not stall waiting on it. The recipe tracks `latest` rather than pinning a release: an unread literal here
would go stale the moment the next tag is cut, silently, and nothing in this repository re-reads a version
written into prose (gh#471):

The package is private (gh#849): run `docker login ghcr.io` first, with the token described under
"Private image" in [deployment.md](documentation/deployment.md).

```bash
docker pull ghcr.io/adammarquette/marqspec.mcp.topstepx:latest
claude mcp add topstepx -- docker run --rm -i ghcr.io/adammarquette/marqspec.mcp.topstepx:latest
```

Or build the image instead of pulling it — `docker build -t marqspec-mcp-topstepx:local .` — and register
that tag. Both were measured for the paragraphs below and behaved identically.

**`-i` is not optional, and omitting it looks like success.** Without it the container is handed an
already-closed stdin: the stdio transport reads EOF before the handshake and the host stops before it ever
serves. Since gh#76 that is a clean **exit 0** with an empty stdout — no crash and no non-zero code to search
for — and the explanation is the container's *last* log line, printed underneath a Kestrel
`TaskCanceledException` that is expected on this path and is not the fault:

The line is 412 characters and is quoted whole below rather than wrapped, so a phrase copied from either
side still finds the other:

```
info: startup[0]
      Shutdown was requested before the server finished starting, so it stopped without listening. On stdio this is what `docker run` WITHOUT `-i` looks like: stdin is closed before the handshake, so there is no client to serve. Pass `-i` (or start the server from an MCP client, which holds stdin open) to keep a session. No background service faulted on the way here, so this exit code is not covering for one.
```

**stdio binds no HTTP port.** `mcr.microsoft.com/dotnet/aspnet:10.0` still bakes
`ASPNETCORE_HTTP_PORTS=8080` into the image — the HTTP transport needs that inherited port — but the
host ignores it under stdio, so a second `docker run --rm -i` on host networking no longer dies on
`AddressInUse` ([ADR-0007](documentation/adr/0007-dual-transport.md), gh#696). Your session is the
pipe. An operator who wants a health or metrics listener under stdio names one with
`ASPNETCORE_URLS` or `ASPNETCORE_HTTPS_PORTS`. `EXPOSE 8443` in the `Dockerfile` describes the
composed deployment rather than this one.

**Do not reach for `--entrypoint`.** It *replaces* the image's entrypoint rather than adding to it, so the
container that runs is no longer this server: an image whose entrypoint named an assembly that did not exist
once passed a smoke step that way, at exit 0 (gh#67). Check whatever you are checking against the entrypoint
that ships.

This is the shape CI runs on every pull request —
[`scripts/check-image-entrypoint.sh`](scripts/check-image-entrypoint.sh) drives `docker run --rm -i`,
publishes no port, and asserts the `tools/list` reply *before* it reads the exit code. And as with the local
process above, the container carries no database and no credentials until you give it some — from inside the
container that means an address reachable in **its own** network namespace, never the host's `localhost` —
and starts anyway.

### The HTTP transport without compose

There is a further way to run this beside `docker compose up` and the two stdio launches above: the **HTTP
transport on its own**, with `dotnet run` and nothing composed around it. It is supported, and it needs less
than the composed stack does — no `.env`, no certificate, no Postgres, no ProjectX credentials:

```bash
Mcp__Transport=Http Mcp__HttpBearerToken=$(openssl rand -hex 24) \
  dotnet run --project MarqSpec.Mcp.TopstepX
```

Measured on this branch with nothing else running: it logs `Now listening on: http://localhost:5000`, and
that is loopback-only — `netstat` shows `127.0.0.1:5000` and `[::1]:5000`, nothing on `0.0.0.0` or `[::]`,
because Kestrel's own `localhost` default is already loopback-only and nothing here has to bind it there on
purpose. `curl` against `/mcp` with no `Authorization` header, or the wrong token, both get `401`; with the
right one, `initialize`, a full `tools/list` and a `list_instruments` call all answer normally, with the
absent-database warning firing exactly as it does under stdio.

**That warning names what it tried.** It reads `Nothing answered at host=localhost port=5432
database=topstepx_mcp user=topstepx` — the four coordinates, and never the password or the connection string
itself. The point is a deployment rather than this recipe: `ConnectionStrings__Default` being unset
substitutes exactly that `localhost` string, so a container whose secret failed to land says `host=localhost`
in its log and points at the secret instead of at a database that is fine (gh#514). Here, where no database
is the *supported* state, it is simply telling you which one it looked for.

`Store__StartupWaitSeconds` sets how long startup keeps retrying before it gives up, in seconds, and is `0`
— one probe, no delay — everywhere including this recipe. Leave it alone locally: waiting is for a
deployment with no cross-service ordering, where the server can reach the migration before Postgres answers
and a single probe would degrade it for the life of the task. Compose does not need it either, since its
`depends_on` is a `pg_isready` health gate. Each retry logs at Information against the same target, the value
is refused outside `0..600`, and on its own none of it makes the store required — an absent one still
degrades to a refusal at the point of use ([ADR-0007](documentation/adr/0007-dual-transport.md)).

`Store__Required` is that switch, and it defaults to false. Leave it unset locally and under stdio:
the process stays up. Set it true only where a failed process is restarted for you. Railway sets it
on the server and the recorder in production and staging, so a store that never answers, or a
connection that drops while migrations are applied (a socket reset, or Postgres `57P01` or
`57P03`, including when EF wraps that SQLSTATE in `InvalidOperationException`), logs an error and
exits non-zero instead of
serving refusals for the life of the container. `reselect-bars`, `export-tape` and `import-tape`
log that error and return their store exit codes. `/health` does not consult the store either way.
The startup holder is still set once. Two processes migrating one database share one session
advisory lock for the whole apply, so the second waits until the first apply has finished.

`Store__Mode` is `Persistent` by default. `Passthrough` keeps no store at all: no database, no migration,
and every bar and indicator call reads the venue, with indicators computed in memory per call. Only the
tools that need no store are listed, and trading, the recorder, quotes, warmup, tape export, backfill and
`Store__Required` are refused beside it ([ADR-0029](documentation/adr/0029-passthrough-mode-stores-nothing.md)).

`Migrations__CommandTimeoutSeconds` is how long one migration command may run, in seconds. The default is
`3600`. Npgsql's own default is 30, which is shorter than a per-chunk index-build migration on a large
`Trades` hypertable: the command is cancelled, the invalid index is dropped, and the next start re-runs
the index-build migration under the same cap. The previous timeout is restored after the migration,
including when it throws. Values outside `1..604800` are refused. `604800` is a typo guard. `0` is refused
on purpose — Npgsql treats it as no timeout. On Railway the image build does not count. The healthcheck
window starts after the image is built and the container is deployed, and this migration runs before the
process listens. A missed healthcheck stops the failed container and marks the deploy failed, while the
previous deployment keeps serving. Set `RAILWAY_HEALTHCHECK_TIMEOUT_SEC` so that healthcheck timeout ≥
`Store__StartupWaitSeconds` + `Migrations__CommandTimeoutSeconds` + ~300s (3900 with the defaults). A
`healthcheckTimeout` in the Railway service config overrides that variable. The server and the recorder
share the advisory lock, and their waits overlap. The second service tries the lock and logs
once when it has to wait. `Migrations__LockWaitSeconds` (default 300) is how long that wait may last.
It is separate from the per-command timeout. A normal multi-command apply finishes inside the default.
A wait that reaches it is the store unavailable: the process degrades when `Store__Required` is false,
and logs an error and exits non-zero when it is true. If the first service's index build outlasts the
wait, the second does not sit for the whole command. It degrades or exits, and a restart tries again
once the first is healthy ([`documentation/deployment.md`](documentation/deployment.md)).

Two things this recipe deliberately does **not** carry over from `docker compose up`:

- **No TLS.** The composed endpoint's HTTPS on `:8443` is gh#416's answer to one client's requirement, not
  something the HTTP transport itself demands — only the bearer token is required
  ([ADR-0007](documentation/adr/0007-dual-transport.md)). Naming `ASPNETCORE_HTTPS_PORTS` and
  `Kestrel__Certificates__Default__Path=/https/localhost.pfx` here — carrying the composed `.env` values over
  literally — does not add TLS, it reproduces the container-path trap in the table above: point
  `Kestrel__Certificates__Default__Path` at a certificate on **this host** if you want one, never at
  `/https/...`.
- **No override for `KeyLevels__Source`.** It is not needed: the option's C# default is already
  `HeikinAshiBody`, and .NET's configuration binder leaves it alone when the key is absent rather than
  resetting it — measured above, starting cleanly with nothing set for it. Setting the variable to something
  real is fine. `Source` binds as a **string**, not the `PivotSource` enum (gh#468): every other value — a
  typo, an empty string, `Unknown`, a bare number, a comma-separated list — reaches the same friendly startup
  refusal, because whether the server boots turns on one question only, whether `PivotSources.Resolve` reads
  it, trimmed and case-insensitive, as one of the three names. String binding is what closed the comma case:
  `Enum.Parse` used to OR `HeikinAshiBody,Body` onto `HighLow`, a real source, and boot on it. See
  [ADR-0007](documentation/adr/0007-dual-transport.md)'s 2026-09-03 update for the measurement that first
  found the gap this closed.

What this mode is **not**: it is not TLS, it is not reachable by Claude Cowork (which refuses a non-TLS
endpoint), and it carries no real venue credential or database by default. It exists for testing and
debugging the HTTP transport itself — with `curl`, the MCP inspector, or a client that accepts plaintext
loopback HTTP — without standing up the composed stack to do it.

### Use it remotely

Two hostnames, same tool surface. The hosts in the table are **placeholders** (`example.com`), not a
deployment this repository publishes. **For now both use a static bearer token**, each environment with its
own value, until an OAuth provider is chosen
([ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md)'s 2026-10-29 update, #855):

| Environment | Origin | MCP resource |
|---|---|---|
| Staging | `https://mcp.staging.example.com` | `https://mcp.staging.example.com/mcp` |
| Production | `https://mcp.example.com` | `https://mcp.example.com/mcp` |

Point the client at the MCP resource and send `Authorization: Bearer <your token>` on every request. The
operator hands out each environment's token; it is never written in this repository. A call without it
returns `401` with a bare `Bearer` challenge, and `/health` answers anyone. This is temporary: the app
still supports [the OAuth mode](#the-oauth-mode-a-resource-server-for-the-remote-instance) below, and that
mode comes back once a provider exists.

Published releases only push a container image to GHCR (after the `production` approval on `release.yml`); there
is no deploy job in that workflow. To run a release on your host, use Docker or compose — see
[deployment](documentation/deployment.md) and [Run it](#run-it) above.

### The OAuth mode — a resource server for the remote instance

Everything above authenticates with **one shared secret**, `Mcp__Auth__Mode=StaticToken`, the default. The
non-loopback instance of [ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md) does not:
it is an **OAuth 2.1 resource server**, and every call to `/mcp` carries an access token Amazon Cognito
issued (gh#512, gh#517). The mode is selected by environment and the tool surface is identical under both:

```bash
Mcp__Transport=Http Mcp__Auth__Mode=OAuth \
  Mcp__OAuth__Issuer=https://cognito-idp.<region>.amazonaws.com/<poolId> \
  Mcp__OAuth__ClientIds=<connector-client-id>,<deploy-check-client-id> \
  Mcp__OAuth__ResourceUrl=https://mcp.staging.example.com/mcp \
  dotnet run --project MarqSpec.Mcp.TopstepX
```

**Exactly one mode.** `Mcp__HttpBearerToken` must be unset here, and an `Mcp__OAuth__*` key beside
`Mode=StaticToken` refuses too — both directions, at startup, naming the key. That is ADR-0021's coupling (*a
target group in front of the port ⇒ this mode, never the static token*) as a check rather than a sentence.

What the server does in this mode, in the order a connector meets it. A call with no token, or a wrong one,
gets **`401`** with `WWW-Authenticate: Bearer resource_metadata="<origin>/.well-known/oauth-protected-resource/mcp",
scope="topstepx-mcp/read"`. That document — and the bare `/.well-known/oauth-protected-resource` — answers
**unauthenticated** with `Mcp__OAuth__ResourceUrl` echoed **exactly as entered** (the connector compares it
with what the user typed, path included), the issuer under `authorization_servers`, and the scope. The
connector then discovers the issuer, runs authorization-code + PKCE, and sends the access token as a bearer.
The server verifies it against the keys discovered from `{Issuer}/.well-known/openid-configuration` — RS256,
signed, in date within 60 s, the issuer byte for byte — and then checks what a Cognito access token carries
*instead of* an audience: `token_use` is `access`, `client_id` is one of `Mcp__OAuth__ClientIds`, and the
`scope` claim carries `Mcp__OAuth__RequiredScope`. Any of those wrong is the same `401`. `/health` answers
with no credential under this mode too — the load balancer probing it has none under either scheme.

Measured on this branch with a **stub issuer** on `127.0.0.1:5077` (gh#517's Cognito pool did not exist
yet; the stub serves a discovery document and a key set generated for the run, and mints a token shaped
like Cognito's `client_credentials` access token), the server on `127.0.0.1:5299`:

```console
$ curl -i http://127.0.0.1:5299/mcp                                  # no Authorization header
HTTP/1.1 401 Unauthorized
Server: Kestrel
WWW-Authenticate: Bearer resource_metadata="http://localhost:5299/.well-known/oauth-protected-resource/mcp", scope="topstepx-mcp/read"

Unauthorized.

$ curl http://127.0.0.1:5299/.well-known/oauth-protected-resource/mcp   # still no header
{"resource":"http://localhost:5299/mcp","authorization_servers":["http://127.0.0.1:5077/stub-pool"],"scopes_supported":["topstepx-mcp/read"],"bearer_methods_supported":["header"]}

$ curl -X POST http://127.0.0.1:5299/mcp -H "Authorization: Bearer $TOKEN" ... initialize ...
HTTP/1.1 200 OK
data: {"result":{"protocolVersion":"2024-11-05", ... "serverInfo":{"name":"MarqSpec.Mcp.TopstepX", ...
```

A `list_instruments` call answered in the same run; a token from an unlisted client, an ID token
(`token_use=id`), a token without the scope, and the compose stack's `changeme-local` each got the `401`
above. The refusal log names the claim and never the token. **Nothing here has been measured against a real
Cognito pool** — the stub honours the same discovery contract, and the first real measurement is gh#517's.

**Any issuer that puts an audience in its tokens (gh#997).** Set `Mcp__OAuth__Audience` and the server checks
`aud` instead of the Cognito shape: the audience must be carried exactly (ordinal, no trailing-slash
leniency), `sub` must be present, and `token_use` is checked only when the issuer writes one.
`Mcp__OAuth__ClientIds` becomes optional (blank accepts any client, which CIMD and dynamic registration
need; a list narrows it, read from `client_id` or else `azp`), and `Mcp__OAuth__RequiredScope` defaults to
**none**, so the challenge and the metadata document name no scope for the connector to request. Startup
refuses an audience when
`Subjects`, `ClientIds` and `RequiredScope` are all empty. `Mcp__OAuth__Subjects` limits the endpoint to
listed `sub` values; set it whenever the issuer's sign-up is open. WorkOS AuthKit, the target provider:

```bash
Mcp__Transport=Http Mcp__Auth__Mode=OAuth \
  Mcp__OAuth__Issuer=https://<project>.authkit.app \
  Mcp__OAuth__Audience=https://mcp.example.com/mcp \
  Mcp__OAuth__ResourceUrl=https://mcp.example.com/mcp \
  Mcp__OAuth__Subjects=<your WorkOS user id, user_…> \
  dotnet run --project MarqSpec.Mcp.TopstepX
```

Keycloak (`Issuer=https://<host>/realms/<realm>`, an audience mapper adding the resource URL), Auth0 (the
tenant root, trailing slash kept) and Entra ID (scope under `scp`) fit the same keys.
`Mcp__OAuth__MetadataUrl` points discovery at an RFC 8414 `oauth-authorization-server` document for an issuer
that has no OpenID discovery.

**Moving clients over: `Mcp__Auth__Mode=OAuthWithStaticToken`.** Both credentials, asked for by name: a
request carrying exactly `Mcp__HttpBearerToken` is admitted (fixed-time compare, logged as
`auth.method=static_token`,
the token never), and anything else goes through OAuth and is refused with the OAuth challenge. That
challenge is also what a bad static token gets, so a client that expected a bare `Bearer` 401 (Trader
Jon's) is steered into OAuth discovery. The mode is for staging first; production stays `StaticToken`
until a separate ADR. Startup
requires both halves complete. It keeps the shared secret's exposure while it runs; switch to `OAuth` when
nothing depends on the token.

**Telemetry is off here, and everywhere, until you name a collector.** Set `Otel__Endpoint` — a collector's
`http://host:4317` for OTLP over gRPC, or its `:4318` with `Otel__Protocol=http` — and this server exports
traces, metrics and logs over OTLP: a span per `tools/call` tagged `mcp.method.name`, the Npgsql and
HttpClient calls beneath it, ASP.NET Core's requests, the runtime's meters, and every existing log line
stamped with the trace id that ties them together. `Otel__Headers` carries a backend token in OTLP's
`key=value` form when the collector wants one; `Otel__ServiceName` names the process (`marqspec-mcp-topstepx`
by default). **Leave `Otel__Endpoint` unset and nothing is registered at all** — no exporter, no background
thread, no warning about a collector that is not there — which is why a stdio session on a laptop, where no
collector exists, is unchanged by any of this. There is **no console exporter under either transport**, on
purpose and behind no flag: under stdio stdout is the protocol frame, and telemetry written there breaks the
handshake rather than the trace. See
[ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md); the local `grafana/otel-lgtm` stack that
receives it is one `.env` line and a compose profile away — see
["See what it is doing"](#see-what-it-is-doing) below.

**Two credential facts that are not guessable from the field names**, and both of which cost real debugging
time in the sibling repo:

- `ProjectX__ApiKey` is your **username**. `ProjectX__ApiSecret` is your **API key**. Putting the API key in
  both authenticates as a user who does not exist, and fails with a bare "Unknown error" on an HTTP 200.
- `ProjectX__DataTier` is **required in the application**, and is `Simulated` or `Live`. The wrong tier
  returns an **empty** universe rather than an error — practice credentials asking for the live tier see
  zero contracts, and the failure surfaces far away as "no contract matches ES". The compose stack is the
  exception: it defaults `Simulated`, the same local convenience as `Mcp__HttpBearerToken:-changeme-local`,
  so `docker compose up` with credentials and no tier does not fail startup.

Two hosting knobs behind this transport, both configuration only (gh#515): `Logging__Console__FormatterName=json`
switches the console to one JSON object per line, which helps log aggregation behind Docker or a reverse
proxy. Railway is the exception: it shows that JSON's `Message` as blank, so its template uses single-line
`simple` (gh#873, [deployment.md](documentation/deployment.md#railway-gh758)).
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` makes `HttpContext.Connection.RemoteIpAddress` the caller's own
address when a trusted reverse proxy forwards `X-Forwarded-For` — use it only when that proxy is the sole
path to the server ([ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md)).

### See what it is doing

`docker compose up` never starts a collector, and telemetry stays off exactly as described above. To point
this server at a **local** one, both in one `.env`:

```bash
Otel__Endpoint=http://lgtm:4317
```

```bash
docker compose --profile observability up -d
```

That brings up one more container, `lgtm` — [`grafana/otel-lgtm`](https://github.com/grafana/docker-otel-lgtm),
one image carrying an OTLP collector plus Loki, Tempo, Prometheus and Grafana with the datasources pre-wired
([ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md) decision 5, gh#535). It is
**profile-gated and off by default**: plain `docker compose up` never starts it, and the `server` carries no
`depends_on` on it either way, so the server starts identically whether `lgtm` exists or not. Only Grafana is
published, and only to loopback — `docker port <lgtm container>` names one line, `127.0.0.1:3000`. The
collector's OTLP ports, Tempo's query API and Prometheus are reachable only from the `server` container, over
the compose network, by the service name `lgtm`.

Open <http://localhost:3000>. The image ships two ways in unconfigured: a built-in `admin` / `admin` login, and
an anonymous session that needs no login at all — and that anonymous session is **Admin**, not a lesser role
(`GF_AUTH_ANONYMOUS_ENABLED=true`, `GF_AUTH_ANONYMOUS_ORG_ROLE=Admin`, read from `/otel-lgtm/run-grafana.sh` in
the image). Both are upstream defaults, not a bar lowered here, but together they mean **changing
`GF_SECURITY_ADMIN_PASSWORD` alone does not lock this port down**: a visitor who never logs in already has
Admin — measured below, every API call in "Trace → log click-through" ran with no `Authorization` header at
all and none were refused. Set `GF_AUTH_ANONYMOUS_ENABLED=false` in `.env` to close that door; change the
password too, since it is still the one login the image ships. The loopback bind is what makes the shipped
defaults tolerable meanwhile, the same posture as `POSTGRES_PASSWORD` and `Mcp__HttpBearerToken` above.

The one checked-in dashboard, **MarqSpec.Mcp.TopstepX**, is provisioned automatically from
[`observability/grafana/dashboards/mcp-server.json`](observability/grafana/dashboards/mcp-server.json) — bind
mounted read-only, so editing the file and recreating `lgtm` is how it changes. Every panel on it, save one,
reads an instrument the .NET SDK's `Experimental.ModelContextProtocol` source, ASP.NET Core, HttpClient or the
.NET runtime emits on their own (gh#536 is this repository's own meters and spans, out of scope here); the
dashboard's own text panel says which instrument backs which panel and what breaks it on an SDK bump — read
that before trusting a panel that has gone empty. The one exception, **Npgsql query duration**, reads Npgsql's
own meter — `db.client.operation.duration` (`Npgsql.MeterProviderBuilderExtensions.AddNpgsqlInstrumentation`,
subscribed by `ConfigureTelemetry` in `Program.cs`), whose Prometheus translation is
`db_client_operation_duration_seconds`. Measured against a real container (gh#553): after one store-reading
tool call, `db_client_operation_duration_seconds_count{service_name="marqspec-mcp-topstepx",
db_system_name="postgresql"}` read a non-zero count. It carries the same SDK-owned-instrument caveat as the
panels above it — on Npgsql rather than `ModelContextProtocol.Core` — not a second, independent instability
built on a metric Tempo derives from spans.

**Trace → log click-through** needs no dashboard of its own: this image provisions Loki's `trace_id` field as
a Tempo-linked derived field out of the box, so any log line opened in Grafana Explore is already a link to
its trace. Tempo's and Loki's own ports (3200, 3100) are **not published** — only Grafana's 3000 is — so
reproducing the click-through from the host goes through Grafana's own datasource proxy instead, the same path
the UI's Explore view uses. Verified on gh#553, from the host, with only the profile up: one `tools/call`
produced a span in Tempo and, in the same second, a log line in Loki carrying the identical id:

```bash
# Tempo, via Grafana's proxy (datasource uid "tempo"): search for a span, note its traceID
curl -s -G http://localhost:3000/api/datasources/proxy/uid/tempo/api/search \
  --data-urlencode 'q={span.mcp.method.name="tools/call"}'

# Loki, via Grafana's proxy (datasource uid "loki"): the same trace id, as the app's own scope field
curl -s -G http://localhost:3000/api/datasources/proxy/uid/loki/loki/api/v1/query_range \
  --data-urlencode 'query={service_name="marqspec-mcp-topstepx"} | TraceId="<trace id from above>"' \
  --data-urlencode "start=$(( ($(date +%s) - 3600) * 1000000000 ))" \
  --data-urlencode "end=$(( $(date +%s) * 1000000000 ))"
```

Neither call above needs `-u`/`Authorization` against the image's own defaults — see the anonymous-Admin note
above; add `-u admin:$GF_SECURITY_ADMIN_PASSWORD` once `GF_AUTH_ANONYMOUS_ENABLED=false` is set. Tear down
with `docker compose --profile observability down`; add `-v` only if you also want to discard Postgres's
volume, which the profile has nothing to do with.

Full configuration catalogue: [`.env.example`](.env.example). Real secrets are never committed; this repository
is public.

## Operator verbs

The same image is also a command line. Pass a verb as the first argument and the process does that one thing
and exits instead of serving — no transport is started, no MCP client is involved:

```bash
docker compose run --rm server rebuild-indicators
docker compose run --rm server reselect-bars MES 2026-06-01T00:00:00Z 2026-07-01T00:00:00Z
docker compose run --rm server export-tape
docker compose run --rm server import-tape 2026-10-01
```

**Each verb reports only through the log.** Under stdio, stdout carries the protocol, so none of them prints
a result to the console; the numbers arrive as log lines. Each disposes the host before returning, because
the console logger writes from a queue and the OTLP exporter batches on a timer — without that the **last**
lines, the summary among them, are exactly the ones a process exit drops.

### `rebuild-indicators [symbol]`

Replays the indicator projection over the bars already stored — every series, or only those of one symbol.
**It reaches no venue at all**: every value is reproducible from the bars ([ADR-0006](documentation/adr/0006-indicators-as-projections.md)),
so this is a recomputation, not a fetch. It is transactional per series, and it is the remedy for the things a
read cannot heal on its own — a corrected arithmetic, whose `(Indicator, Period)` pairs are all still present
so no read will recompute them, and the stale values a concurrent backfill can leave behind (`R-2.5`,
`R-2.11`).

It **does not migrate the store**, and it **always exits 0**: the counts are in the log and there is no
failure code to read. It writes only `IndicatorValues`; no bar and no provenance is touched.

### `reselect-bars <symbol> <fromUtc> <toUtc>`

**The one thing in this server that rewrites an attributed bar.** A read never does — it fills what the store
lacks and keeps the contract a bucket already carries, which is what makes a warm read cheap and stops a seam
appearing inside a day ([ADR-0020](documentation/adr/0020-historical-contract-selection.md) §5). So a window
filled before that policy — every bar stamped with the venue's own pick, however thin that contract's series
was — stays wrong until an operator decides to fix it. This is that decision, bounded by a window they name
(`R-1.15`).

**What it re-decides.** Every resolution series the store holds for the instrument inside the window, each
one on its own. The window is **widened to the whole trade dates it intersects, and never narrowed** — a day
decided from part of its volume and rewritten in part would leave two contracts inside one day — so a series
the store holds only in the widened part is re-decided too. Both windows are logged. Each of the cycle's
listed candidates is then paged over the window and the contract with the most volume on a trade date keeps
that date, ties going to the nearer expiry; **nothing is pinned**, which is the whole difference from a read.
A cold window therefore costs about **K×** the venue requests one contract's would, K being the product's
candidate depth.

**What it deletes, and why.** Buckets inside the window that another contract held and the new winner does
not restate — those rows are that contract losing a day it did not carry. Buckets carrying **no** contract
at all are deleted on the same rule and counted **apart**, because folding the two together would report a
contract as having lost buckets it never held. And every `BarCoverage` claim **overlapping a trade date that
actually received a winner** goes, for every contract: a settled "this range was empty" memo never expires and
can reach into a re-decided day from outside it, and left standing it would suppress the next read of a day
whose decision has just been overturned. A slice nobody could decide leaves its claims standing — sweeping the
whole effective window would open holes a later warm read refills under degradation. Losing a claim outside a
winner's session costs one re-ask. The indicators are re-projected in the same
transaction — including on a run that only deleted, or values would stand over bars that no longer exist. That
reach is **the pairs the catalogue currently computes**, which is the projection's own scope and not a
narrowing added here: a value under an `(Indicator, Period)` pair the catalogue was later reconfigured away
from is not walked, and survives the delete (gh#571).

**What it logs.** One line per resolution series — bars revised, removed, unattributed rows removed, trade
dates changed, dates decided by a tie, coverage claims dropped, venue requests — and a closing summary naming
the window asked for beside the whole trade dates re-decided, carrying the same counters **except the coverage
claims, which appear per series only**, plus the series and slices it skipped — a *slice* being a stretch the
cycle lists no candidate for, left alone rather than fetched from the venue's front. Two cases are `Warning`
instead: a series whose widened
window is wider than one pass will enumerate is **skipped rather than trimmed**, naming both windows and the
cap; and a run that finds **no stored series** in the window says so loudly and prints no summary, because
"0 revised, 0 removed" is what an already-correct window reports and also what a mistyped year reports.

**It migrates the store first**, where `rebuild-indicators` skips migration entirely, and the difference is
that this verb writes: rewriting provenance through a schema this build has not applied is a write nobody can
reproduce.

| Exit | Meaning |
|---:|---|
| `0` | The run finished. The log lines say by how much. |
| `2` | The command line was refused **before anything touched the store** — a missing or extra argument, a symbol this server does not serve, an instant that is not ISO-8601, an empty or inverted window, or one ending past the calendar's horizon. The message names the argument and the rule. Nothing was written. |
| `3` | **The run stopped.** The store was unreachable or its migration dropped the connection, or the plan degraded for a whole window — the venue lists no contracts, its front does not read against the product's cycle, or the instrument is not served (*not reachable through the verb — the parse refuses it first, at `2`*). |

`Store__Required=true` is still exit `3`. The verb logs the cannot-run line and returns that code.

**Exit 3 does not mean nothing was rewritten.** The run commits one unit of work per resolution series, so a
degradation on the second series exits 3 with the first already committed, and the migration itself can stop
partway. The per-series log lines are what say how far it got. Anything the verb has no story for — a
contention, a cancellation, a bug — arrives as an unhandled fault with its stack rather than as a tidy code,
on the same rule that makes a missing number missing here rather than a default.

Two limits worth knowing before a long window: "too wide" is **not** refused before the store is touched, because
the cap is per resolution and the verb takes none — the resolutions are whatever the store holds, so it is a
`Warning` after the migration ran rather than a refusal before it. And a window entirely in the future is
accepted; it finds no stored series and says so.

### `export-tape [yyyy-MM-dd]` and `import-tape [yyyy-MM-dd]`

Copies recorded tape to a directory, and puts a verified copy back (`R-10`, gh#755). The optional day is
exact `yyyy-MM-dd`. With no day, export walks every UTC day the store still holds and import walks every
manifest. Neither verb reads `TapeExport__Enabled`.

Files are gzip CSV and Parquet under `TapeExport__Path` (default `/data/tape-exports`), one pair per
contract per day for trades and coverage. That path is a **mounted volume**; the process does not
create the volume. `TapeExport__Format` is `csv.gz+parquet`. A UTC day is copied only after it has
ended, and only when the manifest sha256 and row counts match. Local rows are not deleted.
Drive (`TapeExport__Drive__FolderId` and a service-account JSON or path) is a second copy and is off
when those are empty; a repeat replaces the file, and a failed upload leaves the local copy.
The export does not delete rows. ADR-0027 deletes a UTC day of `Trades` only after an `uploaded`
trades receipt for that day and contract (`TapeRetention__Days`, default 90, gh#763). No receipt
means no delete. `Retention__*` is not a key. Import inserts with
`ON CONFLICT DO NOTHING` and inserts nothing for a day that fails verification. Loading the files
with DuckDB or pandas is [documentation/tape-export-reload.md](documentation/tape-export-reload.md).

| Exit | Meaning |
|---:|---|
| `0` | Every day the pass touched verified. |
| `1` | At least one day failed verification or was refused on import. |
| `2` | The day argument is not exact `yyyy-MM-dd`. |
| `3` | The store could not be migrated. |

`Store__Required=true` is still exit `3` for both verbs. Each logs the cannot-run line and returns
that code.

The full environment contract, including the names gh#758 must use, is in
[`documentation/deployment.md`](documentation/deployment.md#config-contract-for-758).

---

## For AI agents & new readers — start here

Two entry points, in this order:

1. **[`AGENTS.md`](AGENTS.md)** — the rules every agent follows (imported by `CLAUDE.md`, so it loads itself).
   It routes you to the Coding or QA contract beside the project you are editing.
2. **[`documentation/README.md`](documentation/README.md)** — the map of the documentation layer: what each
   document is, when to open it, and what it costs to read. **Go through the map; do not sweep the folder.**

## Where to find things

| Path | What's there |
|---|---|
| [`documentation/`](documentation/) | All specs and design docs — the [PRD](documentation/prd.md) (`R-#`), [architecture](documentation/architecture.md), [data dictionary](documentation/data-dictionary.md), the [tool catalogue](documentation/mcp-tool-catalog.md), [ADRs](documentation/adr/), and the [`wiki/`](documentation/wiki/) companion knowledge base (vendor-API and market-session reference; not read by the product) |
| `MarqSpec.Mcp.TopstepX/` | The MCP host — tool registration, both transports, the composition root, and the cache-aside services |
| `MarqSpec.Mcp.TopstepX.Domain/` | The pure layer — bars, indicators, the session calendar, gap detection, key levels. **References nothing** |
| `MarqSpec.Mcp.TopstepX.Data/` | EF Core entities, the `DbContext`, and the migrations |
| `scripts/` | The CI gates and the claim helper. Each opens with why it exists |
| [`documentation/AGENT-MEMORY.md`](documentation/AGENT-MEMORY.md) | Agents' catch-all — practices and cross-agent notes with no formal home |

## What it exposes

**Numeric-only** — every field an agent receives is a number, a timestamp or an enum name, so no
vendor free text reaches the model ([ADR-0008](documentation/adr/0008-numeric-only-tool-payloads.md)).
Order tools are off unless `Trading__Enabled` is true, and then only for practice account names
([ADR-0024](documentation/adr/0024-gated-trading-actions-practice-v1.md)). Full
signatures: [the tool catalogue](documentation/mcp-tool-catalog.md).

| Group | Tools |
|---|---|
| Reference & session | `list_instruments` · `search_contracts` · `get_market_session` |
| Market data | `get_quote` · `get_bars` · `get_latest_bars` · `get_session_bars` · `get_latest_session_bars` · `get_indicators` · `get_indicator_at` · `get_session_indicators` · `get_session_indicator_at` · `get_key_levels` · `get_footprint` · `get_volume_profile` · `get_contract_roll` |
| Account (read) | `list_accounts` · `get_positions` · `get_orders` · `get_trades` |
| Composed | `get_market_snapshot` — bars, indicators, levels and session state in one call |
| Observations | `record_observation` · `search_observations` — writes to *this* database, never the venue |
| Orders (off unless enabled) | `place_order` · `modify_order` · `cancel_order` · `close_position` · `partial_close_position` — practice accounts only, through the risk gate ([ADR-0024](documentation/adr/0024-gated-trading-actions-practice-v1.md)) |

`Trading__Enabled` defaults to false. The five order tools are registered only when that flag is true at
process start, so listing them needs a restart. A reload does change, without a restart,
`Trading__Enabled` (a call then refuses), `Trading__KillSwitch`, `Trading__KillSwitchFile`,
`Trading__DeniedSymbols`, `Trading__AllowedAccountIds`, `Trading__MaxContractsPerOrder` and
`Trading__MaxContractsPerDay`. A reload into a configuration that fails validation refuses the call and does
not keep the last good values.

`get_quote` is registered only when `MarketData__GetQuoteEnabled` is on. The code default
is off. The Railway server sets it on and keeps `MarketData__RecordLatestQuotes` false.
The recorder sets `MarketData__RecordLatestQuotes` on and does not list the tool. The call
reads the latest stored bid and ask. It does not open a market hub. ProjectX publishes no
REST quote endpoint; live bid/ask is SignalR-only, and the recorder is what writes the row.
The HTTP
transport can opt in to recording the trade tape (`MarketData__RecordTape`), which is prints and volume, not
quotes. Whenever the venue client is configured, the process keeps the held TopstepX session fresh with
`POST /api/Auth/validate` and does not call `loginKey` on a timer. That renewal is not tied to the recorder.
A session conflict latches login closed and stops further validate calls. A recovery `loginKey`, used
when the held bearer is dead, disconnects whatever session is live on the account — including the
trading platform — and a failed recovery waits before it tries again. With the switch off, two
replicas kick each other about once per 54-minute cycle (gh#772). A drop that is not a
conflict stops the recorder without closing login for REST tools. Recorded tape is also copied to
`TapeExport__Path` (default `/data/tape-exports` on a mounted volume) as gzip CSV and Parquet, one pair
of files per contract per day. The copy does not delete the rows in Postgres (`R-10`, gh#755). Drive is
off unless `TapeExport__Drive__FolderId` and a service account are set. A tool called `get_quote` that
returned a bar close would be a lie an agent trades on.

## How the cache works

The interesting part, and the reason this is not just a thin proxy:

1. Read the stored bars for the window.
2. Ask the [session calendar](MarqSpec.Mcp.TopstepX.Domain/MarketData/BarSessionCalendar.cs) which buckets the
   venue was *expected* to publish — excluding weekends, the daily maintenance window, session boundaries and
   declared holidays.
3. Diff. **Nothing missing means zero API calls.**
4. Fetch only the missing ranges, paged at the gateway's 1000-bar cap.
5. Drop still-forming bars, upsert on the composite key, and project indicators for the affected buckets in the
   same transaction. A bucket that already records the contract that produced it is **never rewritten** by a
   read; re-deciding a stored window is [`reselect-bars`](#reselect-bars-symbol-fromutc-toutc)' job, and it is
   the only thing here that does.
6. Record ranges the venue answered *empty*, so a real data hole is not re-requested on every call.

Step 2 is what makes it terminate. Without it, "no bar at 03:00 on Sunday" and "a bar we are missing" are the
same observation, and the cache asks the vendor for the weekend forever.

## Related projects

- [`MarqSpec.Client.ProjectX`](https://github.com/adammarquette/MarqSpec.Client.ProjectX) — the gateway client
  this consumes as a NuGet package ([ADR-0003](documentation/adr/0003-client-as-package.md)).
- [`MarqSpec.Repo.Template`](https://github.com/adammarquette/MarqSpec.Repo.Template) — the scaffolding
  conventions this repo follows.

## Contributing

[`CONTRIBUTING.md`](CONTRIBUTING.md) — branching, claiming, commits, and the Definition of Done. Work is
issue-first and tracked on the [project board](https://github.com/users/adammarquette/projects/5).

## License

MIT. See [`LICENSE`](LICENSE).

## Notice

See [`NOTICE`](NOTICE). Not affiliated with, endorsed by, or sponsored by ProjectX, TopstepX or Topstep.
Trademarks belong to their owners and are used only to identify what is being integrated with.

---

*Built AI-first: the documentation and the issue tracker are the source, and the C# is written against them.*
