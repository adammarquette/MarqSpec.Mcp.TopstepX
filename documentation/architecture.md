# Architecture

**Companion to:** [`prd.md`](prd.md) (*what* must be true) and [`mcp-tool-catalog.md`](mcp-tool-catalog.md)
(the surface). **Status:** Living · **Date:** 2026-08-21

The runtime view: the pieces, and what happens on a tool call.

## Shape

```mermaid
flowchart LR
  AGENT["MCP client (Claude Cowork / Claude Code)"]
  AGENT -->|stdio or streamable HTTP| TOOLS[Tool surface]
  TOOLS --> CACHE["BarCacheService — the read-through"]
  TOOLS --> IND["IndicatorCacheService — the indicator read-through"]
  TOOLS --> READS["Account reads — pass-through, no cache"]
  CACHE --> STORE[("Postgres · TimescaleDB + pgvector")]
  CACHE -->|only what is missing| VENUE["MarqSpec.Client.ProjectX → api.topstepx.com"]
  READS --> VENUE
  CACHE --> PROJ["IndicatorProjector — same transaction"]
  IND -->|only what the store lacks| PROJ
  PROJ --> STORE
  STORE --> TOOLS
```

Three assemblies, layered so the pure part stays pure:

| Project | Depends on | Holds |
|---|---|---|
| `…​.Domain` | **nothing** | `Bar`, `InstrumentId`, `InstrumentSpec`, `IIndicator` and `ILevelMethod` + implementations, `BarSessionCalendar`, `BarGapDetector`, `KeyLevels`, `SessionLevels`, `PivotLevels`, `VolumeLevels`, `TradeDirection`, `FootprintAggregator`, `VolumeProfileAggregator`, `TapeVolumeFront`, `ContractExpiry`, `ContractMonthCycle`, `HistoricalContractPolicy` |
| `…​.Data` | Domain | Entities, `DbContext`, migrations |
| `MarqSpec.Mcp.TopstepX` | Domain, Data, the venue client | Tools, transports, cache-aside services, the ProjectX adapter, composition root |

