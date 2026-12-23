# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

> **How this file is maintained.** The version comes from the git tag, not from a file
> ([ADR-0001](documentation/adr/0001-tag-driven-versioning.md)), so this changelog is the only thing here that
> can go stale. Its entry moves in the **promotion PR**, not after the release — "write it up afterwards" does
> not survive contact with a merge, and the repo this template came from ended up backfilling three releases
> because of it.

## [Unreleased]

### Added

- **`Store__Mode=Passthrough`: a thin client that stores nothing** (gh#1053,
  [ADR-0029](documentation/adr/0029-passthrough-mode-stores-nothing.md)). No database, no migration, no
  recorder. `get_bars`, `get_latest_bars`, `get_indicators` and `get_indicator_at` read the venue on every
  call, and indicators are computed in memory per call. Only the seventeen tools that need no store are listed;
  the rest are hidden. Trading, the recorder, quotes, warmup, tape export, backfill and `Store__Required` are
  refused at startup beside it, and the store verbs exit 1. The default, `Persistent`, is unchanged.
- **Key levels, the market snapshot and the session tools in passthrough** (gh#1056). `get_key_levels`,
  `get_market_snapshot`, `get_session_bars`, `get_latest_session_bars`, `get_session_indicators` and
  `get_session_indicator_at` are listed in passthrough and read the venue on every call, with the persistent
  payloads. Session indicators read a look-back of `max(20, 3 × WarmupBars)` sessions. The volume key-level methods come back absent with
  `no tape in passthrough`. The snapshot makes one read per resolution for its bars, indicators and levels.

### Changed

- **MCP SDK 2.4.0** (from 2.3.0). The SDK still ignores a key a tool does not declare and still reports a
  missing required argument only as "An error occurred invoking '<tool>'.", so the gh#984 filter stays. The
  test that pins that behaviour now pins 2.4.
- **Microsoft.Extensions.\* 10.0.15** (from 10.0.11), all ten central pins together (gh#1041). EF Core
  10.0.15 needs `Microsoft.Extensions.Options` 10.0.15 or later, so the 10.0.11 pins failed its restore with
  NU1109. A Dependabot bump (gh#1050) moved two of them and the two testing packages to 11.0; they are back on
  10.0.15 and 10.11.0, and Dependabot now skips major versions of `Microsoft.Extensions.*`.
- **`MarqSpec.Client.ProjectX` 3.0.1** (from 3.0.0, gh#1080). The client no longer retries
  `POST /api/Position/partialCloseContract` on a transport fault, `429` or `5xx` (Client#98). The host write
  guard already sent every execution write once, so the order path is unchanged; the retry probe now pins the
  new exemption.
- **The repository is licensed under MIT** (gh#1092). `LICENSE` is back, held by Adam Marquette, and `README.md`
  and `NOTICE` point at it. This replaces the all-rights-reserved position the repository has had since the
  earlier MIT grant was removed. `NOTICE` keeps its no-warranty and non-affiliation text.

### Security

- **`Microsoft.Bcl.Cryptography` 10.0.16** (from 10.0.2, gh#1094). It arrives through `Microsoft.IdentityModel.Tokens`,
  which the OAuth token validation uses. GHSA-jhxf-6qff-p2jg (high) covers 10.0.0 to 10.0.15, and `NuGetAudit`
  failed restore on it. The version is now pinned centrally; the audit settings are unchanged.

## [0.7.5] - 2026-11-06

### Added

- **Staging Railway template carries the OAuth migration references** (gh#997). Staging's server
  is `OAuthWithStaticToken` with shared `MCP_OAUTH_ISSUER`, `MCP_OAUTH_AUDIENCE`,
  `MCP_OAUTH_RESOURCE_URL` and `MCP_OAUTH_SUBJECTS`, and the static token stays required.
  Production's evaluated template is unchanged. The deploy check compares the issuer and the
  audience with the protected-resource document. Create the shared variables and the GitHub
  staging vars before the first deploy.
- **Audience-bound OAuth, and a static-token migration mode** (gh#997). With `Mcp__OAuth__Audience` set,
  the HTTP gate accepts access tokens from any OAuth 2.1 / OIDC issuer that puts an audience in them
  (WorkOS AuthKit, Keycloak, Auth0, Entra ID). `Mcp__Auth__Mode=OAuthWithStaticToken` also admits the
  static token, for staging first. Production stays `StaticToken` until a separate ADR. An audience with
  no subjects, no client ids and no required scope is refused at startup. Refusals and admits are on
  `mcp.oauth.refusals` and `mcp.oauth.admits` (`auth.method` is the off-signal). A bad static token gets
  the OAuth challenge, so Trader Jon's client is steered into discovery.

## [0.7.4] - 2026-11-05

### Changed

- **EF Core no longer logs every successful command**. `Executed DbCommand` (event 20101) now
  logs at Debug instead of Information, so the recorder's per-print `INSERT INTO "Trades"` and quote upserts
  stay out of the console. On Railway they hit the log rate limit and dropped up to ~439 lines a second.
  Failed commands still log at Error. `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Debug`
  brings the lines back.
- **Unknown tool arguments are refused** (gh#984). MCP SDK 2.3.0 ignores a key the tool does not declare.
  It throws only when a required argument is missing, and that exception reaches the caller as
  "An error occurred invoking '<tool>'." This server now refuses the call before the tool runs. An unknown
  key is a validation error naming that key. That is a deliberate break: a call that bound before, because
  the extra key was ignored, now fails. A missing required argument is named in the same error. The allowed
  list is always complete. A call that uses only the listed arguments still runs.

### Fixed

- **`get_quote` does not invent a last or a volume** (gh#983). A bid or ask of zero is that side
  gone. A zero last or volume is omitted. A trade fills `last` and `lastAt`. Volume stays omitted
  unless a quote carries it, which is the usual case. A carried last or volume stops at the CME
  session boundary and after 30 minutes, so a fresh `ageSeconds` does not date them. An older last
  from another session is not kept under the new trade date. `ageSeconds` dates the bid and ask.
- **`get_recorder_health` reads the recorder's hub state** (gh#869). The server process
  does not record, so its own holder is `NeverStarted`. `feedConnected` is true only when
  the recorder has written that its hub is connected and its heartbeat or last tick is
  within 90 seconds, including a timestamp that far ahead of the server. A takeover clears
  the previous holder's hub flags, and listening is published only after the subscription
  is confirmed. A lease held while the hub is reconnecting is `Reconnecting`. A released
  claim stays as a tombstone and is `Stopped`. An expired lease with no stop is `Stopped`.
  No row stays `NeverStarted`. A feed write that loses the claim stands the recorder down.
  The process `feed` is the worst instrument.

## [0.7.3] - 2026-11-01

### Fixed

- **Production volume size** (gh#975). The template now states production's `postgres-data` as 51200 MB,
  which is what Railway holds, so the promote plan no longer tries a destructive 51200 → 10240 shrink.
  Staging stays 10240 MB.

## [0.7.2] - 2026-11-01

### Added

- **Historical bar backfill** (gh#899). `Backfill__Enabled` defaults off and is not a Railway
  variable. When it is on, one HTTP startup pass fills uncovered ranges through the existing bar
  cache. Stdio does not run it. A second replica skips when the advisory lock is held. Minute and
  hour edges are the sim-tier measurements from gh#494 (63 days and one year). The live tier is
  not measured. Pages stay at 1,000 bars. The combined history cap is 50 per 30 seconds and the
  backfill cap is 20. Live reads count backfill still in the window and wait for at most those
  20. Backfill yields while a live read is waiting. HTTP 429 stops the pass. An empty answer within
  2 days of now expires after 15 minutes. An older empty answer is permanent until its
  `BarCoverage` rows are deleted. The last pass is on `get_recorder_health`.
- **One trading writer per account** (gh#772, ADR-0024). A session advisory lock is taken
  before a trading write. A second replica refuses with `account_writer_held`. Reads and the
  recorder are not locked. The template's one-replica check (gh#774) stays as defence in depth.
  Migration `20261101114605_AddTradingAuditFinaliseId` adds nullable `FinaliseId`. The partial
  unique index on `(FinaliseId, Outcome)` allows one reversal and one `Refused` row per attempt.
- **Unknown account stage is visible on the writes counter** (gh#732, ADR-0024).
  The tag and the unwired alert are specified in
  [deployment.md](documentation/deployment.md#unknown-account-stage-gh732).
- **The recorder can store the latest quote per contract** (gh#351). `LatestQuotes` is one row
  per contract, upserted from the hub the tape recorder already holds. Volume is `bigint`.
  `ReceivedAt` is the database clock. `MarketData__RecordLatestQuotes` defaults off and does
  not open a hub. The Railway recorder sets it to the literal `true`; the Railway server
  keeps the literal `false`. `True`, padding, and a shared reference are rejected.
  Flushes are at most once per `MarketData__LatestQuoteFlush`
  (one second). A refused subscribe retries only that contract, on
  `MarketData__LatestQuoteSubscribeBackoff`. Fronts are resolved again on
  `MarketData__LatestQuoteFrontRefresh`. A volume that does not fit in `bigint` is skipped.
  No tool reads the table until `MarketData__GetQuoteEnabled` is on.
- **`get_quote` reads that stored row** (gh#351, `R-5.2`, `R-5.7`, `R-5.10`). It is not
  registered unless `MarketData__GetQuoteEnabled` is on, which defaults off. When it is on,
  the front is the newest stored row for the instrument. It returns bid, ask, last, age and
  whether the row is past `MarketData__LatestQuoteStaleAfter`. A missing row and an unknown
  symbol are results. An unknown symbol is `unknown_symbol`, not the `R-5.3` error
  (ADR-0016). A store failure is `failed`, not `missing`. The call does not open a market
  hub and does not search the venue. The Railway server sets `MarketData__GetQuoteEnabled`
  on. Around a roll the answer stays on the old contract until the new one ticks, named
  and then stale (gh#922).
- **Tape retention after a confirmed export (gh#763, ADR-0027).** The recorder deletes a UTC
  day of `Trades` only when an `uploaded` `csv.gz` trades receipt exists for that day, venue,
  instrument and contract. `TapeRetention__Days` defaults to 90 (accepted 7 through 3650).
  Zero and a negative number are refused. No receipt, including `drive_disabled`, means the
  rows stay, and the pass logs and counts the skipped days. A chunk is dropped only when it
  ends before the cutoff and every key in it has that receipt with a matching source count.
  A partly exported compressed chunk is left. `LatestQuotes` is not pruned. Timescale
  `policy_retention` stays empty.
  The Railway template is not edited; the code default applies where the key is absent.

### Changed

- **The kill switch blocks new orders and modifies only** (gh#770, ADR-0024). Cancel and close
  stay allowed. A full close sends no side and no size. A partial close that would exceed the
  open position is still refused. A lost acknowledgment stays `OutcomeUnknown` plus
  reconciliation. v1 adds no client order id (gh#771).
- **A tape day whose source count no longer matches is exported again** (gh#795).
  The export checks gzip row counts before it records a receipt. A fresh day is written
  at most twice in one pass. A generation already on disk counts as the first write, so
  that pass writes it at most once more. The receipt's export time is the database `now()`
  inside that read snapshot. Retention deletes an uploaded day only when the current source
  count equals the receipt `RowCount` and no row was recorded later. That comparison is
  once, before any delete. A difference withdraws the receipt (`source_count_changed`, or
  `late_rows` when a later row is still with the full day), keeps the Drive file id, and
  deletes nothing. The next export writes the whole day through that file. The day is
  re-exported whole until a pass can delete it. After a delete has started, the receipt
  stays `uploaded` and only rows recorded at or before the export time are removed.
  Withdrawn receipts still waiting are `tapeDaysKept`. `lock_timeout` and
  `statement_timeout` are separate drop failures.

### Fixed

- **A database outage on the trading gate refuses instead of throwing** (gh#958, ADR-0024).
  A connection failure, a command timeout, or a store exception before the send returns the
  fail-closed refusal. The writer-lock re-check still refuses on any non-fatal finalise fault,
  and both save attempts plus the `FinaliseId` lookup run with or without a cap charge. When
  both saves fail and the lookup fails too, the caller still gets `account_writer_unavailable`
  or `account_writer_held`. A failed cap reversal leaves the cap over-charged. A failed claim
  writes `error` under the caller's key. Schema and constraint errors are not outages. Caller
  cancellation still throws. Nothing is sent.
- **Expected tape-volume prepare logs are not Errors** (gh#894).
- **Required-store review follow-ups** (gh#843, #864). The cold-start termination test
  waits until the applying command has started, without polling pg_stat_activity.
  Compose's 300 second migration-lock wait is documented with the `docker-compose.yml`
  setting that configures it. A dropped migration and a lock-wait timeout log no
  connection string and no password. A failure that only wraps a dropped connection
  still fails the process.

## [0.7.1] - 2026-10-31

### Added

- **A required store exits, and one lock covers the migration apply** (gh#843). `Store__Required`
  defaults to false. When it is true, an unreachable store or a dropped migration connection (a
  socket reset, or Postgres `57P01` or `57P03`, including the `InvalidOperationException` EF wraps
  around that SQLSTATE) logs an error and the process exits.
  `reselect-bars`, `export-tape` and `import-tape` return their store exit codes. The apply holds
  one session advisory lock. A second process waits up to `Migrations__LockWaitSeconds`
  (default 300), separate from the per-command timeout. A wait that times out is the store
  unavailable. The recorder makes no lease or tape attempt while the store is
  unavailable at startup.
- **`get_recorder_health` reports hub reconnects and last-tick age** (gh#793).
  `hubReconnects` counts a successful market-hub connect after a previous connection was
  lost or a connect attempt failed. A clean first connect is zero, and zero is reported.
  `lastTickAgeSeconds` is the report's `asOfUtc` minus `lastTickUtc`, in seconds, on the
  wall clock, clamped at zero, and omitted when there is no print. A print later than
  `asOfUtc` is outside the report window and is omitted. A reply reused from the
  five-second memo keeps the age relative to that reply's `asOfUtc`.

### Changed

- **`get_bars` names its bar-window cap** (gh#868). The tool description states the shipped
  `MaxRows` default, 5000, as a bar count at any resolution. A window over the cap in force
  is refused with the bars it would have needed, that cap, and how to page from the request:
  a shorter window from the requested start through exactly that cap at the requested unit, or
  the smallest bar unit that fits the whole requested window. It does not truncate.

### Fixed

- **A failed tape connect retries on the probe backoff** (gh#869). A handshake that throws,
  including the first one and a throw after a valid probe, no longer ends the recorder.
  `AutoReconnect` stays off. The wait is one second, doubling to 30 seconds, and it resets
  only after a connect lands, so a hub that stays down does not validate every second. A
  session conflict, `InvalidSession`, HTTP 401, or no fresh token still stops the loop.
  With the switch on and no session probe, a token that expires during the wait stops the
  loop and does not call loginKey. With the switch off, that wait connects without a
  validate call while the held token is fresh, and it does not call loginKey. The tape
  claim keeps being renewed during the wait.
- **Railway shows log messages again** (gh#873). Railway reads a JSON line's text only from a lowercase
  `message`, and the `json` console formatter writes `Message`, so every entry was blank. The Railway
  template now uses the `simple` formatter on one line with UTC timestamps. Railway no longer gets a level
  or attributes; filter by text. Compose and the AWS path keep their formatters.
- **The Railway log formatter is pinned** (gh#878). `check-railway-template.sh` now requires the
  `simple` formatter, `SingleLine` true and `ColorBehavior` `Disabled` (new in the template), so a return to
  `json` fails CI instead of blanking Railway's log messages again.
- **`initialize` reports the release version** (gh#867). `serverInfo.version` and `/health`'s `version`
  are the assembly informational version, with `+` build metadata removed. The image build takes
  `MINVER_VERSION` (`MinVerVersionOverride`) from CI and from the release tag, so an image no longer
  answers `0.0.0.0`. A `Deployment__Version` that is set and differs from that stamp is one startup
  warning; a match or an unset key is silent.

## [0.7.0] - 2026-10-30

`v0.6.0` was published as a pre-release tagged on `develop` and never got a section in `CHANGELOG.md`, so this
section covers everything since `[0.5.0]`. gh#843 is not in this release; it is planned for 0.7.1.

### Added

- **The image entrypoint prepares the tape volume, then drops to uid 64198** (gh#767). `ENTRYPOINT` is now
  `scripts/prepare-tape-volume.sh` ahead of `dotnet`. `USER` stays 64198, so every service starts as before
  and logs one skip line. Started as root (`RAILWAY_RUN_UID=0`), it refuses symlinks, `chown -h`s `/data`
  and its top-level entries (not recursive), then `setpriv` execs `dotnet` as 64198, keeping it PID 1.
  Export on Railway stays blocked by the template until `EXPORT_UNBLOCKED` is flipped in a config change.

- **Five gated order tools, with a durable idempotency claim** (gh#750). `place_order`, `modify_order`,
  `cancel_order`, `close_position` and `partial_close_position` call `TradingRiskGate` only. They are registered
  only when `Trading__Enabled` is true, and each method still refuses when it is false. Before a send the gate
  writes an `Unknown` audit row keyed by account, tool and idempotency key. A unique index makes that claim
  survive a restart, a redeploy and a second replica. The migration that creates it temporarily disables the
  append-only update trigger, reclassifies duplicate Unknown rows, and re-enables the trigger. A throw during
  the send, including a timeout, or an audit write that fails after an ack, returns structured `OutcomeUnknown`
  and does not rethrow. Only a fault the gate classified as before the send is a retryable error. Anything
  thrown after the send has started, including a daily-cap unlock or a telemetry listener, is `OutcomeUnknown`.
  Those two disposals catch, log a constant line and count the failure. The disposal itself does not throw.
  After the send, the gate raises a failed unlock into the post-send handler, which returns structured
  `OutcomeUnknown`. The gate is scoped. Send-started state is per call, and a second operation on the same
  instance throws before any vendor call. Only `PreSendFaultException` is retryable. The tool catch-all is
  defensive: any other exception is `OutcomeUnknown` with no refusal and result code `-1`. A replay ignores a
  `Refused` row written before the claim, and a later refusal with a different request hash. A refusal recorded
  after the claim with the same hash is replayed as that refusal. The master switch is read through
  `IOptionsMonitor`, so turning trading off, the kill switch, the denylist, the allowlist and the contract caps
  take effect without a restart. A reload into an invalid configuration refuses and does not keep the last good
  values. The five tools stay listed or unlisted as they were at process start until a restart. A key longer
  than 256 characters is `idempotency_key_too_long` and writes no row. Modify charges the full new size. When
  trading is enabled, an empty `Trading__AllowedAccountIds` fails startup. The kill switch still blocks cancel
  and close; that block is pending Adam's decision.

- **`get_recorder_health` and `GET /health/recorder` (gh#756).** Read-only report of `feedConnected`, `feed`,
  `database`, `lastTickUtc`, `gaps`, `contractId`, `session`, `cachedAtUtc` and `ageMs` for the configured
  symbols and the contracts active in the elapsed session. The HTTP path is behind the bearer gate. `/health`
  stays the unauthenticated liveness probe. `lastTickUtc`, `contractId`, `session`, `gaps`, `cachedAtUtc` and
  `ageMs` are omitted when they do not apply. `cachedAtUtc` and `ageMs` apply when this process reused a
  report from the last five seconds. `ageMs` is that read's clock minus the instant the report was stored.
  The `(Instrument, TradeTimeUtc)` index uses a per-chunk build on a hypertable and a plain index when
  Timescale is absent. Startup applies `Migrations__CommandTimeoutSeconds` (default 3600) for that migration
  and restores the previous command timeout. A second replica waits on the build's session advisory lock;
  `55P03` is raised only when `lock_timeout` is set, and the migration does not set it. The lock is released
  once. `dotnet ef migrations script` includes the Timescale reloption unconditionally, and the five build
  statements have to share one connection.

- **The trade-tape recorder stops on a TopstepX session conflict** (gh#757). The recorder and the
  trading platform share one login, and another login disconnects the platform.
  `MarketData__StopOnSessionConflict` defaults to true. A hub close that names a documented
  validate error (`invalid session` or `session not found`), or `POST /api/Auth/validate` returning
  `InvalidSession`, `SessionNotFound`, or HTTP 401, disconnects, waits
  `MarketData__SessionConflictBackoff` (default five seconds, from zero through two minutes), and
  does not reconnect. The probe uses only the token already held. It does not call `loginKey`,
  including when that token is inside the client's refresh window (about 54 minutes). An
  inconclusive probe does not reconnect and does not latch login: a fresh token is probed again
  on its own interval (one second, doubling to 30 seconds), and no fresh token stops the recorder
  instead of logging in, without closing login for REST tools. The held token is renewed with
  `POST /api/Auth/validate` whenever the venue client is configured, before the client's 54-minute
  refresh, so a quiet process does not call `loginKey` on a timer. A renewal failure closes login
  only while that token is still fresh. `ExpiredToken`, or a token that has reached its refresh
  window, allows a budgeted `loginKey` so the process can recover. The first attempt runs
  immediately; a failure, including the venue client returning the bearer that was just rejected,
  waits from 30 seconds, doubling up to 5 minutes. That login disconnects whatever session is live
  on the account, including a healthy trading platform. With the switch off, replicas (gh#772) kick
  each other about once per 54-minute cycle; with it on, the other replica latches until restart.
  A conflict with the switch off backs off the same way instead of re-validating every 30 seconds.
  A latched stop posts no further validate. Freshness follows a monotonic clock, which stalls
  across a Linux suspend; REST then fails until the next validate, at most 35 minutes. After a
  conflict stop, tools may keep using the held token until it ages out and then fail rather than
  calling `loginKey`. `mcp.tape.session_conflicts` and the `tape.session_conflict` span record
  `source` = `hub` or `api`. `mcp.session.renewal_refusals` and the `session.renewal_refusal` span
  record a refusal (`latched`, `outage`, `conflict`, `closed_suspecting`, `closed_probe`,
  `closed_backoff`, `closed_latched`). `mcp.session.renewal_reopens` records `expired` and
  `exhausted`. `mcp.session.recovery_logins` records each budgeted recovery attempt. This
  repository does not log the vendor's sentence. The venue client still logs its own text when its
  login methods run.

- **Scheduled tape export (gh#755, `R-10`).** `TapeExportWorker` writes `Trades`, closed `TapeCoverage`
  and `FootprintCells` as gzip CSV and Parquet under `TapeExport__Path` (default `/data/tape-exports`,
  a mounted volume the process does not create). Trades and coverage are one pair of files per contract
  per day; footprint files are per instrument and resolution because a cell has no contract.
  `TapeExport__Format` accepts only `csv.gz+parquet`. Off unless the transport is HTTP and
  `TapeExport__Enabled=true`. `TapeExport__Schedule` defaults to `06:00` UTC. The worker waits for that
  time and runs only while this process holds a recorder lease. A UTC day is copied only after it has
  ended and no open listen still overlaps it. Files are `yyyy-MM-dd.vN`, the manifest is renamed into
  place last, and a matching receipt hash is not read again. The export is additive: local rows, older
  generations, and Drive files are not deleted. Google Drive is a second copy, off unless
  `TapeExport__Drive__FolderId` and a service-account JSON or path are set. Prefer the path. Inline JSON
  is visible to anyone who can inspect the container. The scope is `drive.file` (ADR-0026). The same
  identity updates one file. A transient failure backs off. A permanent failure is not retried and keeps
  the last file id. `TapeExportReceipts` records `pending`, `drive_disabled`, `uploaded`, or `failed`.
  `export-tape` and `import-tape` archive or restore one day
  or every day; import refuses an unverified day and inserts nothing for it. `mcp.tape.exports`,
  `mcp.tape.uploads` and `mcp.tape.export.duration` record the pass, and spans `tape.export` and
  `tape.upload` trace it. Timescale `policy_retention` on `Trades` stays empty. gh#758's template uses
  `TapeExport__Schedule`, `TapeExport__Path` and `TapeExport__Format`, plus the Drive keys above.
  `Retention__*` is not read; dropping raw tape is out of scope and needs its own ADR.

- **`live` and `reason` on `get_footprint` and `get_volume_profile` (gh#728).**
  `live` true means this process is listening, not that the cells are current. `reason` is a closed
  code. A window that is not the ask — a gap at the start, a cut at the end, a hole, or a roll —
  is `covered.narrowed`, and `covered.end` is when the data ends. A read served with `live` false
  is counted, tagged with the reason, and only after the answer is actually returned.

- **`TradingRiskGate` (gh#711).** Central practice-only gate with allowlist, symbol denylist, per-order and
  daily caps, dry-run preview, and append-only audit rows before every outcome. Future MCP order tools will call
  this type
  instead of `IExecutionGateway` directly (ADR-0024).

- **`TradingExecutionOptions` — master enable, kill switch, allowlist, caps and symbol denylist (gh#708).**
  `Trading__Enabled` defaults to false. `Trading__KillSwitch` and an optional watched
  `Trading__KillSwitchFile` halt writes without redeploying; `Trading__AllowedAccountIds` is a secondary
  filter only and cannot override the practice-only stage rule in ADR-0024 v1. Caps:
  `Trading__MaxContractsPerOrder` and `Trading__MaxContractsPerDay`. No MCP trading tools or venue order calls
  ship in this change — configuration, validation, and refusal tests only.

- **`TradingAuditLog` — append-only trading audit table.** EF entity and migration for every trading attempt
  (preview and live): timestamp, account id, parsed stage, tool, idempotency key, request hash, dry-run flag,
  outcome, and venue error code — no secrets. Postgres triggers refuse updates and deletes (gh#709, ADR-0024
  Proposed §5, gh#707).

- **`available` on every bar-series payload.** `get_bars`, `get_latest_bars`, `get_session_bars` and
  `get_latest_session_bars` report `available.earliest` / `available.latest` — the first and last bar this
  call actually returned. Both keys are omitted when the series is empty. A requested window past the
  vendor's depth comes back short with no error; the timestamps are how a caller tells that from a quiet
  market. Paging at the silent 1000-bar cap and pacing at 50 requests / 30 seconds were already in the
  gateway; unit tests now drive that walk against a scripted `retrieveBars` (gh#695, `R-1.16`).

- **`adx`, `plus-di` and `minus-di` in the indicator catalogue, at Wilder's default 14.** Readable on
  `get_indicators` / `get_indicator_at` and on the session twins, at the primary period and at any additional
  `Indicators__AdditionalAdxPeriods` an operator configures. The three share one period: ADX is a smoothing of
  the spread between the DI, so separate windows would publish an ADX no pair of this server's own DI
  explains. `adx` warms up in `2n` bars where the DI need `n + 1` — it smooths a value that is itself
  smoothed — so a freshly rolled contract carries DI rows for buckets `adx` has none for. A flat series
  reports both DI as absent rather than zero, and a DX with no denominator restarts ADX's warm-up rather than
  resuming a value from before the break (gh#670).

### Removed

- **AWS CDK deployment infrastructure.** The `infra/` CDK application, OIDC deploy workflows, and related CI
  gates are gone. **`release.yml` ends at the GHCR push** (no post-publish deploy jobs). Run published images
  with the root `Dockerfile` and `docker-compose.yml` ([`documentation/deployment.md`](documentation/deployment.md)).
  ADR-0023 is superseded.

### Changed

- **MCP clients authenticate with `Authorization: Bearer <token>`** (gh#855, via #856). Both staging and
  production serve the static bearer token (`Mcp__Auth__Mode=StaticToken`, from the shared
  `MCP_HTTP_BEARER_TOKEN`) until an OAuth provider is chosen; this is the ADR-0021 exception. OAuth returns
  with a provider.

- **The GHCR image is private** (gh#849, via #854). Pulling `ghcr.io/adammarquette/marqspec.mcp.topstepx`,
  on Railway or with `docker pull`, needs a `read:packages` credential. On Railway that is Registry
  Credentials, which need the Pro plan. `bootstrap.sh` step 5 reports a private package as expected.

- **Server and recorder restart retries go from unset (null) to 100** (gh#848, via #853). Railway restart
  policy stays ON_FAILURE with `restartPolicyMaxRetries: 100`, so a `Store__Required` exit rides out a
  Postgres outage of a couple of hours. The first deploy of this release plans `null -> 100` and redeploys
  both services once. Checked by `[app-restart]`.

- **The `postgres-data` volume region is pinned to `us-east4-eqdc4a`** (gh#850, via #852), so plans stop
  trying to null it and production's volume is created in the same region. Checked by `[pg-volume]`.

- **A swallowed daily-cap release follows the same post-send rule** (gh#780). When the coordinator reports
  `LastReleaseFailed` and no cleanup exception was stored, a send that has already started is
  `OutcomeUnknown` and is not safe to retry. The result keeps the acked broker order id and the parsed
  stage in the outcome-unknown cases, and leaves the id null when nothing was sent. The id is not kept
  when the send throws, or when the audit write fails after the ack.
  A release that fails before the send leaves the refusal that was already decided.

- **Railway staging deploy and production promotion** (gh#758). These are manual workflows. `railway-staging`
  succeeded on 2026-10-29 (7:40 and 8:40 PM CT); `railway-promote` has not run against production yet.
  `railway-staging` deploys a GHCR tag+digest to staging (template checks, saved plan,
  `/health` identity, synthetic seed), then records the digest that passed. `railway-promote` deploys only
  such a digest to production, behind the `production` environment. `railway-staging-preflight` reports what
  staging is missing (names only), and `railway-seed-check` keeps the seed in step with the migrations.
- **Railway deploy template** (gh#758). `.railway/railway.ts` describes three image-sourced services:
  `postgres` (Timescale pg17, pinned by digest), a public `server` behind the static bearer token (gh#855),
  and a private single-replica `recorder`. Both server roles run one pinned image, and `/health` reports its
  tag and digest. Production and staging keep Postgres on the `postgres-data` volume (gh#846); other
  environments are disposable, with no volume and no export.
  Secrets are Railway shared variables. A new `railway-template` CI job checks the template offline for every
  environment name; it is not a required check yet. `no-order-path` now refuses any `Trading__Enabled` in
  `.railway/` that is not the literal `"false"`. Nothing is deployed by this change. ADR-0025 (Railway as the
  target) is a draft; retention keys are proposed names only, pending their own ADR. See
  [`documentation/deployment.md`](documentation/deployment.md#railway-gh758).
  The gh#755 tape export stays off everywhere: the image now drops root itself (gh#767, this release), but the
  template keeps export blocked until `EXPORT_UNBLOCKED` is flipped in a follow-up config PR; the check
  already enforces the #765 contract for when it is enabled. Both checks read env keys the way .NET does
  (case-insensitive, `:` equals `__`) and refuse colon keys, colliding keys and miscased known keys.

- **Tape export uploads hold a session lock, not a transaction lock** (gh#755, gh#767, gh#774).
  `pending` commits before the Drive call and the file id commits after, on one direct connection for
  the pass. That connection is not pooled, sets `lock_timeout` and TCP socket keepalive (not Npgsql's
  keepalive query), and a drop fails that file without aborting the rest. `IdentityBusy` and `LockLost`
  record a span and a counter. A lock lost after the bytes land is not counted as uploaded. A deadline
  during backoff records `Timeout` with reason `upload_timeout` and continues.
  Transient retries honour `Retry-After` up to 30 seconds. The Google client's own 503 backoff is off.
  Railway allows one volume per service, mounted at `/data`. The image entrypoint that
  prepares it now exists (gh#767, via #860): it refuses symlinks, uses `chown -h`, and does not `chown -R`
  the volume. An unwritable path inside the application is still logged and skipped. The recorder's
  tape-export config is still off: the template (gh#774) blocks export until `EXPORT_UNBLOCKED` is flipped
  in a follow-up config PR.
- **`no-order-path` now gates the order path instead of forbidding it** (gh#718, ADR-0024). The required
  check of the same name changes meaning: from "no order path exists" (ADR-0002) to a tripwire for "orders
  only through `TradingRiskGate` -> `IExecutionGateway`, `Trading__Enabled` off by default, Practice accounts
  only". It discovers product projects (any csproj without a test SDK / `IsTestProject`), fails on any search it could not run, confines order names and the
  gateway to the seam (Program.cs to its `AddScoped` registrations), checks the master-switch default across
  options, code (including `nameof(Enabled)` and `["Enabled"]` key idioms), appsettings, compose, Dockerfile and `.env.example`, requires the gate at
  `Configuration/TradingRiskGate.cs` with the disabled/halted check first in every member, and requires
  `Gate=ADR-0024` tests that actually execute. Railway variables are outside what CI can see.
  New: `scripts/check-no-order-path-selftest.sh`, `scripts/check-gate-tests-ran.sh`, CODEOWNERS entries for the
  allowlisted files.

- **Default `MarketData__Instruments` includes the common micros.** The shipped list is
  `ES,NQ,MES,MNQ,MGC,MCL` — the same string in `MarketDataOptions`, `.env.example` and compose —
  so MES / MNQ / MGC / MCL no longer return "Unknown instrument" out of the box (gh#694).

### Fixed

- **`get_footprint` and `get_volume_profile` under stdio.** When this process is not the recorder,
  the closed window is aggregated from stored prints in memory and nothing is written. `live` is
  false. A window up to now is cut back to the last closed run (`covered.narrowed`). The ask
  is floored to the bar open before the ledger confines it, on both paths, so an edge bar the
  tape covers is complete and `covered.start` is that open. The end is aligned up to the bar
  close before the ledger confines it, so an edge bar the tape covers is complete and
  `covered.end` is that close. A ledger that begins later in the bar is not backdated over a
  hole, and a ledger that ends sooner is not extended past the tape. A window
  with no closed tape still refuses and names a separate HTTP recorder; it does not say to stop
  one. A claim this process lost still refuses. The still-open sentinel is not served as history
  (gh#728, R-5.8, R-9.6).

- **The OAuth refusal line cannot be forged.** `LogText.Sanitize` escapes CR, LF, the other C0/C1 controls,
  U+2028, U+2029, the bidi overrides and isolates, LRM, RLM, ALM, ZWSP, BOM, a lone surrogate, and a literal
  backslash, and an opening bracket, then caps the escaped text — on an escape boundary, and not through a
  surrogate pair — so an 8 KB control-character path cannot expand to about 48 KB. Escaping the bracket keeps
  a caller-supplied ` [truncated]` distinct from one that already contains a backslash, and distinct from the
  suffix the cap appends. The gate logs method, path, reason, `sub` and `client_id` through it, and the
  `reselect-bars` command-line refusal does too. The token is still never logged (gh#747,
  [ADR-0007](documentation/adr/0007-dual-transport.md)).

- **Migration command timeout (gh#756, PR #761).** The previous command timeout is restored when
  `MigrateAsync` throws, including when a migration command fails, and when the call is cancelled. Startup
  passes the host stopping token into that migration, the same token the reach probe already uses. The
  index-build probe and unlock use the migration command's timeout, on the async failure path as well as
  the sync one. The async unlock uses the async query API. An unlock that throws a database, timeout, or
  invalid-operation error is logged and does not replace the original command error. A non-fatal failure
  while resolving or writing that log is discarded. Out of memory and the other fatal exceptions still
  propagate. A missing logger is `NullLogger`. Cancellation still propagates.
  `documentation/deployment.md` records that a missed Railway healthcheck stops the failed container and
  marks the deploy failed, while the previous deployment keeps serving. The image build does not count:
  the window starts after deploy. Size it as the startup wait plus the command timeout plus about 300
  seconds. A Railway `healthcheckTimeout` overrides `RAILWAY_HEALTHCHECK_TIMEOUT_SEC`. The server and the
  recorder both migrate against the same advisory lock. Their waits overlap. The second service's wait is
  one call, cancelled at the command timeout with `57014`. If the first index-build migration runs close
  to that timeout, redeploy the second once the first is healthy. A plain-Postgres index-build migration
  on `Trades` blocks writes for its duration. The seven-day ceiling stays a typo guard.

## [0.5.0] - 2026-09-11

A **minor** bump: a published release now deploys staging by digest (then production
behind `aws-production`), the shipped indicator catalogue lists the additional EMA and
SMA periods a default deploy had been omitting, staging keeps the trade tape on,
Cognito accepts the known MCP-host callbacks, daily dumps land in S3, and the Fargate
sidecar exports OTLP to CloudWatch rather than Grafana Cloud. `v0.5.0-rc.1` was a
throwaway staging deploy of the immutable OIDC-subject fix; this heading is the first
published 0.5.0.

### Added

- **A published release deploys staging by digest, then production behind `aws-production`.**
  `release.yml`'s `publish` exposes the image digest; `deploy-staging` assumes `GitHubDeploy-staging`
  with no Actions environment and passes `ImageDigest` and `Version` as CloudFormation parameters;
  `deploy-production` waits on the literal `aws-production` environment, starts an EFS backup
  only after a successful describe names a filesystem (a failed describe stops the deploy),
  and deploys the same digest.
  `deploy.yml` redeploys or rolls back either environment from a version tag
  (`gh workflow run deploy.yml --ref main`). The stack writes SSM history; the pipeline never
  `put-parameter`s and never reads `{{resolve:ssm}}` to decide what runs (gh#520, ADR-0023 §5).
  This repository was created after GitHub's 2026-07-15 immutable OIDC cutoff, so both deploy
  roles trust `repo:owner@id/name@id:…` — a name-only `repo:owner/name` subject does not match.
  `v0.5.0-rc.1`'s first `deploy-staging` failed `AssumeRoleWithWebIdentity` on that mismatch.

- **Daily `pg_dump` to S3 from a two-container scheduled task.** The Timescale image's
  `/usr/bin/aws` crashes (`KeyError: opsworkscm`), so the dump writes to an ephemeral volume
  and `aws-cli` by digest uploads it. The dump container is non-essential so ECS accepts a
  `SUCCESS` `dependsOn`. Expiration on the versioned bucket is `NoncurrentVersionExpiration`
  at 90 days plus expired-delete-marker cleanup — a current-version expiration only writes a
  delete marker and left bytes billed. EFS AWS Backup remains crash-consistent, not a restore
  (gh#522).

- **The Fargate OTLP sidecar exports to CloudWatch, not Grafana Cloud.** The collector
  targets X-Ray, CloudWatch Metrics and CloudWatch Logs under SigV4 on the task role. The
  `otel` shell is gone so nothing secret remains in the template. The CloudWatch logs
  exporter writes only to an existing stream, so the stack creates `AWS::Logs::LogStream`
  `otlp` on the server group (gh#646).

- **The `claude-connector` code-grant door accepts the closed MCP-host callback allowlist,
  not Claude Cowork's URL alone.** Same confidential client. Cognito matches exact redirect
  URIs; a sixth host is a stack PR. The five registered callbacks are Claude Cowork, Cursor
  Desktop (`http://localhost:8787/callback`), Cursor Cloud / Agents, Gemini CLI
  (`http://localhost:7777/oauth/callback`), and the stable ChatGPT Apps redirect (gh#656).

### Changed

- **The shipped indicator catalogue now lists additional EMA periods 9, 10, 13, 21, 24, 48, 200 and SMA
  periods 9, 22.** Primaries stay 20. The three copies — `.env.example`, `docker-compose.yml`
  defaults, and `ServerConfiguration.Fixed` — carry the same two strings; ATR, RSI, MACD,
  Bollinger and rolling-VWAP additional lists stay empty. The C# `IndicatorOptions` class
  defaults for the additional lists stay empty, so a hand-built test catalogue that omits them
  still computes only the primary. `get_market_snapshot`'s map stays primary-only
  ([ADR-0018](documentation/adr/0018-period-selection-among-configured-periods.md), gh#659).

- **Staging records the trade tape by default.** `RecordTapeDefault` on `topstepx-mcp-staging` is
  now `true`, matching production. `WarmIndicatorsDefault` on staging stays `false`. Volume
  profile and footprint have no backfill; a staging MCP that only answers a leftover window is
  not a rehearsal of production (gh#660, ADR-0023 §12). Local compose still defaults
  `MarketData__RecordTape` to `false`. The CloudFormation `RecordTape` Description and
  `RecordTapeDefault` XML no longer tell operators to turn it off after a measurement.

- **The deployment runbook and ADR-0023 now quote the v0.4.0 staging live state** —
  `CREATE_COMPLETE` observations, the v0.4.0 digest, filled secret ARNs, SNS confirm, Cognito
  user, six shell keys, sidecar-kill path, and the WAF log-group orphan — rather than leaving
  those as outstanding first-deploy steps (gh#519).

- **`deployment.md` now has the remaining operator paths** — which release is running, secret
  rotation, scale-to-zero, and a failed-deploy dispatch — with staging output shapes.
  Copy-paste of which-release reads the live task definition rather than hardcoding a
  revision. First-month Cost Explorer is still missing (gh#523).

- **The 2026-09-11 remaining-cash EFS tape measure is quoted, and the write-up does not close
  what it did not measure.** The window that ran stayed under every stated trigger; cash-open
  insert p99 and the first eligible `compress_chunk` remain unmeasured. 16.5 ms was
  `compress_after` ineligibility, not a 120 s reading. Do not approve the first
  `aws-production` run until gh#525 closes or a dated ADR-0023 entry says production went
  first (gh#525).

- **The coordinator contract now writes the parallel cohort loop** — post-merge scan, parallel
  default, pipeline refill, rebase, live-stack mutex, and who re-dispatches — so a session
  does not wait for the user to restate them (gh#651).

## [0.4.0] - 2026-09-09

A **minor** bump: session-bar and session-indicator MCP tools, OAuth 2.1 on the HTTP
transport, volume-based historical contract selection, OpenTelemetry, and the AWS
deployment as code — merged onto `develop` since `[0.3.1]` without a release of their
own.


### Added

- **Indicators are projected over session series too, and two tools read them:
  `get_session_indicators(symbol, session, indicator, fromUtc, toUtc, period?)` and
  `get_session_indicator_at(symbol, session, indicator, asOfUtc, period?)`.** One value per **whole trading
  session** rather than per bar, stored in a new `SessionIndicatorValues` table keyed
  `(Venue, Instrument, Session, Indicator, Period, BucketStart)` — the resolution table's key with the
  session name where the bar size sits, and `BucketStart` the session bar's opening instant. The windowed
  form answers `{ symbol, session, indicator, period, values: [{ tradeDate, t, v }], contracts }`, one entry
  per trade date that **has** a value; the as-of form answers `{ value, tradeDate, bucketStart, contractId }`
  from the last session that had **closed** at or before the moment asked about, so a session still in
  progress is never answered from, and **cannot-measure drops the `value` key** so the whole reading arrives
  as `{}` — test whether the key is there, never whether it equals null. **Both read stored series only**:
  the vendor is never called and no session bar is built here, so a window whose sessions
  `get_session_bars` or `get_latest_session_bars` never covered answers with no values at all. **`period`
  counts sessions** — an `sma` at 20 over `rth` is twenty trading days inside one contract run — and it
  selects among the operator's configured periods on `get_indicators`' terms. **Asking for `vwap` on a
  session series is an error naming `vwap-rolling`**, not an empty series: session-anchored VWAP weights a
  session's own volume distribution and a session that *is* one bar has none. It is one projection and not
  two — a `SeriesKey` picks which pair of tables a pass reads and writes, and the seeding, the contract
  segmenting, the rounding, the reconcile and the whole-series guard are the same code, so the two kinds
  cannot drift apart on a number. A session read projects inside the unit of work that writes its bars —
  **when that pass changed them**: a bar upserted, a stale one reconciled away, or a row discarded as built
  under a definition that no longer holds. So session bars never commit without the values they justify, and
  a **warm** session read pays no projection at all rather than recomputing the whole series for an empty
  diff on every call. **Three things change for operators.**
  `rebuild-indicators` now walks the distinct session series `SessionBars` holds as well as the resolution
  series in `Bars`, and boot-time warm-up (`MarketData__WarmIndicators`, HTTP only) replays them too — both
  do more work than before, in proportion to the session history kept. **The projector's and rebuilder's
  structured-log templates now carry `{Series}`** — `ES 5m`, `ES rth` — where they carried `{Instrument}` and
  `{Resolution}`, so a saved log query keyed on the old fields returns nothing and must be re-pointed. And
  `mcp.cache.reads` and `mcp.indicator.projections` now carry a **`session` tag in `resolution`'s place** on
  a session series, never both and never a sentinel resolution; `series` is unchanged and still names the
  cache, so the resolution flavour emits exactly the tags it always did and existing panels are untouched.
  Known limits: the fill's *bars and values commit together* rests on inspection rather than on a
  failed-retry test, there is no concurrency suite for the `SessionIndicatorValues` write, and a value stored
  under a period the catalogue was later reconfigured away from is not reconciled — a pre-existing rule of
  this projection, now true of session series too. The [tool catalogue](documentation/mcp-tool-catalog.md),
  the PRD (`R-2.14`, `R-2.15`, `R-5.12`), the [data dictionary](documentation/data-dictionary.md) (§12), the
  [architecture doc](documentation/architecture.md) and
  [ADR-0006](documentation/adr/0006-indicators-as-projections.md),
  [ADR-0014](documentation/adr/0014-indicators-are-projected-on-read-too.md) and
  [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md) — each gaining a dated
  update — are updated in the same change (gh#501, gh#496).
- **Session bars are reachable from the MCP surface: `get_session_bars(symbol, session, fromUtc, toUtc)` and
  `get_latest_session_bars(symbol, session, count)`.** One OHLCV bar per **whole** trading session — the day,
  the overnight, or any named slice of it — derived from the cached base series rather than fetched as a bar
  that size, over the four shipped sessions `full` (17:00→16:00 Central, 60-minute base), `rth`
  (08:30→15:00, 30), `asia` (17:00→02:00, 30) and `europe` (02:00→08:30, 30). The windowed form returns one
  row per trade date whose **whole** session lies inside the window; the count form anchors on the last
  session whose close is at or before now and never the one in progress, so it answers with the sessions
  before today's rather than with a partial one. Both answer `{ symbol, session, baseResolutionMinutes,
  bars: [{ tradeDate, t, closeUtc, o, h, l, c, v }], absent: [{ tradeDate, reason, expectedBuckets,
  missingBuckets }], fetchedBuckets, venueRequests, contracts }`: **a session this server could not build
  whole is an `absent` entry with a reason — `Incomplete`, `SpansRoll`, `ProvenanceUnknown` or `NotClosed` —
  and never a bar with holes in it**, and the two lists partition the trade dates asked for, so among the
  sessions a window wholly contains a date in neither list is a day the calendar says did not trade. Their
  own tool type rather than a `session` argument on `get_bars`
  ([ADR-0017](documentation/adr/0017-one-tool-type-per-concern.md)), since a session bar is defined on the
  CME trade date rather than on the bucket grid and carries a second list `get_bars` has no place for.
  `contracts` is built from each session bar's single contract id — a session whose base bars disagreed is
  `absent` rather than spliced — so a roll falls *between* two trade dates and `contracts.span` reads
  `Unknown` only when no session bar could be built at all. **Refused rather than truncated on either cap,
  and every refusal fires before the store or the venue is touched**: a window is checked for emptiness, then
  against the calendar horizon, then against `BarGapDetector.MaxBucketsPerPass` counted in **base** buckets,
  then against the row cap on trade dates; a count is checked against `MaxRows`, then the horizon, then the
  bounded closed-session walk of four calendar days per session plus fifteen, then the same base-bucket cap
  over the covering window it would read. `fetchedBuckets` and `venueRequests` are the base series' numbers,
  and `venueRequests == 0` is the exact test that **no bars were fetched** rather than that the vendor went
  untouched — a read whose gaps the coverage ledger covers still resolves the instrument's contract list, so
  it is venue-dependent and raises with the venue down (gh#504), and a session read's covering window spans
  the overnight so the warm path is always that case. **A repeat is not free until the third read**: the
  first fetches the bars, the second discovers and memoises the ranges the venue has none for, and the third
  is the one served from the store. The
  [tool catalogue](documentation/mcp-tool-catalog.md), the PRD (`R-1.13`, `R-5.11`), the
  [architecture doc](documentation/architecture.md)'s *session read* section and
  [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md) — which gains a dated update
  for the tool surface — are updated in the same change, and the 1,380-and-above resolution refusal now names
  the two tools rather than promising them (gh#500, gh#496).
- **`reselect-bars <symbol> <fromUtc> <toUtc>` — the one verb that rewrites stored provenance, bounded and
  counted.** A read fills what the store lacks and never rewrites a bucket that already carries a contract,
  so a window filled before the volume policy keeps whatever contract it was filled under. This is the
  operator's remedy. It re-decides **every resolution series the store holds** for the instrument inside the
  window, each in its own transaction, with **nothing pinned** — each trade date goes to the candidate that
  carried the volume, ties to the nearer expiry. **The window is widened to the whole trade dates it
  intersects and never narrowed**, because deciding a day from part of its volume and rewriting only that
  part would leave two contracts inside one day; both windows are logged, and a series held only in the
  widened part is re-decided too. It **deletes** the buckets the new winner does not restate — those another
  contract held, and, counted apart, those carrying no contract at all — and every `BarCoverage` claim
  **overlapping a trade date that actually received a winner**, for every contract, since a settled memo
  straddling a re-decided day would suppress the next read of it; a slice nobody could decide leaves its
  claims standing. Indicators are re-projected in the same unit of
  work, unconditionally, so a delete-only run leaves no value standing over a bar that no longer exists —
  **for every `(Indicator, Period)` pair the catalogue computes**, which is the projection's own scope: a
  value under a pair the catalogue was later reconfigured away from is not walked and survives the delete
  (gh#571). The
  report is log lines: one per series — bars revised, removed, unattributed rows removed, trade dates
  changed, dates decided by a tie, coverage claims dropped, venue requests — and a closing summary naming the
  window asked for beside the one re-decided, with the same counters **except the coverage claims, which
  appear per series only**, plus the series and slices it skipped.
  A resolution whose widened window is
  wider than one pass will enumerate is **skipped loudly** rather than trimmed, and a run that finds no
  stored series warns instead of reporting the zeros an already-correct window reports. **It migrates the
  store first**, where `rebuild-indicators` skips migration entirely, because this one writes. Exit **0** on
  a finished run, **2** on a refused command line — an unserved symbol, a non-ISO-8601 instant, an empty or
  inverted window, one past the calendar's horizon — refused **before the store is touched**, and **3** when
  the run *stopped*: an unreachable store, or a plan that degraded for the whole window. **Exit 3 does not
  mean nothing was written** — one unit of work per series, so an earlier series may already be committed,
  and the per-series lines say how far it got. Both verbs now dispose the host before returning, so the last
  log lines are flushed rather than dropped at process exit.
  [ADR-0020](documentation/adr/0020-historical-contract-selection.md) §5 is the record and `R-1.15` the
  requirement (gh#506, gh#497).
- **History is fetched from the contract that carried the volume; the present still comes from the venue's
  own pick.** A read now cuts what it owes the venue in two. The **present band** starts at the first bucket
  of the store's trailing run of the venue-front contract — `BarCacheService.TenureStartAsync`, two
  `AsNoTracking` queries unscoped by resolution, a bucket with no contract counting as *not* the front's —
  and falls back to `now − PresentHorizon`, **seven days**, only on a store holding no such run. That band
  is fetched exactly as it was before: the same pages, the same `requests++`, the same forming-bar drop, and
  a warm `get_latest_bars` costs the `venueRequests` it always did with zero contract lookups. Everything
  **older** is history: `HistoricalRangePlanner.PlanSlices` cuts it at each trade-date boundary where the
  registry cycle's candidates change (a binary search on the same `BarSessionCalendar.TradeDateFor` the
  fetch will ask, so the cut lands where the trade date actually turns), `ContractDirectory.FindAsync`
  confirms each constructed id against the venue before it is asked, each surviving candidate is paged
  through the same paced walk, and `HistoricalContractPolicy.Decide` keeps per trade date the bars of the
  contract with the most volume — ties to the nearer expiry, and a trade date the store already holds an
  attributed bar for keeping the contract it is recorded under **when that contract is among the ones that
  answered bars for the date**, volume deciding when it is not. That pin is read by
  `StoredContractByTradeDateAsync`
  from the trade dates rather than from the caller's window so half a day is never one contract and half
  another. **The behaviour change is plain: a historical range may now be served from a contract the venue
  did not mark active**, and `contracts.segments` therefore reads as one run per roll in expiry order rather
  than two interleaved by when each stretch was fetched. **Existing attributed rows are not rewritten** — a
  read fills what the store lacks and nothing more; re-deciding a window is `reselect-bars`' verb (gh#506).
  Selection runs *outside* the transaction, before `ApplyAsync`, so a loser's bars are never written and
  then deleted. The coverage ledger is consulted per slice against that slice's own candidate set — the
  `.Take(1)` is gone — and a candidate that answered nothing records its emptiness under its own id, cut at
  `SettledHistoryAge` so the settled part is permanent while only the young remainder carries the
  fifteen-minute TTL. **Degradation is loud, and it takes two shapes.** An instrument the registry does not
  serve, and a front whose expiry does not read against the cycle, end the plan for the **whole read**:
  every range becomes one present slice on the venue's pick — today's behaviour exactly, memoisation
  included, since an empty answer from that contract is a true statement about *it* under the per-contract
  ledger, and a later read whose candidate set is wider still asks the others — with a `LogWarning` naming
  the instrument and the front, and the cycle where there is one. Only the narrower case, a **stretch no constructed candidate is
  listed for**, withholds the claim: that slice alone falls back, with a `LogWarning` naming the range, and
  writes **no** memo, so the next read asks
  again. Counters stay honest: `GapFilled` still counts ranges rather than slices, every candidate's history
  pages count in `venueRequests` — a cold historical window costs about **K×** a single contract's, K being
  the candidate depth, two on the equity indices and silver and three on gold and the energy products — and
  the `find_contract`
  lookups are on the platform meter beside `resolve_contracts`, never in `venueRequests`. `Domain` is
  untouched; the policy, the cycle and the expiry arithmetic are consumed as gh#502 and gh#503 left them.
  [ADR-0020](documentation/adr/0020-historical-contract-selection.md) is the record, `R-1.14` the
  requirement, and `R-2.7` and `R-3.5` gain what the seams cost a long series — four a year on MES, six on
  MGC's listed cycle, twelve on MCL, and an indicator whose warm-up outruns one tenure never producing a
  value (gh#354 is the remedy) (gh#505, gh#497).
- **The host counts what it is for: cache hits and misses, venue calls, gap fills, tape ticks, hub
  reconnects and claim hand-offs.** One `Meter` and one `ActivitySource`, both named
  `MarqSpec.Mcp.TopstepX`, registered once and subscribed by `ConfigureTelemetry` beside the framework
  sources it already reads. Eight instruments — `mcp.cache.reads` (`series`, `outcome` = hit/miss/partial,
  `symbol`, `resolution`), `mcp.venue.calls` and `mcp.venue.call.duration` (`operation`), `mcp.gap.fills`
  (`reason` = absent/gap/unattributed), `mcp.tape.ticks`, `mcp.tape.reconnects` (`transition`),
  `mcp.tape.lease.changes` (`change` = acquired/refused/lost) and `mcp.indicator.projections`
  (`indicator`) — plus two spans under the SDK's `tools/call`, `venue.<operation>` per vendor request and
  `cache.<series>` per cache-aside read. Whether a read was a cache hit or a venue round trip is the number
  the cache-aside design is judged on (`R-1.1`, `R-1.3`) and it was invisible from outside the process; the
  market hub runs over SignalR, which nothing instruments, so a silently dead subscription looked exactly
  like a quiet market. Every tag value comes from a closed vocabulary, an instrument symbol or a resolution
  — a unit test enumerates the keys and refuses a timestamp, a contract id or vendor free text, because a
  counter keeps one accumulator per distinct tag set for the life of the process. Registered
  unconditionally and subscribed only when `Otel__Endpoint` is set, so an unconfigured host is exactly as
  quiet as before and no call site carries an "is telemetry on" branch. `ProjectXMarketDataGateway.Guarded`
  moved out to `VenueCallGuard` unchanged, so the funnel every vendor call goes through has a test for the
  first time. The checked-in Grafana dashboard gains a row for all eight, and its opening note no longer
  claims the page carries nothing of this repository's own. `Domain` is untouched
  ([ADR-0006](documentation/adr/0006-indicators-as-projections.md): a `Meter` is a process-wide singleton).
  [ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md) gains a dated update naming these as
  the stable surface, and [architecture](documentation/architecture.md) gains *What the host measures*
  (gh#532, gh#536).
- **`Mcp__Auth__Mode` — the HTTP transport authenticates in one of two modes, and the gate stays global.**
  `StaticToken`, the default, is byte for byte what every launch did before: one shared secret,
  `Mcp__HttpBearerToken`, compared in fixed time — the local and compose mode. `OAuth` makes the server an
  OAuth 2.1 resource server for the non-loopback instance
  ([ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md)): every call to `/mcp` carries
  an access token Amazon Cognito issued (`Mcp__OAuth__Issuer`), verified against the keys discovered from the
  issuer's OpenID configuration — RS256 only, signed only, an `exp` required, 60 s skew, the issuer compared
  byte for byte by an explicit validator (the handler would otherwise also trust whatever `issuer` the
  discovery document names, measured in review) — and then checked for what a Cognito access token carries
  *instead of* an audience:
  `token_use == access`, one `client_id` in `Mcp__OAuth__ClientIds`, and `Mcp__OAuth__RequiredScope`
  (default `topstepx-mcp/read`) present as a whole entry of the `scope` claim. A refused call answers `401`
  with `WWW-Authenticate: Bearer resource_metadata="…", scope="…"`, and the RFC 9728 document that names —
  `/.well-known/oauth-protected-resource` and `…/mcp` — answers unauthenticated with `Mcp__OAuth__ResourceUrl`
  echoed exactly as entered, so the connector can find the issuer before it has a token. `/health` answers
  without a credential under both modes; every other path stays behind the gate under both. Startup refuses
  an incomplete OAuth section naming the key, an `http` issuer off loopback, a resource URL that is not the
  `/mcp` endpoint, and **both directions of two modes at once** — the coupling ADR-0021 stated is now a
  check. The accepted principal's `sub` and `client_id` reach the log scope; the token never does. Stdio
  reads none of it. Pinned by 122 unit tests against an in-process stub issuer with a key generated for the
  run — no test reaches the network — and **not yet measured against a real Cognito pool**, which gh#517
  builds ([ADR-0007](documentation/adr/0007-dual-transport.md) 2026-09-06 update, gh#512, gh#509).
- **`infra/` — the AWS deployment as code, synthesised and asserted in CI with no credentials.** A CDK app
  in C# joins the solution ([ADR-0023](documentation/adr/0023-aws-deployment-topology.md) §7): one
  `EnvironmentStack` instantiated for production and staging from the same class, differing only in its
  props — the root domain, the environment name, the zone mode (looked up, or created and delegated) and
  the two tape flags — plus the `GitHubOidcStack` with the two deploy roles and their exact trust
  conditions. Per environment: a VPC over two AZs; the four security groups in loopback's role; one ALB with
  the `*.<root>` ACM wildcard, HTTPS 443 defaulting to 404 with one host rule, HTTP 80 answering 301, a
  target group probing `/health` on 8080, idle timeout 600 s and access logs; the released image **by digest
  from a CloudFormation parameter** with no default, and the Timescale image by digest on an EFS access point
  as uid/gid 1000, one task each, old-stops-before-new with circuit breaker and rollback; three empty secret
  shells for gh#519 to fill, the SSM deployment history, 30-day log groups, a daily 35-day AWS Backup plan,
  and `RETAIN` on delete **and** on replace for everything stateful. 107 template tests pin all of it,
  including that every `.env.example` key outside the compose-only set reaches the task and that no image
  reference contains `:latest`; `build & unit tests` runs them and then `cdk synth --no-lookups` through a
  pinned CLI. **The tasks' outbound path is deliberately undecided**: it is a required stack property with no
  default, every shape it admits is asserted and synthesised, and the choice stays the maintainer's on
  ADR-0023's decision log. No deployment exists yet — that is gh#520 (gh#516, gh#509).
- **Amazon Cognito as the authorization server, in the same stack.** Per environment: a user pool with
  self-sign-up off, optional TOTP MFA and no SMS role, `RETAIN`; the `topstepx-mcp` resource server with
  its one `read` scope; the confidential `claude-connector` client on the authorization-code grant alone,
  scopes `openid topstepx-mcp/read`, callback `https://claude.ai/api/mcp/auth_callback` and no other,
  one-hour access tokens and rotating refresh tokens; the `deploy-check` client on `client_credentials`
  alone with no callback; the Cognito-provided prefix domain; two empty secret shells for the client
  secrets; and four outputs that never name a secret. **`Mcp__OAuth__Issuer` and `Mcp__OAuth__ClientIds`
  now reach the server task as `Fn::GetAtt` of the pool and `Ref`s of the two clients — never literals — and
  the deferral gh#516 wrote for them is gone**, so the task no longer refuses to start on an incomplete OAuth
  section and the catalogue-parity test demands both keys. 139 template tests, each new one proven red by
  mutation. The discovery-document measurements wait for the first credentialed deploy
  ([ADR-0023](documentation/adr/0023-aws-deployment-topology.md) 2026-09-07 Cognito entry, gh#517, gh#509).

- **`Store__StartupWaitSeconds` — how long startup waits for a store that is not answering yet.** `0` by
  default, which is one probe and no delay: byte for byte what every launch did before, and what compose
  wants, since its `depends_on` is a `pg_isready` health gate. It exists for a deployment with **no
  cross-service ordering**, where the server can reach the migration before Postgres answers and a single
  probe leaves the task degraded for its whole life — healthy, and serving refusals — until someone restarts
  it. A non-zero bound retries with backoff capped at five seconds, logging each attempt at Information
  against the same named target. Range `0..600`, `ValidateOnStart`, and **refused rather than clamped**
  outside it: reading `-1` as `0` would leave an operator believing a wait is configured. It does not make the
  store required — an absent store still degrades to a refusal at the point of use
  ([ADR-0007](documentation/adr/0007-dual-transport.md)), and a migration that fails against a database which
  *did* answer still fails the process (gh#514, gh#509).
- **[ADR-0023](documentation/adr/0023-aws-deployment-topology.md) — the AWS deployment topology.** A decision
  record only; **no code, no workflow, no AWS resource changes with it**. It carries the shape
  [ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md) decided and records the
  maintainer's 2026-09-06 choices on the AWS epic: one CDK stack in C# under `infra/`, in the solution and
  synthesised in CI with no credentials, instantiated once for a production zone and once for a
  delegated staging zone (the staging-label spelling stays a caveat until gh#519 confirms it); one
  Application Load Balancer per environment as the whole edge, no sidecar; **ECS Fargate with two services**
  — the released GHCR image **by digest, never `:latest`**, and `timescale/timescaledb-ha:pg17` by digest on
  an EFS access point, **not RDS**, which has no TimescaleDB and would make `SchemaTests` describe a database
  nobody runs; **one server task per environment**, because MCP sessions are in memory, the tape lease is
  per instrument and migrations run at startup — so a migration before a rollback must be additive
  (gh#529); Amazon Cognito in the same stack as the issuer, a prefix domain by default; GitHub OIDC deploy
  roles with no long-lived key, and a new `aws-production` environment for the production approval while
  the staging job carries none. The review corrections are folded in with their rejected first drafts named:
  the digest as a CloudFormation parameter rather than an unversioned `{{resolve:ssm}}` that would not
  redeploy, `RemovalPolicy.RETAIN` on everything stateful, the staging OIDC role trusting `refs/heads/main`
  as well as `v*` tags, and a two-container backup task because the Timescale image has no AWS CLI. EC2 +
  EBS is the named escalation if gh#525's EFS measurement crosses the threshold that card states first;
  telemetry on AWS is cross-referenced to
  [ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md), not re-decided. ADR-0021 gains a
  dated update pointing here (gh#509, gh#511).
- **`GET /health` — the one path that answers without a credential.** `200 application/json` with
  `{status, store, version, digest}` and no `Authorization` header; **every other path, method and casing
  stays behind the bearer gate**, `/healthz`, `/health/anything` and `/Health` included. A load balancer's
  target-group probe has none to send, so without it a task in
  [ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md)'s shape answers 401 to the only
  request that decides whether it lives. The gate stays global and deny-by-default, and the carve-out is a
  **terminal branch rather than a mapped endpoint** — `WebApplication` runs every endpoint after every
  middleware whatever order they were added in, so a `MapGet` in the same position is answered 401 by the
  gate, measured. Not `MapHealthChecks`: `store` is the startup probe's answer already in hand, so a probe
  every 30 s opens no connection, and an unavailable store is still `200` because this is liveness, not
  readiness. `version` and `digest` come from the optional `Deployment__Version` /
  `Deployment__ImageDigest`, `unknown` when unset — nothing here declares a version in a file
  ([ADR-0001](documentation/adr/0001-tag-driven-versioning.md)), so a running task can only be told which
  release it is by the deployment that started it. Nothing about the venue, the token or the connection
  string appears in the body. `BearerTokenGate` also gets its first tests of its own (gh#513, gh#509,
  ADR-0007's 2026-09-06 update).
- **Named sessions are configuration, and a session bar is stored as a real series keyed by trade date
  (`R-1.12`, [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md), gh#499).**
  `MarketData__Sessions__<name>__Window` and `__BaseResolutionMinutes` bind on the dictionary-by-name shape
  `KeyLevels__Weights__<name>` already uses; an entry **overlays** the shipped set rather than replacing it, so
  the four defaults — `full` 17:00-16:00 at a 60-minute base, `rth` 08:30-15:00 at 30, `asia` 17:00-02:00 at 30
  and `europe` 02:00-08:30 at 30 — stand until a name is configured over them. A definition that does not
  describe a servable session is **refused at startup naming the key and the rule**, and there are six of them:
  a window that is not exactly `HH:mm-HH:mm`, a name that is not a storage key (`^[a-z][a-z0-9-]{0,15}$`), a
  base resolution that does not divide 60, a boundary whose minutes past the hour are not a multiple of that
  base and so does not land on the UTC bucket grid under both offsets, a window that does not run forwards
  inside the session measured from its open, and a window shorter than one base bucket. Validation runs over
  the **effective** set — the configured entries plus every shipped session nobody replaced — against the
  operator's own `MarketData__SessionCloseCentral`, so a moved close that leaves `full` or `rth` unstatable
  fails the boot rather than dropping a session quietly.
  `SessionBars` is a **plain** table — one row per trade date per session, 250-odd a year for one series — keyed
  `(Venue, Instrument, Session, TradeDate)` because the UTC bounds move with daylight saving, with a unique
  index on `OpenUtc` so two rows can never claim one opening, and carrying the `WindowCentral` and
  `BaseResolutionMinutes` that produced it; a row whose pair disagrees with the definition standing today is
  discarded and rebuilt, never served. `SessionBarService` derives one bar per **closed** trade date from the
  stored base bars and stores the complete ones — incomplete, roll-spanning and unattributable sessions are
  absent with a stated reason and are never written, and no absence is recorded, since it is re-derived on every
  read. **The service opens no fetch of its own**, which is not the same as reaching no vendor: it makes one
  `BarCacheService.GetBarsAsync` at the definition's base resolution over the covering window — outside its own
  transaction — and that path is cache-aside, so it pages the venue for the base buckets the store is missing,
  the overnight included, and reports what that cost. A warm base series answers with zero venue requests.
  `R-1.12` and ADR-0022 §7 are scoped to match: *never reaches the vendor* is the session-**indicator** read's
  claim, and ADR-0022 gains a dated update saying what a session-**bar** read costs.
  **No tool shipped with this slice.** Session bars reached the MCP surface one slice later, as
  `get_session_bars` and `get_latest_session_bars` (gh#500, above); the data dictionary (§11) and the
  architecture doc's *session read* section describe what is stored and how.
- **[ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md) — a non-loopback instance is
  supported, in one shape, and each of the three same-machine couplings has a named replacement.** ADR-0007's
  2026-09-01 TLS update scoped the composed endpoint to a client on the same machine and left a remote
  instance "not decided here"; Anthropic's connector documentation says Cowork reaches a connector from
  Anthropic's infrastructure, so that scoping cannot serve the client it was built for. The record names the
  replacements the maintainer decided on the AWS epic: bind `[::]:8080` inside a VPC with the security group
  in loopback's role, reached only through an Application Load Balancer; **OAuth 2.1 with Amazon
  Cognito-issued tokens** in place of the static bearer token, which stays the local and compose mode only;
  an ACM certificate at the load balancer in place of the mkcert leaf, plaintext inside the VPC. gh#415's
  coupling is restated as *a target group in front of 8080 ⇒ the OAuth mode must be configured, never the
  static token*. What it assumes about the connector dialog — pending gh#510 — is written as assumptions, and
  the topology itself is left to gh#511. No code, no compose change: the local shape is unchanged and now
  scoped rather than wrong (gh#445, gh#509).
- **The Domain can name a product's listed expiries and decide which contract's bars belong to a trade
  date.** `ContractExpiry` reads the venue's `MYY` code and orders expiries year-first; `ContractMonthCycle`
  (`HMUZ`, `GJMQVZ`, every month) names the `depth` nearest listed expiries for a trade date, year-aware
  across December; `HistoricalContractPolicy.Decide` keeps, per trade date, the bars of the contract with the
  most volume — a trade date the store already holds keeps its contract, a tie goes to the nearer expiry, and
  a bar outside every session groups under its UTC date. All three are pure. The gateway's `ExpiryRank` now
  delegates to `ContractExpiry` with its values unchanged.
  [ADR-0020](documentation/adr/0020-historical-contract-selection.md) records the policy this is the first
  half of — history fetched from the contract that was front at the time, decided by volume; the present
  from the venue's pick — and marks the roll-policy question
  [ADR-0011](documentation/adr/0011-contract-roll-boundary.md) deferred as decided. The fetch flow, the
  registry facts, the per-contract ledger and the `reselect-bars` verb follow in gh#503–#506 (gh#497,
  gh#502).
- **The gateway can look a contract up by its exact id, and the registry knows each product's listing
  cycle.** `IMarketDataGateway.FindContractAsync(instrument, expiry)` builds `CON.F.US.{product}.{MYY}` from
  the registry's product code and asks the venue for that one id — the only route to a *historical* contract,
  since search and available-contracts return only the active expiry (gh#494). It applies the same
  product-code and tick-size match-or-refuse the search path does, and answers `null` — never an invented
  contract — when the venue does not list the id. `InstrumentRegistry` gains `CycleFor` and
  `CandidateDepthFor`: `HMUZ` at depth 2 for the equity indices, `GJMQVZ` at **3** for gold because the
  market skips October outright, `HKNUZ` at 2 for silver, every month at **3** for energy because a crude
  contract expires before the month it is named for. Listing facts, not configuration — nothing in
  `.env.example` or compose changes. `ContractDirectory`, a new singleton, memoises the lookup per id: a
  positive for the life of the process, a negative for an hour, since a far-out expiry lists eventually. The
  lookup draws on the venue's 200 / 60 s pool rather than the 50 / 30 s history allowance, so `GetBarsAsync`'s
  paced paging is untouched. Second half of
  [ADR-0020](documentation/adr/0020-historical-contract-selection.md); nothing fetches through it yet
  (gh#497, gh#503).
- **`period` on `get_indicators` and `get_indicator_at` — an optional *selector*, not a computation
  input.** Omit it and you get the indicator's primary period, exactly as before; pass one the operator
  configured and you get that series. Any other period is an **error listing the configured ones**, with the
  primary labelled, rather than an empty series a caller would read as *cannot measure*. `vwap` refuses a
  period at all — it is anchored to the session, not to a window — and for `macd`, `macd-signal` and
  `macd-histogram` the period is the **slow** length. The refusal happens before the store is touched, so a
  rejected call cannot trigger a whole-series replay.
  [ADR-0018](documentation/adr/0018-period-selection-among-configured-periods.md) records why selection is
  safe where an ad-hoc per-call period is not: the storage key carries `Period`, and the catalogue's own
  instance set drives the projection, the read-time probe, the reconcile and `rebuild-indicators` alike
  (gh#495, `R-2.12`).
- **Additional periods per indicator** — `Indicators__AdditionalAtrPeriods`, `…RsiPeriods`, `…SmaPeriods`,
  `…EmaPeriods`, `…MacdSlowPeriods`, `…BollingerPeriods` and `…RollingVwapPeriods`, each a comma-separated
  list, empty by default. The existing singular `Indicators__*Period` keys are unchanged and stay each
  indicator's **primary**, so a deployment that sets none of the new keys computes exactly what it computed
  before. A list that does not parse, falls out of range, repeats a value, or repeats that indicator's
  primary is refused **at startup**, naming the key and the value — `(Indicator, Period)` is a storage key,
  and two instances sharing one would overwrite each other on every bar.
- **`vwap-rolling`** — the volume-weighted average price over the trailing `period` bars, configured by
  `Indicators__RollingVwapPeriod` (20 by default). It is a **new name rather than `vwap` at a period**
  because it is a different calculation: a session anchor is not a lookback window. `get_market_snapshot`'s
  `indicators{}` map gains it as a key, and keeps reporting each name at its **primary** period only.
- **OpenTelemetry traces, metrics and logs over OTLP — off unless `Otel__Endpoint` is set.** Set it to a
  collector's endpoint and this server exports all three signals behind **one exporter and one trace id**: a
  span per `tools/call` from the MCP SDK's `Experimental.ModelContextProtocol` source, the Npgsql and
  HttpClient calls beneath it, ASP.NET Core's requests, the runtime's meters, and every log line the ~60
  existing `ILogger<T>` sites already write — now stamped with the trace and span id that lead from a slow
  call to its own log lines and back. **No call site changed and no source here is this repository's own**;
  everything below was already emitting and going unread. Three more keys tune it and none of them names a
  backend: `Otel__Headers` (the collector's token, in OTLP's `key=value` form), `Otel__Protocol` (`grpc` for a
  collector's 4317, `http` for its 4318) and `Otel__ServiceName` (`marqspec-mcp-topstepx`). A malformed
  endpoint, protocol or header list is refused **at startup, naming the key** — the alternative is a throw on
  a background thread that arrives as an absence of telemetry.
  **Leave `Otel__Endpoint` unset and nothing at all is registered**: no provider, no background exporter
  thread, no retry queue, and no warning about a collector that is not there. That is the default and it is a
  supported state, which is what keeps a stdio session on a laptop — where the collector is not there and
  cannot be — exactly as quiet as it was. **There is no console exporter under either transport, behind no
  flag and in no environment**, and the package is not referenced: stdout under stdio is the protocol frame,
  so telemetry written there corrupts the handshake rather than adding noise (`R-5.5`). The stderr console
  logger is untouched. `/health` is filtered out of tracing on the path name ahead of gh#513 landing it — a
  probe every 30 seconds is 2,880 spans a day that say nothing. `service.version` comes from the assembly, so
  per [ADR-0001](documentation/adr/0001-tag-driven-versioning.md) it reads `0.0.0-alpha.0` inside the
  published image until gh#513's `Deployment__Version` arrives.
  ([ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md), `R-5.10`, gh#532, gh#534.)
- **[ADR-0019](documentation/adr/0019-otlp-as-the-telemetry-boundary.md) — OTLP is the telemetry boundary.**
  A decision record only; **no behaviour changes with it**. It settles the six questions the observability
  epic's implementing cards would otherwise each have answered separately: OpenTelemetry attached to the
  existing `ILogger<T>` rather than a logging library, since that is the only path giving logs, traces and
  metrics **one exporter and one trace id**; a single OTLP exporter with no backend named anywhere in the
  host, the same boundary shape as [ADR-0003](documentation/adr/0003-client-as-package.md); **silence unless
  `Otel__Endpoint` is set**, because a default of `localhost:4317` would make every stdio session dial a
  collector that is not there; **no console exporter under any configuration**, since stdout under stdio is
  the protocol frame (`R-5.5`); and no header value in a span or log attribute, with the embedding-key
  redaction test as the model. It also **decides where the stack runs**: `grafana/otel-lgtm` behind an
  off-by-default compose profile locally, and **Grafana Cloud via an OTLP collector sidecar** on Fargate —
  self-hosting Loki, Tempo and Grafana on EFS is recorded as considered and rejected for adding three more
  stateful services to a stream already nervous about one (gh#525). CloudWatch alarms stay the paging path
  (gh#526); Grafana alerting is additive until a dated `## Update` says otherwise (gh#532, gh#533).
- **A compose `observability` profile: `grafana/otel-lgtm:0.32.1`, off by default, one dashboard.** Set
  `Otel__Endpoint=http://lgtm:4317` and add `--profile observability` to `docker compose up` and one more
  container starts — the collector, Loki, Tempo, Prometheus and Grafana pre-wired together, Grafana on
  `127.0.0.1:3000` only, every other port reachable from the `server` container alone over the compose
  network. **No `depends_on` ties `server` to `lgtm`**: the server starts identically whether the profile is
  on or off. `observability/grafana/dashboards/mcp-server.json` is provisioned by bind mount with six panels
  — tool-call latency and rate/error by `mcp.method.name`, venue `HttpClient` latency, process memory and GC
  — built on the SDK's `Experimental.ModelContextProtocol` names ADR-0019 already flags as unstable, plus a
  seventh, Npgsql query duration, built on `Npgsql`'s own meter — `db.client.operation.duration`
  (`ConfigureTelemetry`'s `AddNpgsqlInstrumentation`), measured against a real container as the Prometheus
  series `db_client_operation_duration_seconds_bucket`/`_count`/`_sum`, non-empty after a store read. Loki's
  `trace_id` field arrives pre-wired as a Tempo-linked derived field; the click-through this card documents
  runs through Grafana's own datasource proxy on the one published port, `127.0.0.1:3000`
  (`/api/datasources/proxy/uid/<uid>/...`), never against Tempo's or Loki's own ports, which this profile does
  not publish. `GF_SECURITY_ADMIN_PASSWORD` joins `.env.example`, forwarded to `lgtm` alone; unset it ships the
  image's own `admin`/`admin` default — and so does anonymous access, at `ORG_ROLE=Admin`, so the password
  alone does not lock the port down. `GF_AUTH_ANONYMOUS_ENABLED` joins `.env.example` beside it, forwarded and
  defaulted to the image's own unchanged behaviour, as the key that does.
  (gh#535, gh#534, gh#532, gh#553.)
- **Two hosting keys, documented and compose-forwarded: `Logging__Console__FormatterName` and
  `ASPNETCORE_FORWARDEDHEADERS_ENABLED`.** Both are built into the framework — no logging library, no
  request-logging middleware — and both default to today's behaviour (`simple` / `false`), so an existing
  deployment is unaffected. Measured under the compose stack: `simple` writes each event as a header line
  plus an indented message line, which CloudWatch would ingest as two unattributed events; `json` turns the
  same event into one JSON object, which is what the AWS deployment (gh#509) will set once it exists.
  Enabling the forwarded-headers switch clears the framework's loopback-only proxy restriction, so a request
  carrying `X-Forwarded-For` is trusted from whatever reaches the listener — measured here as a spoof, curl on
  the docker host with no proxy anywhere in the path — and what will make that safe in the AWS deployment is
  that only the ALB can reach a Fargate task at all. `.env.example`'s new "Hosting" section quotes both
  measurements verbatim and states that a human will look up a caller's address there in the ALB's own access
  logs, not this application (gh#515).
- **The Domain session model**, with no tool surface yet: `SessionDefinition` (a named Central wall-clock
  slice of the trade date, shipped as `full` 17:00→16:00 at a 60-minute base, `rth` 08:30→15:00 at 30,
  `asia` 17:00→02:00 at 30 and `europe` 02:00→08:30 at 30), `SessionWindows` (definition plus calendar to
  the absolute UTC bounds of one trade date's session, and the validation that a base resolution divides 60
  so wall-clock boundaries land on the stored UTC grid under both offsets), and `SessionBarAggregator` with
  `SessionBar`, `SessionBarAbsence` and `SessionBarOutcome` — which yields a session bar **only** when every
  expected base bucket is stored from one contract, and otherwise an absence with its reason
  (`Incomplete` with the expected and missing counts, `SpansRoll`, `ProvenanceUnknown`), never a partial bar
  (gh#498, `R-1.12`).

### Changed

- **The AWS account was bootstrapped and the GitHub OIDC stack deployed; staging was not** (gh#519).
  Region is `us-east-1`. The staging hostname's label was confirmed. The apex's public nameservers
  were not the Route 53 zone's, so the staging stack was not deployed — ACM would stall. The OIDC
  stack is up; the production GitHub environment exists with the maintainer as reviewer; the OIDC
  thumbprint is IAM fill-in, not drift. [`documentation/deployment.md`](documentation/deployment.md)
  records the runbook (ARNs and client-id slots, no values). [ADR-0023](documentation/adr/0023-aws-deployment-topology.md)
  and [ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md) gain dated entries.
  Practice ProjectX / Cohere / Grafana values and the Cognito user stay the maintainer's.

- **Cowork's custom-connector dialog was measured on the maintainer's plan (gh#510).** The maintainer cancelled
  without submitting — no Authentication or OAuth-client choice, no request headers, a fake URL only to read
  the second screen (including Advanced → Transport), then cancel. Two screens: name and URL with Continue
  gated on a syntactically valid URL; then authentication mode, OAuth client choice
  (Anthropic hosted metadata, DCR, or use your own client), additional request headers, and Advanced transport
  (`Streamable HTTP` or `SSE (legacy)`). Plan tier, callback URL, own-client field labels and any HTTPS/path
  rule on the URL were not shown. [ADR-0007](documentation/adr/0007-dual-transport.md) and
  [ADR-0021](documentation/adr/0021-a-non-loopback-instance-is-supported.md) each gain a dated update;
  assumption 2 is partially confirmed — DCR is offered but not exclusively, so Cognito and ADR-0023 §9 stand;
  assumptions 1 and 3 remain for gh#524 and a separate stdio question.
- **`SessionCloseCentral` before 02:00 Central is refused at startup rather than admitted silently.** At
  `00:30` the reopen is `01:30`, so the spring-forward transition falls inside Monday's session on trade date
  2030-03-11 and that session is 1,320 elapsed minutes rather than 1,380 — once a year, with nothing in the
  calendar's contract saying a session may be short. `BarSessionCalendar.Parse` now refuses the hundred and
  twenty whole-minute closes from `00:00` to `01:59`, naming the close and the shortened length. Every
  admissible close produces the nominal session, so `ToolGuards.ShortestSessionMinutes` equals
  `SessionMinutes`; the resolution ceiling stays at 660 until a separate card justifies 690 (gh#613,
  [ADR-0005](documentation/adr/0005-session-aware-gap-detection.md) *Update (2026-09-08)*, `R-1.9`).

- **The resolution ceiling is now 660 minutes — below the pigeonhole bound on the nominal session — rather
  than 1,379, and a `resolutionMinutes` between 661 and 1,379 is refused instead of served.** Those widths
  were legal and, on most trade dates, unanswerable: buckets are anchored on a fixed UTC grid rather than on
  the session open, so a bucket wider than half a session only *sometimes* opens and closes inside one, and
  which trade dates it fits on depends on where the grid falls that day. `get_bars("MES", 1379, …)` answered
  `[]` with `venueRequests: 0` on all but a handful of scattered dates — the exact shape the 1,440 refusal
  abolished, one minute lower. The bound is derived: a session of `S` minutes admits an `r`-minute bucket only
  when a multiple of `r` lands in a run of `S - r + 1` consecutive minutes, which is guaranteed only while
  `S - r + 1 >= r`, so `r <= (S + 1) / 2`. With gh#613, every admissible close produces `S = 1,380` and the
  pigeonhole bound is 690; the served ceiling stays at 660 until a separate card justifies raising it. 660 fits
  every trade date at every admissible close; 661 does too but is refused with the band above the ceiling.
  Refused rather than flagged, because an empty series carrying a warning is still an empty series and reads
  as a market that printed nothing. **It over-rejects and says so**: thirty-four widths above the ceiling fit
  every trade date at the shipped 16:00 close, and the count keeps falling as the sweep widens. Two separate
  refusals — 1,380 and above is still "that is a session bar, ask `get_session_bars`"; 661 to 1,379 is "ask
  for a narrower bar", with the rule and its arithmetic in the message. `get_market_snapshot` is unaffected:
  its defaults are 5 and 60 and its 240-minute slice is far inside the ceiling. The last servable `toUtc` at
  the ceiling moves to `9999-12-28T01:59:59.9999999Z` (gh#538,
  [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md),
  [ADR-0010](documentation/adr/0010-per-call-resolutions-fetched-not-derived.md), `R-1.9`).
- **`get_session_bars` now refuses a window inside which no session both opens and closes, rather than
  answering with two empty lists.** A non-empty window naming zero whole trade dates — nine hours of a
  trading day over an `rth` session that runs longer, say — passed every existing guard and answered
  `bars: []` and `absent: []` both, which reads cold as "this instrument did not trade": the same confusion
  an *empty* window is already refused to avoid (`ToolGuards.ValidateWindow`).
  `ToolGuards.ValidateSessionWindow` now refuses it too, naming the window, the session, and the **nearest**
  whole session's bounds — nearest by how much widening it would take to reach, the window's start moved back
  plus its end moved out, over a scan that starts on the window's own market dates and widens outward until
  no further trade date could need less. The scan reads **across** a weekend, a declared holiday or the
  maintenance break rather than stopping at one, because the session on the far side of a gap is usually the
  nearest there is; only a closure longer than `SessionWindows.LastClosedWalkSpanDays` of one leaves nothing
  to name, and that refusal carries no bounds and says only to widen. The refusal also **narrows** the "a
  wholly contained trade date in neither list did not trade" signal, which now needs a window holding at
  least one whole session. `get_latest_session_bars` is unaffected: its dates come from the closed-session
  walk and can never be zero. The [tool catalogue](documentation/mcp-tool-catalog.md), the PRD (`R-1.13`) and
  [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md) are updated in the same
  change (gh#568, gh#500).
- **A historical slice the venue narrowed to the front alone is now loud, and stays history.** A cycle that
  names two expiries the venue lists only one of leaves a candidate set of one, and when that one is the
  venue's own pick the slice is — by the candidate list alone — identical to a slice the cycle genuinely
  named the front for. So an hour-long `ContractDirectory` negative on the liquid contract (one hiccup on
  `MES.M26`) folded the stretch into the neighbouring **present** band, stored the front's bars under it, and
  logged nothing: the pre-ADR-0020 series for that stretch, served as an ordinary answer, with the volume
  decision never run and nothing anywhere saying so. `RangeSlice` now carries the expiries that **did not
  resolve**, so the caller can tell the two apart: a narrowed slice earns a `LogWarning` naming the
  instrument, the trade dates, the expiries that fell away and what survived, and is never merged into the
  present band. It keeps its memo — the surviving candidate really was asked — and the re-ask comes from the
  ledger rule instead: a range is answered only when *every* candidate of the slice answered it, so the
  dropped expiry rejoining the set after the negative lapses puts the range back on the venue. The
  `FellBackToFront` warning now names the expiries too. **Bars a degraded read already stored are not
  rewritten**, here or by any later read; `reselect-bars` (gh#506) is the verb for that, and no migration
  ships for rows written before this change (gh#570).

- **A projection now sweeps the two kinds of orphaned indicator value it used to leave standing, and
  `rebuild-indicators` visits the series that hold them.** `IndicatorValues` has no foreign key to `Bars`
  ([ADR-0011](documentation/adr/0011-contract-roll-boundary.md) §2), so a value can outlive both its
  window and its bar. Neither survivor threw and neither read back empty — each was an ordinary number at
  the right scale, in the right column, computed over bars that are gone or under a period the operator
  reconfigured away from, and `rebuild-indicators` reported an **empty diff** over exactly those rows.
  A pass now removes, from the series it projected and nothing else, values under an `(Indicator, Period)`
  pair the catalogue **no longer computes** (previously skipped deliberately, to protect a period change from
  its own cleanup — reversed, because such a row is not another series but this one under a window nothing
  recomputes, so no replay can confirm or correct it) and values whose `BucketStart` has **no bar**. The
  three removal kinds — unjustified at a contract seam, retired, orphaned — are **counted and logged
  separately**, the two new ones at *Information*, since one total cannot say whether a configuration change
  or a bar delete caused it. `rebuild-indicators` walks the **union** of the series in `Bars` and in
  `IndicatorValues`: read off `Bars` alone, a series whose every bar had been deleted was in no worklist and
  was never visited again. **Nothing about reproducibility moves** — a store with no orphans has nothing to
  sweep, so a confirming rebuild is still `(0, 0)` — and a **read still does not sweep**, because its probe
  only projects when a *configured* pair is missing
  ([ADR-0014](documentation/adr/0014-indicators-are-projected-on-read-too.md)), so retired rows stand until a
  fill or the verb visits the series — unreachable meanwhile, since a read refuses a period the catalogue does
  not carry. **Orphaned rows are not unreachable**: their pair is configured, so the reads serve them (with a
  null contract where a payload carries one), and for a series whose bars are *all* gone no read will ever run
  the pass that removes them. **Run `rebuild-indicators` once after upgrading** — existing stores can already
  hold both kinds, that verb is what reaches them, and no migration ships (gh#571,
  [ADR-0006](documentation/adr/0006-indicators-as-projections.md), `R-2.8`).

- **`get_bars`, `get_latest_bars` and `get_market_snapshot` now refuse a `resolutionMinutes` of 1,380 or
  more** — as does every other tool that takes one, since the rule lives in `ToolGuards.ValidateResolution`
  rather than in a tool. `ToolGuards.MaxResolutionMinutes` was 10,080 and admitted the day and the week, neither of which
  has ever been servable: the session calendar expects a bucket only when it **closes inside** its session,
  and a session is 24 hours less the venue's one-hour maintenance window — so `get_bars` at `1440` answered
  with an **empty series** and `venueRequests: 0`, which is indistinguishable from a market that printed
  nothing. The ceiling is now **1,379**, one minute short of a session, and the refusal names where the
  answer lives rather than only saying no: a bar of a session's length or longer is a **session bar**,
  defined on the CME trade date rather than on the bucket grid, and the session-bars tools will serve it
  (gh#496): since gh#500 the refusal names `get_session_bars` and `get_latest_session_bars` outright.
  **This is breaking for any caller passing 1,440 to 10,080** — it now gets a
  tool error where it used to get `[]` (gh#498,
  [ADR-0022](documentation/adr/0022-session-bars-derived-complete-or-absent.md), `R-1.9`).

### Fixed

- **The store-unreachable warning names what it tried** — `Nothing answered at host=… port=… database=…
  user=…` — where it previously said only "nothing answered on the configured connection string". The
  difference is not cosmetic in a container: an unset `ConnectionStrings__Default` substitutes a
  `Host=localhost` fallback, so a task whose secret never landed and a database that is genuinely down used to
  produce the same sentence, and the operator went and looked at the database. **The password is never in the
  line, and neither is the connection string** — the target is rebuilt from `NpgsqlConnectionStringBuilder`,
  including on the branch where the string does not parse, and the unit tier asserts the sentinel reaches no
  log line at any level. Validation was rejected as the fix: the documented plain `dotnet run` HTTP recipe
  starts with no database by design, so refusing an unset connection string would break a supported mode
  (gh#514, gh#509).
- **The store-unreachable `McpException` no longer names the database's host, port, name or user** — only the
  fix, "start it" or set `ConnectionStrings__Default`. PR #548's review found the four coordinates it had just
  added to the warning also reached every store-requiring tool call through `StoreAvailability.Require()`,
  which is harmless under stdio (the caller is the operator) but not under ADR-0021's non-loopback instance,
  where a bearer-token holder is not necessarily the operator. The coordinates still reach the **log** line
  unchanged. Also from that review: an elapsed-time assertion now pins the startup wait's deadline clamp — a
  test that stayed green when the clamp was deleted — and `MigrateAsync` threads `app.Lifetime
  .ApplicationStopping` into the wait instead of `CancellationToken.None`, rather than leaving a 600-second
  uncancellable wait resting on an ordering no comment enforced. Nit: the give-up warning no longer reads
  "after 1 attempts" (gh#551).

### Changed

- **The empty-answer ledger is keyed by contract, and the migration emptied it.** A `BarCoverage` memo now
  records **which contract** answered a range empty, and a range counts as answered only when **every**
  candidate contract has said so — "the venue has nothing here" was never a fact about a range alone, and the
  roll-aware history fetch (gh#497) asks earlier contracts about ranges the front cannot speak for. The old
  rows could not be kept: which contract wrote one is not recoverable from anything it holds, and every one of
  them was the front contract's answer over exactly those ranges. The settled ones are **permanent**, so left
  in place they would hide real bars forever. Migration `BarCoverageIsPerContract` therefore deletes every row
  rather than backfilling a guess. **What an operator will see:** the first read of each previously-empty
  settled range costs **one paced venue page** again, once, showing up in `venueRequests`, and **no stored bar
  moves** — the bars themselves are untouched, and that cost does not recur. One further cost is new and will
  **not** show up in `venueRequests`: a read answered entirely from the memo now resolves the instrument's
  contract universe to know who the candidates were, which is **one contract search per request** (memoised
  for the rest of it) where such a read previously reached the venue not at all. That search is **not paced** —
  only `History/retrieveBars` goes through the pacer's 50-per-30-seconds allowance, and the search draws on
  the separate 200-per-60-seconds pool — so it does not slow the paging, and it is never counted in `venueRequests` — an operator sees it only on the
  platform meter, as `venue_calls_total{operation="resolve_contracts"}`. **It does make a memo-covered read venue-dependent, which it was not before**: during a
  venue outage a read the store could have answered in full now fails with a `VenueException` instead of
  succeeding. That is the repository's loud-over-quiet posture and is stated here as a deliberate trade —
  the alternative is serving a range as "covered" on the strength of a candidate list nobody could confirm,
  which is an absent number handed back as an ordinary one (gh#504).
- **A venue that returns no contracts for an instrument now raises the existing `ProjectX__DataTier` refusal
  even for a range the ledger had covered.** That empty universe is what the wrong market-data tier looks like
  on this gateway — it answers with no contracts rather than with an error — and with nobody to have answered
  a range empty, nothing is treated as covered. Previously such a range was served quietly from the ledger: a
  silent empty answer produced by a misconfiguration, which reads as an ordinary "the market had nothing" and
  is acted on as one. The message is unchanged and still names the setting (gh#504).

- **A Live canary proves an expired contract still answers hourly bars** — opt-in under
  `Category=Live`, excluded from the default tier, so the integration suite keeps running
  without credentials while a maintainer can still verify the venue serves history the
  registry names (gh#507).
- **GitHub OIDC deploy roles and the `aws-production` environment** — two roles in the
  `GitHubOidcStack` with exact trust conditions, a production approval gate, and
  `bootstrap.sh` / ADR-0023 records that name what was synthesised (gh#518).
- **`scripts/check-deployment.sh` — HTTPS smoke against a running instance** — `/health`
  without a credential, `401` on `/mcp`, Cognito token acquisition, `initialize`, and
  `tools/list` over TLS, with a self-test that reddens when the script itself breaks
  (gh#521).
- **AWS Budgets and cost-allocation tags on every stack** — a monthly alarm on the
  estimate ADR-0023 carries, tags on every resource the CDK creates, so the bill is
  checked against the plan rather than discovered after the fact (gh#527).
- **AWS WAF on each ALB** — a REGIONAL web ACL per environment load balancer: a
  rate-based **block** on source IP (`WafRateLimit`, default 300 requests per
  five-minute window), plus `AWSManagedRulesCommonRuleSet` and
  `AWSManagedRulesKnownBadInputsRuleSet` in count mode on staging and block on
  production, default action allow, and WAF logs to a 30-day CloudWatch log group.
  Sequenced before the first `aws-production` approval; live load-generator and
  count-mode log measurements remain on gh#519 (gh#528).
- **OTLP export from Fargate through a collector sidecar** — the task definition gains a
  second container; `Otel__Endpoint` and `Otel__Headers` reach the server from secrets,
  forwarding to Grafana Cloud rather than self-hosting Loki/Tempo on EFS (gh#537).
- **The indicator reference wiki — canonical definitions and the LuxAlgo library** —
  operator-facing definitions aligned with what the catalogue computes, linked from the
  README rather than duplicated in product code (gh#492).
- **A caller can see when history was narrowed to the front contract** — degraded slices
  that fell back because no constructed candidate listed now surface in the read payload,
  not only in operator logs (gh#592).
- **Whole-read fallback is recorded where the plan is cut** — a range answered from the
  venue's pick after a cycle or registry failure carries that fact on the response, so a
  warm read is distinguishable from a degraded historical one (gh#598).

### Fixed

- **A re-added indicator period is projected on the next bar fetch, not left partial until
  someone notices** — restoring a period the catalogue once dropped replays the series on
  the fill that follows, rather than serving a truncated window forever (gh#531).
- **A series whose bars are all deleted no longer serves indicator values over zero
  bars** — orphaned `IndicatorValues` rows after a delete-only pass are removed when the
  verb visits the series; a read alone still does not sweep (gh#577).
- **`check-deployment.sh`'s unfilled-shell guard** — the paragraph that warns when a
  placeholder shell variable is still literal now fires only when the shell is actually
  unfilled, not on every run (gh#582).
- **Staging ACM validation no longer races zone delegation** — the CDK orders certificate
  validation after the delegated zone exists, so a first deploy does not stall with a cert
  that cannot validate (gh#588).
- **Exactly warm-up bars may still yield the one value the indicator can measure** — the
  off-by-one at the series boundary that withheld a reading when the store held precisely
  enough history is corrected (gh#614).
- **Session suites compile against required telemetry again** — parallel construction sites
  on `develop` pick up the `telemetry` parameter gh#562 made mandatory (gh#572).
- **The session-break fixture comment matches the measured gap** — nine hours in prose
  where the calendar gap is twenty hours fifty-five minutes, corrected so mutation tests
  cite the right window (gh#615).
- **`ALeftoverStillListeningRow_IsDiscarded_WhenTheRecorderStarts` no longer races its
  subscription wait** — the test waited on hub subscription readiness then read rows
  the recorder writes after subscribing, so an intermittently empty collection redded
  unrelated CI; it now waits on the asserted state instead (gh#563).
- **The leftover-discard test now fails when `DiscardAbandonedOpenRangesAsync` is
  deleted** — the seeded leftover shared the contract the recorder subscribed, so
  same-key retirement satisfied both assertions without the discard ever running; the
  fixture now seeds a different contract id (gh#579).

### Changed

- **Test and CI gates tightened across telemetry, deployment, migration and Live tiers**
  — hand-enumerated tag cardinality on `mcp.*` instruments (gh#559); removal of the
  `HostTelemetry` fallback that let suites emit into a name-matched listener (gh#562);
  `NoRequestHeaderReachesASpanAttribute` pinned while the exporter list is still being
  written (gh#591); a deterministic race injected for the HttpClient-instrumentation
  assertion (gh#596); history-selection arms on the no-closed-dates session path pinned
  (gh#599); the migration gate's boundary test anchored to the declaration, not a line's
  text (gh#601); the gate's `Down()` search bounded to the migration class's own brace
  span, closing the file-scoped-namespace sibling-decoy bypass (gh#612);
  `Synthesised.DependenciesOf` no longer handles a bare-string `DependsOn` — every
  synthesised stack emits arrays and the unreachable scalar arm was removed rather than
  pinned with a synthetic fixture (gh#602).
- **Agent-facing documentation records how to score a mutation run and the Application
  Control block's two presentations** — `Total:` is discovery, `Passed:` is execution;
  the full-total failure mode is restored beside the short-total one (gh#600, gh#608);
  a green CI check is evidence about a commit, not about a branch — compare the run's
  `headSha` to the head you mean and confirm the PR head moved after a push (gh#611).
- **ADR-0019's Context no longer says gh#515 made compose emit JSON** — gh#515 documents
  and forwards `Logging__Console__FormatterName` with the default unchanged (`simple`);
  the AWS task definition flips to `json`. Only that Context sentence was loose
  (gh#544).


## [0.3.1] - 2026-09-06

Carries the `KeyLevels__Source` fail-closed fix and a set of documentation corrections to what an
operator is told, all merged onto `develop` since `[0.3.0]` without a release of their own.

### Changed

- **`KeyLevels__Source` now binds as a string and resolves by name, through the same
  `PivotSources.Resolve` a call's `pivotSource` argument already goes through, rather than as the
  `PivotSource` enum.** Binding it as the enum let `Microsoft.Extensions.Configuration`'s converter —
  plain `Enum.Parse`, no `[Flags]` check — decide what counted as a value, and that converter OR-ed a
  comma-separated list onto whichever real source the bits happened to name: `HeikinAshiBody,Body` bound
  as `1 | 2`, which is `PivotSource.HighLow`, and the server booted and answered every `get_key_levels`
  call from a source nobody named — the `detection` block on the payload was the only trace. **A numeral
  (`1`, `2`, `3`) or a comma-separated list that booted before is refused at startup now**, with a
  `ValidationResult` naming the three known sources by name. Fail-closed and deliberate: nothing here can
  trade either way, but an operator whose configuration relied on either shape now sees the server refuse
  to start rather than serve from a source nobody chose. A plain typo reaches that same friendly message
  now too, rather than a raw binder exception — which is what this card started out fixing, before review
  found the deeper hole (gh#468, gh#459).
- Agent-facing contract entries: `git grep` over an unscoped `grep -r` in the root contract (gh#456); a
  third signal recorded for when a report cannot witness its own success (gh#461); this checkout being a
  shallow clone, corrected from present to past tense once the maintainer unshallowed the shared checkout
  on 2026-09-06 (gh#477, gh#485); and a note on ADR-0007 that its console block is a past state of the
  working copy it was written against, from before that same unshallow (gh#487).

### Fixed

- The `KeyLevels__Source` class remarks and the `Validate` refusal message said where the value is
  checked, and they were wrong; both now describe the mechanism rather than a list of shapes (gh#459).
- The container recipe states the networking constraint its stdio example depends on (gh#464).
- The container recipe's 412-character shutdown line in the README is unwrapped, so it is searchable
  (gh#470).
- The container recipe tracks `latest` rather than pinning `:0.2.0`, with the reason stated (gh#471).
- The container recipe's `docker pull` step states why it pulls before it runs (gh#472).
- ADR-0007's "16 tools" figure is pinned to the tree that actually held 15 (gh#460).

## [0.3.0] - 2026-09-03

A **minor** bump rather than a patch: the composed MCP endpoint is HTTPS-only and every local client's
URL changes once, which is breaking for them even though nothing here can trade. It also carries the
`0.2.1` fix, which was written up but never tagged — folded in here rather than cut retroactively, so
there is one release to date rather than two, one of them wrong.

### Security

- **BREAKING for local clients.** The composed MCP endpoint is now **HTTPS only**, on
  `https://localhost:8443/mcp`, and there is no plaintext port beside it — a client that requires HTTPS could
  not connect at all before, and a bearer token sent in clear is replayable by anyone on the path. (Claude
  Cowork is *reported* to be such a client; that report is not independently verified here and nothing rests
  on it.)
  Every local client's URL changes, once, from `http://localhost:8080/mcp`. `docker compose up` now needs a
  locally trusted certificate and `Kestrel__Certificates__Default__Password` in `.env` — the one setting in
  the stack that ships with **no value**, because it unlocks a private key and this repository is public. It
  is not enforced by compose: compose interpolates the whole file before selecting a service, so a `${...:?}`
  guard on it broke `docker compose up -d postgres` and the containerised test loop, neither of which needs a
  certificate. `docker compose up -d postgres` and the `sdk` loop still run with no `.env` at all. The
  certificate comes from **mkcert**, a local CA installed into the host trust store with `mkcert -install`
  (reversible with `mkcert -uninstall`) — a machine-wide change the README now states before the command —
  and not from
  `dotnet dev-certs`: that one issues a self-signed leaf (`CA:FALSE`) which OpenSSL cannot anchor on, so an
  OpenSSL-based client rejects it and no client-side setting fixes that. Removing `ASPNETCORE_HTTP_PORTS` was
  not enough on its own — the ASP.NET base image sets it to 8080, so compose overrides it to empty
  explicitly. The loopback bind and the bearer token are both unchanged: TLS is confidentiality on the wire,
  not authorisation, and not a licence to widen the bind
  ([ADR-0007](documentation/adr/0007-dual-transport.md), gh#416 — gh#422 is a duplicate of it).
- The composed MCP endpoint is no longer published on every interface. `docker-compose.yml`'s `ports` entry
  was a bare `- "8080:8080"`, which Docker maps on `0.0.0.0` and `[::]` — every interface the host has — while
  [ADR-0007](documentation/adr/0007-dual-transport.md) asserted the HTTP path was "not exposed by default".
  Compose also sets `Mcp__Transport: "Http"` and defaults `Mcp__HttpBearerToken` to `changeme-local`, a value
  committed to this **public** repository, so anything able to route to the host could read balances,
  positions and trade history on the default token. The port now binds `127.0.0.1` explicitly; the default
  token stays, because the two are a coupling and widening the bind means setting a real token in the same
  change. IPv6 `::1` is no longer bound either — a client that resolves `localhost` to `::1` without falling
  back to IPv4 will need the literal `127.0.0.1` address (gh#415).
- The composed Postgres is no longer published on every interface either — the same defect one service down,
  onto the store the MCP endpoint reads. `docker-compose.yml`'s `5432` entry was the same bare
  `- "5432:5432"` shape, behind `POSTGRES_PASSWORD` defaulting to `changeme-local` in this **public**
  repository, and unlike the MCP endpoint there is no bearer token in front of it at all — a database
  credential is not read-only, it owns the schema. The port now binds `127.0.0.1` explicitly
  (`docker compose config` resolves `host_ip: 127.0.0.1` with no `[::]` companion); `POSTGRES_PASSWORD`'s
  default stays for the same coupling reason as the bearer token's — the bind, not the value, is what makes
  it tolerable (gh#421).

### Changed

- **Every write path has one implementation again.** `BarCacheService`, `IndicatorProjector` and
  `FootprintProjector` each carried a second, in-memory version of their write — roughly 200 lines of shipped
  code no production process ever executed — kept only so the unit suite's `Microsoft.EntityFrameworkCore.InMemory`
  provider had something to run. The consequence reached callers: the two paths disagreed about what a write
  count *meant*, one returning rows attempted and the other rows affected, and that number is reported as
  `fetchedBuckets` on `get_bars`. **It is now, unambiguously, the count the store reports.** The four
  `ON CONFLICT … DO UPDATE` statements and `SeriesUnitOfWork`'s `RepeatableRead` transaction are no longer
  conditional on the provider, and the suites that exercise them run against a real Postgres. No statement's
  behaviour changed (gh#387).
- `get_market_snapshot` reads its whole indicator map for a resolution in one query instead of eleven
  `get_indicator_at` calls, each of which had gone back to `Bars` for its bucket's contract. A default call
  cost **60** database statements, **44** of them that block; it now costs **18**, with the block down to one
  statement per resolution. **The payload is unchanged** — every reading keeps its own `value`, `bucketStart`
  and `contractId`, which just past a contract roll legitimately differ between entries, and cannot-measure is
  still the map's own `null`. `get_indicator_at` is untouched (gh#388).

### Added

- **A second concurrent tape recorder is refused rather than tolerated.** A start now takes a store-backed
  claim on each instrument — a `TapeLeases` row keyed `(Venue, Instrument)` — **before** it subscribes and
  before it discards crash leftovers, so two processes configured for the same instrument no longer both
  write prints and double every volume ([ADR-0016](documentation/adr/0016-subscribe-to-the-market-hub.md)).
  The refused recorder declines cleanly — it does not subscribe, does not fault its `ExecuteTask`, and still
  serves every read — and reports the new `HeldByAnotherRecorder` tape reason naming the holder, distinct
  from "the switch is off". **It also stays up and re-attempts** every claim it was refused, so a rolling
  redeploy does not end with the arriving container quitting and the draining one releasing its rows, which
  would leave nothing recording at all. **The split-by-instrument deployment is unaffected**, because the
  claim is per instrument and not per store. A claim whose expiry has passed is reclaimable, so a crash
  strands the tape for at most one term rather than indefinitely; a quiet holder whose expiry has *not*
  passed is still the holder; and a holder **stores no print past its own claim's expiry**, so a takeover
  does not leave two processes writing the same prints under different `Sequence` keys. A retiring holder
  closes its coverage range on its own clock, so a replacement's clock cannot extend what this process
  claims. **Not closed, and with no mitigation in the server:** two hosts whose clocks differ by more than
  the claim's term can still both write, and those duplicate prints **are** counted as volume — the
  footprint projection reads every stored print for an instrument with no coverage join. Run the recorder on
  one host, or keep hosts synchronised (gh#404).

### Fixed

- A legacy bar carrying no `ContractId` at a bucket the **session calendar does not expect** now heals like
  any other. The read-path heal (gh#402) reaches a bucket by way of `BarGapDetector.FindMissing`, which walked
  only the calendar's expected grid — so a null off that grid was in neither set the read path knows about,
  was never asked for, and never healed. A row can sit off that grid by construction rather than by accident:
  the session close and the holiday list are **configuration**, and the write path does not consult them, so
  correcting a close or declaring a holiday late moves the grid under rows already written. The cost was not
  vendor traffic but a **degraded answer**: one unattributed run beside a recorded one makes the window
  `Unknown`, so a single unhealable off-grid null pinned `get_key_levels` and `get_market_snapshot` at *cannot
  tell whether this window spans a roll*, on every read, over bars that were all one contract. `FindMissing`
  now enumerates the buckets the store holds **unattributed** on top of the expected ones — sorted into the
  sequence, so a run still coalesces around them. A bucket the store holds *with* a contract is still not
  enumerated off-grid, so gh#408's accepted cost does not grow, and no `ContractId` is guessed anywhere: the
  venue is asked, and a bar it will not restate keeps its null and its honest `Unknown`. The 16:30 Central
  bucket the tests use is a constructed demonstration of an off-grid bucket, not an observation of a live
  store ([ADR-0011](documentation/adr/0011-contract-roll-boundary.md), gh#412).

- A missing bar range wider than one venue page is no longer re-fetched on every read. The range is fetched in
  pages and the "venue answered empty" memo is written **per page slice**, while the lookup dropped a range
  only when a *single* memo contained it whole — so N page-memos never answered the N-page range they came
  from, and it cost N paced vendor pages on every read, forever. The containment test is now made against the
  **union** of the unexpired memos. It bites hardest on the read-path contract heal (gh#402), whose population
  is everything written before the `ContractId` migration and therefore multi-page by construction: two days
  of one-minute bars measured three pages per read before, three once in total after. A genuine gap between
  two memos is still covered by neither, and a range is still never split around a covered sub-range (gh#408).

- A starting recorder no longer discards every still-open `TapeCoverage` row in the store. The crash-leftover
  discard now names the venue and the instruments that start resolved a front contract for, so two HTTP
  recorders against one store **split by `MarketData__Instruments`** stop wiping each other's coverage ledger.
  An open row for an instrument this process does not record is left alone: it may still be owned, and a
  coverage range has no backfill. Two recorders configured for the **same** instrument — a rolling redeploy,
  or a restart overlapping a still-draining container — still collide: they resolve the same front contract,
  so no predicate can tell one's leftover from the other's listen. ADR-0016 already calls that deployment
  wrong; refusing the second recorder outright is gh#404 (gh#382).

- The stdio transport no longer holds the framework's default port. `WebApplication` starts Kestrel under both
  transports ([ADR-0007](documentation/adr/0007-dual-transport.md)), and under stdio it was taking
  `http://localhost:5000` for a listener that serves nothing — so a second stdio session could not start, and
  anything else wanting :5000 was locked out. It now binds an ephemeral loopback port; an explicitly named
  `ASPNETCORE_URLS`, `ASPNETCORE_HTTP_PORTS` or `ASPNETCORE_HTTPS_PORTS` still wins, and the HTTP transport is
  unchanged (gh#392).

## [0.2.0] - 2026-08-30

The first promotion since `v0.1.0`. New MCP tools are additions. Two existing payloads changed: a
`get_market_snapshot` indicator entry is `{ value, bucketStart, contractId }` rather than a bare number
(gh#286), and overlapping `get_key_levels` (and snapshot levels) merge across support and resistance
([ADR-0015](documentation/adr/0015-levels-merge-across-support-and-resistance.md)).

### Added

- Live trade tape under HTTP when `MarketData__RecordTape` is on (stdio never records). Re-subscribe after a
  reconnect; per-instrument health; volume-front from the tape ([ADR-0016](documentation/adr/0016-subscribe-to-the-market-hub.md)).
  A confirmed subscribe writes a still-open `TapeCoverage` row so a first listen is not an empty ledger (gh#365).
- `get_footprint` and `get_volume_profile` — stored cells only; no vendor backfill. A covered window with no
  cells is projected on the read (gh#366). A window before recording, or an instrument that is not listening,
  refuses rather than looking empty.
- Tape volume-front on those two payloads (`front.used` is `tape-volume` or `none`; no silent prefer of the
  gateway).
- `get_contract_roll` — the changeover the stored tape can prove, plus the bar-side seam around it. A
  historical `asOfUtc` omits the live gateway pick.
- Volume-derived price-level methods from the tape, not a spreading rule.
- Session levels, the pivot family, selectable `ILevelMethod` sources, and family-aware confluence on
  `get_key_levels`.
- Projection-on-read for an indicator the catalogue has outrun the store ([ADR-0014](documentation/adr/0014-indicators-are-projected-on-read-too.md)).
- Optional HTTP warmup via `MarketData__WarmIndicators` (stdio never warms). `/mcp` still accepts calls while
  the replay walks; a read that arrives before that series is written is still today's first-read path.
- Counters for how often a read triggers a projection and how often adjacent-fill write-skew is healed.

### Changed

- `MarqSpec.Client.ProjectX` **3.0.0** — omitted `Side` is `Unknown`; hub argument stamps `TradeUpdate.ContractId` (Client#86).
- Repository license is all rights reserved (the MIT grant is gone).
- `get_key_levels` takes per-call source and lookback; levels stay computed on read
  ([ADR-0013](documentation/adr/0013-levels-are-computed-on-read.md)). Overlapping zones merge whichever
  side of price they formed on ([ADR-0015](documentation/adr/0015-levels-merge-across-support-and-resistance.md)).
- `get_market_snapshot` indicator values are no longer a bare number: each entry is
  `{ value, bucketStart, contractId }` (gh#286). Snapshot levels inherit ADR-0015.
- Contracts are ordered by parsed expiry, not by the id as text.

### Fixed

- MACD signal / histogram warm-up is the sum minus the shared bar.
- `get_bars`'s description names `venueRequests`, the field that is the round-trip test.
- Tape health is **this** instrument's subscribe — another symbol's session does not make this one healthy.
- A `PivotFormula` or `VolumeLevelKind` outside its own vocabulary is not treated as "unset".
- A confirmed subscribe writes `TapeCoverage` immediately; `get_footprint` / `get_volume_profile` no longer
  treat a first live listen as no tape (gh#365).
- A covered tape with no footprint cells is projected on the read, same trigger as indicators (gh#366).
- A store fault after the hub confirms a subscribe drops the subscription, rather than filling `Trades`
  against a window no `TapeCoverage` row claims (gh#376).
- A print stored after a footprint projection is no longer skipped by the on-read probe (gh#377).
- A stdio or switch-off start no longer deletes a live HTTP recorder's open `TapeCoverage` row (gh#378).

### Removed

- The unused `PriceLevels` table. Nothing ever wrote it; ADR-0013 decided against caching.

## [0.1.0] - 2026-08-24

First tagged release. Read-only MCP server over the ProjectX/TopstepX gateway: cache-aside bars, indicators as
projections, contract-aware series, observations with semantic search, fifteen tools on stdio and streamable
HTTP. The tag was re-cut after the first publish failed on an uppercase image reference (gh#115).

[Unreleased]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.5...HEAD
[0.7.5]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.4...v0.7.5
[0.7.4]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.3...v0.7.4
[0.7.3]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.2...v0.7.3
[0.7.2]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.1...v0.7.2
[0.7.1]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.5.0...v0.7.0
[0.5.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.3.1...v0.4.0
[0.3.1]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/adammarquette/MarqSpec.Mcp.TopstepX/releases/tag/v0.1.0
