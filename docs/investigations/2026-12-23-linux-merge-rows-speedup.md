# Where the Linux Merge-subset rows spend their time, and what was made faster

Night of 22 to 23 December 2026. The question was the cost of the Linux rows that
`scripts/antiphon impacted-classes --merge-subset` selects (33 rows, 2,432 tests, 18 projects, about
5,613 s of group wall when the owner counted; 34 rows, 2,512 tests, 20 projects at `a6e6045a85`).

**No figure here was measured on server2.** They come from an M-series Mac: arm64 Linux containers, emulated
x64 where a test refuses arm64, or macOS itself. Server2 figures are estimates and say so.

## Where the time goes

All rows, one checkpoint run per project, warm build, arm64 container, one sample: 564.6 s wall.

| Part | Seconds |
|---|---|
| Test bodies | 575.3 |
| Test host start and discovery | 65.0 |
| Builds with nothing changed (20 runs) | 45.7 |
| Checkpoint tool start and finish (20 runs) | 19.9 |
| Checkpoint tool per row | 14.8 |
| Test host teardown | 14.6 |

Two rows overlap inside some groups, so the parts add up to more than the wall.

- Neither 5,613 s nor the 2,247 s of the Antiphon.Tests group is recorded in the repository. They look like
  sums of the measured `BUDGET wall` of each group, because groups run one after another (CARD-2648).
- Scaling the Mac by the one row with both figures (invariants, 69 s here and 395 s there) puts the 2,247 s
  at roughly 400 s of build and 1,850 s of tests. This is an estimate.
- A Merge no longer runs this set. Since CARD-2190 it runs 6 cases in 2 rows; the rc cut runs the full set.

## What made the tests slow

1. **Real waiting.** Tests sat out one-minute deadlines and queue delays on the system clock.
2. **Parsing the repository again.** Several source scans each read and parsed the same checkout.
3. **Repeating the same setup.** EF models, Roslyn references, audits and seeds were rebuilt per test.

## What is on master

Same tests and same outcomes; eight cases were added and none removed.

| Row or classes | Before | After | Change | Where |
|---|---|---|---|---|
| Checkpoints.Contracts, terminal-receipt classes | 172.6 s | about 50 s | The child's clock jumps the minute; one case keeps a real deadline | emulated x64 |
| Antiphon.Tests merge subset | 136 s | 62 s | Shared audit and queue race, batched seed, delivery and Grok rules worlds at clock speed 5, selector inputs read once | arm64 container |
| Antiphon.Tests land-2 | 68 s | 35 s | Notification cases start the next pass themselves | arm64 container |
| Antiphon.Tests invariants | 63 s | 47.5 s | One shared parsed checkout (`CheckoutSnapshot`) | arm64 container |
| Migrations | 22 s | 11 s | One EF model per migration per process | arm64 container |
| Server.Persistence | 17 s | 8.5 s | Same | arm64 container |
| Antiphon.Tests land-3 | 51 s | 43 s | One audit of the real repository | arm64 container |
| Server.PhoneHome | 16 s | 10.8 s | Queue clock at speed 5 | arm64 container |
| Resilience census | 7.6 s | 2.9 s | Each file read once | arm64 container |
| Server.SessionQueue | 8.7 s | 5.6 s | Queue clock at speed 5 | arm64 container |
| Agents.Pty invariants | 6.5 s | 4.5 s | Shared Roslyn references | arm64 container |

Two changes were not checked by breaking the code on purpose: the shared queue race and the batched seed.

## What each row protects

Without a row here, its fault would surface hours later in the Windows qualification. A Linux-only fault might
not surface at all.

