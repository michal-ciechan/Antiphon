# CARD-2289 Fail closed in `watch-qual --follow`

A follower may report completion only from terminal evidence that belongs to the run and attempt it opened. Qualification's own TRX, verdict and process exit remain the release authority. Keep the watch off the rc cut's critical path.

## Ground truth

The card history has one revision, the December 5 update recording Review `de6a0c5c`. The pinned master is `e95fc43857411b2411f12e02f527d3d44bdc8ce6`. The first parked tip is `df8c7cc5682360733d6639e66535be2fcfa3b8e4` on `feat/card-task-c6f69e15`. The redesign baseline is `18366944d9b7b26b941e765e2811a381d244346d` on `feat/card-task-90a6aff5`, from common ancestor `9187b163ad460880cb72ba5b93b95f4c77e39376`. Neither parked tip is on master. Git pickaxe for the new sidecar field and Vitest failure reason, and code and test reads at all three refs, locate the fixes on the parked history. GitHub's issue search API returned zero results for `is:issue "watch-qual"` in this repository. The GitHub CLI was unavailable.

| Card premise | Code and evidence |
|---|---|
| The follow reader was expected to land with three carried gaps. | Master has `WatchQual.cs` and the legacy command at `WatchQualCommand.cs:20–23`. It lacks `--follow`, `WatchQualFollow.cs`, and `WatchQualRunFiles.cs`. The card's later update supersedes its go-ahead to land. |
| A failed Vitest run with JSON was reported as completed. | On the first parked tip, `NightlyChunkRunner.cs:835` emits `no-trx:client` for both exits. On the redesign baseline, exit nonzero emits `client-failed`, which the timing parser treats as failure. The consumer still accepts a command success from a sidecar with no run or attempt binding. |
| Native all-skip decisions should cover exit 0, 2 and 8. | The first tip publishes the all-skip field only on exit 8. The later tip also publishes when it sees all `NotExecuted` identities. `ChunkVerdict.cs:273–279` rejects missing, stale or unreadable TRX before producing those identities. The stale exit-2 path still leaves a readable old all-skip TRX waiting for a decision. |
| The legacy skip fallback can approve another attempt. | The first tip checks `runId` and an optional top-level string attempt. The later tip validates top-level, selection and matching-row attempt in the skip fallback. `ReadTerminal` still goes through the weaker `RequireRun`, so it can return a foreign summary's exit 0. |
| A terminal marker proves the outer run has settled. | `summary.json` precedes the report hop. The supervisor copies `last-run.json` by run ID and publishes a plain integer `commission-exit.txt`. The integer does not identify an attempt or the record it was read beside. |
| The parked branch has useful evidence to retain. | The card records 47 watcher cases at the first tip and 70 cases across the later direct selection. A source census finds 58 watcher cases (36 methods) on the later tip. Reuse the existing CLI, fake launcher, skip roster/diagnostic fixtures, TRX parsing, failure digests, portable read guards, heartbeat and operator output format. Carry the short-message/long-name locator and log-flush assertions forward. |

## Root cause

The follower constructs a verdict by joining mutable, independently written records with weaker identities than the decision it reports. The executor captures run and attempt at `NightlyTests.cs:164–166,542–551` and stamps dispatch at `NightlyDispatch.cs:68–88`. The chunk launch writes running or launch-failure timing at `NightlyChunkRunner.cs:497–520`, reads exit and cleanup at `:597–619`, judges native inputs at `:631–725` and client JSON at `:737–746`, settles watchdog and exit at `:748–828`, then writes terminal timing and an optional skip verdict at `:830–866`. The native reader checks TRX freshness and reads identities at `ChunkVerdict.cs:265–279` and `NightlyTrx.cs:107–119`. `QualificationTiming.cs:408–455` merges timing memory, an optional old sidecar and publication data into a replaceable file. For the overall result, `NightlyTests.cs:716–805,995–1006` publishes the summary and its selection. `NightlyRun.cs:362–368,525–528,549–579,615–633,654–686` updates shared state and may settle the summary before calculating the final exit. `QualificationSupervisor.cs:256–294,648–676,739–742` copies state by run ID, writes process identity and writes the unbound commission exit. The follower reads the attempt and heartbeat at `WatchQualRunFiles.cs:67–102`, independently reads and caches TRX and timing at `:151–262`, consults a second summary path at `:265–303`, and reads owner state, commission exit and summary at `:350–428` through the permissive attempt check at `:480–487`. `WatchQualFollow.cs:45–86,97–139,144–159,211–226,255–285` pins initial inputs, combines those observations, emits the verdict, updates deduplication state and returns an exit. A stable path, a parseable file, a matching run ID, or one matching member of a multi-file read cannot establish that the producer made that decision for this attempt.

All file/line coordinates in this paragraph refer to the redesign baseline. The timing-root journal binding and active chunk plan supply status and ETA.