`Domain`'s emptiness is load-bearing. An indicator is a pure function of the bars handed in, and that is what
makes "rebuild = replay" true — a dependency on a clock or a store there would make a recomputation depend on
*when* it ran, and no test would notice. The footprint aggregation is the same shape: a pure function of the
prints handed in, which is why `TradeDirection` lives here rather than on the store entity (gh#220).
The volume profile is the next projection over those cells: a pure function of the cells and the
listening ranges handed in — point of control, 70% value area, and a window confined to one
contract (`R-9`, gh#221). It is not a stored table. Volume-front is a third pure read over the
prints themselves: per session, per contract, highest `Size` wins, including an `Unknown`
direction (gh#219). It is not a stored table either, and it is not the profile's `contracts`
block.

**A session boundary is the one thing bars cannot supply, and it arrives by construction rather than by
widening a signature.** `vwap`, `session` and all five `pivot-*` need to know where a session begins; neither
`IIndicator.Compute` nor `ILevelMethod.Detect` carries a calendar, and neither gained one — the pivot family
was the third method family to want one and the second to be built on the answer (gh#258). `IndicatorCatalog`
and `LevelMethodCatalog` each take the single `BarSessionCalendar` the composition root parses once from
`MarketData__SessionCloseCentral` and `MarketData__Holidays`, and hand it to the one member that needs it.
That is a **value**, not a source — deterministic in its configuration, fixed for the process — so a method
holding one is still a pure function of what it was built and handed, and every other method keeps a
signature free of a parameter it would never read (gh#257).

**A request-scoped tape is the other thing `Detect` cannot see, and it does not take that constructor
path.** Cells and the profile they roll up to belong to this request's window. Widening `Detect`, putting
the tape on `KeyLevelOptions`, deriving a POC from bar volume, or hanging request-scoped cells on
`LevelMethodCatalog`'s constructor were all refused (gh#319). The fourth path is a `VolumeProfileScope`
bound around the call: the four `volume-*` methods are constructed without a profile so they stay in
`LevelMethodCatalog.All`, `Detect` reads the bind after the roll and ordering guards, and a call with
nothing bound refuses rather than spreading OHLCV.

**The catalogue also carries correlation, because the scorer must not.** Every `ILevelMethod` declares the
family it belongs to; the five `pivot-*` names share one, the four `volume-*` names share one, `swing` and
`session` are families of one. A
confluence score groups by that rather than by a list of names it holds itself, so the next pivot variant
joins the discounted budget by being written rather than by somebody remembering to add it (`R-3.11`).

## The cache-aside read — the only genuinely interesting path

**`resolution` is chosen by the caller, not by configuration.** There is no supported-resolution list: every
whole number of minutes from **1 to 660** is servable (`R-1.9`), each becomes an independent cached series,
and a timeframe is fetched from the venue rather than derived from a finer one —
[ADR-0010](adr/0010-per-call-resolutions-fetched-not-derived.md).
Zero and negative are refused at the tool boundary by `ToolGuards.ValidateResolution` and never reach this
path (gh#69); so is a bucket of a session's length or longer, which can never close inside one session and is
a **session bar** rather than a resolution (`R-1.12`,
[ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md), gh#498). **The ceiling is below the
pigeonhole bound on the nominal session** because the bucket grid is anchored on UTC and not on the session
open, so a bucket wider than half a session is not guaranteed to open *and* close inside one — and because
closes before 02:00 Central are refused at calendar construction (gh#613), every admissible session is 1,380
minutes and the pigeonhole bound is 690 while the served ceiling stays at 660. The derivation is in
ADR-0022's *Update (2026-09-08)* (gh#538).

`BarCacheService.GetBarsAsync(instrument, resolution, window)`:

1. **Read** the stored bucket starts for the window, split by whether the row records the contract that
   produced it. A bucket carrying no `ContractId` is *not* counted as held: the venue is re-asked and the
   upsert heals it ([ADR-0011](adr/0011-contract-roll-boundary.md), gh#402).
2. **Ask the calendar** which buckets the venue was expected to publish — `BarGapDetector.ExpectedBuckets`
   over `BarSessionCalendar` — **plus** the unattributed buckets from step 1, which are enumerated even when
   the calendar does not expect them. Off the grid they would otherwise never be asked for, and the window
   would report its contract span as `Unknown` for good (gh#412).
3. **Diff.** Nothing missing ⇒ return. **Zero vendor calls** (R-1.3).
4. **Consult the coverage ledger.** A range the vendor previously answered empty is treated as covered — but
   **only for the contract that gave that answer**, and a range is covered only when every candidate contract
   has said so (gh#504). With one candidate, which is what this slice resolves, *which* ranges are dropped is
   exactly the previous behaviour. A window whose buckets are all present never reaches this step — it left
   at step 3 — so the **zero vendor calls** that step promises (`R-1.3`) are untouched. **What did change is
   the cost of a read served entirely from the memo.** Answering "who are the candidates?" needs the
   instrument's contract universe, resolved at most once per instrument per request and only once the ledger
   has produced rows worth attributing — so that read now pays **one contract search** where it previously
   reached the venue not at all, and because step 5 is never entered that call is **not counted in
   `venueRequests`** — it is counted on the platform meter, as `venue_calls_total{operation="resolve_contracts"}`
   ([ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md)). The search is **not paced**: only `History/retrieveBars` goes through the pacer, and
   every other endpoint — this one included — draws on the vendor's separate 200-per-60-seconds pool
   ([wiki — rate limits](wiki/pages/projectx-gateway-api.md#rate-limits)), so it neither waits behind nor
   slows the paging in step 5. **It does make a memo-covered read venue-dependent, which it was not
   before**: with the venue down, a read the store could have answered in full raises a `VenueException`
   where it used to succeed. Loud over quiet, deliberately — the alternative is treating a range as covered
   on the strength of a candidate list nobody could confirm. What the search buys is the roll: after one,
   the new front's ranges are unanswered and get asked, instead of inheriting the retiring contract's
   permanent "empty" over a window the new front does cover.

   **The candidate set now varies by slice, and it is decided before this step rather than inside it**
   (gh#505, `R-1.14`). `PlanAsync` runs between step 3 and this one — only when something is actually
   missing, so a warm read pays neither of its two store queries — and cuts each outstanding range into
   `RangeSlice`es. A slice at or after the store's trailing run of the venue front is *present* and carries
   `contracts[0]` alone, which is what keeps a warm read byte-identical; an older slice is *historical* and
   carries the registry cycle's candidates for its trade dates, each **existence-checked by id** through
   `ContractDirectory` first, unlisted ones dropped — and *which* ones were dropped is carried on the slice,
   because a set the venue narrowed to one survivor is otherwise the same list of ids as a set the cycle
   named (gh#570). Adjacent slices the **cycle** brings down to the front alone are merged back into one, so
   a range cut at the tenure start does not silently buy a page boundary the old shape did not have; a slice
   the venue *narrowed* to the front is not one of those and is never merged — folded into the present band
   it would stop being history at all, for a stretch the front is not the answer for. That merge is
   **insurance rather than a hot path**: every served instrument has a candidate depth of at least two, so a
   historical slice can only come down to the front alone by *losing* a candidate, which is the case now
   refused. It fires the day a single-candidate product is added, and is exercised at depth one in the unit
   tier rather than left to go quietly green (gh#570). This step then asks the
   ledger the same question per slice against that slice's own set — the `.Take(1)` is gone — and the two
   must not drift: a range answered here for a candidate the fetch would not have asked is a hole nothing
   ever fills again. A slice whose candidates **all** fell away is fetched from `contracts[0]` anyway, with a
   warning naming the range, and is deliberately excluded from earning a memo at step 9. A slice that merely
   lost some of them is a **warning too**, naming the expiries that did not resolve and what survived: the
   volume decision ran over the survivors rather than over the cycle, and a directory negative lapses after
   an hour, so the same read can decide differently later. It keeps its memo — the surviving candidate really
   was asked — and the re-ask comes from the ledger rule above instead: a range is answered only when *every*
   candidate of the slice answered it, so the dropped one rejoining the set puts the range back on the venue.
   Bars a degraded read already stored are **not** rewritten by a later read; `reselect-bars` (gh#506) is the
   verb for that. Two coarser conditions end the plan for the **whole read** instead — an
   instrument the registry does not serve, and a front whose expiry does not read against the cycle — and
   those are today's behaviour unchanged: every range becomes one present slice on `contracts[0]`,
   memoisation included, under a warning naming the instrument and the front, and the cycle where there is one. The existence checks are `FindContractAsync` calls: unpaced, on the vendor's general pool, and
   counted on the platform meter as `venue_calls_total{operation="find_contract"}` beside
   `resolve_contracts` — **never in `venueRequests`**, which is history pages and nothing else.
5. **Fetch** each remaining range, paged at `1000 × barSize` — the gateway caps a history call at 1000 bars and
   silently truncates past it. The pages are **paced** to the vendor's 50-per-30-seconds allowance on the
   history endpoint, shared process-wide, because a cold year of five-minute bars is 106 requests back to back
   (`R-1.10`, [wiki — rate limits](wiki/pages/projectx-gateway-api.md#rate-limits)). Past the vendor's depth a
   page returns **empty with no error** — Simulated-tier minute bars are a rolling ~63 days, hourly about a
   year ([wiki — history depth](wiki/pages/projectx-gateway-api.md#expired-contracts-and-history-depth--measured-2026-09-06-on-the-simulated-tier))
   — so the walk still issues those pages rather than inventing a skip that would also skip the empty-range
   memo (`R-1.7`). The tool payload reports the range that actually came back as `available.earliest` /
   `available.latest` (`R-1.16`, gh#695). Every bar is **stamped
   with the contract it was fetched from**, here and nowhere else: one layer up, the series is keyed by the
   symbol alone and the fact is gone ([ADR-0011](adr/0011-contract-roll-boundary.md)).

   **A present slice is that loop unchanged; a historical slice runs it once per candidate** and then
   chooses (gh#505). Every candidate's pages go through the same paced walk, so a cold historical stretch
   costs **K×** the venue requests a single-contract fetch would — K being the product's candidate depth,
   **two on the equity indices and silver, three on gold and the energy products** — and every one of those
   pages *is* counted
   in `venueRequests`, because every one of them is a history request. `HistoricalContractPolicy.Decide`
   then groups the answers by trade date and keeps, per date, the bars of the contract with the highest
   summed volume, ties going to the nearer expiry, and a date the store already holds an attributed bar for
   keeping the contract it is recorded under **when that contract is one of those that answered bars for the
   date** — a pin naming a contract the fetch has no bars from is ignored and volume decides. That pin is a
   second `AsNoTracking` query over the trade
   dates the slices touch, asked only for a slice with more than one candidate, because with one the pin
   cannot change the answer. **Selection happens here, outside the transaction, and that ordering is
   load-bearing**: a loser's bars upserted at step 7 would have to be deleted again, and a read that rewrote
   attributed history is exactly what [ADR-0020](adr/0020-historical-contract-selection.md) §5 refuses —
   `reselect-bars` is the one thing that does, and it re-projects (`R-1.15`, gh#506).
   Only winners' bars and per-candidate empty answers leave this step.
6. **Drop still-forming bars** (`OpenTime + barSize <= now`) even though the request already sends
   `includePartialBar: false`. This does not depend on a venue behaving.
7. **Upsert** on `(Venue, Instrument, ResolutionMinutes, BucketStart)` — one `ON CONFLICT … DO UPDATE`, so the
   insert-versus-update decision is made against the row the store has **committed** rather than against this
   transaction's snapshot of it (gh#103). The composite key *is* the idempotence guard, and this is how the
   write reaches it. A read of the overlap still runs first, but only to drop the buckets that have not moved
   before they are sent; the rule that an unchanged bar is not rewritten is restated in the statement's own
   `WHERE`, where both sides carry the column's `numeric(18,8)`. **The write bypasses the change tracker, so
   every read of `Bars` is `AsNoTracking`** — a tracked row is a copy the identity map would hand back to the
   next call in the same scope in preference to the row it just read, and both the context and the cache
   service are scoped (gh#103).
8. **Project indicators** for the affected buckets, in the same unit of work, so an indicator exists the moment
   its bar does. The values are written with one `ON CONFLICT … DO UPDATE` on
   `(Venue, Instrument, ResolutionMinutes, Indicator, Period, BucketStart)`, for the same reason step 7 is
   (gh#133) — a pass recomputes the whole series *its own snapshot* can see, so two fills of ranges sharing no
   bucket still both produce the history in front of both. There is **no skip-unchanged `WHERE` here**, unlike
   step 7: the rule is stated once, in C#, because the value is rounded to the column's own scale before it is
   compared and the stored side came out of that column, so both sides already carry `numeric(18,8)` (gh#37).
   The removals still go through the change tracker, so this step needs a **transaction** around it rather than
   merely one snapshot, and refuses without one.
9. **Record coverage** for ranges that came back empty — one `ON CONFLICT … DO UPDATE` on
   `(Venue, Instrument, ResolutionMinutes, ContractId, RangeStart, RangeEnd)`, for the same reason step 7 is
   (gh#122). The memo records **which contract answered empty**, because that is what step 4 asks of it
   (gh#504); the target grew with the key, and a list that had not would fail at runtime rather than at
   compile time. Each candidate of a historical slice that answered nothing writes its own row, cut at the
   settled age so the older part is permanent and only the young remainder carries the TTL; a **winner**
   writes none, and a slice that **fell back** to the venue's pick writes none either — a degraded answer
   must not become a permanent claim (gh#505).
   There is **no pre-read here at all**: the ledger holds the latest answer for a range rather than a history
   of asking, so `RecordedAt` moves on every ask and there is no unchanged write to save. `ExpiresAt` is
   assigned unconditionally, `null` included — `null` means *never*, not *not recorded*, so preserving a
   stored expiry would leave a permanent claim wearing the TTL it was given while the range was still recent.

**Step 5 sits outside the transaction; steps 7–9 sit inside one, at `RepeatableRead`.** The projection reads
the bars and then the values standing over them; under `READ COMMITTED` those are two snapshots, so a
concurrent fill of the same series can commit between them and the pass then deletes values it never saw the
bars for (gh#73). Not `SERIALIZABLE`: SSI would take predicate locks over a whole-series scan, escalate them
from page to relation on `Bars`, and start aborting fills of unrelated instruments — for an anomaly that is
read skew between two statements, which `RepeatableRead` already forbids.

**The fetch is deliberately outside.** The pacer sits inside the gateway's page loop, so a cold year of
five-minute bars is 106 pages at 50-per-30-seconds — about a minute of sleeping. Holding a snapshot across that
would pin the transaction's `xmin`, and vacuum's horizon with it, for the whole minute, and would widen every
serialization window on this path from milliseconds to a minute. The whole venue answer is held in memory and
written afterwards.

**One retry, and the conflict it survives is ordinary.** Snapshot isolation turns a silent last-writer-wins
into a `40001`, and that is reachable from the tool surface: the reconcile is unscoped by bucket range, so a
whole-series sweep is a whole-series *write set* — two fills whose fetched ranges share no bucket still delete
the same unjustified rows — and the coverage ledger reaches it with no bars at all, because two callers asking
for one empty range both *write* one row, whether that row already existed or not (gh#122). The retry is not a
gamble: in every shape of this conflict the
transaction that won committed exactly the work the loser was missing, so the second attempt runs over a
better-informed store, and because the fetch already happened it costs no vendor requests. A second collision
is sustained contention rather than a race, so it becomes a `StoreContentionException`, which the **store-fault
boundary** below turns into an `McpException` naming the condition rather than a nested Postgres stack.

**Every store fault stops at one boundary, not at a call site.** A `StoreFaultGuard` call-tool filter is
registered on the MCP server itself, so *every* `tools/call` passes through it — a tool added tomorrow is
covered by having been registered rather than by its author remembering a `try`. It translates a
`StoreContentionException`, a `DbUpdateException` and a bare `NpgsqlException` into an `McpException` stating
the condition and its SqlState; it catches nothing else, so an `InvalidOperationException` — the projector's
whole-series guard among them — still propagates as the defect it is. Before it, `BarTools.ReadAsync`
was the only translation on the surface, and the thirteen tools that never call it had none: a `23505` from
two overlapping fills reached a caller of `get_bars` as a raw `DbUpdateException` (gh#89).

**The boundary says only what a filter can know, which is less than any one call site knows.** It sees an
exception type and a SqlState — not which unit of work was open, not what shared it, and not whether a write
reached disk. Three consequences, and they are the contract the tool surface offers:

- **An unknown outcome is reported as unknown.** Postgres can commit and then lose the connection before the
  acknowledgement arrives. Npgsql raises a bare `NpgsqlException` with *no* SqlState, EF wraps it, and the
  rows may well be on disk — so that branch claims no outcome at all. It says the call did not complete, that
  the fate of its write is unknown, and that reading back is how to establish what landed. Reporting a
  completed operation as not having happened is the failure this repository reviews for first.
- **A rollback is claimed only where the server established one.** A `PostgresException` means the server was
  alive and answered, and in Postgres an error response and an aborted transaction are the same event. No
  SqlState means no such evidence.
- **Transient and permanent are told apart by SqlState class, not by CLR type.** `NpgsqlException` is the
  provider's base type, so a `PostgresException` arrives on the same `catch`. Classes `08`, `53`, `57` and
  `40` are conditions of an environment and are reported as worth retrying; `42`, `3D` and `28` are this
  deployment's own defect — an unapplied migration answering `42P01`, a database that is not there, bad
  credentials — and are reported as permanent, saying plainly that retrying will not help. Neither list is a
  default: a code in neither is reported as unclassified rather than swept into either.

**A lost race is reported, not swallowed and not retried at the boundary.** A duplicate key on an idempotent
write looks like a success someone else achieved — the rows it collided on *are* in the store. It is not one:
the collision aborts the whole transaction, so answering "fine" would return work assembled inside a
transaction that rolled back. Retrying at the boundary is equally wrong — it would re-run the whole tool call,
paced page-walk included; a retry belongs in `SeriesUnitOfWork`, bounded, where the fetch already happened.
So the caller is told that another writer committed the rows it collided on, that its own transaction kept
nothing, and that a retry is served from what that writer committed. *What else* was in the aborted
transaction — here, the bars and the coverage ledger over the same series — is a fact about
`SeriesUnitOfWork`, and it is stated there rather than in a sentence handed to every tool.

**No write on this path reaches that boundary with a `23505` any more** (gh#103, gh#122, gh#133 — epic gh#80).
The bar write, the coverage ledger and the indicator projection were the three instances of one shape: read the
key from this transaction's snapshot, then decide insert-versus-update from what that read said. All three are
now real upserts, so a losing insert updates instead of faulting and the caller of `get_bars` is not handed a
database error for asking an ordinary question. The duplicate-key branch above stays — the schema has unique
keys and a writer added later can still hit one — but nothing in the fill path can reach it, and the
store-fault boundary's own integration test therefore drives a `40001` past the retry instead.

**And one is decided rather than fixed.** A fill whose snapshot does not reach the start of the series seeds
its values from the first bar it *can* see, so two fills of adjacent ranges leave the seam unmeasured and the
values after it smoothed from the wrong bar. Nothing refuses — the two write sets are genuinely disjoint — so
this is write skew rather than contention and the retry above cannot reach it. **Fills are deliberately not
serialised** ([ADR-0012](adr/0012-fills-are-not-serialised.md), `R-2.11`): the remedy is a lock rather than an
isolation level, and a session-level advisory lock was measured going on holding the key after its connection
returned to the pool — an unbounded wedge traded for values that are **recoverable** rather than
self-correcting. The next pass over that series recomputes them, and a series nothing writes to again has no
next pass: that one is repaired by `rebuild-indicators` and by nothing else (`R-2.9`, `R-2.11`,
[ADR-0006](adr/0006-indicators-as-projections.md)).

### Why step 2 exists

Without it, "the store has no bar at 03:00 on Sunday" and "the store is missing a bar the venue published" are
the same observation. A cache built on that difference-blindness asks the vendor for the weekend on every call,
gets an empty answer, concludes nothing, and asks again. The session calendar is what turns an unbounded loop
into a terminating one. Detail: [ADR-0005](adr/0005-session-aware-gap-detection.md).

### Why step 4 exists, and where it has no prior art

An earlier system polls a fixed watchlist on a timer, so it never faces "an agent asked for an arbitrary cold
range twice in a row". This server does, on every call. A range the venue genuinely has no data for — before
the contract listed, a session the exchange cancelled — is expected by the calendar and absent from the store,
which is indistinguishable from a fetch that has not happened yet. The `BarCoverage` ledger is the third state.

Its TTL is asymmetric: **short near `now`** (a bucket that is empty because it has not printed yet will print
shortly) and **`ExpiresAt = null` — never — for settled history** once the range is older than
`SettledHistoryAge` (2 days). A hole in 2024 is not going to fill in; null means *never*, not *not recorded*,
which is already how this page's step 9 and the data dictionary word it.

### The seam step 5 records, and why nothing crosses it

A series is keyed by the venue-neutral symbol and contract resolution picks the front month, so a quarterly
roll writes the *next* contract's bars under the same key, directly beside the previous one's. The buckets stay
contiguous and nothing errors — but adjacent ES quarters differ by tens of points, and a value smoothed across
that seam reports a bookkeeping event as market movement (gh#42).

The rule, stated once: **bars are returned with the seam named; nothing derived from bars is computed across
one.**

- Bars are observations, so `get_bars` and `get_latest_bars` return them and carry a `contracts` block —
  `span` (`SingleContract` / `SpansRoll` / **`Unknown`**, the last meaning the provenance was never
  recorded rather than that there was no roll) plus one segment per contiguous run.
- Derived values are claims about a *series*, so there is no honest number to return across a seam and none is.
  `IndicatorGuard.RequireSingleContract` refuses, on the same shared path as the ordering check, so a new
  indicator inherits the rule rather than remembering it.
  **A level method does not inherit it.** Each `ILevelMethod` detects its own way — swing pivots, session
  extremes, arithmetic on a prior session — so there is no shared compute path to hang the check on. Every
  implementation must therefore **refuse** a spliced series, reaching the guard directly *or through whatever
  it delegates detection to*: `swing` delegates to `KeyLevels.FindPivots`, which already calls it, and adding
  a second call there would only change which of two refusals a caller sees when a series is both spliced and
  handed a misaligned ATR. `session` has nothing to delegate to — it reads a finished session's extremes
  rather than running the pivot pipeline — so it calls both guards itself, and `PivotLevels` does the same
  for all five methods built on it. So `LevelMethodCatalogRollTests`
  sweeps `LevelMethodCatalog.All` for **the refusal**, not for the call — a method that skipped it would not
  fail, it would answer with an ordinary-looking zone built across the seam.
- The two callers that legitimately hold a multi-contract series segment first, using the pure
  `ContractRollDetector`: the projector computes each run independently, and `get_key_levels` detects over the
  newest run only and reports `detectedOverBars`.

Detail, including why keying by contract id and back-adjustment were both rejected for now:
[ADR-0011](adr/0011-contract-roll-boundary.md).

## The session read — derived, complete or absent

`SessionBarService.GetAsync(instrument, definition, tradeDates)` answers a list of trade dates with one session
bar each, or with the reason there is none. It is **not** a second cache-aside path: it derives from the base
series the path above maintains, and the only step here that can reach the venue is one call into that path
([ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md)). The definition it derives against — a name,
a Central window and a **base resolution** — comes from `SessionCatalog`, bound from
`MarketData__Sessions__<name>__Window` / `__BaseResolutionMinutes` and validated at startup against the
operator's own session close (`R-1.12`, gh#499).

1. **Refuse a repeated trade date.** One trade date is one session bar, and a repeat is refused here rather
   than in the store: a duplicated array entry makes Postgres reject the upsert with a `21000` cardinality
   violation naming a constraint, from inside a transaction, which says nothing about the caller that asked
   for the same day twice. Refused rather than quietly de-duplicated — a caller asking twice has a bug, and
   `Distinct()` would answer it as though it had not.
2. **Split into closed and not-closed, by the clock.** `SessionWindows.WindowFor` resolves each trade date's
   window on `BarSessionCalendar` ([ADR-0005](adr/0005-session-aware-gap-detection.md)), and a window whose end
   has not passed — or that the calendar does not carry at all, a Saturday or a holiday — is `NotClosed`.
   **This is the one judgement `Domain` may not make**, because it needs a clock and nothing in `Domain` may
   read one; `SessionBarAbsence.NotClosed` is merely *declared* there so both ends share one vocabulary. A bar
   for a window still running would be the partial the whole design refuses, and an ordinary-looking one: every
   bucket printed so far is present, and the count is simply lower than the calendar expects.
3. **Return early when nothing has closed.** No store, no venue: a read that can only answer *not yet* must
   cost neither.
4. **One `BarCacheService.GetBarsAsync`**, at the definition's `BaseResolutionMinutes`, over the single window
   covering the first closed session's open to the last one's close — **outside the transaction below, and the
   only step that can reach the venue.** The service **opens no fetch of its own**, and that is not the same
   as reaching no vendor: it asks the cache-aside path above for base bars, and that path pages the venue for
   whatever base buckets the store is missing. What it cost comes back as `FetchedBuckets` and
   `VenueRequests`, so a warm base series answers with **zero venue requests** and a cold one does not. The
   stronger claim — *never reaches the vendor* — belongs to a session-**indicator** read, which projects over
   stored session bars and fetches nothing (`R-1.12`,
   [ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md) §7 and its 2026-09-07 update).
   The base resolution is not a detail — a `Bar` carries its open time and not its size, so a **finer** series
   passes the completeness check and yields a session bar whose extremes are only the sub-buckets that
   happened to start on the boundary. **The one call is not free**: the
   covering window spans the overnight between sessions and the calendar expects buckets right around the clock
   apart from the maintenance hour, so a daytime session like `rth` fetches and stores the seventeen-odd
   overnight hours too. That is the right trade — the base series is shared, `BarGapDetector` coalesces a run
   of missing buckets into one paged range whether or not a session boundary sits inside it, and the coverage
   ledger memoises the ranges the venue answers empty. One call per date would buy a narrower first fetch and
   pay a round trip per date, forever. It sits outside the transaction for the reason the fetch above does: the
   page walk is paced, and holding a `RepeatableRead` snapshot across a minute of deliberate sleeping pins
   `xmin` and widens every serialization window on this path — and it makes the retry free, since a second
   attempt re-derives from the store and re-fetches nothing.
5. **Aggregate, purely.** `SessionBarAggregator.Aggregate` asks the calendar which base buckets the window
   expects and refuses to build anything from fewer: `Incomplete` with the expected and missing counts,
   `SpansRoll` when the buckets came from two contracts
   ([ADR-0011](adr/0011-contract-roll-boundary.md)), `ProvenanceUnknown` when they cannot say which contract at
   all. It reads no clock and no store, so recomputing over the same bars yields the same numbers
   ([ADR-0006](adr/0006-indicators-as-projections.md)).
6. **One unit of work**, at `RepeatableRead` with the same single retry the path above uses:
   (a) **discard** every row of this instrument's session name — venue, instrument and session, all three —
   whose `(WindowCentral, BaseResolutionMinutes)` disagrees with the definition standing today, and
   *unscoped by date*, because a changed definition
   invalidates the whole series rather than the window this call asked about
   ([ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md) §4/§5);
   (b) an **`AsNoTracking` pre-read** of the asked dates, because the write below is raw SQL the change tracker
   never sees and a tracked row is a stale copy the identity map would hand the next query in this scope
   (gh#103);
   (c) a **C# skip-unchanged pre-filter**, which saves a write and decides nothing;
   (d) one **`ON CONFLICT … DO UPDATE`** on the primary key `(Venue, Instrument, Session, TradeDate)`, with the
   skip-unchanged rule restated in the statement's own `WHERE` where both sides carry the column's
   `numeric(18,8)` (gh#37). Deliberately **not** aimed at the unique `(Venue, Instrument, Session, OpenUtc)`
   index: that one exists to make a calendar bug fail the write, and a `DO UPDATE` on it would turn that
   failure into a silent revision;
   (e) **reconcile, scoped to the dates that were actually re-derived** — a date this call asked about and the
   aggregator refused no longer has a bar the store may serve, which is exactly what a roll landing on stored
   buckets does. An explicit list rather than a sweep of the span, because a date outside the ask was not
   re-derived and deleting it would throw away a bar on the strength of not having looked;
   (f) **save before anything reads back** — normally a no-op, since nothing in this body tracks an entity,
   kept because both the projection and the read-back below are *queries* and a query does not see rows that
   are only tracked;
   (f2) **project the session series this body wrote, when the pass changed the series** — through the same
   `IndicatorProjector` and inside this transaction (gh#501, `R-2.14`). Changed means any of the three: a bar
   upserted at (d), a stale one reconciled away at (e), or a row discarded at (a) as built under a definition
   that no longer holds. See [the projection](#the-indicator-projection) for why all three terms are needed
   and why its replay under the retry is free;
   (f3) **save again**, because the projection is deliberately half-tracked: it writes values with a
   statement the store runs as it is sent and removes what the bars no longer justify through the change
   tracker, which waits for this;
   (g) **read back what this transaction committed**, `AsNoTracking`, restating the provenance pair in the
   predicate. What a caller receives is what the store holds, not what the aggregator produced — and stating
   the definition makes *a row built under a definition that no longer holds is never served* a property of
   the read itself rather than of the sequence that preceded it. **Inside the unit of work, not after it**:
   under `RepeatableRead` the statement sees this transaction's own writes against its own snapshot, so a
   concurrent deletion landing between the commit and a later read cannot leave a trade date in *neither*
   list — the silent gap `get_session_bars` reads as *not a trading day*.

   **A retry replays this call's own reconcile decision, and that decision is a `DELETE`** — the only
   `SeriesUnitOfWork` body in the repository of which that is true. Which dates are stale is derived at step 5
   from *this* call's base view, outside the transaction, so a second attempt re-runs (e) against the same
   view rather than re-deriving from the store the winner just committed; re-deriving inside would mean
   aggregating over bars read under the retry's snapshot, and the base read is the one step that may not
   happen in there. The consequence is a bounded lost update: a bar a concurrent call derived for a date this
   one found `Incomplete` can be removed from the **store**. Nothing served is wrong — each call's answer
   stays truthful to the base view it derived from — and since nothing records an absence, the next read
   re-derives and re-upserts the row.
7. **Report every trade date asked for in exactly one list.** The bars and the absences partition the ask, and
   the boundary checks it rather than assuming it: a date in neither, or in both, is an `InvalidOperationException`
   naming the date. A caller cannot see the invariant break — a date missing from both looks exactly like a
   date nobody asked about.

**An incomplete session is absent with a reason, and is never recorded** — no row, no marker, no ledger. It is
re-derived on every read, so a session that heals simply appears on the next one
([ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md)).

**Two tools reach this: `get_session_bars(symbol, session, fromUtc, toUtc)` and
`get_latest_session_bars(symbol, session, count)`** (gh#500, `R-5.11`). They are their own tool type
([ADR-0017](adr/0017-one-tool-type-per-concern.md)), they hold no gateway — the venue is reached only through
`SessionBarService` — and the trade-date list each hands the service is a walk over the session calendar, so
it can never contain a duplicate and never a date the calendar disowns.

**Every refusal is decided before the store or the venue is touched**, and the order differs between the two
forms. `get_session_bars`: an empty or inverted window → a `toUtc` past the calendar horizon → the
base-bucket cap (`BarGapDetector.MaxBucketsPerPass`, counted in the session's **base** buckets, since those
are what the covering read enumerates) → the row cap on the trade dates the window wholly contains. The
bucket cap comes **before** the row cap here, the opposite of `ToolGuards.ValidateWindow`'s order, because
the row count is a calendar walk rather than arithmetic and the bucket span is what bounds the walk.
`get_latest_session_bars`: `count` positive and within `MaxRows` → `now` past the horizon → the bounded
closed-session walk (`SessionWindows.LastClosedWalkSpanDays` — four calendar days per session plus fifteen,
refused naming the count and the span when a holiday-dense calendar holds fewer) → the same base-bucket cap,
measured over the covering window the read will issue. That last one is not the row cap restated: a `count`
well inside `MaxRows` can still span more base buckets than one pass enumerates.

## The indicator read — cache-aside on the same terms, and never against the vendor

`get_indicators` and `get_indicator_at` read stored values. Since gh#246 they also **fill what is missing
before they read**, which is what makes them cache-aside rather than merely cached
([ADR-0014](adr/0014-indicators-are-projected-on-read-too.md)).

**Which series a read answers from is `IndicatorCatalog.Resolve(name, period)`, and it resolves before the
store is touched.** The catalogue owns every configured `(name, period)` instance: each indicator's singular
`Indicators__*Period` is its **primary**, and `Indicators__Additional*Periods` adds more. An omitted `period`
means the primary; a configured one selects that instance; anything else is refused, listing the configured
periods with the primary labelled — never an empty series
([ADR-0018](adr/0018-period-selection-among-configured-periods.md), `R-2.12`). `vwap` refuses a period
outright, being anchored rather than windowed; a VWAP with a lookback is `vwap-rolling`, a separate member of
the vocabulary. **Resolving first is the point of the ordering**: a period this server does not compute is
rejected without the read ever reaching `EnsureProjectedAsync`, so a rejected call cannot make a whole series
replay. `IndicatorCatalog.ForSeries(key)` — every instance *that series* carries — is what the projection,
the probe's diff and the reconcile all walk: the compute and the reconcile are handed one read of it, and the
probe gets the **same** instance back from `ForSeries`; for a resolution key it is `IndicatorCatalog.All` itself, the same instance, so nothing about
an existing series moved. `IndicatorCatalog.Primaries` — exactly one per name — is what keys
`get_market_snapshot`'s `indicators{}` map.

`IndicatorCacheService.EnsureProjectedAsync(key)`, where the key is a `SeriesKey` — a resolution series or a
named session series (see [the projection](#the-indicator-projection)):

1. **Probe** — the series' **newest buckets, capped at the largest warm-up in the catalogue**, which follows
   the largest *configured* period rather than the shipped one, and one
   `GROUP BY (Indicator, Period)` carrying `max(BucketStart)` over the series' stored values, which returns
   one row per configured instance rather than per name. Two aggregates, and they are the whole cost
   of a warm read: **4.3 ms** at 2,000 bars, **11.2 ms** at 70,000, **measured at the shipped catalogue** —
   eleven indicators at one period each, before `vwap-rolling` and before additional periods were configurable,
   and before gh#531 replaced a `DISTINCT` with the grouped `max` over the same scan. Read them on the same
   terms as the 8.3 s below: the grouping returns a row per configured instance, so
   the second aggregate's result set grows with what an operator adds. The cap is why the first half does not
   grow with the series — what that count decides is `WarmupBars <= bars` for each catalogue member,
   and any number at or above the largest warm-up answers every one of those identically. It is no longer the
   *only* thing the query decides: the buckets it returns also carry the completeness boundary in step 2.
2. **Diff against the catalogue, on completeness rather than existence** (gh#531). A pair is *missing* when
   the store holds no value for it **or** its newest value sits further back than `tail[WarmupBars - 1]` —
   the **`WarmupBars`-th newest bucket**, which is `WarmupBars - 1` bars behind the newest, because a warm-up
   of `w` may leave exactly `w - 1` trailing bars without a value and no more. Read as *`w` bars behind the
   newest* this is one bar looser, and one bar looser serves the very series the card exists to replay. A pair the bars cannot yet satisfy is **not yet
   measurable**, which is a fact (`R-2.3`) rather than a gap — and treating the two alike would replay a
   short series on every read forever while never writing a value. The warm-up offset is what keeps the run
   of absences after a contract roll a fact too: counted in bars rather than in time, because stored buckets
   are not contiguous across a weekend.
3. **Nothing missing ⇒ return**, opening no transaction — on every series except the short-run one
   ADR-0014's consequences describe, where *nothing missing* is never reached. The answer is memoised for
   the life of the request scope, so a snapshot covering several resolutions pays **one** probe per series
   key however many times that series is read. The memo is a set of `SeriesKey`s, and the key compares by
   value *and* by runtime type — a key comparing by reference would memoise nothing, and one whose type were
   not part of its equality would let a session named `5` collide with the five-minute series.

**`get_market_snapshot` reads the whole indicator map for a resolution in ONE query** —
`IndicatorTools.GetLatestIndicatorReadings`, which groups by `(Indicator, Period)`, takes each group's own
latest bucket at or before the anchor, joins the bar at *that* bucket for the `ContractId`, and then matches
the rows against `Primaries`. **That match is what keeps the map keyed by name honest**: walking `All` would
write one entry per configured period and let the last win, publishing a name at a window nothing in the
payload states. It composed
eleven `get_indicator_at` calls until gh#388, and each of those paid a second round trip to `Bars` for the
contract of the bucket it had just found: **44** statements of a default call's **60** — measured on
Postgres in `SnapshotQueryCountTests` against the eleven names the catalogue held then — now **2** of **18**,
and **2** whatever the catalogue grows to, because the collapsed read is one query per
`(instrument, resolution)` rather than one per indicator.

**The collapse is bounded by provenance, not by convenience.** Warm-up restarts at every contract seam
(`R-2.7`), so just past a roll the readings legitimately sit on different buckets and different
contracts — which is what gh#286 put `bucketStart` and `contractId` on each reading for. One bucket
broadcast across the map would attribute a number to the wrong contract, so
`SnapshotIndicatorProvenanceTests` compares the map against one `get_indicator_at` call per catalogue name
across a roll rather than asserting its shape. `get_indicator_at` was unchanged by that collapse, and stays
the single-purpose tool.
4. **Otherwise replay the whole series** through the same `IndicatorProjector` inside the same
   `SeriesUnitOfWork` the fill path uses — never a window around what was asked for (`R-2.13`).

**The venue is unreachable from here by construction**: the service takes no `IMarketDataGateway` at all, the
same statement `IndicatorRebuilder` makes. Every bar a projection needs is already stored.

**The first read of a cold series pays for the replay, once** — about **8.3 s** for a year of five-minute
bars **at the shipped catalogue**, measured, against **106 paced venue pages and roughly a minute of
sleeping** for the `get_bars` call that put those bars there. It grows with the number of configured
`(name, period)` instances, not only with the history kept: every additional period is one more series inside
the same replay. It is not capped: a cap would hand the caller back the operator step this path
exists to remove, and only on the largest series. An HTTP process with `MarketData__WarmIndicators` on
moves that cost to start via `IndicatorRebuilder` (gh#350). HTTP is not consent; stdio never warms — a
Cowork child would stall the handshake. The tool descriptions say so.

**A `40001` is now reachable from a read.** Two simultaneous cold reads of one series both replay, the loser's
write meets the winner's committed rows, and `R-2.10`'s single retry re-derives against them and writes
nothing — so one projection lands. Nothing is serialised and no lock is taken
([ADR-0012](adr/0012-fills-are-not-serialised.md) measured both shapes and rejected both).

**`get_session_indicators` and `get_session_indicator_at` are this same read over the other key shape**
(`R-5.12`, gh#501). One difference before the store is touched: they resolve through
`IndicatorCatalog.ResolveFor(key, name, period)` rather than `Resolve`, which adds a third, series-aware
refusal to the two above — a name the catalogue computes but *this* series does not carry. Today that is
`vwap` alone, and it is refused **by name**, naming `vwap-rolling`, rather than answered with an empty
series, because an empty series is indistinguishable from a market that produced none
([ADR-0022](adr/0022-session-bars-derived-complete-or-absent.md)). They then call the same
`EnsureProjectedAsync` with a `SeriesKey.Session`, and read `SessionIndicatorValues` **joined to
`SessionBars` on the session's opening instant** — that join is where `tradeDate` and `contractId` come
from, since a value row carries neither. `get_session_indicator_at` compares `SessionBars.CloseUtc <=
asOfUtc` rather than the opening, so a session still in progress is never answered from; that is the one line
where it differs from `get_indicator_at`. Neither tool builds a session bar, so a window whose sessions
`get_session_bars` never covered answers with no values at all — a fact about what has been asked for rather
than about the market. The venue stays unreachable here for the reason above: the tools read the venue id
off the gateway once and keep no gateway, exactly as `IndicatorTools` does.

## The footprint read — on-read, the same trigger, never against the vendor

`get_footprint` and `get_volume_profile` read stored cells. Since gh#366 they also **project what the
tape has and the cells do not**, which is what makes them cache-aside rather than a reader over a
writer that never ran ([ADR-0014](adr/0014-indicators-are-projected-on-read-too.md) shape).

`FootprintCacheService.EnsureProjectedAsync(venue, instrument, resolution)`:

1. **Probe** — no stored prints ⇒ nothing to project. Otherwise the cells
   `FootprintAggregator` produces from that tape, against the cells already stored at the
   asked bar size. That is a completeness check (the ADR-0014 missing-pair shape), not a
   comparison of two `RecordedAt` clocks: trade `RecordedAt` is receipt time and cell
   `RecordedAt` is the projection clock, and they are different facts (gh#377). Matching
   cells ⇒ return, opening no transaction. A print whose receipt is earlier than the last
   cell write but which is not in the cells is still missing, and is projected.
2. **Otherwise replay the whole tape** through the same `FootprintProjector` inside the same
   `SeriesUnitOfWork` — never a window around what was asked for, and never a vendor call. A
   confirming rebuild is still an empty diff. A bucket whose counted prints span two contracts
   still produces no cell.

Ingest after each print is **not** taken. The projector is whole-tape; live `TapeCoverage` is a
sibling claim (gh#365). The read of a covered window is the moment cells have to exist.

**The venue is unreachable from here by construction**: the service takes no `IMarketDataGateway`.

## The indicator projection

Indicators are **projections** over the bar store, not facts. Every row is reproducible from `Bars`, and that
is the point ([ADR-0006](adr/0006-indicators-as-projections.md)). They are computed **when bars are written,
and on the first read that finds the catalogue has outrun the store** (`R-2.1`) — two triggers over one
replay.

A projection seeds from the **start of the stored series**, never from a moving window. Wilder smoothing is
path-dependent: seeding from a window would make a value depend on how much history happened to be loaded, so
two runs over identical data would disagree and neither would be wrong in a way you could point at.

The one thing it will not seed across is a **contract roll**: the series is split into contiguous
single-contract runs and each seeds from its own first bar (ADR-0011). That is not the moving window the
paragraph above rejects — a window is an accident of the caller, a roll is a fact about the stored bars — so
recomputation is still exact and a confirming rebuild is still an empty diff. The visible consequence is that
the warm-up restarts at every roll, so the values immediately after one are **absent**.

`(Venue, Instrument, ResolutionMinutes, Indicator, Period, BucketStart)` is the key. `RecordedAt` is bumped
only when a value actually changes, so a rebuild that confirms the existing numbers leaves the timestamps alone
and the diff is empty.

**The key has a second shape, and the rule did not change** (`R-2.14`, gh#501).
`(Venue, Instrument, Session, Indicator, Period, BucketStart)` is a *named session* series' key, in
`SessionIndicatorValues`, with `BucketStart` the session bar's `OpenUtc`. Which of the two a pass uses is
decided by a **`SeriesKey`** — `SeriesKey.Resolution(venue, instrument, minutes)` or
`SeriesKey.Session(venue, instrument, name)` — and by nothing else. The key picks an **`ISeriesTables`**,
which names the bars a pass reads and the values it writes and is the *only* thing that differs between the
two kinds; it is built from the key inside the projector and the cache service rather than injected, because
those constructors are hand-built at fifty-odd sites across the two test projects. Everything above the
tables — the seeding, the contract segmenting, the rounding to the stored scale, the skip-unchanged rule, the
reconcile and its whole-series guard — is one body of code running over whichever pair the key chose. Two
copies would be two projections free to disagree about a number nobody would question. The vocabulary is the
second and last difference: `IndicatorCatalog.ForSeries(key)` hands back `All` itself for a resolution key
and `All` minus session-anchored `vwap` for a session key — a session that *is* one bar has no intra-session
volume distribution to weight — and the compute and the reconcile are handed the same list, since a compute
walking one list while the reconcile walked another would delete rows on every pass. `SeriesKey.Describe()`
is also the label a series carries in an operator's log: `ES 5m`, `ES rth`.

**A session read projects inside the unit of work that wrote its bars, when it changed them.**
`SessionBarService` derives the sessions, upserts them, and then — between that write and the read-back of
what it committed — projects the session series and saves a second time, all inside the one `SeriesUnitOfWork`
transaction, so session bars never commit without the values they justify. **It is gated, on all three ways
that body can change the series**, which is `BarCacheService`'s `written > 0` widened rather than dropped: a
bar upserted, a stale one reconciled away, or a row discarded as built under a definition that no longer
holds. All three, because the upsert's row count alone is not *something changed* — a pass that only removed
stale rows, and a pass that only discarded mismatched ones, have both left values standing over bars that no
longer exist, and removing those is the projection's reconcile. **And gated at all, because the unit of work
is entered on every read with one closed date**: an unconditional pass made a warm `get_session_bars` for a
single trade date recompute the whole session series, which is an empty diff by ADR-0006 but one paid per
call over a series that grows with the store. It replays with the unit of work's serialisation retry, and
that is free for the ADR-0006 reason — a projection derives entirely from the bars on its own attempt's
snapshot, so running it twice yields the same numbers.

**A pass reconciles, it does not only upsert.** It removes every value it is configured to produce that the
current bars no longer justify. Before segmenting that could not arise: the warm-up boundary was the start of
the stored series, so a bucket could only move from *not computable* to *computable*. A contract seam moves it
the other way — a bucket that had a value can correctly have none — and a row nothing rewrites is a row that
stays. There is **no foreign key** between `Bars` and `IndicatorValues` (a projection is not a child row), so
deleting bars alone would orphan their values rather than remove them; the reconciliation is what actually
reaches them.

It removes **three kinds of row, counted and logged apart** (gh#571): *unjustified* — the pair is computed and
the bucket has a bar, but the pass produced nothing there, which is the contract seam above; *retired* — the
`(Indicator, Period)` pair is one the catalogue no longer computes; *orphaned* — the `BucketStart` has no bar.
The second used to be skipped, to keep a period change from erasing the previous window's rows; that is
reversed, because such a row is not another series but **this** one under a window nothing recomputes — no
replay can confirm or correct it, and it reads back as an ordinary number
([ADR-0006](adr/0006-indicators-as-projections.md)). The two orphan kinds log at *Information*: one total
cannot say whether a configuration change or a bar delete caused it. The classification costs no extra query —
it is over the bars and values the pass already read.

**A read runs no sweep of its own**, and the two orphan kinds differ in what that costs. `get_indicators`
projects only when its probe finds a *configured* pair missing — no rows, or rows that stop short of the bars
by more than that indicator's warm-up (gh#531) —
([ADR-0014](adr/0014-indicators-are-projected-on-read-too.md)), and `EnsureProjectedAsync` returns before that
probe when the series holds no bars at all. The replay it opens *does* reconcile, over the series it has just
projected; what a read never does is delete without projecting. **Retired** rows are unreachable while they stand — the read
refuses a period the catalogue does not carry, before the store is touched. **Orphaned** rows stand too, and
for a series whose bars are all gone no read will ever run the pass that removes them, so an operator
upgrading past gh#571 runs `rebuild-indicators` once.

**But an orphan is no longer *served*** (`R-2.14`, gh#577). All three read paths — `get_indicators`,
`get_indicator_at` and the batched read behind `get_market_snapshot` — serve a stored value only where the
store still holds the bar at its bucket, evaluated at read time rather than by a migration. Until then they
did: 37 ATR points over zero bars, and a `65.32947503` carrying a null contract that no caller could tell from
a real reading. The rule is per **value**, so a partial delete still serves what the surviving bars justify and
an as-of read falls back to the newest bucket that has one — the same fallback the contract seam produces. The
snapshot's bar join is an **inner** join for this reason and no longer a `LEFT` one; the case its comment
defended, a bar present with no recorded `ContractId`, still matches on `BucketStart` and is still served with
its unknown provenance ([ADR-0006](adr/0006-indicators-as-projections.md), 2026-09-07).

It is **not** scoped by bucket range, and that is only sound because a pass reads the whole series — true at
both call sites, and until gh#73 guaranteed by nothing. So the claim is checked rather than trusted: a pass
that read a different number of bars from what the store holds **refuses to reconcile**, naming the two counts,
instead of deleting every value outside what it read. That is the shape a future `ProjectAsync(range)` would
have. Under one snapshot it cannot fire — both counts come from the same predicate on the same snapshot — so it
is a regression guard against a narrowed read or a weakened isolation level, not a second line of defence
standing behind gh#73 in production. The check costs one count, and only when there is something to remove,
which is neither a confirming rebuild nor an ordinary fill.

The same whole-series sweep is why concurrent fills collide at all: it makes the pass's *write* set the whole
series regardless of which range it fetched. That is the substance of the retry described above.

`rebuild-indicators` runs the same projection over every stored series and is **transactional per series**, at
the same isolation level, for the same reason. **Every stored series now means both kinds**: the distinct
`(Venue, Instrument, ResolutionMinutes)` the `Bars` table holds, then the distinct
`(Venue, Instrument, Session)` `SessionBars` holds, one transaction each (gh#501). A session series the
correction pass could not see would be a series nothing can repair, and this verb is what an operator reaches
for when they are trying to. The boot-time warm-up is that same class, so an HTTP process with
`MarketData__WarmIndicators` on replays session series at start too, and pays for them. Both the rebuilder's
per-series line and the projector's debug line now name the series as `SeriesKey.Describe()` renders it —
`{Series}`, e.g. `ES 5m` or `ES rth` — where they carried `{Instrument}` and `{Resolution}` before, because a
session series has no resolution to report. The series is the unit of work because a rebuild is idempotent
per series; one snapshot held across the whole run would be pinned for its length and would discard everything
on a late failure. **"Every stored series" is the union of the series in `Bars` and in `IndicatorValues`** —
read off `Bars` alone, a series whose every bar had been deleted was in no worklist and the verb reported an
empty diff over the rows that most needed it (gh#571). On a store with no orphans the second list is a subset
of the first, so the union is the first and a confirming rebuild is still `(0, 0)`.

Its job is now **correction rather than repair** (`R-2.5`). A read self-heals only what the probe can see — a
`(Indicator, Period)` pair with no rows, or one whose newest value falls further back than its warm-up allows
(gh#531) — so **correcting an indicator's arithmetic leaves every pair present, and reaching the newest bar,
and no read will ever recompute it.** That forced replay, the accepted write skew of `R-2.11`, and warming a
series ahead of its first caller are what the verb is for. It reports how many series it rewrote — values that
actually changed, not confirming rebuilds — so the heal of `R-2.11` is visible without measuring it from
inside a fill ([ADR-0012](adr/0012-fills-are-not-serialised.md), gh#348).

Multi-output and multi-parameter indicators are the awkward case: the key carries *one* period, and MACD takes
three parameters. The non-period ones are **fixed at their conventional values** rather than hidden behind a
config knob the key cannot see — two parameterisations written under one key are indistinguishable once stored.

## Transports

One host, one tool registration, two ways in ([ADR-0007](adr/0007-dual-transport.md)):

- **stdio** — what an MCP client launches locally. **All logging goes to stderr**; anything on stdout corrupts
  the protocol frame, and it surfaces as a confusing handshake error rather than as a logging problem. The
  host still starts in this mode, but it **binds no HTTP port** unless the operator named one for
  health or metrics — the aspnet image's inherited 8080 is not that opt-in, and two stdio containers
  sharing a namespace collided on it (gh#696). A well-known port stopped a second *host* session
  starting at all (gh#392).
  **Console logging is the floor, not the ceiling** — where the lines go *beyond* the console is
  [ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md): logs, traces and metrics leave the host as **OTLP and
  in no other form**, behind a collector the host never names, so the backend is a deployment edit rather than
  a code change. It is off unless `Otel__Endpoint` is set, and **no console exporter is ever registered** under
  either transport — under stdio that would corrupt the protocol frame rather than merely add noise (R-5.5).
  The wiring is `ConfigureTelemetry`, called beside `ConfigureLogging` and returning before it registers
  anything when no endpoint is named; what it subscribes to is what was already emitting — the MCP SDK's
  `Experimental.ModelContextProtocol` spans and meter, Npgsql's, ASP.NET Core's, HttpClient's and the
  runtime's — so no log site changed and no source is this repository's own yet (`R-5.10`, gh#536).
- **streamable HTTP** — for a deployed instance, behind a bearer token. The composed stack serves it over
  **TLS only**, on `https://localhost:8443`, with a certificate from a **local CA** that must be installed
  into the host trust store first — `mkcert -install`, a prerequisite rather than a given, see
  [`README.md`](../README.md#run-it). A client requiring HTTPS could not connect at all before, and a bearer
  token in clear is replayable by anyone on the path (gh#416); *Claude Cowork is reported to be such a client
  and that report is not verified here*. TLS is confidentiality; the token is still what authorises the call,
  and the loopback bind (gh#415) is unchanged by it. That is the **same-machine** shape; the remote one — a
  VPC behind an Application Load Balancer, OAuth 2.1 with Cognito-issued tokens in place of the static token,
  an ACM certificate in place of the local CA — is
  [ADR-0021](adr/0021-a-non-loopback-instance-is-supported.md), and is never compose with one line widened.
  Hosting that shape is Docker: the [`Dockerfile`](../Dockerfile) and compose stack in this repository, or
  the GHCR image `release.yml` publishes — see [`deployment.md`](deployment.md). [ADR-0023](adr/0023-aws-deployment-topology.md)
  described an AWS topology that was superseded; OAuth issuer and client configuration remain product
  settings, not CDK outputs.

### The one path that answers without a credential

Under HTTP the pipeline is the liveness probe, then the bearer gate, then `/mcp` and `GET /health/recorder`.
**`GET /health` answers `200 application/json` with no `Authorization` header** — `{status, store, version,
digest}` — and **every other path, method and casing stays behind the gate**, `/healthz` and
`/health/anything` included. A load balancer's target-group probe has no credential to send, so without this
a task in ADR-0021's shape answers 401 to the only request that decides whether it lives (gh#513).

Two things about it are easy to undo by accident:

- **It is a terminal branch, not a mapped endpoint.** `WebApplication` inserts routing ahead of every
  middleware the composition root adds and endpoint execution after all of them, so a `MapGet("/health", …)`
  written *before* the gate would still run *after* it and be answered 401. Registering earlier does not put
  an endpoint earlier; short-circuiting the pipeline is what carves the path out.
- **It reaches nothing.** `store` is the startup probe's answer, already in hand — not `MapHealthChecks`, and
  no round trip. A probe every 30 s per task that opened a database connection would be load rather than a
  measurement of it. An unavailable store is still `200`: this is **liveness**, and the tools needing no store
  answer normally, so killing the task would replace a degraded server with no server.

`GET /health/recorder` is a different request (R-5.14, gh#756). It returns the same payload as
`get_recorder_health` — hub connection, the last stored print of each contract active in the elapsed
session, `TapeCoverage` holes in that session, and whether the database answers now — and it is mapped
after the gate, so it stays authenticated. A contract whose prints and coverage ended before the session
is not a row. It is not the probe: a down feed is still HTTP 200, and it does open a database connection,
which is why it is not on the 30 s check. The body carries no connection string and no token. A declared
early close shortens only this report's session. The report span is `recorder.health`, and the HTTP span
carries the same `outcome`. Tracing excludes only the exact
`/health` probe, matched ordinally, the same comparison the probe uses, so `/Health` stays behind the gate
and is still traced.

`version` is the assembly informational version, with `+` build metadata removed — the same string
`initialize` reports as `serverInfo.version` (gh#867). The image build does not see `.git`, so CI and
`release.yml` pass the tag in as `MinVerVersionOverride`. `Deployment__Version`, when set and different,
is one startup warning naming both values; a match or an unset key is silent. `digest` still comes from
the optional `Deployment__ImageDigest`, `unknown` when unset. Nothing in a file declares a version
([ADR-0001](adr/0001-tag-driven-versioning.md)).

### What the host measures

`ConfigureTelemetry` mostly *subscribes* — to the MCP SDK's `Experimental.ModelContextProtocol` source and
meter, Npgsql's, ASP.NET Core's, HttpClient's and the runtime's. **One `Meter` and one `ActivitySource` are
this repository's own**, both named `MarqSpec.Mcp.TopstepX`, registered once in the composition root and
subscribed beside the rest (`R-5.10`, gh#536). They exist because the frameworks report what *they* see and
nothing about what this server is for: whether a read was a cache hit or a venue round trip is the number the
cache-aside design is judged on (`R-1.1`, `R-1.3`), and the market hub runs over SignalR, which nothing
instruments at all. They are also the **stable surface** — the SDK's names carry `Experimental` and may move
on a bump, so a dashboard that must not break is built on these
([ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md) decision 6).

| Instrument | Kind | Tags | Recorded by |
|---|---|---|---|
| `mcp.cache.reads` | counter | `series` = bars \| indicators \| footprint · `outcome` = hit \| miss \| partial · `symbol` · `resolution` **or** `session` | `BarCacheService`, `IndicatorCacheService`, `FootprintCacheService` |
| `mcp.venue.calls` | counter | `operation` | `VenueCallGuard`, the one funnel `ProjectXMarketDataGateway` calls through |
| `mcp.venue.call.duration` | histogram, seconds | `operation` | as above |
| `mcp.gap.fills` | counter, ranges | `reason` = absent \| gap \| unattributed · `symbol` · `resolution` | `BarCacheService`, around `BarGapDetector` |
| `mcp.tape.ticks` | counter, prints | `symbol` | `TradeTapeRecorder`, where the print landed |
| `mcp.tape.reconnects` | counter | `transition` = connected \| disconnected | `TradeTapeRecorder` |
| `mcp.tape.lease.changes` | counter | `change` = acquired \| refused \| lost · `symbol` | `TradeTapeRecorder` (ADR-0016) |
| `mcp.tape.session_conflicts` | counter | `source` = hub \| api | `TradeTapeRecorder`; span `tape.session_conflict` carries `source` only (gh#757) |
| `mcp.tape.exports` | counter | `outcome` = skipped_open \| skipped_receipt \| days_exported \| rows_exported \| verification_failed \| rows_imported \| import_refused \| lock_held \| export_failed · `reason` = manifest \| source_count on `verification_failed` · `exception.type` on `export_failed` | `TapeExportPass` (gh#755, gh#795, `R-10`). One measurement per pass for a repeated outcome |
| `mcp.tape.export.stuck` | counter, days | `reason` = source_count | `TapeExportPass`, a day whose source count still disagreed after the pass wrote it again (gh#795) |
| `mcp.tape.export.duration` | histogram, seconds | (none) | `TapeExportPass`, once per pass including a lock skip |
| `mcp.tape.pruned` | counter, rows | (none) | `TapeRetentionPass`, measured deletes only (gh#763) |
| `mcp.tape.prune.skipped` | counter, keys | `reason` = no_receipt \| key_cap \| source_count_changed \| late_rows | `TapeRetentionPass`. `no_receipt` is a key with no uploaded trades receipt. `key_cap` is the walk hitting its cap, so a chunk is not dropped. `source_count_changed` and `late_rows` each withdraw a receipt once, before any delete |
| `mcp.tape.prune.failures` | counter | `reason` = prune_error \| lock_timeout \| statement_timeout | a thrown pass is `prune_error`. `lock_timeout` (5s) and `statement_timeout` (30s) are separate drop failures. Row deletes continue |
| `mcp.tape.prune.lease_lost` | counter | `reason` = lease_lost | `TapeRetentionPass`, the lease was gone |
| `mcp.tape.chunks_dropped` | counter, chunks | (none) | `TapeRetentionPass`, chunks `drop_chunks` removed. Not a row count |
| `mcp.tape.uploads` | counter | `outcome` = drive_disabled \| drive_retried \| drive_uploaded \| drive_failed \| drive_permanent \| drive_orphan_pending · `operation` = upload \| lock · `reason` = uploaded \| retried \| upload_timeout \| permanent \| failed \| disabled \| orphan_pending \| identity_busy \| lock_lost \| lock_fault | `TapeExportPass` records `drive_disabled` once when Drive is off, `drive_orphan_pending` for receipts still pending, and exactly one terminal measurement per file. `drive_uploaded` only when the receipt is `uploaded`. `drive_failed` with `identity_busy` or `lock_lost` when the lock does not stay held. A lost lock wins over a Drive failure on the same file: the receipt is `LockLost`, and the counter and the `tape.upload` span are `lock_lost` once, not also `failed`, `permanent`, or `upload_timeout`. The uploader records `drive_retried` only. The pass records a Drive timeout, a permanent failure, or another Drive failure after the probe shows the lock is still held. A lock-session exception that is not a dropped connection is `lock_fault` once and `export_failed`, and the pass continues. The `tape.upload` span covers that file's upload and its retries. When `lock_lost` supersedes a Drive failure, the span tag `drive.failure_type` names that Drive error (gh#755, gh#804, `R-10.6`). `drive_retried` counts the retries, not one event per attempt. A lock lost after the bytes land is `lock_lost`, not `drive_uploaded` |
| `mcp.indicator.projections` | counter, values | `indicator` · `symbol` · `resolution` **or** `session` | `IndicatorProjector` |
| `mcp.recorder.health.reads` | counter | `outcome` = ok \| degraded \| unavailable \| timeout | `RecorderHealthService`, once per report that was built (gh#756) |
| `mcp.quote.writes` | counter | `outcome` = quote_written \| quote_failed \| quote_subscribe_refused \| quote_front_unresolved \| quote_subscribed \| quote_volume_rejected | `LatestQuoteWriter` (gh#351). Spans `quote.flush` and `quote.subscribe` carry the same `outcome` |
| `mcp.quote.reads` | counter | `outcome` = quote_fresh \| quote_stale \| quote_miss \| quote_unknown \| quote_read_failed · `reason` = front_lookup_failed \| store_failed · `exception.type` = the CLR type name, not the message | `LatestQuoteReader` (gh#351). Span `quote.read` carries the same `outcome`. `quote_read_failed` sets Error and is not a miss. `reason` and `exception.type` are set only then. `quote_stale` is still a row |
| `mcp.quote.failures` | counter | `reason` = quote_failed \| quote_subscribe_refused \| quote_front_unresolved \| quote_volume_rejected \| quote_unsubscribe_failed \| quote_shutdown_failed · `exception.type` = the CLR type name, not the message | `LatestQuoteWriter`. `quote_failed` is a store flush. Unsubscribe and shutdown are their own reasons |
| `mcp.bars.backfill.pages` | counter, pages | (none) | `BarBackfillWorker` (gh#899) |
| `mcp.bars.backfill.bars` | counter, bars | (none) | bars the pass wrote |
| `mcp.bars.backfill.empty` | counter, pages | (none) | empty venue pages |
| `mcp.bars.backfill.rate_limited` | counter | (none) | passes that stopped on HTTP 429 |
| `mcp.bars.backfill.errors` | counter | `exception.type` = the CLR type name, not the message | a thrown pass |
| `mcp.bars.backfill.stops` | counter | `reason` = the `BarBackfillStop` vocabulary | every finished pass. Span `bars.backfill` carries `outcome` |

`mcp.recorder.health.reads` reuses the `outcome` tag key. Its values are `ok`, `degraded`, `unavailable` and
`timeout`, not the cache `hit` / `miss` / `partial` set. `ok` means the hub is up, every reported contract is
listening, the database answered, and the elapsed session has no hole. `timeout` means the database check
exceeded its deadline; the wire still says `database` Unavailable, and a caller who cancelled is not this
value and is not counted. This process reuses a report for five seconds, so a tight poll does not scan the
tape again and does not count a second read. A reused reply carries `cachedAtUtc` and `ageMs`; a reply that
was just built omits both. A build the caller cancelled is not stored.

**`resolution` and `session` are alternatives, never both, and which one a measurement carries is what says
which kind of series it was over** (gh#501). A session series has no resolution — its window is wall-clock
and its minutes move with daylight saving — and it is deliberately given no sentinel one, because a sentinel
colliding with a real resolution would silently merge two series in the backend. `series` is unchanged: it
stays the cache vocabulary (`bars`, `indicators`, `footprint`), so a session read of the indicator cache is
`series=indicators` with a `session` tag. The resolution flavour of every one of these emits the tags it
always did, byte for byte, because a renamed or added tag retires every stored series in every backend
scraping it. The `cache.<series>` span carries the same pair.

`operation` is a closed vocabulary too — `resolve_contracts`, `find_contract`, `get_bars`, `get_accounts`,
`get_positions`, `get_orders`, `get_trades` — named here rather than taken from the vendor's method names, so
a vendor rename cannot silently retire a series. **That it stays closed is asserted against the gateway's
compiled body**, not against a list beside the test: `VenueCallGuardTests` walks `ProjectXMarketDataGateway`'s
IL — the state machines its `async` methods compile into included — and reads the string literal **in the
operation argument's own stack slot** at every `VenueCallGuard.RunAsync` call site, tracking depth from each
instruction's stack behaviour rather than searching near the call. **Every call site is either answered or
refused**, never skipped: a slot two paths can fill is treated as unknown, so an operation forwarded from a
parameter (a private guarding helper) or arriving through `??`, a ternary, an interpolated string or a
`switch` expression fails rather than being read from whichever branch the linear walk happened to follow. So
the set it returns *is* the set of operation strings the gateway names, and comparing it to the vocabulary
fails in both directions: an invented literal in that position, and a vocabulary value no call site names
(gh#559).

Two spans sit under the SDK's `tools/call`: **`venue.<operation>`** per vendor request and
**`cache.<series>`** per cache-aside read, which is what makes a slow tool call legible as *where* the time
went.

**Three rules hold this together, and each is a test rather than a convention — one that enumerates no
instrument.** The gate discovers what is on the meter through a `MeterListener`, which is blind to measurement
type, and drives it through `HostTelemetry`'s public methods reflectively, so a new instrument is inside it the
day it is written and a `double` histogram is covered like a counter. Before gh#559 the gate listed its
collectors and its drive calls, and `mcp.venue.call.duration` was in neither list. That an instrument exists is
decided unconditionally; which tag keys and manufactured values it writes is decided **on the paths the drive's
fixed inputs reach**. *Every tag value is a closed
vocabulary, an instrument symbol or a bounded resolution* — never a timestamp, a venue contract id or vendor free
text, because a counter keeps one accumulator per distinct tag set for the life of the process, so an
unbounded tag is a memory leak here before it is a bill anywhere else. **`resolution` is the one that is
bounded rather than closed**, and the difference is worth stating: it is chosen by the caller, not written
down here, and the only thing over it is `ToolGuards.ValidateResolution`, which admits any integer from 1 to
`ToolGuards.MaxResolutionMinutes` (660). So a caller walking every one of them pins on the order of
660 × symbols × 3 series × 3 outcomes accumulators for the life of the process. That is accepted rather
than fixed — the ceiling is enforced *before* the tag is written so the set is finite by construction, no
answer is wrong or missing, and the same caller can already create as many distinct stored series, which is a
larger exposure this instrumentation neither creates nor worsens. *The instrument names and the
vocabulary values are storage keys*, exactly as an `IIndicator`'s `Name` is in the store: renaming one
orphans every panel built on it, where it reads back as an absence rather than an error. And *nothing moves
below the host* — `Domain` reads no clock, store or config singleton
([ADR-0006](adr/0006-indicators-as-projections.md)), and a `Meter` is a process-wide singleton, which is all
three at once.

With no `Otel__Endpoint` the instruments still exist and **nothing listens**, which costs a predicate and a
return per measurement and no allocation per span. That is why the instrumentation is unconditional at every
call site: there is no "is telemetry on" branch to get wrong, and no configuration under which a counted path
and an uncounted path can diverge.

### Two authentication modes, one gate

The gate in front of `/mcp` runs in one of two modes, selected by `Mcp__Auth__Mode`, and **it is global in
both**: everything not positively authenticated is refused, and the only things past it are the terminal
branches registered ahead of it. Under **`StaticToken`** — the default, the compose stack and the plain
`dotnet run` recipe — that is `BearerTokenGate`, one shared secret compared in fixed time, byte for byte
what it was before gh#512. Under **`OAuth`** — the non-loopback instance of
[ADR-0021](adr/0021-a-non-loopback-instance-is-supported.md), Amazon Cognito issuing — the pipeline is four
calls in one order: the liveness probe, the **protected-resource metadata** (a second terminal branch, for the
same reason as the first: a connector reads it before it has a token), the **OAuth gate**, then `/mcp` and
`GET /health/recorder`.

The OAuth gate is `Microsoft.AspNetCore.Authentication.JwtBearer` doing the cryptography — the signing keys
discovered from `{issuer}/.well-known/openid-configuration`, `iss` compared byte for byte with
`Mcp__OAuth__Issuer`, lifetime with a 60 s skew, RS256 only, signed only, `exp` required — and
`CognitoAccessTokenPolicy` doing what the library cannot: **a Cognito access token carries `client_id` and
`scope` and no `aud`**, so `ValidateAudience = false` is necessary and, alone, would accept every token the
pool ever signed. The policy runs inside the handler's `OnTokenValidated`, so no principal is ever
authenticated without it: `token_use == access` (an ID token from the same pool is signed by the same key and
is not a credential here), exactly one `client_id` and in `Mcp__OAuth__ClientIds`, and
`Mcp__OAuth__RequiredScope` present as a whole entry of the space-separated `scope`. A refusal is
`401` with `WWW-Authenticate: Bearer resource_metadata="<origin>/.well-known/oauth-protected-resource/mcp",
scope="…"`, the document there echoing `Mcp__OAuth__ResourceUrl` **as entered** — a `Uri` round trip would
lowercase the host or drop a port, and the connector compares against what the user typed. The accepted
principal's `sub` and `client_id` become a log scope on the request; the token is never retained and never
logged.

**Exactly one mode, checked at startup.** ADR-0021's coupling — *a target group in front of 8080 ⇒ the OAuth
mode, never the static token* — is `McpOptions.Validate`: an incomplete OAuth section refuses naming the key,
and both directions of two modes at once refuse, because an OAuth key beside `Mode=StaticToken` is a public
listener on a shared secret with the OAuth keys silently ignored. Stdio reads none of it.

## Degradation — what an absent dependency does

Neither the store nor the venue is required to start. Each absence becomes a **refusal at the point of use**,
carrying the fix, rather than a dead process (ADR-0007):

| Absent | What still works | What refuses |
|---|---|---|
| Database | The tool list, `list_instruments`, `get_market_session`, `search_contracts`, and `get_recorder_health` (it answers with `database` Unavailable and `gaps` omitted, R-5.14) | Anything reading bars, indicators, levels or observations, with an `McpException` naming the fix — start the store, or set `ConnectionStrings__Default`. The **log** names the target too — `host`, `port`, `database`, `user`, never the password — but the caller does not (gh#551). `Store__StartupWaitSeconds` bounds how long startup retries first (gh#514) |
| Credentials | Everything served from the store, plus session and instrument reference | Contract resolution, account reads, and any cache miss |
| Embedding key | Recording and searching observations — search matches text instead of meaning | Nothing |
| OTLP endpoint | Everything — no exporter is registered, no background exporter thread runs, and nothing warns about a collector that is not there | Nothing; the server simply emits no telemetry ([ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md)) |
| OAuth issuer (`Mcp__Auth__Mode=OAuth`) | `/health` and the protected-resource metadata, neither of which consults the issuer; the process itself, which never fetches discovery at startup | **Every call to `/mcp`, and this one fails closed.** A token that cannot be verified is refused with the same `401`; nothing caches an "allow" across a discovery failure. A probe with no token never makes the server reach the issuer at all (gh#512) |

The reason is the transport. An MCP client launches this as a child process, so a process that exits is
reported as a transport failure and says nothing about *why* — the operator is told the server is broken when
the truth is that Postgres is not running.

**Degrading is not the same as degrading blind, and it is not the same as degrading early.** Two properties of
the database row are load-bearing once this runs somewhere without an operator watching (gh#514):

- **The warning names the target — and the target stops at the warning.** `Program` substitutes a
  `Host=localhost` connection string when `ConnectionStrings__Default` is unset, so a task whose secret never
  landed and a database that is genuinely down produce the same sentence unless the sentence says which host
  it tried. `StoreStartup.DescribeTarget` reduces the string to host, port, database and user through
  `NpgsqlConnectionStringBuilder` — **never the password, and never the string itself**, including on the
  branch where it does not parse. Validating the connection string instead is the wrong fix: the supported
  plain `dotnet run` HTTP recipe starts with no database by design, so refusing an unset one would break a
  documented mode. Those four coordinates reach the **log** `StoreStartup.ReachAsync` writes; they do not
  reach `StoreAvailability.Explanation`, which `Require()` turns into the `McpException` every store-requiring
  tool call answers with. Under stdio the caller is the operator reading the log, so the distinction is moot;
  under ADR-0021's non-loopback instance a bearer-token holder is not necessarily the operator, and PR #548's
  review caught the coordinates reaching that caller unremarked — fixed as gh#551. The exception still names
  the fix — start the store, or set `ConnectionStrings__Default` — just not where it looked.
- **The wait is bounded and off by default.** `Store__StartupWaitSeconds` (0..600, `ValidateOnStart`) is `0`
  everywhere but a deployment that needs it. Compose gates the server on a `pg_isready` health check and so
  never does; an orchestrator with no cross-service ordering — the AWS target of ADR-0021 (PR #540) — can put
  the server at the migration before Postgres answers at all, where one probe leaves the task degraded for its
  whole life, healthy and serving refusals. A non-zero bound retries with backoff capped at five seconds,
  announcing each attempt at Information against the same target, and then degrades exactly as before. **The
  bound governs the delay between probes, not a probe in flight**, so wall-clock time can exceed it by about
  one probe's duration — measured at 10.6 s against a 10 s bound on PR #548 — which matters when an
  orchestrator's own start-up grace period is sized against this value (gh#551).
- **`Store__Required` narrows the rule, and only where it is set.** It defaults to false, which is the
  paragraph above: unreachable degrades, `/health` does not consult the store, and
  `StoreAvailabilityHolder` is set once. True — Railway, on the server and the recorder, in production
  and in staging — logs an error and exits non-zero when the store never answers or the connection
  drops while migrations are applied — a socket reset, or Postgres `57P01` or `57P03`, including
  the `InvalidOperationException` EF wraps around that SQLSTATE — so the
  orchestrator can restart the process. `reselect-bars`,
  `export-tape` and `import-tape` catch that failure, log their cannot-run line, and return their
  store exit codes. A migration that fails against a database that did answer still fails the
  process either way (gh#843). Nothing retries
  the migration in the background. The recorder, when the holder says unavailable at startup, does not
  claim a lease or record tape, and logs that once; a failure after a run has started is unchanged.

The one thing that still fails hard is a migration that fails against a database which **did** answer. That is
a defect here, not an environment fact, and serving reads against an unverified schema is worse than not
starting. `Migrations__CommandTimeoutSeconds` (1..604800, default 3600, `ValidateOnStart`) is the command
timeout for that migration only. `604800` is a typo guard. The limit that stops a deploy is the
orchestrator's health check, which is shorter, because the migration runs before the process listens
([`deployment.md`](deployment.md)). Npgsql's 30-second default is shorter than a per-chunk index build on a
large `Trades` hypertable, and a cancel there leaves an invalid index that the next start drops and rebuilds
under the same cap (gh#756). The previous timeout is restored when the migration returns, including when
it throws. The whole apply, not only that index build, also holds its own session advisory lock,
`pg_advisory_lock(138608641, 843)` (`0x08430001`), on a dedicated unpooled connection, released in a
finally. The lock is a guard against concurrent applies. The second waits, then finds the schema
already applied (gh#843). The wait is `Migrations__LockWaitSeconds` (1..604800, default 300),
separate from the command timeout. A normal multi-command apply finishes inside the default. A wait
that times out is the store unavailable: degrade when the store is optional, and an error plus a
non-zero exit when it is required. The five statements
that build `IX_Trades_Instrument_TradeTimeUtc` share one connection; that migration's own advisory lock
and the per-chunk mark do not survive a reconnect, and a second replica waits on that lock rather
than receiving `55P03` — raised only when `lock_timeout` is set, which this migration does not do.
`dotnet ef migrations script` emits the Timescale reloption unconditionally, because the skip lives in the
context interceptor rather than in the script.

## The embedding write

`record_observation` embeds in the **same unit of work** as the write, so a note is searchable the moment it
lands and a partial commit cannot leave an observation whose vector points at nothing.

Embedding is the only thing here that costs money per call, which shapes the path:

1. **Availability is probed once at startup**, not per call — a key, a reachable store, and the `vector`
   extension. Missing any of them skips embedding *without* a call. A key with nowhere to put the result is the
   case worth naming: it would embed at real cost and then fail to store the answer.
2. **Identical text reuses the stored vector.** The same text under the same model is the same vector.
3. Otherwise the provider is called, and **the returned width is checked against the column before storing**
   ([ADR-0009](adr/0009-cohere-embeddings.md)) — `embed-v4.0` defaults to 1536 where the column is 1024, so
   forgetting `output_dimension` is a live mistake, and catching it at the seam says *why* where a constraint
   violation would not.

**A failure at any step is not an error.** The observation still commits, and the tool result carries a note
saying it will match on text until re-embedded. The observation is the durable thing; the vector is an index
over it that can be rebuilt. Every call is metered, failures included — an unmetered failure is invisible spend
on the operator's own key.

## The observation search

One call, two paths, one shape. `search_observations` embeds the query as a **query**
(`input_type: search_query`, not the `search_document` used when storing) and orders by cosine distance; when
it cannot embed — no key, a rate limit, an outage, an unusable response — it matches substrings instead and
says so. **The fallback is a path, not an error**: a busy vendor must not turn a working tool into a broken
one.

### The vector query must not join

The nearest-neighbour query selects **owner ids only**, and the observations are hydrated in a second round
trip. That looks like a needless extra query and is not:

> Joining `Observations` inside the ordering query makes the planner hash-join both tables and sort **every
> vector in the store**. The HNSW index is never touched.

This was measured, not reasoned about — `EXPLAIN` over four thousand rows, comparing the joined and unjoined
shapes. It is guarded by `ObservationSearchIndexTests.TheCosineIndexIsActuallyChosen`, which takes the plan of
the query the service itself builds rather than a hand-written lookalike, because the two would drift and the
day they did the assertion would stop meaning anything. **An index that exists but is never chosen is not an
index.**

The second round trip is bounded by the read cap, so it costs one lookup of at most `k` rows.

### The symbol filter takes a different plan, on purpose

With a symbol filter the query becomes a semi-join, which the planner drives from the (small) filtered
observation set and which does **not** use the vector index. That is the right trade: at the row counts a
single instrument produces, that plan is both cheaper and — more importantly — **complete**. The unfiltered
path is the one that has to scale, and it is the one the index serves.

`hnsw.iterative_scan = strict_order` is set per transaction regardless. An HNSW scan visits a fixed number of
candidates and applies remaining filters *afterwards*, so a filtered index scan can return fewer rows than
asked for while matching rows sit in the table — not an error, just a short list that reads exactly like "that
is all there is". `SET LOCAL`, so it cannot outlive the transaction on a pooled connection.

### That makes pgvector 0.8 a hard requirement, checked at startup

`hnsw.iterative_scan` is a 0.8 GUC. On 0.7.4 the statement above raises `invalid configuration parameter name`
— "hnsw" is a reserved prefix — **and aborts the transaction**. Measured, not assumed. Reaching that at query
time would turn a search into an exception in a design whose entire contract is that the text path is a
fallback and not an error path.

So the startup probe reads `extversion`, not merely `extname`, and an older pgvector is reported through the
same `EmbeddingAvailability` channel as a missing key: **search matches text, and says which version it found
and which it needs.** The whole vector path is refused rather than run without the iterative scan — unfiltered
search would work on 0.7, but a filtered one would quietly return fewer rows than exist, and a quietly-short
answer is worse than an honest substring match.

An unparseable version counts as too old. The safe default is the one that degrades, not the one that assumes
the best and throws later.

### What the vector path cannot see

An observation whose embedding failed at write time has no vector, and semantic search cannot reach it —
which is in tension with what `record_observation` told its author, that the note would match on text until
re-embedded. Rather than paper over that, the result carries `unsearchableCount`: how many observations in
scope were invisible to this search. A gap that is reported is a gap someone can act on.

**It is computed only when the page came back short.** The count is a correlated `NOT EXISTS` over every
observation in scope, casting a `uuid` to text per row — nothing an index on `OwnerId` can serve, so at a
hundred thousand observations it is a hundred thousand row scan to produce one integer. A caller holding a
full page is not missing anything they asked for, so the number would not change what they do. When it is not
computed it is **`null`, never `0`**: zero is an answer, and reporting one on the strength of never having
looked is the same fabrication as a `1.0` similarity on the text path. It is a property rather than a map
entry, so that null **reaches the caller as an omitted key**, not as `null` — the two forms and their tests are
in the [tool catalogue](mcp-tool-catalog.md).

## Three answers for the front month

Bars resolve the contract they fetch through the gateway: `ResolveContractsAsync` then
`contracts[0]`. Search is fuzzy and often marks every hit `ActiveContract = true`, so that pick
is not "the front month the venue named" — it is the first surviving result after product-code
filter and front-month sort. The tape answers the same question by volume. Per
`(instrument, contract)`, per session (`BarSessionCalendar.TradeDateFor`), total `Trades.Size`.
The highest-volume contract is the tape's front; the session it overtook the previous front is
the changeover, with the print time it flipped. `Unknown` direction still counts as size.

**A historical contract is a third route, and it is a lookup rather than a search.**
`FindContractAsync(instrument, expiry)` builds `CON.F.US.{product}.{MYY}` from the registry's
product code and the expiry, asks the venue for that **exact id**, and applies the same
product-code and tick-size match-or-refuse the search path does. It answers `null` when the
venue does not list the id — not listed yet, or dropped — because search returns only the
*active* expiry, so a past front month cannot be discovered and has to be constructed and
confirmed (ADR-0020, gh#494). The registry carries each product's listing cycle and candidate
depth for the construction; `ContractDirectory`, a singleton, memoises the answer per id — a
positive for the process, a negative for an hour. The lookup draws on the venue's 200 / 60 s
pool, not the 50 / 30 s history allowance, so it is not paced by `VenueRequestPacer`.

**Which of the three answers the bar fetch is a question of *when*, since gh#505.** The venue's pick owns
the **present band** — the stretch from the store's trailing run of that contract forward, or the last seven
days on a store with no such run — and it owns it precisely because a warm read must not pay to re-litigate
a stretch the store has already answered for. Everything older is decided by **volume**: the cycle's
existence-checked candidates are each fetched over the piece and `HistoricalContractPolicy.Decide` keeps,
per trade date, the contract with the most of it. The **tape** is neither of those; it stays the reported
second opinion, computed from prints rather than from bars, and it is what `get_contract_roll` and the
profile tools carry as `front`. So the three are a division of labour rather than a contest: the venue's
pick for now, volume-over-bars for history, volume-over-prints as the observation reported beside both
(`R-1.14`, [ADR-0020](adr/0020-historical-contract-selection.md)). **And a fourth act re-decides a stored
window: `reselect-bars`** (`R-1.15`, gh#506) runs the historical answer again over whole trade dates an
operator names, with nothing pinned, deletes the buckets the new winner does not restate along with every
coverage claim overlapping a trade date that received a winner, and re-projects. It is not a fourth *answer*
— it is the second one applied to rows already written, which a read is forbidden to do.

**They disagree during a roll, by design, and neither is dropped.** A read that compares them
names both, says the tape is the volume-front, and does not rewrite `Bars` or substitute the
gateway when the tape has no unique winner. Choosing the front is a read-time decision: both
contracts stay in `Trades`. Filtering at ingest would discard the prints that prove the choice.

**Profile `contracts` is a third cut.** `get_footprint` and `get_volume_profile` report
`contracts` from cells and `TapeCoverage` — the newest contiguous listening run, not session
volume. Replacing that block with volume-front without naming the difference would be a second
silent source of truth wearing the first's field names. Both tools call
`TapeVolumeFrontService.ReadAsync` and carry the comparison as `front` beside `contracts`:
`used` is `tape-volume` or `none`, never a silent prefer of the gateway. `why` stays off the
wire (ADR-0008). gh#218 owns the health block that refuses when that instrument's tape is not
listening. **`get_contract_roll` is the dedicated event tool** (gh#349, `R-5.9`): the same
`front` object, tape-side at `asOfUtc`, plus `contracts` for a short window of stored bars
around the tape changeover — every resolution together, so two contracts on different sizes
cannot hide as `SingleContract` — or omitted when the tape cannot prove a flip. The gateway pick
is live only; a historical `asOfUtc` omits `gatewayContractId` and `agree` rather than
dating today's pick. It does not fetch bars and does not write a roll row.

## Passthrough mode — no store at all

`Store__Mode=Passthrough` ([ADR-0029](adr/0029-passthrough-mode-stores-nothing.md), gh#1053) is a different
container, not a degraded one. `Program.ConfigureServices` reads the mode once and registers either the store
half (`AddStoreServices`) or the passthrough half (`AddPassthroughServices`). The passthrough half has no
`TopstepXDbContext`, no projector, no recorder, no backfill and no tape export, and the MCP server publishes an
explicit list of tool types instead of scanning the assembly. `Main` skips the migration and the
embedding probe, and refuses the store verbs. `StoreModeValidator` refuses every store-only switch at start.

`get_bars` and `get_latest_bars` run `BarCacheService.Passthrough`. It is the cache-aside read above with the
store taken out: step 2 finds every bucket missing, the plan and the contract choice run unchanged, the pages
go through the same history pacer, and the closed bars in the window are returned. Nothing is written, so
there is no empty-range memo and `fetchedBuckets` is 0.

`get_indicators` and `get_indicator_at` read the window plus `max(200, 3 × WarmupBars)` bars before it, run the
projector's own per-contract computation and rounding in memory, and keep nothing. A smoothed indicator is
seeded from the look-back's first bar instead of the store's, so its late decimals can differ from a
persistent server's. That drift is accepted (gh#1053); a client that needs exact values reads `get_bars` and
computes the indicator itself.

gh#1056 added four more types. `PassthroughKeyLevelTools` reads the last `lookbackBars` closed bars and calls
`KeyLevelTools`' own `Prepare` and `AssembleLevelSet`, so detection, the ATR scale and confluence are the
persistent code; the volume methods get `no tape in passthrough` as their absent reason, because there is no
tape. `PassthroughSnapshotTools` makes one read per resolution, sized by `PassthroughSnapshotTools.ReadBars`
(the bars shown, `max(barCount, 200)` for the levels, and every primary indicator's look-back), and hands that one list to the
indicator computation and to `PassthroughKeyLevelTools.Detect`. `PassthroughSessionBarTools` runs
`PassthroughSessionBarReader`: the clock splits closed sessions from open ones, one base read covers the closed
ones, and `SessionBarAggregator` decides whole or absent exactly as `SessionBarService` does, without the
upsert, reconcile or projection that follow it there. `PassthroughSessionIndicatorTools` uses the same reader
for the window's trade dates plus `max(20, 3 × WarmupBars)` closed sessions walked back from the first one, and
runs the bar indicators' per-contract computation over the session bars.

## Bar backfill — one HTTP pass, behind live reads

`BarBackfillWorker` is a `BackgroundService`. It runs when `Backfill__Enabled` is true and the
transport is HTTP, the same transport gate `TapeExportWorker` uses, so a stdio child does not
backfill. The server and the recorder are both HTTP. The pass takes `pg_try_advisory_lock` on a
connection with pooling off (`0x08990001`, object `899`). A second process finds the lock held
and stops with `backfill_lock_held`.

The driver asks `BarCacheService` for uncovered ranges. It does not write bars itself. Pages stay
at 1,000 bars. A window is 5,000 bars. Minute bars stop at 63 days and hour bars at 365 days,
both sim-tier measurements (gh#494). The live tier is not measured. While the pass is on the
stack, `BarBackfillLane` is set on an `AsyncLocal`, and `ProjectXMarketDataGateway` takes
`WaitForBackfillSlotAsync` instead of `WaitForSlotAsync`. Live and released backfill share one
queue, trimmed to the window before each decision. The combined cap is 50 history requests in
any 30 seconds. Backfill's own cap is 20. A live read waits only for backfill already sent, so
that wait is at most those 20 requests, one window. Backfill does not book a new slot while a
live read is waiting, and a busy tool can hold the pass back for as long as the reads continue.
That starvation is the yield. A lost lock stops the pass and the pages already
finished stay on the counters and on `get_recorder_health`.

Empty answers use the cache's coverage rule: a range ending within 2 days expires after 15
minutes, and an older empty range is permanent until its `BarCoverage` rows are deleted.
Production exports no OTLP ([ADR-0019](adr/0019-otlp-as-the-telemetry-boundary.md)), so the pass
is visible on the `bars.backfill` span, the counters above, the log line, and `barBackfill` on
`get_recorder_health`. The decision is [ADR-0028](adr/0028-bar-backfill-yields-to-live-reads.md).

## The tape export — a copy that outlives the container

`Trades`, closed `TapeCoverage` and `FootprintCells` are the rows a reset can destroy and no venue call
can put back (`R-10`, gh#755). `TapeExportWorker` is a `BackgroundService` registered beside the recorder.
It runs only when the transport is HTTP **and** `TapeExport__Enabled` is true (default false). It waits
until `TapeExport__Schedule` (default `06:00` UTC, exact `HH:mm`) and runs only while this process holds
a recorder lease. A restart does not export before the next schedule. `export-tape` and `import-tape`
call the same pass and do not read `Enabled`.

**Where the files go.** Exports write to a mounted volume at `TapeExport__Path`, default
`/data/tape-exports`. The process creates `trades/`, `tape-coverage/`, `footprint-cells/` and
`manifests/` under it and does not create the volume. An `s3://` URI and a relative path are refused
as that path. `TapeExport__Format` accepts only `csv.gz+parquet`: both files, not a choice of one.
Trades and closed coverage are one pair per contract per day,
`trades/{venue}/{instrument}/{contract}/yyyy-MM-dd.vN.csv.gz` and `.parquet` (coverage under
`tape-coverage/`). `N` is the generation. Footprint cells have no contract column, so those files are
`footprint-cells/{venue}/{instrument}/{resolution}/yyyy-MM-dd.vN.csv.gz` and `.parquet`. The manifest is
`manifests/yyyy-MM-dd.json` (`csv.gz+parquet/v1`), written last by a temp file, fsync, and rename, and
it is the name a reader trusts. It stores the generation, each file's sha256, and the data-row count.
Before a receipt is recorded, the gzip counts are checked against the source rows. The check is
not inside the file-write transaction: a day still receiving rows is already excluded. A fresh
day is written at most twice in one pass. A generation already on disk counts as the first write,
so that pass writes it at most once more. If it still disagrees, those files are deleted and
`mcp.tape.export.stuck` increments with `reason=source_count` (gh#795). Retention compares the
source count once, before any delete, and withdraws when `max(RecordedAt)` is later than the
export while the full day is still stored. That sets the receipt back to `pending`, clears its
hash, keeps the Drive file id, and deletes nothing. The next export writes the whole day through
that file. The day is re-exported whole until a pass can delete it. After a delete has started,
only rows recorded at or before the export time are removed, and the receipt stays `uploaded`.
`get_recorder_health` reports either withdrawal as `tapeDaysKept`. The `tape.retention` span
tags `source_count_changed` or `late_rows` with how many keys were withdrawn, and that is the
outcome when nothing was deleted. A refused chunk drop sets `reason` on the same span.
`lock_timeout` and `statement_timeout` are different reasons.
`verification_failed` carries `reason=manifest` or `reason=source_count`. A count-query error is
`export_failed` with `exception.type` for that day, and the pass continues.
A generation that verified and whose count matched is left on disk.
The image user is uid 64198. Railway allows one volume per service and mounts it as root at `/data`.
Since gh#767 the image `ENTRYPOINT` is `scripts/prepare-tape-volume.sh`
([deployment](deployment.md#recorded-tape-on-a-persistent-host-gh755)). Started as 64198 (the default) it
execs `dotnet` unchanged. Started as root it refuses symlinks, `chown -h` only top-level entries of `/data`
that are not already uid 64198, then `setpriv` drops to 64198 and execs `dotnet` as PID 1. Export on Railway
stays blocked by the template (gh#774, `[export-blocked]`) until `EXPORT_UNBLOCKED` is flipped; do not set
`RAILWAY_RUN_UID=0` or enable the export on Railway before then. A volume the application cannot write is
still a skipped pass, not a crash and not a silent success.
A key placed after start stays root-owned mode 0644 until the next start, or until it is chowned
and chmodded at placement time. The committed compose file forwards the environment variables and
does not mount the volume.

**Drive is optional and additive** (`R-10.6`, [ADR-0026](adr/0026-drive-file-scope-for-tape-export.md)).
`TapeExport__Drive__FolderId` plus a credential turn it on. Prefer
`TapeExport__Drive__ServiceAccountJsonPath` (on Railway, `/data/keys/drive-sa.json`). Inline
`TapeExport__Drive__ServiceAccountJson` is visible to anyone who can inspect the container. Empty
leaves Drive off and the disabled uploader records nothing; the pass counts one `drive_disabled`.
The OAuth scope is `drive.file`. The identity is `appProperties` plus the stored file id, not the
display name. Nothing is trashed. Day folders are created with `appProperties` and re-listed after
create; two processes converge on the lexicographically first id and may leave one empty extra
folder. A 404 drops the process-wide folder cache. Two uploads of one identity share one direct
session `pg_advisory_lock` for the pass (not the pooled EF connection, and not transaction-mode
PgBouncer). The key is `hashtextextended` of the identity (`objsubid` 1), which does not collide with
the trading coordinator's two-int advisory locks (`objsubid` 2). The connection sets
`lock_timeout` to 30 seconds and TCP socket keepalive to 30 seconds (not Npgsql's keepalive query),
and it is not returned to the pool. The lock is released in a `finally` before the next file, not
only when the connection is disposed. A drop mid-upload is `LockLost`: that file is failed, any
returned file id is kept, the counter is `lock_lost` rather than `drive_uploaded`, and the pass
reopens the same connection for the next file. A Drive failure on that same file is not a second
count. The lost lock is the one terminal measurement, because that is the receipt. A lock timeout is `IdentityBusy` and the pass
continues. Both record a `tape.upload` span and a counter tagged with operation and reason. `pending` is committed before the upload. The file id is
committed after. Rows still `pending` at the start of a pass are logged and counted
`drive_orphan_pending`, then retried. A `drive_disabled` day is finished only while Drive is off;
turning Drive on exports it. A transient failure waits with exponential backoff and jitter, or
`Retry-After` when the response sends one (an HTTP-date is read from the process clock), capped at
30 seconds, up to three attempts and a two-minute deadline. A deadline that fires during the wait
records `Timeout` and the pass continues to the next file. The Google client's own 503 backoff is
off. HTTP 408, 429, 500, 502, and 503 stay transient. A permanent failure is not retried. The local
file, the Postgres rows, and the last good file id stay. Spans are `tape.export` (a day the pass
touches) and `tape.upload` (one file, across its retries). The pass sets that span's outcome tags
when it ends, after the lock probe. `TapeExportReceipts` records `pending`,
`drive_disabled`, `uploaded`, or `failed` (`R-10.7`). That is not a retention check.

**The copy is additive.** A day is the UTC calendar day of `TradeTimeUtc`, of a closed coverage
`RangeStart`, or of a footprint `BucketStart`, half-open `[dayStart, dayEnd)`. It is exported once
`now` is at or after `dayEnd`. The current day is left for a later pass. A re-read of the files must
match the manifest. The export does not delete local rows, on a verified day or on a refused one.
Timescale `policy_retention` on `Trades` stays empty
([ADR-0004](adr/0004-one-postgres-timescale-pgvector.md)). ADR-0027 deletes a UTC day of `Trades`
only after an `uploaded` trades receipt. No receipt means no delete. `Retention__*` is not a key.

A candidate day is one whose rows have no matching receipt, or whose receipt hash no longer matches
the file. Key discovery for the day is one short repeatable-read transaction. Each contract is then
streamed in its own read, so the snapshot is not held across the file write. A contract that commits
after that snapshot waits for the next pass. A day whose receipt hash matches is not read. A day an
open listen still overlaps is skipped. An empty database does not rediscover a day. A path lock
(`.export.lock`) skips the pass when another process holds it. `import-tape` inserts with
`ON CONFLICT DO NOTHING` and writes nothing for a day that fails verification.

`mcp.tape.exports` counts the outcomes above, once per pass when the count is positive.
`mcp.tape.uploads` counts `drive_disabled`, `drive_retried`, `drive_uploaded`, `drive_failed`,
`drive_permanent`, and `drive_orphan_pending`, each tagged with `outcome`, `operation`, and `reason`.
`drive_uploaded` is only the receipt state `uploaded`. `upload_timeout`, `identity_busy`, `lock_lost`, and
`lock_fault` are reasons on `drive_failed`. The lock reasons use operation `lock`. One file has one terminal
measurement. When the upload fails and the lock probe also fails, that measurement is `lock_lost` only.
The span tag `drive.failure_type` names the Drive error that receipt replaced. It is not a counter tag.
`upload_timeout` is not the recorder-health `timeout` value. A non-Postgres `NpgsqlException` is a lost
lock only when its chain contains an `IOException`, a `SocketException`, or a `TimeoutException`. A bare
`NpgsqlException`, a command already in progress, and any other provider error are not `lock_lost`.
That error fails the one file. The receipt is `failed` and is not left `pending`. The measurement is
`lock_fault`. The pass counts `export_failed`, marks the day's `tape.export` span Error, and continues
with the remaining files. The unlock in `finally` cannot replace the original exception.
`mcp.tape.export.duration` is the pass, in seconds, with no tags. A thrown pass is logged by the worker
and does not fault the host. Loading the files back with DuckDB or pandas is
[tape-export-reload.md](tape-export-reload.md).

## What is deliberately absent

- **Venue writes go through `TradingRiskGate` only** ([ADR-0024](adr/0024-gated-trading-actions-practice-v1.md),
  which supersedes [ADR-0002](adr/0002-read-only-venue-boundary.md)). **`Trading__*` configuration is wired and
  validated** (gh#708) — master enable off by default, kill switch, secondary account allowlist, contract caps
  and a symbol denylist. The five MCP tools `place_order`, `modify_order`, `cancel_order`, `close_position`
  and `partial_close_position` are registered only when `Trading__Enabled` is true, and each one calls that
  gate and no other write path (gh#750). The kill switch blocks new orders and modifies only.
  Cancel and close stay allowed (gh#770). A session advisory lock, taken after the daily cap and again
  before the send, refuses a second trading writer (gh#772). The template still requires one server
  replica (gh#774).
  Idempotency is the pre-send `Unknown`
  audit row, unique per account, tool and key, not process memory. `check-no-order-path.sh` still confines
  order-method names to the execution seam. Bracket fields,
  `confirm_trading_action` and the OAuth trade scope are later slices (gh#713, gh#717, gh#719).
- **Market-hub recording is opted in, not implied by HTTP.** The standing choice not to subscribe is reversed
  ([ADR-0016](adr/0016-subscribe-to-the-market-hub.md)). The first first-party `BackgroundService` records
  prints to `Trades` (gh#216) only when the transport is HTTP **and** `MarketData__RecordTape` is on —
  choosing HTTP is not consent. It re-subscribes on every transition into `Connected` and writes
  `TapeCoverage` from that lifecycle (gh#217); `Connected` is not listening. That ledger is its own
  type, `TapeCoverageLedger` — the service keeps the subscription lifecycle and the print pipeline and
  calls it — because five of one release's six defects landed in that half while it had no name (gh#390).
  **One recorder per instrument is enforced, not assumed** (gh#404): a start takes a store-backed
  claim on each instrument — `TapeLeases`, keyed `(Venue, Instrument)` so a deployment split by
  `MarketData__Instruments` stays legal — before it subscribes and before it discards crash
  leftovers. A start that cannot get one declines cleanly rather than faulting `ExecuteTask`, and
  **stays up re-attempting**, so a rolling redeploy does not end with the arriving process quitting
  and the draining one releasing its claim — nothing recording is worse than recording twice, and a
  tape gap has no backfill. A lapsed claim is reclaimable, so a crash strands the tape for at most
  one term. A holder **writes no print past its own claim's expiry**, which is the earliest instant
  a replacement could exist, and closes its coverage range at the handover rather than at the
  moment it noticed; waiting to be told would leave both processes writing under different
  `Sequence` keys, which is doubled volume rather than a collapsed duplicate. Clock skew beyond one
  term is the acknowledged residual (ADR-0016).
  A session conflict stops that loop instead of reconnecting (gh#757, ADR-0016): the recorder and
  the trading platform share one TopstepX login, and another login disconnects the platform.
  `MarketData__StopOnSessionConflict` defaults on. A hub close that names a documented validate
  error (`invalid session` or `session not found`), a validate body of `InvalidSession` or
  `SessionNotFound`, or HTTP 401, disconnects, waits `MarketData__SessionConflictBackoff`, and
  does not subscribe again. The recorder does not call `loginKey` while that is suspected or after
  the stop. The held token is renewed with `POST /api/Auth/validate` whenever the venue client is
  configured, well before the client's 54-minute refresh, so a quiet process does not log in on a
  timer. A latched stop posts no further validate. A renewal failure closes login only while the
  token is still fresh; `ExpiredToken`, or a token that has reached its refresh window, allows a
  budgeted `loginKey` so the process can recover. That login disconnects any live session on the
  account, including a healthy trading platform. A failed recovery waits, from 30 seconds doubling
  to 5 minutes, before the next REST call tries again. With the switch off, replicas (gh#772) kick
  each other about once per 54-minute cycle; with it on, the other replica latches until restart.
  Freshness follows a monotonic clock, which does not advance across a Linux suspend.
  An inconclusive probe does not reconnect and does not latch login. A still-fresh token
  is probed again on its own interval (one second, doubling to 30 seconds), and no fresh
  token stops the recorder rather than logging in without closing login for REST tools.
  The one-way latch is only a documented hub name, HTTP 401, `InvalidSession`, or
  `SessionNotFound`. `AutoReconnect` stays off for both hubs while the recorder is alive,
  because they share one options instance. A validate result of valid is connected by
  this process with automatic reconnect left off. A connect that fails without a latched
  conflict, including the first handshake, does not end the loop (gh#869). The hooks stay
  and the tape reports reconnecting. That same backoff runs, with no attempt cap. It
  grows until a connect lands, then starts again at one second. A throw from the connect
  after a valid probe re-enters it. With the switch on and no session probe, that wait
  connects while the held token is fresh, and a token that expires during the wait stops
  the loop and does not call loginKey. With the switch off, that wait connects without a
  validate call while the held token is fresh, it does not call loginKey, and it does not
  turn automatic reconnect on. A conflict or a missing fresh token still ends the loop
  and does not connect again.
  The drain loop renews the tape claim during the wait.
  The refusal the tape tools return names the platform, the switch, and that limit.
  Live tape health is a
  mutable holder written from that same lifecycle and read at the point of use (gh#218) — the opposite
  of the store probe, which is set once at startup and never re-probed.   `get_footprint` and
  `get_volume_profile` aggregate **closed** coverage from stored prints in memory when this process
  is not the recorder for that instrument, write nothing, and set `live` false, with `reason`
  (gh#728). `live` true means this process is listening, not that the cells are current. A gap at
  the start or a cut at the end is `covered.narrowed`, the only short-window flag, and
  `covered.end` is when the data ends. The ask is floored to the bar open, and its end is
  aligned up to the bar close, before the ledger confines it. When coverage reaches that
  open, `covered.start` is that open; a ledger that begins later in the bar is not
  backdated. When coverage reaches that close, `covered.end` is that close; a ledger that
  ends sooner is not extended past the tape. The recorder status is read
  once per call. A window with no closed tape still refuses with a sentence naming the fix,
  and that sentence does not say to stop the
  recorder. A recorder that is reconnecting, not
  subscribed, or stopped still refuses, closed cells included, as do a claim taken over and a claim
  lapsed — those are not "another recorder holds the claim". A still-open sentinel is coverage only while that
  instrument is listening. A read that is actually returned with `live` false is counted. A refusal is not. The recorder resolves the
  scoped venue client per operation; it does not extend `IMarketDataGateway`. Depth recording
  stays out of this phase. `get_quote` is registered only when `MarketData__GetQuoteEnabled`
  is on. The code default is off. The Railway server sets it on and keeps
  `MarketData__RecordLatestQuotes` false, so the server reads the stored row and does not
  open a hub. The recorder is the process that writes the row (ADR-0016, gh#351).
- **Recorder health is a read.** `get_recorder_health` and authenticated `GET /health/recorder` report whether
  the hub is up, the last stored print of each contract active in the elapsed session, `TapeCoverage` holes
  in that session, and a live database probe that does not replace the startup answer (gh#756, R-5.14).
  A process that is not the recorder reads `TapeLease` instead of its own `NeverStarted` holder.
  The recorder writes hub-connected and listening on that row once the subscription is confirmed,
  and a takeover clears the previous holder's flags. On release it leaves a tombstone
  with the stop reason and `ExpiresAt` at the stop. Connected requires that flag and a heartbeat
  or last tick inside 90 seconds, including one that far ahead of this server. Reconnecting is
  not connected. The process `feed` is the worst instrument (gh#869).
  `hubReconnects` counts a successful market-hub connect after a connection was lost or a
  connect attempt failed. A clean first connect is zero, and zero is a real count.
  `lastTickAgeSeconds` is the wall-clock `asOfUtc` minus `lastTickUtc`, clamped at zero, and
  omitted when that contract has no print. A print later than `asOfUtc` is outside the
  report window and is omitted. A report reused from the five-second memo keeps that age
  relative to the cached `asOfUtc` (gh#793).
  A declared early close shortens only that session. This process reuses a built report for five seconds.
  `/health` stays liveness and the one unauthenticated path.
- **No REST poller.** Bar, contract and account fetches stay caused by a tool call. The tape recorder is a push
  subscriber, not a background poll of a quote endpoint the venue does not have. A second stdio process must
  not subscribe to the same tape, and a second HTTP one is refused a claim rather than trusted not to
  (ADR-0016, gh#404).
- **No LLM.** This server hands an agent numbers. The reasoning happens in the client.