| Row | What it would miss |
|---|---|
| Invariants: Antiphon.Tests, Tests.Invariants | Rosters, pins and boundaries of the checkout |
| Invariants: Agents.Pty, PtyHost, SessionRunner | Console isolation, test classification, sessions surviving a runner restart |
| Invariants: E2E, GitInProcess, Resilience, Server.Git | Windows path custody and project-split boundaries |
| Invariants: MarkdownPdf, Messaging | The fake browser missing from the solution; the NuGet publish workflow doing nothing |
| Antiphon.Tests merge subset | Queue, delivery, dispatcher and nightly regressions |
| land-1, land-2, land-3 | Lost or repeated land notifications; the land graph |
| land-4, GitInProcess, Server.Git | Wrong git reads when landing; index-lock failures |
| Checkpoints, Checkpoints.Contracts | False test receipts, unsafe deletes, lost runs |
| Migrations, Persistence, Messaging, AgentTui | Upgrades that fail or lose data; model and schema drift |
| Hosting, PhoneHome, SessionQueue | User input dropped or sent twice |
| E2E | Client and server disagreeing about the API |
| Resilience | Wrong retry and circuit behaviour |
| SessionRunner, Agents.Pty | Workspace slot custody; live-Claude lane wiring |
| ReleaseGatePlatform, RemoteScriptContract, Scripts, DispatchRecovery | Linux tests silently left out; unsafe deploy order; AppHost restart faults; dispatch database cost |

**Memory or fakes.** Clocks, parsed sources, EF models and compiler references can be shared or faked without
losing a claim, and that is what changed. Claims about the database, git and processes stay real.

**Overlaps.** Only the three `NativeLinuxPolicyWitnessTests` cases run more than once (in 4 rows). Two pairs
check nearly the same thing: `C467_V09` with `C488_ApprovalReceiptQueueKeyRequired` and
`C488_ApprovalReceiptKeyCollisionRefuses`, and `C1483_S5` with `LandNonCodeSkipInvariantTests`.

The ten classes that only touch the database (attention, refine, land receipts, runner defaults and similar) were
read one by one. All of them test SQL, concurrency or statement counts, so they stay on real PostgreSQL.

## Decided: two runs per lane (2026-12-23)

The rc cut now makes two runs per lane, `tests/Antiphon.Tests` and everything else, instead of one per project. A
strict run also writes a report per project, so a failed row voids only its own project.

The run shapes measured below let two rows overlap. The documented Merge rows were all `Serial: true`, so in a cut
they ran one at a time. Since 2026-12-23 they are not, and Linux runs two at a time. With tonight's speedups the Mac arithmetic is:

| Shape | Rows serial, as before | Two rows at a time |
|---|---|---|
| One run per project (20 runs) | about 455 s | about 330 s |
| Two runs | about 410 s | about 215 s |

These are sums of recorded row times, not new measurements. No reason for `Serial: true` is recorded in the commits
that introduced it. In two overlapping runs of all 34 rows on the unchanged tool, every row had the same counts as in
its own run.

## Overhead of the runs and tooling (2026-12-23)

Writing the reports is not the cost: finalization takes under 0.1 s. Waiting for build slots is. Over 114 retained
runs it took 20% of the wall time, and 61 of those runs waited at all.

| Fix on master | Before | After |
|---|---|---|
| A queued waiter asks again after 1 s per place in the queue, not every 15 s (checkpoint tool and `build-slot`) | Two runs sharing one slot on a private broker: 177 s | 127 and 115 s |
| Child processes of the checkpoint tool send no .NET telemetry; the test platform waited up to 3 s for it on exit | Three-row Mac run: 14.4 and 18.4 s | 11.5 and 12.7 s |

| A finished build hands its slot to its first row, once; later rows queue | One run beside two tasks that keep taking the slot: 89 and 87 s | 59 and 60 s. The other tasks waited no longer |
| Two refused connections one second apart end the slot probe, only with no address configured and off Windows | 60 s per run | 1 s |

A carried row is not checked against the broker's memory floor again, and the broker's own listing keeps the build's
label while the row runs.

Still open, small: `--no-restore` when package inputs are unchanged (about 9 s over 20 builds; it needs a check for
that), and starting the built test host directly instead of `dotnet run` (about 8 to 10 s over 34 rows).

Not recommended: one test host for all rows of a project. It saves about 15 s and loses each row's own timeout and
crash isolation. `build.slots` in a manifest is read but never used; only `--slots off` turns slots off.

## Second review (2026-12-23, evening)

A new selection had put `DispatchBaseNotificationTests` into the largest row, which then took 254 s in the arm64
container. The set is 35 rows; both groups ran side by side, two rows at a time each.