## Decisions

- **D-1. Publish one immutable verdict per attempt and scope.** A publisher gets a file claim before launching its work, captures the launch identity in that claim, and publishes the final decision in a single record. A missing TRX, rejected native verdict, or failing command can then be reported without guessing whether a file will appear. Using another conditional `allSkipVerdict` field in the metrics sidecar would leave terminality dependent on that mutable projection.
- **D-2. Use a single reader for terminal identity.** Every route to completion or skip approval produces the same typed observation from one record. Support explicitly bound legacy evidence through that reader. Separate fallback predicates and joins to an unbound exit are the source of the current bypasses.
- **D-3. Distinguish waiting from an evidence failure.** A genuinely running chunk with no terminal signal remains pending. A terminal candidate that lacks proof emits `UNVERIFIED`. `--until any-failure` can stop on that signal. `--until completed` can still accept a later verified result for the same attempt, and expires at its existing deadline when the only summary is foreign. This preserves the card's requirement that a foreign summary cannot close the watch.
- **D-4. Preserve supervised wrapper authority.** Use the exit returned to `QualificationLaunch` by its own build-slot call, with the result of the child it launched. Trusting the tests summary on its own can lose a late wrapper/report failure. The legacy integer remains an indication to inspect the run, never an exit to combine with another record.
- **D-5. Ship publisher and reader together on the parked feature baseline.** The command is absent from master, so the first product landing is the complete repaired feature. Landing the parked tip first exposes the two known integrity defects. Prior receipts are historical evidence and the new review subject is the complete landing diff.
- **D-6. Fail closed on older supervised records that lack a bound final wrapper exit.** Keep legacy status and explicit attempt-bound legacy verdicts. Operators use the qualification run's own TRX and exit for older runs that cannot supply proof. Inferring an attempt from a directory, timestamp, absent field or a sibling suite would turn ambiguity into success.

## Atomic design

### Publisher

Use an internal `WatchQualVerdict` record and publisher in `scripts/lib/Antiphon.Nightly/WatchQualVerdict.cs`. Keys are `(runId, attempt, run)` or `(runId, attempt, chunk, suite, chunkId)`. Use the existing safe name grammar and canonical positive decimal attempt. Derive the leaf from a SHA-256 of the unambiguously encoded tuple, with the full tuple repeated in the record. Put chunk records under the run log directory's `.watch-qual-verdicts/` and run records under the supervisor task directory's `.watch-qual-verdicts/`. Chunk receipt identities use separate suite and chunk values, even though the human-readable TRX leaf uses a dash.

1. Before the launch call, atomically create the key's `.claim` with `FileMode.CreateNew`, in the owned verdict directory. Successful creation is the sole ownership decision. Retain the captured key and an opaque per-launch nonce in the returned publisher object. An existing claim, invalid directory or I/O failure withholds publication authority. The caller follows its existing qualification path and records an observer diagnostic. A losing writer never deletes the claim, overwrites the record, or borrows another launch's outcome. The reader never writes or repairs producer state.
2. The winner writes a unique sibling temp file, flushes and closes it, then moves it into the absent `.json` name without overwrite. Only that claimant can publish. Publish once, and clean up only the temp file owned by this invocation. A crash before publication leaves an abandoned claim and no verdict. Keep claims for the lifetime of the evidence directory and use a fresh attempt key for retries. A crash after the move leaves the immutable record readable. The record is small enough for the existing bounded regular-file record reader. Use the existing test seams for read errors and a real temporary directory for the two-writer boundary.
3. Contents are format `antiphon-watch-qual-verdict-v1`, the key, terminal UTC timestamp, typed disposition, and a stable bounded reason. Chunk dispositions are `passed`, `approved-skip`, `completed-command`, `failed` and `unverified`. Record raw process exit when a process returned, and the digest of accepted TRX bytes when available. Run dispositions are `completed`, `aborted` and `unverified`, with canonical log directory and, for completed, final wrapper exit, `testsPassed` and `coverageComplete`. Use regular files in the owned roots, a single read handle per consumed record, precise types and unique JSON identity fields. Publication errors must leave the qualification verdict and exit alone.

**Chunk owner.** Claim in `NightlyChunkRunner.Run` with the already-bound context and chunk identity. Snapshot any prior expected TRX identity before launch. Stage the terminal data in `RunChunk` and publish at the exit from `Run`, once owned-child cleanup, the suite-row decision and the `RecordActiveChunk` bookkeeping have settled. Early errors go through that same exit and produce a failed disposition. Use the existing native coverage/skip roster decision and the final per-chunk flags. Publish a native rejection even when the reader returned zero identities. Preserve existing reason codes for explicit producer failures and `client-failed` for a nonzero Vitest exit with JSON. Derive `approved-skip` only for the successful native all-skip verdict. Exit 2, rejected exit 8, stale/missing TRX and invalid native evidence all get a terminal failure, with the producer's reason. Exit 0 and roster-tolerated exit 8 can approve when native qualification accepted the evidence. Publish the receipt before the corresponding terminal timing update, including the launch exception. The metrics sidecar keeps progress and timing, replaces the parked nested skip field with a run/attempt terminal hint, and still publishes that hint if receipt publication failed. The hint only makes the absence of a verdict actionable.

