# CARD-2530 · Reviewer session fallback across passes and at startup

Both follow-ups remain open. Inspected `8ae22dfd7ed04b6e4a0a764f14631b200261e167` and rechecked
`origin/master` at `9b9c71e0baa3ea87ebaf8f08eae781fd99203e8d` on 2026-12-20.
Keep CARD-2522's fan-out behavior. Add a regression test for its second pass and warn once at startup when
reviewer sessions will use a private Claude Code config directory.

## Ground truth

| Card assumption | Evidence on master |
|---|---|
| A-1 needs coverage for reading back `session.storeUnusable`. | CARD-2522 (`8e23cf9ecab9c19633cf7bf6d6df15dfeadb6e35`) already implemented it. In `server/Application/Review/Execution/ReviewReviewSteps.cs:469–511`, `FanOutAsync` reads the latest **child** outputs for this iteration before visiting any chain. An unstarted linked group then gets `OnItsOwn` and sends a null session (line 560). A group with a session already in progress keeps it. |
| Existing evidence might prove one server warning across passes. | `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SharedSession.cs:207–258` completes one three-group chain in a single pass. It counts the fan-out warning rebuilt from group records (lines 799–800 of the step). The separate `ILogger<ReviewWalkLog>` warning occurs in the resume catch (lines 601–616). No later-pass witness surfaced in the master search. |
| A-2 treats the optional startup warning as missing. | GitHub #292 (`ea74b72f754afb1383149de65d1c9f3b52f7fa6a`) added `ReviewReviewerStartupWarnings`, registered once in `server/Composition/AntiphonComposition.cs:298`. It warns about unwritable explicit directories or a default pinned by a sign-in. `ReviewReviewerSessions.StartupWarning` explicitly returns null for a usable private fallback. The GH292 test requires silence there. |
| The operator needs to know when the directory changes. | `ReviewReviewerSessions.ConfigDirectory` selects `<work root>/claude-config` for an unwritable default without an override or sign-in. `CliReviewAgentRunner.DefaultConfigDirectory` logs the resolved path at Information on first use. The startup check uses `ReviewReviewerSettings.SharesSession`, which includes both `shared` and `fork` since GitHub #342. |

## Decisions

- **D-1. Exercise the real fan-out twice in memory.** Two chains of two are the smallest natural case where a
  follower can wait before another chain discovers the failure. A pending retry in the failing group alone
  lets later groups start in that same pass. A test of the planner alone misses the stored JSON, requests and logger.
  Reuse the Review unit project's walk fixture to avoid a web host, database and polling loop.
- **D-2. Extend the existing startup warning.** Treat an automatic move away from `~/.claude` as the observable
  mismatch. There is no expected-directory setting to compare. In the default branch, return null for a writable
  probe, preserve the sign-in warning when the file exists, and otherwise return one advisory. Keep the other
  early returns and existing messages. Name the unwritable default, the private `claude-config` folder under the
  reviewer work root and the `Review:Reviewers:SessionConfigDirectory` or `CLAUDE_CONFIG_DIR` override. Explain
  that the old `settings.json` is not copied. Avoid saying resume has failed. Share the folder name with
  `ConfigDirectory` via a private constant so the notice follows the actual selection.
- **D-3. Keep the startup service responsible for this warning.** Its single `StartAsync` call already logs one non-null
  result at Warning. Keep lazy runtime selection and its Information message for the actual path and eval-only
  overrides. A new settings-file guard could block a working setup, and probing or copying files would add I/O
  and change config ownership. No extra probe, new option, second service, deduplication state or per-call warning.

## Slices

**S1** is one slice with two commits. Commit and push each before its checkpoint.

1. **S1-red** changes only `tests/Antiphon.Server.Review.Tests/Review/ReviewWalkUnitTests.cs` (V-1) and
   `tests/Antiphon.Server.Review.Tests/Review/ReviewReviewerSessionTests.cs` (V-2 and R-1). Run CP-1 on unchanged
   production code. The later-pass behavior already works. Expect both new startup cases to fail.
2. **S1-green** changes `server/Application/Review/ReviewReviewerSessions.cs` per D-2. Correct the XML summaries
   there and in `server/Api/ReviewReviewerStartupWarnings.cs`, and the `SessionConfigDirectory` row of
   `docs/features/012-review-engine/getting-started.md`. Distinguish private fallback from inability to resume.
   Run CP-2 with the same tests. Leave `ReviewReviewSteps.cs`, CLI launch, settings and service registration alone.

## Verification design

### Inspection

V-1 follows `ReviewReviewerSessions.For` and `ChainKey` through `FanOutAsync`, `ReviewWalk.Latest`, `Output`,
`SaveReviewerIfCurrentAsync` and `SetStatusAsync`. The C2522 and C342 API tests show how to script the failure
and pending handle. The walk fixture can use the linked `ReviewEndToEndFakes.cs` and `ReviewTestLog.cs`.
V-2 and R-1 cover both directory helpers. Inspection of the lazy CLI call site, single service registration
and single `LogWarning` in `StartAsync` establishes when the message appears. The unit tests exercise the
decision without starting the API host.

