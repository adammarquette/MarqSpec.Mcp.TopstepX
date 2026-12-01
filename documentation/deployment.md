# Deployment

**Deployment is Docker-based.** This repository ships a container image built from the root
[`Dockerfile`](../Dockerfile). CI exercises that build on every pull request; a published GitHub release
pushes the same image to GHCR ([ADR-0001](adr/0001-tag-driven-versioning.md)). Nothing in this repository
provisions a cloud account or runs `cdk deploy`.

The AWS CDK application under `infra/` and the GitHub Actions jobs that assumed OIDC roles into AWS were
removed (gh#509, gh#520, gh#522–#525, gh#678, gh#682). [ADR-0023](adr/0023-aws-deployment-topology.md)
records that history and is **superseded** for where the server runs; the product shape in
[ADR-0021](adr/0021-a-non-loopback-instance-is-supported.md) still applies when you expose the HTTP
transport beyond loopback.

## Local stack (development)

The default path is [`docker-compose.yml`](../docker-compose.yml) with optional
[`docker-compose.dev.yml`](../docker-compose.dev.yml). Copy [`.env.example`](../.env.example) to `.env`,
provide ProjectX credentials and (for HTTPS on `:8443`) a host-trusted certificate as described in the
[README](../README.md#run-it).

```bash
docker compose up -d
```

Postgres uses the Timescale image declared in compose; the server container runs the image this
repository builds.

## Published image (staging / production)

After a release, pull from GHCR using the tag that matches the release (without the leading `v` on the
image tag — see [ADR-0001](adr/0001-tag-driven-versioning.md)) or pin by digest from the release workflow
output.

Resolve the image reference the same way CI and release do:

```bash
./scripts/image-reference.sh
```

Run the container with the environment variables your deployment needs — auth mode, connection string,
ProjectX tier, TLS material, optional OTLP endpoint — as documented in the README and
[architecture](architecture.md). Use the same [`Dockerfile`](../Dockerfile) entrypoint and layout CI
builds; do not substitute a different Postgres major or strip Timescale if you expect parity with tests
([ADR-0004](adr/0004-one-postgres-timescale-pgvector.md)).

For a multi-container layout, start from compose: replace build contexts with `image:` pointing at the
GHCR reference, set secrets through your orchestrator's mechanism instead of a tracked `.env`, and keep
the server behind TLS when the instance is reachable off the machine
([ADR-0021](adr/0021-a-non-loopback-instance-is-supported.md)).

## Railway (gh#758)

Railway is the deploy target. [`.railway/railway.ts`](../.railway/railway.ts), Railway's Infrastructure-as-Code
file, keeps it **swappable**: the legacy `railway.json` / `railway.toml` is deprecated and unread after
2026-12-01. The template uses compose's image and key **names**. It does not copy compose's values; the
differences are listed below, and any key it omits takes the code default. The decision is drafted as
[ADR-0025](adr/0025-railway-as-the-deploy-target.md) (Proposed). Nothing here runs `railway config apply`.

**Checks.** `railway-template` ([`check-railway-template.sh`](../scripts/check-railway-template.sh)) compiles
the file against the pinned SDK (`scripts/railway/`, Dependabot-tracked). It then evaluates it offline for
`staging`, `production`, `dev` and an arbitrary name, so a branch on `ctx.environment` cannot hide anything.
[`evaluate-template.mjs`](../scripts/railway/evaluate-template.mjs) lists every rule, and `recorder-private`
is a named check of its own.

The selftest mutates the file to exercise the rules; it prints its case count, and it is not one case per
rule. The **required** `no-order-path` job also refuses any `Trading__Enabled` line in `.railway/` that is
not exactly the literal `"false"`: no ternary, variable or fallback.

Before a plan, run `--mode deployable`. That mode refuses the `REPLACE_WITH_RELEASE_TAG` sentinel and
requires `X.Y.Z@sha256:<digest>`. The SDK labels IaC experimental, so expect DSL churn; the CLI must be
≥ 5.42.1.

**Services.** All are image-sourced; Railway never builds this repository.

| Service | Image | Role |
|---|---|---|
| `postgres` | `timescale/timescaledb-ha:pg17@sha256:cae37881…` (ADR-0004), digest-pinned | `PGDATA=/home/postgres/pgdata/data`; no domain, no TCP proxy. **Volume in production only** (below) |
| `server` | `SERVER_IMAGE`: GHCR `X.Y.Z` (no prerelease) and `@sha256:`, auto-updates off | public MCP endpoint, **StaticToken** on `MCP_HTTP_BEARER_TOKEN` in every environment (ADR-0021 exception, temporary), `RecordTape=false`, `RecordLatestQuotes=false`, `GetQuoteEnabled=true` |
| `recorder` | the **same** `SERVER_IMAGE`; the check rejects a mismatch, since both migrate | `RecordTape=true`, `RecordLatestQuotes=true`, StaticToken, no `Mcp__OAuth__*`, one replica, no domain or proxy |

### Promoting latest quotes (gh#351)

The recorder writes latest quotes. `MarketData__RecordLatestQuotes` there is the literal
`true`. The server lists `get_quote`. `MarketData__GetQuoteEnabled` there is the literal
`true`, and `RecordLatestQuotes` is the literal `false`, so the server does not open a
hub. The recorder does not set `GetQuoteEnabled`, so it does not list the tool. Each of
the server's `GetQuoteEnabled`, the recorder's `RecordLatestQuotes`, and the recorder's
`GetQuoteEnabled` must be the literal `true`, the literal `false`, or absent. `True`, a
padded `true`, and a shared or variable reference are rejected (`quote-switch`). The
server write switch is only the literal `false` (`server-records-quotes`). The tool and
the recorder's write switch are on together or off together. Compose and the code
defaults stay off. Staging and production share this file (ADR-0016).

**Load.** The recorder adds one price subscription per front contract on the single
TopstepX session it already holds, beside the trade subscriptions. Quotes tick more
often than trades, so the hub carries more messages, and the recorder writes at most
one `LatestQuotes` batch per second. A refused subscribe backs off that contract only
and does not stop the tape. Watch `get_recorder_health` first: `hubReconnects` and
`lastTickAgeSeconds` are the signal until a telemetry backend exists. Production sets
no OTLP endpoint ([architecture](architecture.md), [ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md)),
so the `mcp.quote.writes`, `mcp.quote.failures` and `mcp.quote.reads` counters go
nowhere today. Postgres write load is that one batch a second. `LatestQuotes` is not
a tape and it is not pruned.

**Migration.** The Postgres service config does not change. The `LatestQuotes` table
comes from migration `20261101034408_AddLatestQuotes`, which landed with gh#911.
`LastAt`, `VolumeAt` and `TradeDate` are added by `20261102060628_AddLatestQuoteFieldTimes`
(gh#983). Both
processes apply migrations at startup (`MigrateAsync`, called from `Program` before the
host listens). The promoted image must contain that migration and the reader. An older
image ignores the new switches and does not create the table.

**Rollback.** Set the recorder's `MarketData__RecordLatestQuotes` and the server's
`MarketData__GetQuoteEnabled` to the literal `false` together in this file. Apply to
staging, then promote. The tie rejects flipping just one. A dashboard-only edit is
overwritten the next time staging or production applies this file.

`Deployment__ImageDigest` is derived from `SERVER_IMAGE`, never typed separately, and `/health` reports
it as `digest`. `version` is the informational version stamped into that image at build
(`MinVerVersionOverride`, the release tag). `Deployment__Version` is set to the same tag. Startup logs
one warning when that value is set and differs from the stamp, and logs nothing when they match (gh#867).
[`check-deployment.sh`](../scripts/check-deployment.sh) `<url> X.Y.Z` passes when that stamp is the tag.

**Production and staging keep the Postgres data; other environments are disposable.**
- `production` and `staging` each require exactly one volume (`postgres-data`, at
  `/home/postgres/pgdata`). Staging's was added on 2026-10-29 (gh#846) so its recorded tape is
  meant to survive deploys and Postgres restarts; the first staging deploy after gh#846 checks that.
  Backups and the tape export stay production-only.
- Volume sizes match what Railway holds: production `postgres-data` is 51200 MB (grown outside the
  template), staging is 10240 MB. Shrinking a volume is destructive, so never lower either (gh#975).
- A volume is a paid resource: Railway bills the storage actually used, $0.15 per GB per month
  ([pricing](https://docs.railway.com/reference/pricing/plans)), so a full 10 GiB costs about $1.50 a month.
- `dev` and PR sandboxes have **no volume, no backups and no tape export**; every redeploy starts empty.
- `[pg-volume]` enforces all three directions: production has exactly one, staging has exactly one, and
  every other environment has none. The template does not set `TapeRetention__Days`. The
  reserved-name check matches keys that start with `Retention__` and does not match this key.
  The code default of 90 applies where the key is absent (gh#763, ADR-0027).
- An apply redeploys postgres only when postgres's own config changes (gh#844). Until gh#844 the template
  stated Railway's default restart policy, which Railway stores as null, so every plan re-applied it and
  every apply redeployed (and, before the volume, emptied) staging's Postgres; `[no-default-drift]` now
  rejects that.
- The volume states its region, `us-east4-eqdc4a` (gh#850). Railway stores a region on a volume when it is
  first attached; left unstated, every plan then tried `us-east4-eqdc4a -> null`, which the apply gate
  refuses as destructive (run 40975564814). `[pg-volume]` requires the stated region on every volume, and
  production's volume is created in the same one. Never add `--confirm-destructive` to clear a diff like this:
  changing a volume's region can move or wipe its data.

**Tape export (gh#755, contract from PR #765): deferred.** `TapeExport__Enabled` is the literal `"false"` in every
environment, and no service has an export volume or `RAILWAY_RUN_UID`. Production turns it on only when both are
true: the deployed image contains #765, and the image chowns the mount and drops to uid 64198 at startup (#767,
[the entrypoint](#recorded-tape-on-a-persistent-host-gh755)). With that entrypoint, `RAILWAY_RUN_UID=0` on the
recorder only starts the wrapper as root; the .NET process itself runs as 64198. The key names are provisional
until #765 merges.
- When it is enabled: the production recorder only gets **one** volume (`tape-exports`), mounted at `/data`, and
  `TapeExport__Enabled=true`, Schedule `06:00` (UTC, HH:mm), Path `/data/tape-exports`, Format `csv.gz+parquet`.
  Drive upload is optional. Prefer `TapeExport__Drive__ServiceAccountJsonPath` (absolute) to a key file. The inline
  `TapeExport__Drive__ServiceAccountJson` is visible to anyone who can inspect the container. If it is used anyway,
  it may only be `ctx.shared.TAPE_EXPORT_DRIVE_SERVICE_ACCOUNT_JSON`, and the check prints a `drive-json-inline`
  warning. The Drive scope is `drive.file`, so `TapeExport__Drive__FolderId` must be a folder the service account
  itself created; a folder shared with it is not reachable.
- **Where the Drive key file lives on Railway (when enabled).** Railway has no secret-file mount and allows **one
  volume per service**, so the recorder's single volume is mounted at `/data`. It holds the exports at
  `TapeExport__Path=/data/tape-exports`, and, outside them so it can never be swept into an export, the key at
  `TapeExport__Drive__ServiceAccountJsonPath=/data/keys/drive-sa.json`. The file is mode `0400` and its directory
  `0700`, both owned by `64198:64198`. It is placed once over `railway ssh` from stdin, never through a variable
  or the repo, and it persists on the volume; rotation replaces it the same way. The check requires exactly these
  paths once the export is unblocked; until `EXPORT_UNBLOCKED` is flipped it fails any export-on setup, including any volume on the
  recorder (`[export-blocked]`, flipped by `EXPORT_UNBLOCKED` in `evaluate-template.mjs`).
- **Preparing `/data` as root (a manual fix; the image entrypoint does its own, non-recursive version).** uid 64198 owns everything under
  `/data`, so it can plant a symlink (`/data/keys/drive-sa.json -> /etc/shadow`), and a root `chmod` follows
  symlinks. Never run `chmod` or `chmod -R` as root on those paths. `chown -R` is fine: it does not follow
  symlinks below the top level, and `-h` covers the top. Set modes with `find`, which matches only real files and
  directories and never follows links:

  ```sh
  find /data -type l -print -delete         # refuse symlinks outright, first
  chown -R 64198:64198 /data                 # -R defaults to -P: never traverses a link
  find /data/keys -type d -exec chmod 0700 {} +
  find /data/keys -type f -exec chmod 0400 {} +
  ```

  Run it while no uid-64198 process is running, as the entrypoint does before it drops privileges, so nothing
  can swap a file for a link between `find` and `chmod`.
- The export worker (PR #765 at a186a62) runs only on `TapeExport__Schedule`, while it holds the recorder lease,
  with no pass at startup. Export therefore stays with the recorder, even across a two-recorder overlap.
- Trading keys: only `TradingExecutionOptions`' seven names are allowed. `MaxContractsPerOrder` is 1..5 and
  `MaxContractsPerDay` 1..50; these are the code defaults, deliberately tighter than its `[Range]`. Values may not
  carry leading or trailing whitespace, `POSTGRES_HOST_AUTH_METHOD=trust` is refused in any spelling, and
  `Store__StartupWaitSeconds` must be plain decimal digits.
- The check already enforces that shape: only the seven contract names; Format `csv.gz+parquet`; absolute Path and
  JsonPath; Schedule HH:mm; Drive JSON a shared reference only; at most one exporter or export volume, and it is the
  recorder; in production, export on means the whole shape at once; outside production, off with no Drive keys.

**One server replica, one region (gh#772, gh#774).** Adam ruled out two replicas trading one account.
The gate holds a session advisory lock per account. During a Railway redeploy the new container
refuses trading writes until the old one exits. That overlap is safe: the new process does not send.
The template check (`[single-server]`, gh#774) still
requires `server` to state exactly one replica (`numReplicas: 1`), in every environment, with no
multi-region config. That check is defence in depth beside the lock. SDK 3.16.0 expresses scale only as
`replicas` / `regions`, which compile to
`deploy.numReplicas` / `deploy.multiRegionConfig`. It has no autoscaling field, so there is none to pin. A replica
count or region changed in the dashboard after a deploy is invisible to CI.

**Variable names are checked the way .NET reads them (r3).** .NET configuration keys are case-insensitive and
treat `:` like `__`, but env names on Linux are case-sensitive, so `TRADING__ENABLED=true` beside
`Trading__Enabled=false` would be two Railway variables and one app key. The template check
(`[key-normalization]`) refuses any key containing `:`, any two keys that collide after normalising (including a
`DOTNET_`/`ASPNETCORE_` prefix), and any spelling of a known key other than the exact one. `no-order-path` also
refuses case, colon and computed variants of `Trading__Enabled` in `.railway/`. Railway's docs do not define the
allowed variable-name characters; a Railway forum answer reports that a `:` in a name breaks builds, and nothing
documents case folding. So treat both as unsupported; the check refuses them regardless.

**Volume permissions (production, staging).** Railway mounts volumes root-owned, while the image runs
as `postgres` (uid 1000) and Postgres refuses to run as root. The template therefore:
- sets `RAILWAY_RUN_UID=0` (Railway's documented remedy for non-root images);
- puts `PGDATA` one level below the mount.

Started as root, the image's `docker-entrypoint.sh` creates `PGDATA`, chowns it to `postgres`, and re-execs
itself with `gosu postgres` before `initdb`. Without a volume the same path is image storage that `postgres`
already owns.

This is read from the entrypoint and Railway's docs and is **not yet observed**. Staging now has the same
volume, so the first staging deploy after gh#846 checks it (`initdb`, then one restart with the data intact)
before any production deploy. Production deploys stay manual and need Adam's approval.

**Differences from compose, deliberately:**
- **Ports:** only `ASPNETCORE_HTTP_PORTS=8080`. `ASPNETCORE_URLS` and `ASPNETCORE_HTTPS_PORTS` are rejected
  because TLS is at Railway's edge (ADR-0021).
- **Store wait:** `Store__StartupWaitSeconds=90`, required ≥ 30, because Railway has no `depends_on`.
- **Startup order (gh#844):** server and recorder migrate only at startup and do not retry once the store
  is Unavailable. So each has a [pre-deploy command](https://docs.railway.com/deployments/pre-deploy-command)
  (`PG_WAIT`: bash `/dev/tcp`, the app image has no `psql`) that waits for `postgres:5432`: 100 attempts,
  each capped at 3 s, 5 s apart (800 s at worst), within `preDeployTimeoutSeconds=900`. It runs on the
  private network with the service's variables, and a failure stops that deployment, so the old one keeps
  serving. `[pg-wait]` pins it; postgres and the seed have none.
  **Store required ([#843](https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/issues/843)):**
  `Store__Required=true` on server and recorder in production and staging (`[store-required]`). An
  unreachable store, or a connection dropped while applying migrations (a socket reset, or Postgres
  `57P01` or `57P03`, including the `InvalidOperationException` EF wraps around that SQLSTATE), logs
  an error and the process
  exits non-zero. `reselect-bars`, `export-tape` and `import-tape` log that error and return their
  store exit codes. `/health` does not consult the store. With the key false (the code default; local and
  any environment that is not production or staging), ADR-0007's degrade is unchanged. The pre-deploy
  wait still runs only when server and recorder themselves redeploy. A schema that disappears after
  those processes are already up — a volume wiped underneath them — is not handled in-process: they
  keep their existing errors until they are restarted. `MigrateAsync` holds one session advisory lock
  for the whole apply, as a guard against concurrent applies.
  **Restart budget ([#848](https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/issues/848)):** under
  `Store__Required=true` server and recorder exit while Postgres is unreachable, and Railway's default 10
  restarts give up after roughly 15 minutes (~90 s `StartupWait` each). They state
  `restartPolicyMaxRetries=100` (type left unset: ON_FAILURE is the default, stating it drifts), which rides
  out outages of a couple of hours; a real startup bug still ends in a visible crashed state. Railway doesn't
  document its backoff, so these times are approximate. `[app-restart]` pins it.
- **Healthcheck:** `/health` with `healthcheckTimeout=3990` on server and recorder. The EF migration runs
  **before** the app listens and may build a per-chunk index on `Trades` under `Migrations__CommandTimeoutSeconds`
  (default 3600, #761); Railway's default ~300 s healthcheck would kill the container mid-migration and retry
  it forever. The check requires the timeout ≥ store wait + migration timeout + 300 s (90 + 3600 + 300 = 3990)
  whenever a healthcheck path is set. The cost: a deploy that is genuinely broken takes up to ~65 min to fail,
  while the old deployment keeps serving. The alternative, a pre-deploy migration command, would need an image
  entrypoint that migrates and exits (no such mode today); revisit with #767. The timeout is per command, so a
  migration of several long commands can still exceed it; watch first-deploy logs.
- **Auth:** production, and every environment that is not staging, runs `StaticToken` on that
  environment's shared `MCP_HTTP_BEARER_TOKEN`, with no `Mcp__OAuth__*` key. Staging runs
  `OAuthWithStaticToken` (gh#997): the same static token, plus shared references for
  `Mcp__OAuth__Issuer`, `Mcp__OAuth__Audience`, `Mcp__OAuth__ResourceUrl` and `Mcp__OAuth__Subjects`.
  The file never contains those values. Production's evaluated template is unchanged. Issuer and
  audience are a pair (`[oauth-pair]`). An audience with no subjects, no client ids and no required
  scope is refused (`[oauth-restriction]`). Production stays `StaticToken` until a separate ADR.
- **Forwarded headers:** `ASPNETCORE_FORWARDEDHEADERS_ENABLED` is true on `server` and false on `recorder`.
- **Restarts:** Railway's default (`ON_FAILURE`, 10) for all three services, left **unstated**: Railway
  stores a default as null, so stating it is a diff in every plan and a redeploy on every apply
  (`[no-default-drift]`, gh#844). The seed states only its 3 retries.
- **Logs and telemetry:** single-line `simple` console logs in UTC, colour off (gh#873, gh#878; pinned by
  `[log-formatter]`); a per-role `Otel__ServiceName`.
  Railway takes a JSON line's text only from a lowercase `message` key
  ([docs](https://docs.railway.com/guides/logs#structured-logs)), and .NET's `json` formatter writes
  `Message`, so every entry showed blank. A plain line becomes the whole message. Every line is level
  `info` in Railway; filter by text such as `fail:` or `warn:`. The AWS path keeps `json` (ADR-0023).
  EF Core's successful-command line (`Executed DbCommand`, event 20101) logs at Debug, so the recorder's
  per-print inserts do not reach the console or the rate limit; failed commands still log `fail:`.
- **Absent:** compose's `MarketData__*`, `Indicators__*`, `KeyLevels__*`, `Trading__Max*`,
  `Trading__DeniedSymbols`, `Trading__KillSwitchFile` and `Embeddings__*`, so code defaults apply.

**ADR-0021's load-balancer shape on Railway.**
- Railway's edge terminates TLS and forwards plaintext to `PORT=8080`, as ADR-0021's load balancer did.
- `/health` is the healthcheck.
- The edge is the only path into `server`, so trusting `X-Forwarded-*` there is safe.
- `recorder` has no edge; the private network is its only path in.

**Resource URL and custom domains.** Not used while every server runs the static token. When OAuth returns,
`Mcp__OAuth__ResourceUrl` must be exactly `https://${{RAILWAY_PUBLIC_DOMAIN}}/mcp`, the service's own public
domain. With no domain that is `https:///mcp`, which `OAuthOptions` refuses at startup. With a custom domain,
confirm `RAILWAY_PUBLIC_DOMAIN` is the host connectors use, because `check-deployment.sh` compares `resource`
exactly. This is an ADR-0025 open item.

**Shared variables.** Set them per environment in Railway. CI rejects any literal secret or unknown reference.
Staging's are `POSTGRES_PASSWORD`, the three `PROJECTX_*`, `MCP_HTTP_BEARER_TOKEN`,
`MCP_RECORDER_BEARER_TOKEN`, and the four `MCP_OAUTH_*` references below.
Production's are the first five names, each with its own value. `MCP_HTTP_BEARER_TOKEN` is **required**
in production; don't delete it. Production does not reference `MCP_OAUTH_*`.

| Shared variable | Feeds |
|---|---|
| `POSTGRES_PASSWORD` | `postgres`, and the password in `ConnectionStrings__Default` |
| `PROJECTX_API_KEY`, `PROJECTX_API_SECRET`, `PROJECTX_DATA_TIER` | `ProjectX__*` (the tier is never defaulted, R-7.2) |
| `MCP_HTTP_BEARER_TOKEN` | `server`'s `Mcp__HttpBearerToken` in every environment |
| `MCP_RECORDER_BEARER_TOKEN` | `recorder`'s `Mcp__HttpBearerToken` |
| `MCP_OAUTH_ISSUER` | staging `server`'s `Mcp__OAuth__Issuer`. A reference, never a literal |
| `MCP_OAUTH_AUDIENCE` | staging `server`'s `Mcp__OAuth__Audience`. Required with the issuer |
| `MCP_OAUTH_RESOURCE_URL` | staging `server`'s `Mcp__OAuth__ResourceUrl` |
| `MCP_OAUTH_SUBJECTS` | staging `server`'s `Mcp__OAuth__Subjects`. A reference, not a value |
| `MCP_OAUTH_CLIENT_IDS` | optional. A non-empty list counts as the audience restriction |

The database host is the typed reference `postgres.env.RAILWAY_PRIVATE_DOMAIN`, read into the connection
string as a same-service reference. It runs over the private network, so no `SSL Mode` is needed.

**Two recorders, briefly, on a redeploy.** Railway keeps the old deployment until the new one passes
`/health`. `overlapSeconds: 0` stops the old one at that moment, and `drainingSeconds: 30` gives it time to
release the tape lease. The `TapeLease` fence gives one **owner**, but its own remarks say clock skew can still
produce a second **writer**. ADR-0016 wants one recorder.

**Open for Maker (product):**
- Does a recorder waiting on the lease report healthy? If not, a redeploy fails its healthcheck while the old
  one holds the lease.
- `server` and `recorder` both run `MigrateAsync` against one database. The apply holds a session
  advisory lock for the whole migration (`pg_advisory_lock(138608641, 843)`), because EF's history-table
  lock does not cover the gap between migrations (gh#843). No option exists to limit migrations to one
  service; the lock is what makes the overlap safe.

**Tape retention (gh#763, ADR-0027).** The recorder deletes a UTC day of `Trades` only after an
`uploaded` trades receipt for that day and contract. No receipt means no delete. The window is
`TapeRetention__Days` (default 90). The template leaves the key unset on purpose: this change does
not edit Railway variables, and the `Retention__` reserved-name check does not apply to
`TapeRetention__Days`. Absent, the code default is what runs. Export keys belong to gh#755. Keep
backups on. Unexported prints cannot be refetched.

**Done in the Railway dashboard, not the file:**

1. **Registry credential** on `server` and `recorder`: a GitHub token with `read:packages` only. Private
   registries need Railway Pro, an open decision for Adam in ADR-0025.
2. **Shared variables** above, per environment.
3. **Domain** on `server` only. Generated domains are never in `railway.ts`, by Railway's design.
4. **Volume backups** on production's `postgres-data` only.
5. Pin the image, run `--mode deployable`, then `railway config plan`. Production deploys stay manual until
   Adam approves otherwise.

### Staging deploy and promotion (gh#758)

Two manual workflows. Neither has run yet.

- **[`railway-staging.yml`](../.github/workflows/railway-staging.yml)** runs on `workflow_dispatch` with
  `version` and `digest`, under environment `staging`. There is no push trigger: develop publishes no release
  image. In order, it:
  1. checks that the GHCR tag resolves to the digest;
  2. pins the template with [`pin-image.sh`](../scripts/railway/pin-image.sh) and fills the seed sentinels
     with [`embed-seed.sh`](../scripts/railway/embed-seed.sh), including this run's id;
  3. runs `--mode deployable` and `no-order-path`;
  4. installs the pinned Railway SDK from the root `package.json`
     ([`install-sdk.sh`](../scripts/railway/install-sdk.sh)), then runs
     `railway config plan --out` and `apply --plan`;
  5. waits until `/health` reports exactly that version and digest
     ([`wait-for-health.sh`](../scripts/railway/wait-for-health.sh)), so it fails if nothing shipped;
  6. waits for the staging-only `seed` service to log that it seeded the fixture for this run and digest;
  7. checks `/health` again;
  8. records the digest that passed as a `staging` GitHub deployment and a `staging-passed` artifact.

  Staging's volume (gh#846) is meant to keep its data across redeploys and restarts; the first staging
  deploy after gh#846 checks that. Resetting staging means wiping the `postgres-data` volume (a volume
  action in Railway, see [volumes](https://docs.railway.com/reference/volumes)); a redeploy no longer does.

  **First attach and any wipe:** adding the volume changes postgres's config, so that apply redeploys postgres
  onto an *empty* volume. Server and recorder redeploy only when their own config changes, and they migrate
  only at startup, so a deploy that re-pins the digest already running leaves them unmigrated and the seed
  times out. For that deploy, and after any volume wipe, redeploy server and recorder once postgres is up
  (or deploy a new digest). The volume makes a postgres-only redeploy onto an empty database rarer but does
  not remove it; the app-side retry in
  [#843](https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/issues/843) is the real fix.
- **[`railway-promote.yml`](../.github/workflows/railway-promote.yml)** runs on `workflow_dispatch` only,
  under environment `production`. It refuses any version and digest without a successful staging record,
  then deploys exactly that pin. A destructive plan stops it. **Production never auto-deploys**, and every
  production run stays a manual, watched operation until Adam approves otherwise.

**SDK location.** `railway config plan` evaluates `.railway/railway.ts`, so `import "railway/iac"` must
resolve from `.railway/` upward. The root [`package.json`](../package.json) holds it, pinned exactly with a
committed lockfile; `scripts/railway/node_modules` is not on that path. The root pin must equal
`scripts/railway/package.json`'s, which the template checks compile against.
[`check-sdk-pin.sh`](../scripts/railway/check-sdk-pin.sh) compares both manifests and lockfiles. It runs in
PR CI (`check-railway-template.sh`) and again at deploy time (`install-sdk.sh`). Dependabot bumps both in one
grouped PR.

**Seed.** [`staging-seed.sql`](../scripts/railway/seed/staging-seed.sql) is synthetic and deterministic:
- 4,800 trades on venue `synthetic` (`MNQ` / `MES`, a fixed price formula, no account ids, keys or PII);
- 1-minute bars derived from those trades;
- tape coverage rows.

It is idempotent (`ON CONFLICT DO NOTHING`). It runs **on Railway, headless**, in a one-shot `seed` service
that the template defines for `staging` only. That service:
- runs the pinned Postgres image (it has `psql`) on the private network, with no domain, TCP proxy or volume;
- gets `PGPASSWORD` from `shared.POSTGRES_PASSWORD`, the same variable `postgres` uses;
- runs [`run-seed.sh`](../scripts/railway/seed/run-seed.sh). The script waits for the newest EF migration
  ([`latest-migration.sh`](../scripts/railway/latest-migration.sh)), applies the SQL, and logs
  `seed-staging: ok <run-id> <digest> 4800/240/2`. The counts are of venue `synthetic` rows only, because
  the recorder writes live rows into the same tables.

`embed-seed.sh` copies the SQL, the script and the migration id into the template at deploy time.
`--mode deployable` refuses a template whose copies differ from the repo (`[seed]`). `embed-seed.sh` also
writes `SEED_RUN_ID`, `<GITHUB_RUN_ID>-<GITHUB_RUN_ATTEMPT>`. Both variables are required, with no
fallback; run locally as `GITHUB_RUN_ID=123 GITHUB_RUN_ATTEMPT=1 scripts/railway/pin-image.sh ...`.
`--mode deployable` requires a filled, well-formed run id (`[seed-run-id]`). The id changes every run, so
every apply re-runs the seed, even for the same digest.
[`seed-staging.sh`](../scripts/railway/seed-staging.sh) refuses any environment but `staging`. It reads the
seed's log with `railway logs` and the same project token. It passes only on the ok line with this run's id,
so an older run's line never counts. It fails on this run's `FAILED` line, a timeout, or wrong counts
(`seed-staging: wrong counts: got X want 4800/240/2`). While the seed waits for the migration it logs
`seed-staging: waiting <run-id> for migration <id> (<n> s)` once a minute, so a timeout's last log lines say
what it was waiting for (gh#844).
The seed is idempotent (every insert is `ON CONFLICT DO NOTHING`), so re-running it on the persistent staging
volume adds no duplicate rows, and its counts cover only the fixture's rows.

It does not use `railway ssh`. That needs an SSH key registered to a Railway account or workspace, and a
project token cannot register one ([docs](https://docs.railway.com/cli/ssh); run 40767891986 failed on it).
Until the first staging run, the log line as `railway logs` returns it is unverified.

[`railway-seed-check.yml`](../.github/workflows/railway-seed-check.yml) keeps the seed honest on PRs: it
applies every migration, seeds twice and compares the counts. It also runs `run-seed.sh` twice against that
database. A scrubbed snapshot of recent production tape
is a possible later option; it needs Adam's approval and a scrub spec.

**Adam's settings (not in any file):**
- the GitHub `production` environment's required reviewers;
- the GitHub `staging` environment's required reviewer, `adammarquette` (it gates the staging deploy);
- variables `RAILWAY_STAGING_BASE_URL` / `RAILWAY_PRODUCTION_BASE_URL` on those environments;
- each `RAILWAY_TOKEN` as a Railway project token scoped to that one environment.

### Moving the server to OAuth with WorkOS AuthKit (gh#997)

The app accepts AuthKit tokens (gh#997). Staging's template references the migration-mode keys.
Production's template does not. Names only here, never values. Do not set them on production.

**Before the first staging deploy of this template.** Adam sets these. This repository does not.

1. Railway staging shared variables: `MCP_OAUTH_ISSUER`, `MCP_OAUTH_AUDIENCE`,
   `MCP_OAUTH_RESOURCE_URL`, `MCP_OAUTH_SUBJECTS`. A missing one arrives empty and startup refuses.
2. GitHub `staging` environment variables (not secrets): `MCP_OAUTH_ISSUER` and `MCP_OAUTH_AUDIENCE`,
   the same issuer and audience the document will serve.
3. Merge the audience-bound gate, then this template change.
4. Dispatch `railway-staging` only after those six exist and the image contains the gate.

**In the WorkOS dashboard (operator, once per environment):**
- Connect → Configuration: add the MCP endpoint exactly as users type it,
  `https://mcp.example.com/mcp` (staging: its own host), as a **Resource Indicator**, and make it
  the default for clients that omit `resource`.
- Enable **Client ID Metadata Documents** (CIMD). Enable **Dynamic Client Registration** too if a client
  you use has no CIMD support yet.
- Restrict sign-up to yourself (or invite-only), and note your user id (`user_…`) for `Mcp__OAuth__Subjects`.

**On `server`, once the template allows it:**

| Variable | Value |
|---|---|
| `Mcp__Auth__Mode` | `OAuthWithStaticToken` on staging first, then `OAuth`. Production stays `StaticToken` |
| `Mcp__OAuth__Issuer` | the AuthKit domain, `https://<project>.authkit.app`, no trailing slash |
| `Mcp__OAuth__Audience` | the resource indicator, byte for byte. A mismatch with `ResourceUrl` warns |
| `Mcp__OAuth__ResourceUrl` | the same URL |
| `Mcp__OAuth__Subjects` | your WorkOS user id. Required here, because the next two stay unset |
| `Mcp__HttpBearerToken` | kept from `MCP_HTTP_BEARER_TOKEN` while the mode is `OAuthWithStaticToken`, removed with it after |

`Mcp__OAuth__ClientIds` and `Mcp__OAuth__RequiredScope` stay unset: CIMD clients have ids nobody can list, and
AuthKit grants only its own scopes. Audience with all three of `Subjects`, `ClientIds` and `RequiredScope`
empty refuses startup. None of these values is a secret; the WorkOS API key never reaches this process.
Keys come from `{Issuer}/.well-known/openid-configuration`; if AuthKit answers that path with 404, set
`Mcp__OAuth__MetadataUrl` to `{Issuer}/.well-known/oauth-authorization-server`.

**Staging first.** Do not set this mode on production. The off-signal is `mcp.oauth.admits` with
`auth.method=static_token` staying at zero for 14 days of staging use, and no static client left. The mode
does not turn itself off. A bad or rotated static token gets the OAuth challenge, not a bare `Bearer` 401,
so Trader Jon's client is steered into OAuth discovery.

**Then, in claude.ai:** add a custom connector with the URL above and no client id or secret; Claude registers
through CIMD or DCR and runs the AuthKit sign-in.

**Not covered yet:** `check-deployment.sh` exchanges a Cognito-style client-credentials token. AuthKit's
machine tokens carry the environment client id as `aud`, not the resource indicator, so the deploy check keeps
using the static token until that follow-up decides how it authenticates.

## Verify a running instance

[`scripts/check-deployment.sh`](../scripts/check-deployment.sh) probes a **deployed** HTTPS origin from
outside the process: `/health`, OAuth metadata, token exchange, and MCP `initialize` / `tools/list`. It is
not tied to AWS; pass the base URL and the release version you expect:

```bash
MCP_CHECK_CLIENT_ID=… MCP_CHECK_CLIENT_SECRET=… MCP_CHECK_TOKEN_URL=… \
  scripts/check-deployment.sh https://your-host.example 0.4.0
```

CI runs [`check-deployment-selftest.sh`](../scripts/check-deployment-selftest.sh) against a loopback
fixture so that gate can still fail without a live deployment.

Production still runs the static token. Staging's template is the migration mode, so check staging
with `OAuthWithStaticToken` (the issuer and the audience must match the protected-resource document)
and production with `StaticToken`. `railway-staging.yml` runs the staging form after the seed. The
bearer token is the `staging` secret `MCP_HTTP_BEARER_TOKEN`. Issuer and audience are variables.
For production, pass production's own token (no workflow runs it yet):

```bash
MCP_CHECK_AUTH_MODE=OAuthWithStaticToken MCP_CHECK_ENVIRONMENT=staging \
  MCP_CHECK_BEARER_TOKEN=… MCP_CHECK_OAUTH_ISSUER=… MCP_CHECK_OAUTH_AUDIENCE=… \
  scripts/check-deployment.sh https://mcp.staging.example.com 0.4.0
MCP_CHECK_AUTH_MODE=StaticToken MCP_CHECK_ENVIRONMENT=production MCP_CHECK_BEARER_TOKEN=… \
  scripts/check-deployment.sh https://your-production-host.example 0.4.0
```

## Release (GHCR only)

The **release process in this repository** is only publishing the container to GHCR:

1. Merge to `develop`, promote through the branch policy, cut a `v*` tag on `main`, and publish the GitHub
   release.
2. `release.yml` runs `verify-gate`, waits on the `production` environment approval, then builds and pushes
   the image to GHCR. **No workflow job runs after that push.**

Running the new image on your infrastructure is separate from release — not automated here.

## Rollback and running a version (operator)

- **Upgrade:** `docker pull` the release tag (or digest from the workflow log / GHCR), update compose or your
  run command, restart the server (migrate Postgres if the release requires it).
- **Private image ([#849](https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/issues/849)):**
  `ghcr.io/adammarquette/marqspec.mcp.topstepx` is private, so log in before any pull:
  `docker login ghcr.io -u <github-user>` with a **classic** PAT carrying **only** `read:packages` (GHCR does
  not accept fine-grained tokens). Use a read-only token made for pulling; never reuse CI's `write:packages`
  one. This is the one place the token rules are written; the README and `scripts/bootstrap.sh` point here.
  Railway pulls through **Registry Credentials** in each service's Settings → Source, set for server and
  recorder in staging and production. That field needs Railway's **Pro plan**
  ([private registries](https://docs.railway.com/builds/private-registries)); on Free, Trial or Hobby it isn't
  offered and every deploy fails at image pull. It cannot live in config-as-code: the evaluator rejects
  `registryCredentials` in `.railway/railway.ts`. Production's first deploy follows
  [#851](https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/issues/851).
- **Rollback:** pull the previous tag or digest and restart. GHCR tags can be overwritten; prefer digest
  pinning on production hosts.

## Recorded tape on a persistent host (gh#755)

Prints, closed listening ranges and footprint cells live in Postgres. The compose Postgres volume is
not that store once the container is replaced. Two things a person does, neither of which this
repository applies:

1. Run Postgres that survives the server container (Railway Postgres, or a Timescale image when you
   want parity with the tests) and point `ConnectionStrings__Default` at it.
2. Attach **one** volume at `/data` and turn the export on for **the one** HTTP process that also
   has `MarketData__RecordTape=true`. Railway allows one volume per service, so that mount holds both
   the export tree and the Drive key. `TapeExport__Path` stays `/data/tape-exports`.

The process creates the `trades/`, `tape-coverage/`, `footprint-cells/` and `manifests/` directories
under `TapeExport__Path`. It does not create the volume. The image runs as uid **64198**
(`Dockerfile` `USER 64198`). Railway mounts a volume as root
([volume permissions](https://docs.railway.com/volumes#permissions)), so that uid cannot create those
directories until something has prepared `/data`. The pass logs that the path is not writable
and skips. Rows stay in Postgres. That skip is the fail-safe for the **application**.

**The image prepares the volume itself (gh#767).** The `ENTRYPOINT` is
[`scripts/prepare-tape-volume.sh`](../scripts/prepare-tape-volume.sh) followed by
`dotnet MarqSpec.Mcp.TopstepX.dll`. `USER` stays 64198, so by default the script is not root: it logs
`tape volume prepare skipped: running as uid 64198` and execs `dotnet` unchanged. That is every service
today (server, recorder, compose, `docker run`). On HTTP with recording off that line and the successful
prepare line go to stdout, which Railway shows as Information (gh#894). Only a service started as root
with `RAILWAY_RUN_UID=0`,
which the template allows on the production recorder alone once the export is enabled, prepares the volume:

- With no directory at `TAPE_VOLUME_ROOT` (default `/data`) it logs `skipped: no volume` and changes nothing.
- It refuses a symlink at `/data`, `/data/keys`, `/data/tape-exports` or `/data/keys/drive-sa.json` and exits 1.
- It creates `/data/tape-exports` and `/data/keys`, chowns `/data` and its top-level entries to
  `64198:64198`, sets `/data/keys` to `0700` and the key file to `0400`. Not recursive: `chown -R` of the
  whole volume would include `lost+found` and grow with the export tree. Every ownership change is
  `chown -h`, and `find -type d` / `-type f` never follow a link.
- It then execs `setpriv --reuid=64198 --regid=64198 --clear-groups --no-new-privs` with `HOME=/home/mcp`.
  `setpriv` (util-linux, already in the image) is a plain `execve`, so `dotnet` is PID 1 and receives
  `SIGTERM` directly, and no root process remains. Root or not, the app never runs as uid 0.

The template still blocks export (`[export-blocked]`, `EXPORT_UNBLOCKED` in `evaluate-template.mjs`). Turning
it on is a separate config change once the deployed image contains #765 and this entrypoint. Until then do not
set `RAILWAY_RUN_UID=0`, do not set `TapeExport__Enabled=true` on Railway, and do not place a Drive key. Do not
install a start command by hand: a start command replaces this entrypoint
([start command](https://docs.railway.com/deployments/start-command#configure-the-start-command)).

The key file, once export is unblocked, is `/data/keys/drive-sa.json`, mode `0400`. Its directory is
mode `0700`. Both are owned by uid 64198. gh#774 places that key once over `railway ssh` from stdin,
never through a variable, and rotates it the same way. A key placed **after** the process has started
is created by root as mode `0644` and stays that way until the next start, because `chown` and
`chmod` run only then. At placement time run `chown -h 64198:64198 /data/keys/drive-sa.json` and
`chmod 0400 /data/keys/drive-sa.json`, or restart after placing or rotating the key. Do not do either
until export is unblocked. Set `TapeExport__Drive__ServiceAccountJsonPath=/data/keys/drive-sa.json` only then.
Inline `TapeExport__Drive__ServiceAccountJson` stays the one to avoid.

`RAILWAY_RUN_UID` is Railway's variable, not a `TapeExport__*` key, and it is not in the committed
compose file. Files written only on the container filesystem die with the container. Compose
forwards the variables below and does **not** add this mount, so `docker compose up` is unchanged
while the switches stay at their defaults. The export does not delete local rows.

### Config contract for #758

gh#758's Railway template uses these names. An empty string is refused for the four `TapeExport__*`
keys in the first table: the defaults below are what a running process accepts. The Drive keys are
the opposite: empty means the upload is off.

| Environment variable | Default | What it is |
|---|---|---|
| `TapeExport__Enabled` | `false` | The daily worker. Runs only on the HTTP transport, and only when this is true. `export-tape` and `import-tape` ignore it. |
| `TapeExport__Schedule` | `06:00` | UTC time of day, exact `HH:mm`. The worker waits for this time. A process that starts later waits until the next day. It also skips the pass unless this process holds a recorder lease. |
| `TapeExport__Path` | `/data/tape-exports` | Absolute directory on the recorder volume. Railway mounts that one volume at `/data`. Not object storage. |
| `TapeExport__Format` | `csv.gz+parquet` | The only accepted value. Both gzip CSV and Parquet are written. `csv.gz` alone, `parquet` alone, and an empty string are refused. |
| `TapeRetention__Days` | `90` | Days an uploaded `Trades` day may stay (gh#763, ADR-0027). Accepted values are 7 through 3650. Zero and a negative number are refused and do not turn pruning off. A day is deleted only when an `uploaded` trades receipt exists. The recorder process runs the pass, 15 minutes after start and then every 24 hours, and only while it holds the lease. |
| `TapeExport__Drive__FolderId` | empty | Drive folder id. **Empty disables Drive.** No client is constructed and no network call is made. |
| `TapeExport__Drive__ServiceAccountJson` | empty | Inline service-account JSON. **Empty is off** unless the path below is set. Never commit a value. A path wins when both are set. **Anyone who can inspect the container can read this value.** Prefer the path. |
| `TapeExport__Drive__ServiceAccountJsonPath` | empty | Absolute path of a mounted service-account JSON file. **This is the credential to use** once export is unblocked. On Railway that path is `/data/keys/drive-sa.json` (mode `0400`, directory mode `0700`, owned by uid 64198). Do not set it until export is unblocked. Empty is off unless the inline JSON above is set. A relative path is refused. |

Files on the volume, one pair per contract per day for trades and coverage:

`trades/{venue}/{instrument}/{contract}/yyyy-MM-dd.vN.csv.gz` and `.parquet`, and the same shape under
`tape-coverage/`. Footprint cells have no contract column, so those files are
`footprint-cells/{venue}/{instrument}/{resolution}/yyyy-MM-dd.vN.csv.gz` and `.parquet`. The manifest
`manifests/yyyy-MM-dd.json` is written last and names one generation. Drive uses the `drive.file`
scope ([ADR-0026](adr/0026-drive-file-scope-for-tape-export.md)). Create the folder with the service
account and set `TapeExport__Drive__FolderId` to that id. A repeat updates the stored file id and does
not trash anything. A transient failure is retried with backoff. A permanent failure keeps the last
good file id. `TapeExportReceipts` stores `pending`, `drive_disabled`, `uploaded`, or `failed`. A `pending` row
left by a crash is logged and counted, then retried. A deadline during backoff records `Timeout`
and the pass continues. A dropped lock records `LockLost` and continues. That record is the file's
only terminal upload count, including when Drive also failed. The `tape.upload` span for that file
also carries `drive.failure_type` when Drive had failed. A lock-session error that is not a dropped
connection fails that file, counts `export_failed`, and continues. The `tape.upload` span stays open
across the upload and its retries. A lock held past 30 seconds
records `IdentityBusy` and continues. Turning Drive on later uploads days that were
`drive_disabled`. Two processes creating the same day folder converge on the lexicographically first
id and may leave one empty extra folder.
Reading the files back is [tape-export-reload.md](tape-export-reload.md).

**The recorder prunes an exported day (gh#763, ADR-0027).** A UTC day of `Trades` whose end is at
or before now minus `TapeRetention__Days` is deleted only when `TapeExportReceipts` has `Kind=trades`,
`Format=csv.gz`, `UploadState=uploaded` and a non-empty `Sha256` for that day, venue, instrument and
contract. `drive_disabled`, `pending` and `failed` do not qualify. No such row means the prints stay,
and the pass logs and counts the skipped day. While Drive export is not live, nothing is `uploaded`,
so nothing is deleted. The export itself still does not delete rows.
Timescale `policy_retention` on `Trades` stays empty
([ADR-0004](adr/0004-one-postgres-timescale-pgvector.md)). A chunk is dropped only when it ends at or
before the cutoff and every row in it has that receipt. A compressed chunk that is only partly
exported is left, so the tape kept can be longer than `TapeRetention__Days` until that chunk is
fully exported. `LatestQuotes` is not tape and is not touched. `Retention__Enabled`,
`Retention__RawTapeDays`, `Retention__DailySummaryDays` and `Retention__RequireExportBeforeDrop`
are not keys. The template does not set `TapeRetention__Days`; the code default of 90 applies.

A UTC day is copied once its exclusive end has passed (00:00 UTC the next day). The current day stays
only in Postgres until then. A mismatch between the manifest and the files refuses that day and still
leaves the rows.

Suggested values once the volume is writable by uid 64198 and the database is real, on the recorder
only: `MarketData__RecordTape=true`, `TapeExport__Enabled=true`,
`TapeExport__Path=/data/tape-exports`. On Railway those switches wait for `EXPORT_UNBLOCKED` (gh#767 ships the
entrypoint). The Drive path, when that lands, is `TapeExport__Drive__ServiceAccountJsonPath=/data/keys/drive-sa.json`.

```yaml
# Attach on the recorder service only. Railway allows one volume per service.
# Not part of the committed compose file.
volumes:
  - recorder-data:/data
```

### `export-tape` and `import-tape`

```bash
docker compose run --rm server export-tape
docker compose run --rm server export-tape 2026-10-01
docker compose run --rm server import-tape 2026-10-01
```

The optional day is exact `yyyy-MM-dd`. Exit `0` when every day verified, `1` when any day was refused,
`2` when the argument is not that form, `3` when the store could not be migrated. Import inserts with
`ON CONFLICT DO NOTHING` and inserts nothing for a day that fails verification.

## Migration command timeout (gh#756)

`Migrations__CommandTimeoutSeconds` is how long one command issued by `MigrateAsync` may run, in seconds.
The default is `3600`. Accepted values are `1` through `604800`. `604800` (seven days) is a typo guard, not
a deploy limit: zero is refused because Npgsql treats it as no timeout. Compose forwards the same key as
`${Migrations__CommandTimeoutSeconds:-3600}`.

`MigrateAsync` runs in `Main` before the process listens, so `/health` does not answer while a migration
is in progress. Railway's image build does not count. The healthcheck window starts after the image is
built and the container is deployed. The platform default for that window is 300 seconds.
`RAILWAY_HEALTHCHECK_TIMEOUT_SEC` sets it. A `healthcheckTimeout` in the Railway service config overrides
that variable. A deploy that misses the window stops the failed container and is marked failed, while the
previous deployment keeps serving. A restart policy does not re-run the index-build migration by
itself. The next deploy drops an invalid index and re-runs the index-build migration.

The healthcheck timeout must satisfy healthcheck timeout ≥ `Store__StartupWaitSeconds` +
`Migrations__CommandTimeoutSeconds` + ~300s. With the defaults (startup wait `0`, command timeout
`3600`) that is 3900 seconds.

One replica of each service is not enough on its own. The server and the recorder both migrate, and they
take the same session advisory lock. The two waits overlap. They do not add. Each service tries
the lock and logs once when it has to wait. `Migrations__LockWaitSeconds` (default 300, accepted
`1` through `604800`) bounds that wait. It is separate from the per-command timeout. A normal
multi-command apply finishes inside the default. A wait that reaches it is the store unavailable:
`Store__Required` false degrades, and true logs an error and exits non-zero. The second service does
not leave a partial index: the create is `IF NOT EXISTS` after the lock. If the first service's index
build outlasts the wait, the second degrades or exits instead of sitting for the whole command.
Restart it once the first is healthy.

Compose configures that 300 second wait on the `server` service. `docker-compose.yml` sets
`Migrations__LockWaitSeconds` to `${Migrations__LockWaitSeconds:-300}`. 300 seconds is the code
default, passed through so an operator can change the wait without rebuilding the image. It is
long enough for a normal multi-command apply to finish while the lock is held, and it is not the
per-command timeout, so the waiter does not sit for a whole index build. It is also not Railway's
healthcheck window: that window is 300 seconds by platform default and starts only after the
container is deployed.

The composed server has no healthcheck of its own. Postgres uses `pg_isready` with `start_period: 20s`,
and the server waits on that, not on the server listening. If you add a healthcheck on the server that
gates other services, give it a `start_period` that covers the same index-build migration.

## Unknown account stage (gh#732)

`mcp.execution.writes` with `refusal=unknown_account_stage` is one measurement per refused attempt,
including a dry-run preview. `operation` names the tool. `replay` is `false` for that attempt. A
practice write and a known non-practice refusal do not use that tag. No account id is a tag. The
refusal itself is unchanged.

Railway exports no metrics today. The template sets `Otel__ServiceName` and no `Otel__Endpoint`.
With no endpoint the server emits no telemetry
([ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md)). This alert is specified and unwired until a
Railway telemetry backend is chosen. This section does not set an endpoint or a Railway variable.

When a backend exists, the rule is: the sum of `mcp.execution.writes` where `refusal` is
`unknown_account_stage` is at least 1 over 5 minutes. Missing data does not breach. Any such
increment is a parser gap. Fix the name parser. Do not turn trading on for that account to clear it.

## Bar backfill (gh#899)

`Backfill__Enabled` defaults to false. Nothing in the Railway template sets it. When it is true
the HTTP process runs one pass at startup and then stops. A stdio process does not run it. A
second replica takes a Postgres advisory lock and skips when that lock is held. For each configured
instrument and for `Backfill__ResolutionsMinutes` (default `1,60`) it asks the bar cache for the
uncovered ranges back to the measured history edge. Those edges are sim-tier measurements (gh#494):
one-minute bars stop at 63 days, and hour bars, or any resolution of 60 minutes or more, stop at
365 days. The live tier's depth has not been measured. `Backfill__NotBeforeUtc` may start later
than that edge. A value older than the edge is moved forward to it. A value in the future is
refused at startup. An instrument that the registry does not serve is refused at startup.

An empty venue answer is coverage, on the cache's existing rule. A range that ends within 2 days
of now expires after 15 minutes (`RecentEmptyTtl`). A range older than that is permanent
(`SettledHistoryAge`). The next pass does not ask again while that row stands. A venue outage that
returns empty for a range older than 2 days therefore stays covered until the `BarCoverage` rows
for that instrument, resolution, and range are deleted. Deleting those rows is what makes the next
pass ask again. It does not delete `Bars`. Pages stay at 1,000 bars. A window is 5,000 bars,
several pages. In any 30 seconds the combined history cap is 50 and the backfill cap is 20.
Live reads count backfill requests still in the window, so a live read waits for at most those
20. Backfill yields before booking anything new while a live read is waiting. A dropped lock
stops the pass. HTTP 429 stops the pass. The last pass, including pages finished before a
failure, is on `get_recorder_health` as `barBackfill`, because production exports no OTLP.

## Passthrough mode (gh#1053)

`Store__Mode=Passthrough` runs the server as a thin client over the venue. It keeps nothing: no
database, no migration, no recorder. `ConnectionStrings__Default` is not read and Postgres does not
need to be running. Every bar and indicator call reads the venue through the history pacer, so a
busy client reaches the 50-per-30-seconds cap sooner than a cached one.

Only these tools are listed: `list_instruments`, `search_contracts`, `get_market_session`,
`list_accounts`, `get_positions`, `get_orders`, `get_trades`, `get_bars`, `get_latest_bars`,
`get_indicators` and `get_indicator_at`. The rest are not published.

Startup refuses passthrough beside any of `Trading__Enabled`, `Store__Required`,
`MarketData__RecordTape`, `MarketData__RecordLatestQuotes`, `MarketData__GetQuoteEnabled`,
`MarketData__WarmIndicators`, `TapeExport__Enabled` or `Backfill__Enabled`, and names each one
that is on. `rebuild-indicators`, `reselect-bars`, `export-tape` and `import-tape` exit 1.
`GET /health/recorder` is not mapped; `/health` is unchanged. The default, `Persistent`, is
today's behaviour. See [ADR-0029](adr/0029-passthrough-mode-stores-nothing.md).

## Troubleshooting

### Vendor DNS on a custom Docker network (gh#697)

Reported on a Debian host without systemd, dockerd started by hand: the composed server could not resolve
`api.topstepx.com`, so venue login failed. Putting both the server and Postgres on `--network host` made
the name resolve. The host itself could resolve it; only the container on the compose network could not.

**Cause.** `docker compose up` attaches every service to a *user-defined* bridge (the project default
network — you do not have to declare one). On that network Docker's embedded resolver at `127.0.0.11`
answers service names (`postgres`) and forwards everything else to the daemon's upstreams. Those
upstreams come from `daemon.json` / dockerd `--dns`, or else from the host's `resolv.conf` at daemon
start. A manually started dockerd on a host without systemd often inherits a loopback stub
(`127.0.0.53`, `127.0.0.1`) or an empty list — addresses that exist only in the host namespace. The
container then fails public names while `Host=postgres` still works. The legacy default bridge
(`docker0`) and `--network host` skip that forwarder and use the host resolver, which is why host
networking unblocked the report.

**Fix — pick one.** Do not add a `dns:` default to the committed compose file: a public resolver is
wrong on a filtered or split-horizon network, and a working daemon already forwards correctly.

1. **Compose `dns:`** on the service that dials the vendor (the server; Postgres does not need public
   DNS):

   ```yaml
   services:
     server:
       dns:
         - 8.8.8.8
         - 1.1.1.1
   ```

   Use your network's recursive resolvers if you have them; the two above are the public stand-ins.

2. **`docker run --dns`** for a one-off or the stdio recipe:

   ```bash
   docker run --rm -i --dns 8.8.8.8 \
     ghcr.io/adammarquette/marqspec.mcp.topstepx:latest
   ```

3. **Host / daemon resolver** so every container inherits a usable upstream: `/etc/docker/daemon.json`
   with `"dns": ["8.8.8.8", "1.1.1.1"]`, or start dockerd with `--dns 8.8.8.8`. Recreate containers
   after the daemon reload. Prefer the host's real recursive address (not `127.0.0.53`) when the
   container can reach it.

4. **`--network host`** is the workaround the report used. It shares the host namespace, so the vendor
   name resolves the way the host does — and compose service names stop working. If you take this path,
   both the server and Postgres must share it and `ConnectionStrings__Default` must use `localhost`,
   not `postgres`. Prefer (1)–(3).

**Verify** from inside the server container (glibc `getent` is on the runtime image; `dig` / `nslookup`
are not):

```bash
docker compose exec server getent hosts api.topstepx.com
```

A working resolver prints an address and the name. Empty output, or `Name or service not known`, is
this failure. Confirm the host itself resolves the same name (`getent hosts api.topstepx.com` on the
host) before blaming the container.

Assisted-by: Cursor Grok 4.6 (Cursor)