For attached TRX evidence, use the digest of the bytes that the native verdict actually parsed. Extend the internal read path in `ChunkVerdict.cs` and `NightlyTrx.cs` to carry the digest from the same byte snapshot, preserving the existing public call and qualification predicates. Gate observer success on proof that the accepted artifact belongs to the launch's expected output and is new relative to its captured pre-launch state. A refusal before parse does not need a digest. Verify the digest from the same read used to produce watcher test details, and keep the existing result locator. A digest computed by reopening the path after judging it could attach a newer file to an older verdict.

**Run owner.** The supervised `QualificationLaunch.Run` path loads the launch arguments at `QualificationLaunch.cs:141–158` and receives the wrapper exit at `:177–189`. Capture run ID, attempt (the actual `nightly-run.ps1` default is 1 when the launcher omits `-Attempt`), task root and state root from that invocation before the build-slot call. Pass the winning nonce only to its child via the existing build-slot environment. Store the nonce and actual parsed attempt as additive observer fields in that child's `NightlyRun` state, including the final `last-run.json`, using the existing atomic state writer. With the owned wrapper exit in hand, read the final state once. Verify the captured nonce, run ID, attempt and terminal fields before recording the result. Copy the canonical `logDir` from that same snapshot and require the watcher to match its configured log directory. An unverified receipt for a launch with no proven `logDir` may emit a diagnostic only. A shared state replacement, an older child that omits the nonce, a wrapper exit before final state exists, or conflicting values produce `unverified` with a reason. An invariant abort from that same bound state remains `aborted`. Carry the actual wrapper code and inner exit, and return observer failure if either is nonzero. The observer code runs outside the existing qualification exit decision and must preserve it even on publication failure.

### Reader

- Capture the schedule's run and attempt as the watch key. A missing or invalid attempt disables terminal verification and yields an explicit `UNVERIFIED` on terminal evidence. A schedule replacement can add chunks only for the captured key. Reject a different key using the existing admission/error path and preserve the original scratch binding.
- Prefer the exact-key receipt. Read and validate the complete snapshot before deriving status or writing scratch state. A malformed or inconsistent receipt is an evidence failure. When a claim exists, legacy evidence cannot substitute for its verdict. Raw TRX and plain timing can provide diagnostics or progress, but cannot assert completion. For terminal evidence that claims a TRX, a missing, unreadable or different digest is `UNVERIFIED`. A bound failure still emits `FAIL` even if its optional test details cannot be read.
- When there is no new-protocol claim or receipt, take one stable legacy snapshot per poll, shared by run and chunk decisions. Recheck the exact key for a claim after reading the legacy candidate and discard it if the new owner appeared. Never combine evidence across polls. Normalize attempt once, accepting a positive JSON integer and its canonical decimal string. All present attempt fields relevant to the decision must be valid and agree. Explicit null, empty, malformed, duplicate and conflicting fields reject. Run-wide authority needs matching `runId` and at least one matching top-level or `selection.attempt`. A suite row never supplies the run's identity. Chunk authority additionally needs one exact suite/chunk row and either a bound summary header or a matching `runId` **and** attempt in that row, with all explicit header/row identities consistent. A legacy skip approval also needs the existing explicit tolerated-exit-8, pass and no-timeout facts. Exit-0 all-skip approval comes from the new producer. Test details from a legacy TRX need a digest from the accepted row. For an unsupervised legacy run, require a valid complete, bound record with its own exit to finish the watch. A supervised summary with no wrapper verdict stays interim while its bound owner is alive, and becomes unverified on a terminal signal without a bound wrapper verdict. An invariant-abort record must also bind positively before issuing `ABORTED`.
- In legacy mode, a readable terminal-looking but unbound timing sidecar or a refused terminal summary emits one `UNVERIFIED` diagnostic per identity/reason transition. With a claim, require a matching terminal timing hint or bound run settlement to report a missing chunk receipt. Ignore a stale sidecar while the current claimant is live. When the timing hint is visible, recheck the exact receipt once to cover a poll that started just before publication. For supervised run claims, the legacy commission marker is only a wake-up signal once the bound wrapper is known to have exited. Losing the supervisor alone while the owned run may be alive remains an observation gap. A read error during live execution remains retryable. Preserve a previously emitted failure digest across a transient miss or read/refusal race. Retain the current scratch-file lease, stdout flush before state move, and no duplicate event on identical re-arm. Extend scratch state to account for unverified evidence and reserve the producer verdict trees from the monitor's state and lock paths. Ignore torn temp files throughout.
- `--until any-failure` returns 1 on a new `FAIL` or `UNVERIFIED`. A verified abort returns 3. `--until completed` waits for a bound run record. Emit `COMPLETED exit=0` and return 0 only when the scheduled terminal evidence is accounted for, the bound exits are zero, and no chunk failure or evidence gap remains. A verified nonzero run prints its bound completion and maps to 1. For an otherwise green run with a chunk evidence gap, use `UNVERIFIED scope=run` with the underlying exit and return 1. A confirmed chunk failure paired with a zero run exit reports `FAIL scope=run` and also returns 1. A foreign run record cannot print `COMPLETED` or close the live watch. The existing finite watch window returns 124 if verified completion never arrives. `--follow --once` performs one poll and returns nonzero on explicit unverified evidence. `--until never` keeps its existing window and heartbeats. An intentionally empty prepared schedule can finish from a bound verdict.