| Change | Before | After |
|---|---|---|
| `C508_IntentScanIsolation(query)` waited 90 s for a signal its own fault prevents, and ignored the timeout | Largest row alone: 254 s | 107 s, with the next line |
| `C1349_InspectionWarningsReachCaller` slept 37 s and 6 s; it now ages the stored times | | |
| Invariant rows select `/*/*.Invariants/*/*` instead of the category | `Antiphon.Tests` row alone: 38.5 and 37.8 s | 26.5 and 26.0 s |
| `Antiphon.Tests` group, all seven rows | 254 s | 169 s |
| All other projects, 28 rows | 127 s | 125 s |

Test counts and failing tests were the same before and after (the container cannot pass every x64 or Windows case). One
sample of each group. The largest row took 148 s beside other rows and 107 s alone, so load matters more than any
single class now. What is left in it is many small pieces of real work.

Looked at and left alone: `PlanCoverageBindingInvariantTests` (runs alone because of a real stall deadline), the 30 s
first start of the E2E host (a real first boot on an empty database), and the second audit of the real repository in
land-3 (its row can be selected without the invariants row).

## Decisions for the owner

Only 4 is on master. Savings are Mac figures; "estimate" means no prototype was timed. Prototypes are
local branches in the owner's checkout, not on GitHub.

| # | Change | Saving | Risk | Prototype |
|---|---|---|---|---|
| 1 | One checkpoint run for all projects, longest row first, Pty rows last | All rows 565 to 362 s | Superseded by the two-run decision above. The saving also needs the rows not to be `Serial` | None |
| 2 | Three rows at a time, on top of 1 and 3 | All rows down to 248 s | Server2 is often loaded; the Mac was idle | `--parallel 3` |
| 3 | One build for all projects | About 15 s warm, 10 s cold in the quick rows | One of about 20 builds failed on a nested PtyHost build; the prototype then builds one by one | `proposal/linux-rows-build`, `1d4dc00179` |
| 4 | Invariants filter by namespace instead of category | | Done, see the second review | |
| 5 | Run the land-graph evaluator in process, in a new net10.0 test project | 10 to 12 s of the class, estimate | Static state in the tool, a new seam | None |
| 6 | Cache the impacted-classes selector's scanned text | Up to 8 s, estimate | Product tool code | None |
| 7 | E2E snapshot hosts start on a prepared database | 20 to 12 s | No Merge row would start on an empty database any more | `proposal/linux-rows-other-projects`, `d0c88e66c5` |
| 8 | Read the impacted-classes census in parallel | 79 to 73 s before the last round | Product tool code | `proposal/linux-rows-antiphon-tests`, `c416c78fa6` |
| 9 | Start the real-repository audit with its class | land-3 45 to 40 s | A child process beside the serial lane for about 8 s | `proposal/linux-rows-land-graph-audit`, `4222984366` |
| 10 | Injectable clock in `CapabilityRefusalBackoff` and the provider-dialog retry | About 7 s, estimate | Product code | None |
| 11 | Parse the sources of a coverage pass in parallel | 19 to 15.5 s | Product tool code, no fault check | `proposal/linux-rows-other-projects`, `c548a2648c` |
| 12 | Write only the host's native files | 22.2 to 6.6 GB of output, little time | Five tests pin the shared build files | `proposal/linux-rows-build`, `6c3487dfc2` |

Not recommended: taking the layering guard off the serial lane, although a prototype exists.

Switching analyzers on and off in one worktree recompiles everything (47 s instead of 8 s with nothing edited), so
the rc cut should keep one setting per worktree.

## Problems found, not fixed

- `CheckpointTrackedBaselineBuildContractTests` leaves compiler servers on the shared socket. Once, later builds were
  much slower; the link is likely, not proven.
- `src/Antiphon.HostCleanup` hard-codes x64 file-open flags, so checkpoint receipts cannot be proven on arm64 Linux.

## Not measured

Server2, build-slot waits, and the whole Checkpoints.Contracts row on x64. The next rc cut on server2 gives the real
before and after: compare its group walls with the 5,613 s total.