### Delivery inventory

No delivery, session input, queue or persistence change. The test substitutes an in-memory store and runner.
The boundary under test is serialized reviewer output across two walks of the same run and iteration.

### Proves it works now

**V-1 · `ReviewWalkUnitTests.C2530_a_waiting_chain_reads_store_unusable_on_the_next_pass`** (one Unit result).
Use the existing `RecordingWork` and `FakeStore` with `Current = true`. Let `ContextPacksAsync` return a
fixture-supplied dictionary keyed by group. Construct the walk with real test services (the fixture's
`Walk` helper passes null). Use the default workflow, a running GitHub subject, one iteration, a successful
`group` node with `ReviewWalk.ToJson(new GroupOutput(...))` and a `review` fan-out execution. Give each group
one valid seed check and a small pack. Use CLI transport, Claude Code, `Session=shared`, and ordered groups
A1/A2 (standard, sonnet) then B1/B2 (deep, opus). Register the two typed options, `ScriptedReviewer` as
`IReviewAgentRunner`, a local `ReviewTestLog` provider and `CodeHostRouter` with `ReviewCodeHostSettings.ApplyDefaults()`
on its settings instance and commit statuses disabled on `ScriptedCodeHost`.

| Pass | Script and assertions |
|---|---|
| 1 | Return `Pending("cli:a1")` only for A1's initial request. Throw `ReviewAgentRunnerException` carrying `NoConversationDiagnostic` on **every** resume. Otherwise let the script complete normally. Expect `Polling`. A2 is Waiting with no request or saved session. B1 starts, B2 tries to resume B1 once then succeeds with a null session. Read B2's child `OutputJson` back and require `session.storeUnusable == true`. Exactly one captured server warning identifies this run and the missing conversation. |
| 2 | Construct a fresh `ReviewWalk` over the same run, iteration and stored nodes, retaining the script and log. A1 completes on its handle with its original session. Require `Succeeded`, **one total resume** across both passes, exactly one A2 request with null handle and null session, and still exactly **one** server warning. No repeated B calls. Check the returned `FanOutOutput` for A2 and B2 marked unusable, 0 resumed and 2 fallbacks. This walk's warnings contain the store warning once. |

Do not seed the flag, clear the log between passes or count the two rebuilt warning lists as log events.
Without readback A2 would attempt a second resume, fail, log again and still eventually succeed.

**V-2 · `ReviewReviewerSessionTests.C2530_startup_warns_about_the_private_config_directory`** (two Unit results).
Use `[Arguments("shared")]` and `[Arguments("fork")]`. Supply a synthetic nonempty home, blank configuration,
unset environment, unwritable probe and absent sign-in. Confirm `ConfigDirectory` selects
`Path.Combine(root, "claude-config")` first. Require `StartupWarning(...).ShouldNotBeNull()` and check
the default, private folder, work root, settings-file consequence and actionable override. Reject the
cannot-resume diagnosis. CP-1 must fail both cases at the null warning assertion.

### Guards the regression

**R-1** keeps `GH292_startup_warns_when_shared_sessions_cannot_be_kept` in `ReviewReviewerSessionTests`.
Move the one obsolete quiet case (line 358) to V-2 and replace it here with the same inputs in `per-group`
mode, still quiet. Update the comment. Preserve the configured, environment, writable default, empty home and
sign-in assertions. Keep `C2522_a_shared_session_moves_the_cli_config_directory_only_when_the_default_cannot_be_written`
unchanged to pin path selection and precedence.

### Guard inventory

| Guard | Outcome | Control |
|---|---|---|
| G-1 | A stored failure stops a waiting chain on the next pass | PC-1 |
| G-2 | The later follower starts once without a session | PC-2 |
| G-3 | Reading the failure again emits no second server warning | PC-3 |
| G-4 | Automatic private fallback gives a distinct startup notice | PC-4 |

### Positive controls

All four are **pending** for separately commissioned Mutation. Bind to the implemented SHA and exact methods
after Code. For each compiling change run only its named method in `tests/Antiphon.Server.Review.Tests`
with `/*/*/Class/ExactMethod`, restore and require the same cases green. No mutants in Code or Review.

| PC | Single change | Decisive red |
|---|---|---|
| PC-1 | Initialize `storeUnusable` to false in `FanOutAsync`, leaving the catch assignment intact | V-1 counts 2 total resumes after pass 2 |
| PC-2 | In the unstarted-group branch replace `OnItsOwn(StoreUnusableNote)` with `Start(StoreUnusableNote)` | V-1 sees a non-null session on A2's sole call |
| PC-3 | On entry to the stored-failure branch log `StoreUnusableWarning` again at Warning | V-1's isolated server log contains 2 warnings after pass 2 |
| PC-4 | Return null only for the new private-folder notice | Both V-2 arguments fail at the missing warning |

### Out of scope and known issues

Startup describes the selection under current settings. A later permissions change or a failed directory
creation still uses existing runtime handling. No guarantee about concurrent outside writes, no repeated
checks for them (CARD-2590). No settings migration, credential reads, real CLI, live eval, process restart
or new user-isolation requirement. Read-side findings between signed-in users are notes.

### Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the five paths returns the
two direct classes above, plus `C1729LayeringGuardTests`, `ReviewEndToEndApiTests`, `ReviewEvalBudgetTests`
and `TestFixtureCleanupGuardTests` for rc. No Windows-only rows. No migrations, public DTOs/routes, operation
labels, remote script functions or statement budgets change.

### Checkpoints

Closed **Any** lane, server Unit. `GET /api/runner-defaults` and `GET /api/session-runners` showed an
eligible default and both Linux and Windows available.
Leave placement unpinned. At the inspected SHA only the two intended classes match the prefixes. The two
existing method prefixes each select one result and `C2530_` was unused. Adding V-1 and both V-2 arguments
gives five executed results. Require that exact fresh TRX roster in each row.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.Review.Tests -> bin-c2530-red/` | reviewer-red | `/*/Antiphon.Tests.Review/(ReviewWalkUnitTests*)\|(ReviewReviewerSessionTests*)/(C2530_*)\|(GH292_*)\|(C2522_a_shared_session_moves_*)` | V-1, V-2, R-1 | 5 executed, 3 pass, 2 fail only at V-2 null warning, 0 skipped | 5 | 11 |
| CP-2 | S1-green | `tests/Antiphon.Server.Review.Tests -> bin-c2530-green/` | reviewer-green | `/*/Antiphon.Tests.Review/(ReviewWalkUnitTests*)\|(ReviewReviewerSessionTests*)/(C2530_*)\|(GH292_*)\|(C2522_a_shared_session_moves_*)` | V-1, V-2, R-1 | 5 pass, 0 failed or skipped | 5 | 11 |

Run CP-1 as below at the clean test commit. For CP-2 change only `S1-red` to `S1-green` at the clean fix commit.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2530-reviewer-session-store-plan.md \
  --after S1-red --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 10m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2530 one row at twice 312.5s paired p95" --hard-wall-timeout 23m
```

On exit 75 continue `scripts/antiphon checkpoints wait <run-id>` through completion. Preserve unedited
CHECKPOINT lines, actual SHA, clean source and verified build provenance, counts, waits, failures and TRX.
Exit 4 means unrun. A build error, fixture exception, skip, wrong roster or missing TRX gives no red evidence.

### Cost

Code floor 22 minutes (11 + 11), about 12 minutes expected work before admission. The two SHAs require
two builds. Combining both classes saves two builds, about 323 seconds at the measured median. Pending
Mutation costs about 6 minutes per fresh method build and run, 12 per red/restore-green pair, 48 minutes
across four independent pairs, plus 6 per separately required baseline. Keep each cycle separate.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). The
[CARD-2604 measurements](2026-12-17-card-2604-plan.md#performance-budget) for this project on 24-core
Debian 12, analyzers off, Dec 16–18, give 114 builds at load 4.97–64.74, median 161.4 s and nearest-rank
p95 273.5 s (`0e822d1cc7693ca3da8391df2605c0646da6c760`). Seventeen small green rows had driver p95 25.7 s
and paired p95 312.5 s (run `20261216-121811-a3a3`, `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`, load 39.52).
These are proxies. Exact filter, new methods and Windows remain provisional under CARD-2530/CARD-1404.
Compare both receipts and the next three matching rc samples per OS before revising budgets.

- Each row is one batch and run. Allow 5.5 min build and 30 s driver including 8 s host/discovery, under
  0.1 s data setup per case, 1 s V-1, 0.1 s each V-2/R-1, 1 s teardown and remaining driver overhead.
  Shared build/row deadline 10 min, driver target 52 s, single-row execution cap 11 min (about 2× p95).
  The explicit reason overrides the 32 min derived allowance. Budget admission separately at 8 and 4 min
  for build and test (p95 225 and 120 s), bounded by 23 min total wall per run. No new test timeouts.
- One assembly setup per run. Independent cases own their data and may overlap. V-1 shares four packs,
  one workflow, provider and fake runner across exactly two awaited passes. Keep four groups fixed because
  the step repeatedly scans the run's nodes for the latest child. No sleeps or deadline-sensitive
  assertions. No child starts per case in setup, product or teardown on either OS, so no limiter or launcher
  cost. Directory existence is a local metadata lookup. Fake write and sign-in probes touch no real credentials.
  No container, readiness polling, web host, DB, migrations, snapshots, HTTP or external CLI.
- `Antiphon.Server.Review.Tests` references Review, Tests.Support.Core, TreeSitter and Messaging.Teams.
  Review links the changed application file over Core and Persistence. Server and its downstream tests stay
  with rc. Retain ignored `.antiphon/checkpoints/<run-id>/` reports, phase data and per-row TRX. Record
  membership, SHA, OS, load, per-test durations, slot waits, build, discovery, fixture, body, filesystem,
  teardown and wall separately. Mark missing spans unknown and keep unattributed time as remainder.
  Any selection, batch, row or run expected or observed over 30 min goes to Debug with timings and identity.