## Verification design

Use one parameterized `WatchQualTests.FollowTerminalEvidenceIsAttemptBound` method. Fixture operations inside the same row establish the before-state, perform the competing write or read at a deterministic callback, and observe through `WatchQual.Run`. Reuse `NightlyChunkWorld`, its fake native launcher, and the launch build-slot callback for the producer rows. Test callbacks model completion on a poll boundary or before a stamp recheck. No real-time sleeps, shell children or live qualification. Use fixture evidence from both publishers and feed it through the public watcher entry point. CP-1 must compile against the parked baseline using existing public entry points. Tests can construct raw receipt fixtures for reader rows without new types. Keep the verified behavior witnesses in the same class.

In the table, `A` is run R, attempt 1, and `B` is another run or attempt as specified. For native producer rows, exercise the real verdict against the fixture's TRX and execution diagnostic. Preserve the native result alongside the watcher result in assertions.

| Case | State before | Concurrent actor and ordered event | Expected observer result |
|---|---|---|---|
| I-01 | A, no terminal record, client JSON written | Owned Vitest returns 0 | Bound completed command, no failure, saved completed. |
| I-02 | A, client JSON written | Owned Vitest returns nonzero | `FAIL client-failed`, saved failed, any-failure exits 1 before run completion. |
| I-03 | A, no client JSON | Owned Vitest returns 0 | Bound `FAIL missing-client-json`, no command completion. |
| I-04 | A, fresh rostered all-skip TRX, exit outstanding | Poll inside launch callback, then native exits 0 | First poll pending, then bound approved skip and completed chunk. |
| I-05 | A, fresh rostered all-skip TRX | Native exits 8 | Bound approved skip, with the tolerated native exit retained. |
| I-06 | A, fresh unrostered all-skip TRX | Native exits 8 | Bound failed chunk, no pending after publication. |
| I-07 | A, fresh rostered all-skip TRX | Native exits 2 | Bound failed chunk before the run-wide verdict. |
| I-08 | A, readable all-skip TRX predating the launch and native freshness floor | Native exits 2 without replacing it | Native rejects before reading rows. Bound `FAIL` immediately, no saved completion. |
| I-09 | A, passing TRX written | Watchdog reports completed-but-hung | Bound `FAIL` overrides the passing TRX and persists failed state. |
| I-10 | A, launch begins | Launcher throws before a TRX exists | Bound `FAIL launch-failed`, no fabricated process exit. |
| I-11 | A, native accept with TRX digest | Another writer swaps the TRX before the read | Explicit `UNVERIFIED`, no success or foreign TEST details. |
| I-12 | A, bound failure and saved digest | TRX read fails, then the same artifact returns on re-arm | Failure remains saved, no duplicate FAIL/TEST and no premature state advance. |
| I-13 | A, no new receipt, stable legacy summary with `selection.attempt: 1` | Matching tolerated exit-8 row arrives in that snapshot | Approve the legacy skip and accept the unsupervised summary's own exit. |
| I-14 | A, no new receipt, legacy summary has no header attempt | Exact tolerated exit-8 row contains R and attempt 1 | Approve the chunk. The run stays unverified. |
| I-15 | A, no new receipt, legacy summary and row have no attempt | An all-skip TRX and a successful summary appear | Explicit `UNVERIFIED` without chunk approval or run completion. |
| I-16 | A, legacy summary claims exit 0 and `selection.attempt: 2` | No matching replacement before the deadline | `UNVERIFIED`, no `COMPLETED`, completed-mode exits 124. |
| I-17 | A, legacy summary claims exit 0 and `selection.attempt: 2` | Later a matching attempt-1 final record appears | Only the later record closes the watch and determines the exit. |
| I-18 | A, matching top-level attempt | Legacy writer supplies a foreign `selection.attempt` | Explicit `UNVERIFIED` without run success or skip approval. |
| I-19 | A, matching summary header | Exact suite/chunk row names another attempt | `UNVERIFIED` for that chunk. The gap makes the watch exit nonzero. |
| I-20 | A, legacy header subsumes row without identity | Exact suite/chunk row instead supplies a foreign run ID | `UNVERIFIED` for the row. The gap makes the watch exit nonzero. |
| I-21 | A, legacy terminal summary | Author leaves a null attempt alongside a matching selection attempt | Reject malformed identity and withhold `COMPLETED`. |
| I-22 | A, claim present, no receipt | Another claimant for A gets rejected, writes no final record, winner moves complete receipt into place | Observer sees only the winner. A temporary file and the loser's proposed result are invisible as verdicts. |
| I-23 | A, chunk claim exists, no published verdict | The owner exits before the move and the bound run ends | Emit `UNVERIFIED` for the missing scheduled verdict and exit nonzero. |
| I-24 | A, supervised early summary and standalone `commission-exit.txt` with 0 | Owned wrapper returns 7 after the settled inner result | The bound receipt carries 7 and the watcher exits 1. |
| I-25 | A, supervised launch holds its own key and nonce | Shared state is replaced with a successful record for B before the wrapper's read | Wrapper emits only unverified evidence for A, preserving its own actual code. No `COMPLETED`. |
| I-26 | A, supervised launch exits 0 | Shared state names the same run and attempt but has a different nonce | Explicit `UNVERIFIED` for the different launch. |
| I-27 | A, valid new run/chunk receipts | A stale legacy summary from B and mutable timing overwrite appear | Keep the verified A receipts, no false failure or change to the saved disposition. |
| I-28 | A, one legacy summary snapshot opened | Replace the path and publish a current claim before the read is used | Discard the legacy candidate and wait for the claimant. No cross-snapshot completion or skip approval. |

