# ADR-0029: Passthrough mode stores nothing

**Status:** Accepted · **Date:** 2026-12-01 · **Deciders:** Adam (operator) · gh#1053
**Relates to:** [ADR-0004](0004-one-postgres-timescale-pgvector.md) ·
[ADR-0006](0006-indicators-as-projections.md) · [ADR-0011](0011-contract-roll-boundary.md) ·
[ADR-0014](0014-indicators-are-projected-on-read-too.md) · [ADR-0024](0024-gated-trading-actions-practice-v1.md)

## Context

Every tool that reads market data goes through the store. Bars are cache-aside
([ADR-0005](0005-session-aware-gap-detection.md)), indicators are projections kept beside them
([ADR-0006](0006-indicators-as-projections.md), [ADR-0014](0014-indicators-are-projected-on-read-too.md)), and
the tape, footprints, key levels, observations and trading's audit rows all live in the same Postgres
([ADR-0004](0004-one-postgres-timescale-pgvector.md)). A process with no database still starts, but each of
those tools refuses.

gh#1053 asks for a switch that makes the server a thin client over the venue and keeps nothing. Three
answers came with it: indicators are computed in memory and not cached, store-only tools are hidden rather
than refusing, and the work ships now.

## Decision

`Store__Mode` takes `Persistent` (the default, today's behaviour) or `Passthrough`. It sits on the existing
`Store` section rather than a new one. A value that is neither is refused at startup, naming the key; a number
is refused too, so `1` cannot silently mean `Passthrough`.

In passthrough:

- **No database is touched.** No `DbContext` is registered, no migration runs, no embedding probe runs, and no
  store-backed service or hosted service is in the container. The container is built with
  `ValidateOnBuild`, so a store-backed service left in the passthrough list fails the build by name.
- **Bars are read through.** `BarCacheService.Passthrough` runs the persistent path's own plan, contract choice
  and paging against an empty store, through the same `VenueRequestPacer.ForHistory`, and returns the closed
  bars in the window. Nothing is written. `fetchedBuckets` is always 0; `venueRequests` counts the history
  requests the call made.
- **Indicators are computed per call.** The bars are read for the window plus a look-back of
  `max(200, 3 × WarmupBars)` bars before it, computed one contract run at a time
  ([ADR-0011](0011-contract-roll-boundary.md)), rounded to the stored scale with `AwayFromZero` as the
  projector does, and dropped. Only configured periods are readable
  ([ADR-0018](0018-period-selection-among-configured-periods.md)).
- **Store-only tools are hidden.** The tool list is explicit: `list_instruments`, `search_contracts`,
  `get_market_session`, `list_accounts`, `get_positions`, `get_orders`, `get_trades`, `get_bars`,
  `get_latest_bars`, `get_indicators`, `get_indicator_at`, and since gh#1056 `get_key_levels`,
  `get_market_snapshot`, `get_session_bars`, `get_latest_session_bars`, `get_session_indicators` and
  `get_session_indicator_at`. The passthrough market-data tools
  are their own types with the same names, parameters and payloads, and descriptions that say no store is kept.
- **Store-only switches are refused at startup.** `Trading__Enabled`, `Store__Required`,
  `MarketData__RecordTape`, `MarketData__RecordLatestQuotes`, `MarketData__GetQuoteEnabled`,
  `MarketData__WarmIndicators`, `TapeExport__Enabled` and `Backfill__Enabled` each conflict, and the refusal
  names every one that is on.
- **Store verbs are refused.** `rebuild-indicators`, `reselect-bars`, `export-tape` and `import-tape` exit 1
  with a line naming `Store__Mode`. `GET /health/recorder` is not mapped.

## Alternatives considered

**Publish every tool and refuse the store-only ones per call.** That is what a process without a database
already does. A model that sees `get_key_levels` plans around it and then fails; a tool it never sees is one it
never plans around. Rejected on gh#1053's answer.

**Cache indicators in memory between calls.** Cheaper on repeat reads, but it is a store with no eviction rule
and no replay, and it would answer from bars it no longer holds. Rejected on gh#1053's answer.

**Ignore the store-only switches instead of refusing.** Trading's idempotency rows and writer lock
([ADR-0024](0024-gated-trading-actions-practice-v1.md)) live in the store. Quietly turning trading off would
leave an operator believing a trade is protected, or a recorder is running, when nothing is.

**A new `Storage__Mode` section.** `Store` already holds `Required` and the startup wait, so the switch sits
beside the settings it overrides.

## Consequences

Every passthrough read costs history requests, so a busy client reaches the 50-per-30-seconds cap sooner.
There is no empty-range memo, so a range the vendor answers empty is asked again on every read.

A smoothed indicator (EMA, RSI, ADX) is seeded from the start of the look-back rather than from all stored
history, so its late decimals can differ from a persistent server's. Simple ones (SMA, true range, session
VWAP) match, because the look-back covers their whole period and the session's open. The operator accepted
this drift on gh#1053: a client that needs exact values reads the bars with `get_bars` and computes the
indicator itself.

Persistent mode is unchanged: same container, same tool list, same descriptions.

## Follow-ups

gh#1056 moved `get_key_levels`, `get_market_snapshot`, `get_session_bars`, `get_latest_session_bars`,
`get_session_indicators` and `get_session_indicator_at` into passthrough, each reading the venue on every call
and keeping nothing:

- **`get_key_levels`** reads the last `lookbackBars` closed bars and runs the persistent tool's own detection,
  ATR scale and confluence over them. The volume methods read the recorded tape, which passthrough does not
  keep, so `volume-poc`, `volume-vah`, `volume-val` and `volume-traded` are accepted and always come back
  absent with the reason `no tape in passthrough`.
- **`get_market_snapshot`** makes one read per resolution, far enough back for the bars shown, the `max(barCount, 200)`
  bars the levels detect over and every primary indicator's `max(200, 3 × WarmupBars)` look-back. The bars, the
  indicator readings and the levels all come from that one read.
- **`get_session_bars` and `get_latest_session_bars`** run one covering base read per call and the same
  `SessionBarAggregator`, so a session is still whole or absent with a reason. A session older than the
  vendor's history reaches is `Incomplete`. A call that asks only about sessions still open reaches nothing.
- **The session indicator tools** derive the window's sessions plus a look-back of `max(20, 3 × WarmupBars)`
  **sessions** before it, then compute per contract run and round as the bar indicators do.
  `get_session_indicator_at` reads the last closed session by the moment plus the same look-back. The look-back
  is not the bar indicators' floor of 200, on the operator's answer on gh#1056: 200 sessions is about ten
  months of base bars on every call, most of which the vendor no longer holds at a 30-minute base. A period
  whose warm-up reaches past the vendor's history cannot measure. Two looks-back are refused before the venue
  is asked, naming a shorter period: one that runs out of sessions in the calendar days the walk covers, and
  one whose base buckets pass the 250,000-bucket detection cap, which a fine base resolution can reach.
