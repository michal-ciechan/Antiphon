# CARD-2625 plan: the combined commit-status read follows pages and fails closed

Base: `origin/master` = `3cf04fa825f99e6e099717c26bb34b0ca24e6fb6` (2026-12-20). Plan task 17604a81. Keep it simple (CARD-2590):
one slice, one file in production code, one test file.

Card source: the board API answered HTTP 502 on every read during this task (`scripts/antiphon card get CARD-2625`,
`GET /api/runner-defaults`). The card premise below comes from the dispatch brief, which carries it: "the combined commit-status read is
a single page of 100; truncation can hide a failing status; the gate must never treat a truncated status list as green." Code re-checks
the card text when the API is back. If the card names something this plan does not cover, Code reports it and does not widen scope.

## Recheck: is the defect still on master?

Yes. `server/Infrastructure/Review/GitHubCodeHost.cs:879` reads `GET commits/{sha}/status?per_page=100` once. It never asks for
`&page=2`, and it never compares `total_count` with what it read. That line last changed in `ac627a4974` (GitHub #282).
`git log -S'/status?per_page={PageSize}'` finds no later commit.

The related work does not touch this read:

| Item | What it changed | Touches the status read? |
|---|---|---|
| CARD-2536 (`3ca51fde38`) | Check **runs** read in pages of 100, up to 10 pages, Unavailable past the cap (`GitHubCodeHost.cs:847-877`) | No. The status read right below it stays single-page. This card is that gap. |
| CARD-2534 | A check read that is refused or hidden throws, never reads as no checks. `ReviewChecksWait.ReadAsync` turns a throw into Pending | No. It supplies the fail-closed sink this plan reuses. |
| CARD-2308 (`ad9d8781de` and earlier) | Bounded reads, and conditional GETs through `CodeHostResponseCache` keyed by host + media type + absolute URL (`GitHubCodeHost.cs:698`) | No. Each page has its own URL, so each page is its own cache entry. See R-2. |
| CARD-2546, CARD-2403, CARD-2584, CARD-2618 (landed) | Workspace slots, filesystem reset, launch ownership, launch retry | No |
| CARD-2626, CARD-2630 | No commit on `origin/master`, and no plan or doc mentions them. Their in-flight branches could not be mapped (board API 502) | Unknown. Code re-checks before starting: `git log origin/master -S'/status?per_page=' -- server/Infrastructure/Review/GitHubCodeHost.cs` |

## Ground truth: card vs code

| Card or brief assumes | Code does (file:line) |
|---|---|
| The combined commit-status read is one page of 100 | True. `GitHubCodeHost.cs:879` reads one page with `per_page=100`. The loop at `:883` stops at the end of that page. |
| Truncation can hide a failing status | True. A failing context past entry 100 never enters `checks` (`:883-897`). `ReviewChecksWait.Evaluate` then sees fewer checks (`ReviewChecksWait.cs:158-187`): under `all` mode, or for a `watch` failure, it can pass without the hidden failure; under `required` mode, a hidden failed required context reads `expected` (pending) until `checks-timeout`. |
| "The land gate" reads these statuses | Partly true. The only gate that reads `GetChecksAsync` is the review bot-approval checks wait and watch (`ReviewChecksWait.cs:240`, through `ReviewAuditedCodeHost`/`ReviewDryRunCodeHost`). Antiphon's own card landing does not read GitHub commit statuses. "Gate" below means that approval gate. |
| A truncated list must never read as green | The sink exists. A `CodeHostException` from `GetChecksAsync` becomes `Unreadable` → `Verdict.Pending` with "CI unknown" (`ReviewChecksWait.cs:245-252`, CARD-2534). The read just has to throw when it cannot read in full. |
| Other single-page status reads | `ReadTemplateEvidenceAsync` `Checks` (`GitHubCodeHost.cs:163-169`) is prompt evidence, not a gate, and it prints the combined `state`, which already covers every context. `GitHubService.GetPullRequestStatusAsync` (`server/Infrastructure/GitHub/GitHubService.cs:149-155`) reads only the combined `state`. `GetPullRequestSignalsAsync` (`:808`) is deck chips (check runs only). None is in scope (D-4). |

## Root cause

`GetChecksAsync` (`server/Infrastructure/Review/GitHubCodeHost.cs:842`) pages check runs (CARD-2536) but reads the combined status
(`:879-898`) as one request. It treats the first page as the complete list. GitHub's combined-status endpoint takes `per_page` (max 100)
and `page`, and returns `total_count`. The code ignores both.

## Decisions

- **D-1: How the read fails closed. Recommended: follow pages, with the same cap and the same Unavailable failure as CARD-2536.**
  Read `status?per_page=100`, then `&page=N`, while a page is full (`statuses.length == 100`) and `listed < total_count`. With no
  numeric `total_count`, keep going while pages are full. Past `MaxCheckRunPages` (10 pages = 1000 contexts), throw
  `CodeHostException(Unavailable, "GitHub lists more than 1000 statuses on {sha}; the checks cannot be read in full.")`.
  - Rejected: only a "truncated" flag on `CodeHostChecks`. That changes a public record and every evaluator, and it still fails a real
    head with 101 statuses. Paging reads that head correctly.
  - Rejected: cross-checking the combined `state` (failure, but no failed status read). A check run wins over a status of the same name
    (`TryAdd`, `:897`). So `state: failure` with the failing context shadowed by a passing check run is legitimate (the C282 fixture has
    exactly this). The check would fail correct reads.
- **D-2: Where the cap lives. Recommended: reuse `MaxCheckRunPages` (`:54`) for both loops.** Same bound, same message shape, no new
  setting. Rejected: a separate `MaxStatusPages` constant. Nobody needs a different value.
- **D-3: Code shape. Recommended: a second inline loop next to the check-runs loop, with the first-page URL unchanged.** Keep
  `{repo}/commits/{commit}/status?per_page={PageSize}` for page 1 and append `&page={page}` from page 2, exactly as `:853` does. Every
  existing fake handler then keeps matching. Rejected: extracting a shared paging helper. It touches the reviewed CARD-2536 loop for
  no behaviour change.
- **D-4: Scope. Recommended: `GetChecksAsync` only.** The other three single-page reads are not gates, or read only the combined
  `state` (ground-truth table). File a card only if Review disagrees.

## Slices

One slice pair on one branch (red commit, then green commit).

- **S1 (red):** add V-1 and V-2 to `tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs`, next to
  `C2536_check_runs_past_the_first_page_are_read_and_a_head_past_the_page_cap_fails_closed` (`:1997`). Use the same `FakeHandler`,
  `Host(handler, AskProtectionEachTime)` and `Json` helpers. Commit, then run CP-1.
- **S2 (green):** page the combined-status read in `server/Infrastructure/Review/GitHubCodeHost.cs:879-898` per D-1..D-3. Extend the
  `GetChecksAsync` summary (`:834-841`) with one sentence: "CARD-2625: statuses are paged the same way." Commit, then run CP-2.

### Existing tests affected

None (CARD-1782 impacted-classes table: none).

- No migration, public DTO or route, operation label, remote script function or statement budget changes.
- The resilience route template for `commits/{sha}/status` (`:2586`) matches on the path, so the added `&page=` query keeps the same
  label.
- Fake handlers that serve `…/status?per_page=100` are in `GitHubCodeHostTests.cs`, and in `ReviewChecksWaitTests.cs` and
  `ReviewChecksWatchTests.cs` (`tests/Antiphon.Server.Review.Tests`). None serves `total_count` with 100 statuses
  (`git grep total_count -- tests` shows no status fixture), so each still makes exactly one status request.

## Verification design

Witness-first. Both witnesses go red at base at their decisive assertion, not at compile or fixture time.

### Proves it works now

- **V-1** `C2625_statuses_past_the_first_page_are_read_so_a_failed_status_on_page_2_is_seen`
  - Fixture: page 1 is `{"state":"failure","total_count":101,"statuses":[100 × {"context":"ctx-NNN","state":"success"}]}`. `&page=2`
    is `{"state":"failure","total_count":101,"statuses":[{"context":"legacy-ci","state":"error"}]}`. Check runs are empty, the
    protection requires `legacy-ci`, and the rules are `[]`.
  - Asserts: `read.Checks` contains `new CodeHostCheck("legacy-ci", CodeHostCheckState.Failed, null, "error")` (decisive), there are
    101 checks, and there are exactly 2 requests whose URI contains `/status?`.
  - Red at base: no page-2 request is made, so the `ShouldContain` fails.
- **V-2** `C2625_a_head_past_the_status_page_cap_fails_closed_never_a_partial_list`
  - Fixture: every status page returns 100 distinct success contexts with `total_count: 5000`. Check runs are one short page.
  - Asserts: `GetChecksAsync` throws `CodeHostException` with `Kind == Unavailable` (decisive), after exactly 10 status requests.
  - Red at base: the single page returns 100 "passed" checks with no throw, so `Should.ThrowAsync` fails.

### Guards the regression

- **R-1:** the existing `C282_*`, `C2534_*` and `C2536_*` methods in `GitHubCodeHostTests` stay green unchanged. They pin the page-1 URL
  shape, check-run precedence over statuses, the refused-read throws and the check-runs cap.

### Positive controls (Mutation stage; not Code rows)

| PC | Mutation in `GitHubCodeHost.cs` S2 code | Expected red |
|---|---|---|
| PC-1 | Stop after page 1 (`break` before the page condition) | V-1 at `ShouldContain` |
| PC-2 | Delete the cap check | V-2 at `ShouldThrowAsync` (the loop ends at 50 pages on `listed >= total`, so it is bounded) |
| PC-3 | Cap off by one (`page > MaxCheckRunPages + 1`) | V-2 at the 10-request count |
| PC-4 | Drop `listed >= total` and keep only the full-page test | No witness reds. V-1's page 2 is short. Recorded as equivalent, not a gap: the full-page condition alone stays fail-closed. |

### Checkpoints

Portable Any lane, unpinned: no `--runner` and no `--platform`. `GET /api/runner-defaults` and `GET /api/session-runners` returned 502
during planning, so no host is named. Run each After as its own run:
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2625-combined-status-paging-plan.md --after <After> --expected-source-sha <committed HEAD>`,
then `wait` while the exit is 75.

- CP-1 is the red row. Its expected outcome is exit 1 with exactly the V-1 and V-2 failures as assertion failures. A compile error or
  0 executed is not red.
- No explicit total timeout. The tool derives it.
- `scripts/antiphon checkpoints import --plan` on this table at `3cf04fa825` imported 2 rows. It warned that the derived 81 min row
  timeout is above the 45 min advisory. That is accepted, not a gap: each row is a single cold `Antiphon.Tests` build plus at most 6
  in-process methods, and it cannot be split further.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2625-red/` | status-red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/C2625_*` | V-1, V-2 | 2 executed, both fail at their decisive assertions (red-first), 0 skipped | 2 | 27 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2625-green/` | status-green | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/(C2625_*)|(C2536_*)|(C2534_*)|(C282_*)` | V-1, V-2, R-1 | all 6 pass, 0 failed or skipped | 6 | 27 |
| CP-3 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2625-short-red/` | short-red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/C2625_short_*` | V-3, V-4 | 2 executed, both fail at `Should.ThrowAsync` (red-first), 0 skipped | 2 | 27 |
| CP-4 | S4 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2625-short-green/` | short-green | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/(C2625_*)|(C2536_*)|(C2534_*)|(C282_*)` | V-1..V-4, R-1 | all 8 pass, 0 failed or skipped | 8 | 27 |

### Round 2 repair (Review 9cb760fa D-1)

The card requires a short page with `listed < total_count` to read as Unavailable. D-1 above missed it: a short page broke the loop as
complete. S3 (red) adds V-3 and V-4; S4 (green) throws `CodeHostException(Unavailable)` in both loops when a page is short
(`length < PageSize`) and `total_count` is numeric and not reached.

- **V-3** `C2625_short_status_page_below_total_count_fails_closed`: page 1 has 30 success statuses with `total_count: 101`. The read
  must throw Unavailable. Red at `8ac28282` (30 checks returned).
- **V-4** `C2625_short_check_runs_page_below_total_count_fails_closed`: the same for check runs (Review non-blocking item 1, the CARD-2536
  loop shares the flaw). Red at `8ac28282`.

Roster, checked on `3cf04fa825`:

- `GitHubCodeHostTests` is one partial class in two files (`GitHubCodeHostTests.cs:31`, `GitHubCodeHostTests.Reporting.cs:28`), in
  `Antiphon.Tests.Review`. The class segment is an exact name.
- The method operands have no suffix collisions: `C282_` ×1 (`:660`), `C2534_` ×2 (`:727`, `:1021`), `C2536_` ×1 (`:1997`). None has
  `[Arguments]`. With the 2 new `C2625_` methods, CP-2 is 6. The trailing `_` keeps `C282_` from matching any `C282x` name.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards).

- **Basis:** the CARD-2536 plan's measured `Antiphon.Tests` rows (`docs/superpowers/plans/2026-12-19-card-2536-plan.md:411-418`): build
  plus driver median 548 s, nearest-rank p95 785 s on loaded server2. Build p95 668 s, driver p95 131 s, admission p95 210 s (not in
  the estimate). So `EstimatedMinutes` = 27 (about 2 × 13.1 min). The rows here are lighter than that basis (no DB class factory, see
  below), so expect about 11 min per row, dominated by the cold build.
- **Phases per row:** build ≤ 12 min. The driver starts the test host once. `GitHubCodeHostTests` uses an in-process `FakeHandler`
  only: no PostgreSQL, no web host, no shared setup. V-1 is under 1 s (about 5 fake responses). V-2 is under 1 s (about 12 fake
  responses with 1000 small JSON objects). Existing R-1 methods take under 1 s each.
- **Clock and deadlines:** none exercised. There are no sleeps and no timeouts. The protection-unreadable memo is off through
  `AskProtectionEachTime`.
- **Processes and network:** no child processes and no network.
- **PCs (Mutation, if dispatched):** 3 mutant builds plus a restore run, about 4 × 12 min ≈ 48 min serial. Batch PC-2 and PC-3 only
  if they go in separate builds. They touch the same method, so they run serially.
- **Artifacts:** TRX, console and phases under ignored `.antiphon/checkpoints/<run-id>/`.
- No selection, row or batch should come near 30 min. One that does goes to Debug with its timing evidence.

## Risks

- **R-1 (data integrity / authorization; this card's blocker class):** while the defect stands, a failing status past entry 100 can
  let bot approval pass under `all` mode, or skip a `watch` failure. S2 closes this. Fail-closed is preserved: any read error or cap
  overflow throws, and the gate reads it as Pending ("CI unknown"), never green.
- **R-2 (data integrity, residual, accepted):** pages are separate conditional GETs (CARD-2308 cache, one entry per URL). A status that
  lands between page reads can shift the order, so one context is read twice and one is skipped. CARD-2536 accepts the same window for
  check runs. Each event or poll re-reads, and a new status at the head fires a `status` event that re-reads. Not mitigated here.
- **R-3 (availability):** a head with more than 1000 status contexts never passes. It stays "CI unknown" until `checks-timeout`. That
  is the intended fail-closed behaviour (same as CARD-2536). Real repos are far below this.
- **R-4 (availability, cost):** heads with more than 100 statuses now cost extra GETs (at most 9). Unchanged pages answer 304 from the
  cache, which GitHub does not count against the rate limit.
- No custody or secrets change: the same token and host, through the same `GetAsync`.

No session that waits for input is added or changed, so the parking checklist does not apply.

## Stage split

One slice pair (S1 red, S2 green) in one Code task. The Verification design is in this plan, so the next stage is Code.