Retain the legacy `--once` probes and the existing follow tests for fresh TRX, active/stale heartbeat, malformed inputs, bounded output, abort and flush-before-state. Update their fixtures to provide proof where those tests expect a terminal disposition. Preserve the count of those cases. Consolidate `FollowReportsClientExitWithJson` (2 cases), `FollowUsesTheNativeVerdictForZeroExecutedPlatformSkips` (4) and `FollowRequiresAttemptEvidenceForLegacySkipApproval` (7) into the matrix. Source census gives 45 retained cases + 28 matrix cases = 73. Keep matrix assertion failure identifiers in the receipt. The red witness must expose the stale exit-2 pending path (I-08) and the foreign summary close (I-16), with all 28 rows discovered. Older behavior may already satisfy other rows.

## Slice S1

Land the writer, protocol reader and witness as one independently buildable unit. Use `18366944d9b7b26b941e765e2811a381d244346d` as the parked source and red baseline. Commit the test-only witness and run CP-1 before editing product code. Then commit and push the complete repair and run CP-2 against its committed SHA. Use the authorized future Code branch from that source. Carry the design artifact separately if needed. The prior branch's non-Clean verdict cannot authorize landing an intermediate commit.

- Terminal storage and observer core. Add `WatchQualVerdict.cs`. Change `WatchQualRunFiles.cs` and `WatchQualFollow.cs` for identity normalization, polling, input paths, state, event output and exit handling.
- Producer calls. Change `NightlyChunkRunner.cs`, `ChunkVerdict.cs`, `NightlyTrx.cs` and `QualificationTiming.cs` for the captured chunk decision. Change `QualificationLaunch.cs` and `NightlyRun.cs` for the captured wrapper result. Reuse the existing parked `WatchQual.cs` and `Antiphon.Scripts/WatchQualCommand.cs` wiring. Update the parked follow guidance in `.claude/skills/antiphon-rc-qualification/SKILL.md` and `docs/orchestration-loop.md` to describe `UNVERIFIED`, the exit map and the authoritative rc evidence.
- Direct tests. Change `tests/Antiphon.Tests/Scripts/WatchQualTests.cs` for the table and compatibility fixtures. Reuse the in-process launch/checkpoint style of `QualificationSupervisorTests` and the native policy examples in `RcRunEvidenceTests`. Fix the parked nullable fixture annotations where touched. The existing classes outside the direct row retain their rc coverage. The [CARD-1782 impacted-classes table](../../testing-and-build.md#impacted-classes-card-1782) matches `nightly-live-lane` (`LiveLaneRunnerTests`, `NightlyCoreGoldenTests`) for the library changes. Those are rc coverage under the November 30 rule. No migration, public API DTO/route, operation label, remote shell function, or statement-budget path is involved.
- Lane. Both checkpoints run on the portable Code lane. Live `GET /api/runner-defaults` and `GET /api/session-runners` showed an eligible Linux and Windows lane on 2026-12-05. Use normal placement for the portable rows. Native Windows startup is owed in rc. Dispatch that lane by OS requirement when needed.

## Round 2 terminal proof

Review 2d938552 identified five false-success paths on
`c41ba86ac5a7db325e5ca9a6b6e68692f6d344d8`. The supervisor seals terminal evidence
after observing the wrapper's actual exit. Supervised success binds the launch nonce,
run, attempt, schedule and accepted chunk receipts. The chunk producer gives each
launch its own result paths. The follow state retains confirmed failures across
schedule updates and re-arms. Explicitly bound unsupervised summaries retain their
compatibility path.

| Case | Boundary witness |
|---|---|
| I-29 | The supervisor's copied state appears beside a generic heartbeat and no other supervisor files. |
| I-30 | The build-slot return is zero, final wrapper output throws, and the supervisor observes exit 7. |
| I-31 | An old receipt is restored beside a new claim, and a legacy selection supplies its attempt under a foreign run ID. |
| I-32 | Another attempt writes client and native outputs after the watched attempt launches, before it judges its output. |
| I-33 | The watch reports a chunk failure, then the same run and attempt announce an empty replacement schedule and a zero exit. |

The invariant is that success requires terminal proof from the watched launch.
CP-1 and CP-2 retain the original slice's selections and history. Run CP-3 on the
round-two witness commit and CP-4 on its repair. The WatchQual class has 78 cases. The changed producer class and named guards run
in CP-5 through CP-9. The repository invariants under test are consistent lane
classification, owned fixture cleanup and runnable, correctly designated plan
selections. The task admits the named classes above. The full assembly is rc
coverage. Group the main project rows on one build and retain the existing
30-minute ceiling per row. The first sample for the small guards and combined
row is provisional. The default total budget for the repair group covers the
sequential builds and each narrow test run.

## Round 3 legacy output paths

Review 0428b933 found that the round-two output layout broke the restart planner
and prior-failure history, duplicated heartbeat TRX counts, and let unavailable
observer storage stop qualification. Native and client artifacts, execution
diagnostics and discovery return to the legacy paths. The supervisor creates its
identity without overwrite before launching. The follower checks the claim's PID
and start time against that identity. The test dispatcher holds an exclusive
writer for the actual log directory. After the child exits, the supervisor reads
the legacy artifacts and seals their digests against the bound chunk receipts.
The follower checks those bytes again.

I-34 keeps the previous claim, schedule and seal intact while replacing the
supervisor identity with a new generation of the same PID. I-35 replaces the
legacy TRX after a valid seal. Both must emit `UNVERIFIED`. I-22 now drives a
second supervisor into the winner's task directory before the winner publishes a
seal. I-32 drives two live dispatches at the same legacy output directory and
checks that only the winner reaches the child launcher. The supervisor exit
witness also replaces the output before sealing and checks that restoring it
cannot turn the refusal into success. Native and client producer cases exercise
refused observer storage.

Run CP-10 on the round-three witness commit and CP-11 through CP-16 on the
round-three repair. CP-18 covers the additional integration classes selected by
the impact resolver. Run CP-17 against a detached scratch merge with the fetched
master to use its four refreshed goldens. CP-1 through CP-9 retain their earlier
commit groups. The invariant is one owned supervisor and one writer for each
legacy output root, with the observed artifact bytes required for terminal
success. The named evidence readers are bounded by CP-16, and no unbounded
classes require an assembly run. Budget about 15 minutes for each cold main
assembly build, with reuse for its other rows, and 10 minutes for the separate
invariant project. Slot wait and evidence validation are recorded separately.

Compare the compiled restart planner, qualification observer, history export and
heartbeat on the mixed fixture from Review 0428b933 and a normal single-result
fixture. Use the same input paths for both revisions and a fixed observation
clock when supplying the supervisor host. The compatibility witness must
distinguish the old pass beside the private failed TRX from a failed TRX at the
legacy path. Preserve raw output, including live timestamps and generated
digests, with the comparison.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2289-watch-red/` | portable Unit, red witness | `/*/Antiphon.Tests.Scripts/WatchQualTests/FollowTerminalEvidenceIsAttemptBound` | I-01 through I-28 | 28 executed, expected assertion failures for I-08 and I-16 on the parked baseline | 28 | 15 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2289-watch-green/` | portable Unit, direct class | `/*/Antiphon.Tests.Scripts/WatchQualTests/*` | I-01 through I-28 and retained legacy/follow cases | 73 executed, zero failed, zero skipped, no extra class | 73 | 15 |
| CP-3 | S1-round2-red | `tests/Antiphon.Tests -> bin-c2289-watch-r2-witness/` | portable Unit, red witness | `/*/Antiphon.Tests.Scripts/WatchQualTests/FollowRejectsFalseSuccessAtTerminalBoundary` | I-29 through I-33 | 5 executed, five false-success assertion failures | 5 | 15 |
| CP-4 | S1-round2 | `tests/Antiphon.Tests -> bin-c2289-watch-r2-green/` | portable Unit, direct class | `/*/Antiphon.Tests.Scripts/WatchQualTests/*` | I-01 through I-33 and retained legacy/follow cases | 78 executed, zero failed, zero skipped | 78 | 15 |
| CP-5 | S1-round2 | `tests/Antiphon.Tests -> bin-c2289-watch-r2-green/` | portable Integration, producer class | `/*/Antiphon.Tests.Scripts.Nightly/NightlyChunkRunnerTests/*` | Native and client result paths and production custody | Named classes execute with zero failures | 1 | 15 |
| CP-6 | S1-round2 | `tests/Antiphon.Tests -> bin-c2289-watch-r2-green/` | portable named impact | `/*/Antiphon.Tests.Scripts/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | nightly-live-lane | Named classes execute with zero failures | 2 | 15 |
| CP-7 | S1-round2 | `tests/Antiphon.Tests -> bin-c2289-watch-r2-green/` | portable named repository guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)/*` | Lane category, plan classes and C2082 reader namespace | Named classes execute with zero failures | 2 | 15 |
| CP-8 | S1-round2 | `tests/Antiphon.Tests.Invariants -> bin-c2289-watch-r2-guards/` | portable named repository guard | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | Test fixture cleanup | Named classes execute with zero failures | 1 | 10 |
| CP-9 | S1-round2 | `tests/Antiphon.Tests -> bin-c2289-watch-r2-green/` | portable real-process witness | `/*/Antiphon.Tests.Scripts/QualificationSupervisorTests/DetachedStartWritesItsOwnFilesAndExitCode` | Production detached child wait and exit | Named classes execute with zero failures | 1 | 5 |
| CP-10 | S1-round3-red | `tests/Antiphon.Tests -> bin-c2289-watch-r3-red/` | portable red witness | `/*/Antiphon.Tests.Scripts/WatchQualTests/FollowRejectsSupersededSupervisorOrReplacedLegacyOutput` | I-34 and I-35 | Both reproduce false completion | 2 | 15 |
| CP-11 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable direct class | `/*/Antiphon.Tests.Scripts/WatchQualTests/*` | Watcher, launch ownership and artifact digest | Zero failed or skipped | 81 | 15 |
| CP-12 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable producer | `/*/Antiphon.Tests.Scripts.Nightly/NightlyChunkRunnerTests/*` | Legacy paths, refused observer storage and custody | Zero failures | 1 | 5 |
| CP-13 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable named impact | `/*/Antiphon.Tests.Scripts/LiveLaneRunnerTests/*` | Nightly live-lane contract | Zero failures | 1 | 5 |
| CP-14 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable repository invariants | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)/*` | Lane category, plan class selection and C2082 reader namespace | Both classes including C2082, zero failures | 2 | 5 |
| CP-15 | S1-round3 | `tests/Antiphon.Tests.Invariants -> bin-c2289-watch-r3-guards/` | portable repository invariant | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | Fixture cleanup | Zero failures | 1 | 10 |
| CP-16 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable compatibility readers | `/*/*/(QualificationSupervisorTests*)\|(RcStoppedRunSeedTests*)\|(NightlyTestsParityTests*)/*` | Supervisor, restart planner and history export | All three classes, zero failures | 3 | 10 |
| CP-17 | S1-round3-scratch-merge | `tests/Antiphon.Tests -> bin-c2289-watch-r3-golden/` | portable named impact | `/*/Antiphon.Tests.Scripts/NightlyCoreGoldenTests/*` | Goldens with four refreshed master fixtures | Entire class green | 30 | 15 |
| CP-18 | S1-round3 | `tests/Antiphon.Tests -> bin-c2289-watch-r3-green/` | portable named impact | `/*/Antiphon.Tests.Scripts/(RcDirtyLaunchOrderTests*)\|(RcRunEvidenceTests*)/*` | Derived launch order and run evidence | Both classes, zero failures | 2 | 10 |

Run each committed group through the checkpoint tool. Set `CARD2289_CHECKPOINT` to `CP-1` on the red SHA and `CP-2` on the repair SHA, then await the receipt. The class name is unique in the pinned and parked test sources, and neither filter uses a class or method suffix pattern. Inspect the fresh TRX names and counts. Zero discovery, fixture failures, or failure to build do not satisfy CP-1. The Code report retains unedited CHECKPOINT lines and provenance. The round-two
red row (CP-3) requires all five assertions to fail with the old false success.
Use CP-4 through CP-9 against the committed repair. Check every intended class
and method in fresh TRX, including the specific C2082 method in CP-7.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-05-card-2289-watch-qual-follow-fail-closed-plan.md \
  --rows "$CARD2289_CHECKPOINT" --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 30m --total-timeout 30m \
  --total-timeout-override-reason 'CARD-2289 single isolated row with a provisional 15-minute wall budget'
```

## Performance budget

The portable selection is `Antiphon.Tests.Scripts.WatchQualTests` under `tests/Antiphon.Tests`, category Unit, with the matrix method alone for red. The test assembly references `Antiphon.Nightly` directly and builds the downstream `Antiphon.Scripts` CLI as a staged helper. The native launcher and other Nightly consumers are covered by normal rc selection. Each row builds once in its own checkpoint output.

| Phase | Budget and measurement |
|---|---|
| Cold build and restore | Approximately 13 minutes per row provisionally, recorded separately from execution. The parked S2 plan records one prior red run with 740.688 s build, 9.562 s test host and 887.651 s elapsed, zero slot wait. The historical watcher sample has no exact build SHA, host/load or comparable p95 in the stored plan. |
| Test host, data setup, body and teardown | Provisionally budget up to 1 minute for host/discovery and 1 minute for fixture creation, launch/read callbacks, case execution and teardown combined per row. Aim for under 1 s per matrix case excluding discovery and shared load. Use the existing fake clock, recording launch and process-table seams. Share policy loading once via the existing lazy fixture. Each case uses private mock paths or its own temporary fixture directory. Record filesystem reads/writes and cleanup separately when the existing timing output exposes them. |
| Container, readiness, web host, migrations, snapshot/restore/clone, DB, HTTP and child process | Inapplicable to the direct class. The atomic writer witness uses a fresh local directory and no out-of-process setup. The fake wrapper and its slot callback do not spawn a child or acquire a second build slot. |
| Admission and execution | Track build-slot wait apart from row wall time. Budget about 15 minutes per committed group, about 30 minutes across both independent runs before admission. The existing checkpoint gate bounds each acquisition at 45 minutes by default. Report exit 4 as unrun. The importer currently derives a 45-minute row ceiling for a 15-minute estimate and a 40-minute default execution ceiling for a single selected group. The working timeout target after measurement is about 2× comparable p95, near 30 minutes if the 15-minute provisional estimate holds. Use the documented override for a 30-minute build/row cap and a 30-minute charged execution cap per selected group. Keep existing per-test limits. Fake-clock watcher deadlines are assertions, with no added wall time. |

Use the two required Code executions and any comparable rc history to measure rather than schedule sampling runs. Under CARD-2289 collect both rows' timing and at most the next three comparable runs where present. A small sample stays provisional. Record exact selection, sample count, source SHA, OS, host/load, test duration and phase spans in ignored checkpoint receipts, fresh TRX and existing timing artifacts. Record unknown phases and unattributed wall time explicitly. If a selection is expected or observed to run over 30 minutes, file the required Debug task with measured timings and scope. Keep the execution cap pending the Debug findings. [Performance standards](../../testing-and-build.md#performance-standards) · [Measured timeout rules](../../test-performance-standards.md#rules)

## Compatibility, activation and remaining work

- Schema and restart. The new files and additive observer-only fields in nightly state are local evidence. There is no database migration and no AppHost, runner, or worker restart. No process changes are required on landing to master.
- Activate with a fresh supervised qualification launch after the repaired CLI is present in both the candidate checkout and its task-local supervisor copy. Existing in-flight runs stay on their pinned binaries and retain their logs and process custody. An upgraded watcher can use independently bound legacy evidence. Old supervised results without the matching wrapper proof get `UNVERIFIED`. Keep the legacy watcher available for those runs. Do not synthesize a receipt retrospectively. The scratch format adds the unverified status. Read prior follow state for the matching run/attempt as a deduplication baseline. An older CLI encountering the new scratch format should use a fresh state path.
- Expected trade-off. If a captured child settles but its final state is replaced before the wrapper's single read, the watcher has less information and reports `UNVERIFIED`. A failed observer claim or publication similarly reduces available evidence without taking ownership of qualification work. Keep reason codes visible and bounded. Prefer a verified run's authoritative TRX and process result when the observer reports a gap.
- The orchestrator owns the rc placement and activation window. Default under D-6 is to accept the diagnostic for older supervised runs. If an older supervised run must produce a successful `--follow` exit, schedule that as a separate compatibility design with a bound old-launch identifier. The retained evidence supplies no such identifier.
- Keep the native Windows startup proof on the card for the next appropriate rc run. Confirm the staged CLI's startup, the new launch evidence and the real watcher against an owned candidate. The twenty historical SourceLanding positive controls remain carried evidence obligations under the applicable later commissioning policy. This plan adds no mutant testing. Qualification policy, skip roster, release credit, supervisor/process custody, database state, and the existing rc cut are outside this redesign.
