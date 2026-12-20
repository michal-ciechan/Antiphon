# CARD-2641 plan: retire settled rc release checkouts (desktop disk growth)

Card: CARD-2641 (High/Soon, Platform Windows). Related: CARD-2639 (desktop retention, plan task 5d29813b in flight),
CARD-2401, CARD-1895 (operator decision 2026-11-16), CARD-1629 (in Review), CARD-0673.
Source of evidence: Custom 8268a7b2 report (2026-12-20), and a recheck of `C:\Antiphon\releases` on 2026-12-20.
Base: origin/master `31c2db1906b1ecd48a6a5abd5388d80739050617`.

## Round-limit repair after Review 9a3ba0cc

D-6 extends V-1 to a locked nested scoped package with its own command. Its parent
cannot authorize another package or a command installed at the wrong level.
CP-1 and CP-2 keep the same class filter and 15-minute budget for 34 cases.
CP-1 requires four refusal assertion failures and a passing mixed control.
CP-2 requires all 34 green. Native Windows evidence remains pending under D-5.

## Round 2 repair after Review 36baeee5

For D-6, CP-1 and CP-2 keep the same class filter and 15-minute budget with 30 cases.
CP-1 must expose the mixed checkout's `protected-content` refusal before the fix.
CP-2 requires all 30 cases green. V-1 adds an npm install and Vite build alongside recorded
DLL and PDB outputs. Preview selects only those two files. Windows apply must preserve the
client tree byte for byte. Seven variants add unknown, untracked or protected content to
an eligible mixed checkout and require refusal. The earlier checkpoint counts remain historical.

## Round 1 repair after Review 747d17a1

This amendment supersedes the original untracked-content assumption, D-2, and the corresponding apply,
risk and V-1 wording below. Keep the original CP-1 and CP-2 history. The repair uses the same class
filter with 22 cases on the reviewed implementation and the repaired tip. Its red run requires the
specific custody failures and its green run requires all 22 cases.

- Preview binds the effective coordination root of every owner, the exact output list and the
  contents of those files. Apply requires the preview token and repeats admission per candidate.
- Refuse unknown untracked and ignored content, protected evidence, overlapping coordination roots
  and native locks. Only ignored DLL and PDB files under a project's bin directory listed by that
  project's MSBuild FileListAbsolute can be cleaned. Pass nonempty literal file batches to
  `git clean -fx` with the marker and launcher exclusions. No directory pathspecs.
- Linux runs preview and proves refusal of destructive apply. Windows owns the native apply part of
  V-1 and V-10, the V-7 junctions and V-9 directory probe. V-7 isolates each invalid path from the
  others and checks a valid control. Follow [the operator procedure](../../release-gates.md#retiring-settled-release-checkouts-card-2641).

## Recheck: the defect still exists on master

- **Symptom 1 (release checkouts): still present, nothing retires them.** No code in the repository names
  `checkout-<run>` or removes a release checkout. The path is chosen by whoever writes the run's
  `C:\Antiphon\releases\task-<run>\launch-record.json` (`"checkoutRoot": "C:\\Antiphon\\releases\\checkout-<run>"`,
  confirmed for 13a85b7c and 10c0fae6). `NightlyRun` clones into it (`scripts/lib/Antiphon.Nightly/NightlyRun.cs:458-463`)
  and resets it with `git clean -fdx` only at the start of a run in that same checkout (`NightlyRun.cs:474`). Each run
  uses a fresh `checkout-<run>`, so that reset never happens again and the build outputs stay. On 2026-12-20 there are
  now **nine** `checkout-*` folders (`10c0fae6` and `260d5a12` were added since the report). No commit since 2026-12-18
  touches this.
- **Symptom 2 (per-task `bin-*` copies): present, but by design, and owned elsewhere.** The checkpoint row writes
  `--property:OutputPath=bin-<name>/` under the project folder (`tools/Antiphon.Checkpoints/Execution/BuildStep.cs:88-101`)
  and keeps build outputs on purpose for `--no-build` reuse (docs/testing-and-build.md, "The row retains build outputs
  and evidence"). They are removed only when the whole worktree is removed. On the desktop nothing removes finished-task
  worktrees: that is CARD-2639 (and CARD-2401). The operator parked "delete build output at task end" on 2026-11-16
  (CARD-1895: data-loss risk in deciding what is safe to delete). See D-1.

Neither part is operator-only. Part 1 gets a small command, and part 2 gets no code here.

## Ground truth

| Card assumes | Code / disk does | Consequence |
|---|---|---|
| Each rc run leaves a full checkout of about 22 GB | Yes. The launch record names `checkout-<run>`, NightlyRun clones there and builds there (`NightlyRun.cs:458-475`) | Needs a retirement step |
| "Keep `state-*`/`task-*` records" | Run evidence lives under LogRoot (`<candidate>\logs\<run-dir>`, `NightlyRun.cs:539-546`) and StateRoot (`state-<run>`), not in the checkout. The supervisor runs from a CLI copy in `task-<run>\cli` | Only the checkout itself needs to shrink. Records stay untouched |
| Retire "once its run has settled" | `QualificationSupervision.Classify` (`scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs:103-140`) already says `completed` only when `completedAt` for the bound run id is in `last-run.json` or the task's `own-last-run.json` | Reuse the existing classifier. Do not write a new "settled" rule |
| Untracked content in a release checkout is disposable | NightlyRun already runs `git clean -fdx -e /.antiphon-nightly-owned -e /.antiphon-release-owned -e /bin-launcher/` on it before every run (`NightlyRun.cs:474`) | Retirement applies the same reset as the producer, after the run instead of before a next run that never comes |
| Per-task `bin-*` should be deleted at settle | The operator rejected delete-at-task-end (CARD-1895, 2026-11-16). Whole-tree desktop retention is CARD-2639 | No task-end deletion in this card |
| "Report size per run in the qualification summary" | `summary.json` is written by NightlyRun into the run directory (`NightlyRun.cs:572`), before any retirement | Report sizes in the retire command's output instead (D-4) |

## Root cause

1. `C:\Antiphon\releases\checkout-<run>` is a producer-owned clone created per run (launch record `checkoutRoot`;
   clone at `NightlyRun.cs:458-463`). Its only cleanup is the start-of-run reset at `NightlyRun.cs:474`, which never
   runs again in a per-run checkout. No command or schedule retires it.
2. Labelled build outputs are retained by the checkpoint row on purpose, and the desktop never removes the finished
   worktree that holds them (CARD-2639).

## Decisions

- **D-1 (symptom 2): no new code. CARD-2639's desktop worktree retention owns it.** *Recommended.* Whole-tree
  retention (`git worktree remove` under the existing 48 h and no-live-holder guards) removes every `bin-*`, `obj` and
  `.antiphon\checkpoint-obj` with the tree. CARD-1629 step 1 (one stable output per worktree, in Review) cuts the number
  of copies. Rejected: (a) deleting the task's labelled outputs at settlement. The operator parked this on 2026-11-16
  (CARD-1895) because deciding what is safe to delete is a data-loss risk, and three Review rounds failed on it.
  (b) A cap of one copy per worktree. That is a new deletion authority inside live worktrees, for a gain CARD-2639 already
  delivers. Handoff: CARD-2639's plan should count `bin-*` bytes in its reclaim report.
- **D-2: retirement runs `git clean -fdx` with NightlyRun's exclusions. It does not remove the checkout folder.**
  *Recommended.* This is the producer's own reset (`NightlyRun.cs:474`), so it adds no new class of deletion. It keeps
  `.git`, tracked source and the ownership markers, and the clone can still be inspected (about 1-2 GB stays; nearly all of
  the 22 GB is build output). Rejected: (a) removing the whole `checkout-<run>` folder. That deletes a `.git`, which the
  2026-11-20 safety list protects, and is a step for the operator. (b) Deleting a fixed list of `bin`/`obj` names. That is
  more code and misses `node_modules`, `client/dist` and `TestResults`.
- **D-3: preview by default; `--apply` is the authorized housekeeping action.** *Recommended.* The command is run by a
  desktop housekeeping Custom under the 2026-11-20 policy (finished owner, at least 48 h, exact literal paths), never by a
  timer or a settlement hook. Rejected: deleting automatically when a run completes. The brief keeps deletion as a
  delegated, authorized action.
- **D-4: per-run size goes in the command's output, not in the qualification summary.** *Recommended.* Preview prints
  the bytes held per checkout and apply prints the bytes freed, from a file walk that does not follow reparse points.
  Rejected: adding sizes to `summary.json`. The run writes that file before any retirement, so it would describe a size
  the next step changes, and it touches the rc evidence schema.
- **D-5: do not refactor NightlyRun.** *Recommended.* The retire command keeps its own literal exclusion list (the same
  three `-e` entries). If the two lists ever drift, the retire command can only keep more. This leaves NightlyRun and its
  tests out of the change. Rejected: a shared constant. It would pull `NightlyScriptsTests` into scope for no safety gain.
- **D-6: keep the newest completed run's checkout, and use a minimum age of 48 h after `completedAt`.** *Recommended.*
  This matches the card's "a newer run exists" and the age the housekeeping Custom uses. `--min-age-hours` can raise the
  age but not lower it below 24. Rejected: no age bound, because restart planning still reads the run directory in the
  first hours.

## Design (one slice)

New verb `release-checkout-retire` in the scripts CLI:

```
scripts\antiphon.cmd release-checkout-retire --release-root C:\Antiphon\releases [--min-age-hours 48] [--apply]
```

Enumeration (read-only):
1. Look only at direct children of `--release-root` named exactly `^task-[0-9a-f]{8}$` that hold `launch-record.json`.
   From each record read `checkoutRoot`, `expectedSha`, and `-RunId`, `-StateRoot` and `-LogRoot` from
   `nightlyArguments`.
2. Classify each run with `QualificationSupervision.Observation(taskRoot, stateRoot, ...)` (the same code as
   `qualification-observe`; it writes nothing).
3. Group the records by their checkout path, normalized with `GetFullPath`.

A checkout is **eligible** only if all of these hold. Otherwise it is listed as `refused` with the first reason that
failed:
- `path-shape`: its leaf matches `^checkout-[0-9a-f]{8}$`, it is a direct child of the release root, its full path equals
  its `GetFullPath` form, and neither it nor the release root is a reparse point.
- `no-launch-record`: at least one launch record names it. A checkout with no known owner is never touched.
- `run-<classification>`: every record that names it classifies as `completed`.
- `too-young`: the newest `completedAt` among those records is at least `--min-age-hours` old.
- `newest-settled`: it is not the checkout of the newest completed run under this release root.
- `evidence-inside-checkout`: no record's LogRoot or StateRoot lies inside it.
- `not-producer-owned`: `.git` is a directory and `.antiphon-nightly-owned` or `.antiphon-release-owned` exists.
- `head-moved`: `git rev-parse HEAD` equals the record's `expectedSha`.
- `tracked-changes`: `git status --porcelain --untracked-files=no` is empty, which protects a repair made by hand.

Apply (`--apply` only, for each eligible checkout): re-check every guard at that moment, then run
`git -C <checkout> clean -fdx -e /.antiphon-nightly-owned -e /.antiphon-release-owned -e /bin-launcher/`. No other
command deletes anything. It prints one JSON line per checkout (`path`, `runIds`, `status`, `reason`, `bytesBefore`,
`bytesAfter`) and a summary line. Exit codes: 0 success (including when nothing is eligible), 1 a `git clean` that
failed (reported, not retried), 2 invalid arguments or an unreadable release root.

Nothing under `task-*`, `state-*`, `candidates`, logs or evidence is ever opened for writing.

### Files

| File | Change |
|---|---|
| `scripts/lib/Antiphon.Nightly/ReleaseCheckoutRetire.cs` | new: options parse, enumeration, guards, apply (host seams: `NightlyHost.RunGit`, `IFileSystem`) |
| `scripts/lib/Antiphon.Scripts/ReleaseCheckoutRetireCommand.cs` | new: verb `release-checkout-retire`, usage |
| `scripts/lib/Antiphon.Scripts/Program.cs` | register the verb (dictionary near line 97, usage near line 444) |
| `tests/Antiphon.Tests/Scripts/ReleaseCheckoutRetireTests.cs` | new: V-1..V-10, built on `QualificationWorld` (`tests/Antiphon.Tests/Scripts/QualificationTestWorld.cs:196`) with a recording fake git |
| `docs/release-gates.md` | new short section "Retiring settled release checkouts (CARD-2641)": command, guards, who runs it |
| `.claude/skills/antiphon-rc-qualification/SKILL.md` | one bullet: after a run settles and a newer run exists, dispatch a desktop housekeeping Custom to preview, then `--apply` |

### Existing tests affected

None. No migration, public DTO or route, operation label, remote script function or statement budget changes.
NightlyRun is not touched (D-5). A new CLI verb has no inventory test (grep: `qualification-observe` appears only in
its own test class). Code confirms this with `scripts/antiphon impacted-classes --range <base>..HEAD` and reports the
result.

## Verification design

Witness-first. The first commit adds `ReleaseCheckoutRetireTests` plus a stub `ReleaseCheckoutRetire.Run` that compiles
and returns 0 without doing anything. CP-1 must then fail on assertions, never on build errors or zero tests. The green
commit adds the implementation. Every case uses real directories under a temp root, fake process owners
(`QualificationWorld`) and a recording fake `RunGit` that answers `rev-parse` and `status` and records `clean`. Nothing
real is deleted beyond the temp root.

| V | Case | Red with the stub because |
|---|---|---|
| V-1 | Two completed runs, the older one 72 h old, clean, HEAD = expectedSha, marker present: preview marks the older one `eligible` and records no `clean`. `--apply` records exactly one `clean -fdx -e /.antiphon-nightly-owned -e /.antiphon-release-owned -e /bin-launcher/` in that checkout, exit 0 | stub prints nothing and records no clean |
| V-2 | The newest completed run's checkout is `refused newest-settled`, and nothing is recorded for it under `--apply` | no refusal line |
| V-3 | A run classified `running`, and one classified `unknown` (state-superseded): both checkouts `refused run-running` / `run-unknown` | no refusal line |
| V-4 | Completed 10 h ago with `--min-age-hours 48`: `refused too-young`. `--min-age-hours 12` is clamped to 24 and still refused | no refusal line, no clamp |
| V-5 | A `checkout-<8hex>` with no launch record: `refused no-launch-record`. A checkout named by two records, one still running: `refused run-running` | no refusal line |
| V-6 | Fake git reports a tracked change: `refused tracked-changes`. HEAD differs from expectedSha: `refused head-moved` | no refusal line |
| V-7 | A checkout that is a symlink/junction, a leaf `checkout-old`, and a record whose checkoutRoot is outside the release root: each `refused path-shape` | no refusal line |
| V-8 | A record whose `-LogRoot` is inside its checkout: `refused evidence-inside-checkout` | no refusal line |
| V-9 | No `.antiphon-*-owned` marker: `refused not-producer-owned` | no refusal line |
| V-10 | After `--apply` over a mixed tree, every file under `task-*`, `state-*` and `candidates` is byte-identical, and the fake git saw only `rev-parse`, `status` and `clean` (only in eligible checkouts) | stub passes the identity part but fails the "clean ran in the eligible checkout" assertion |

### Checkpoints

Lane: server2 (`--runner` omitted; the global default is server2). Platform Any: the code is portable, and the tests use
temp roots and fakes.

| CP | After | Project | Build | Filter | Expect |
|---|---|---|---|---|---|
| CP-1 | S1-red | tests/Antiphon.Tests | `tests/Antiphon.Tests -> bin-c2641/` | `/*/*/ReleaseCheckoutRetireTests/*` | RED: 10 executed, at least 9 failed on assertions (V-10 may be partly green), 0 build errors |
| CP-2 | S1-green | tests/Antiphon.Tests | `tests/Antiphon.Tests -> bin-c2641/` | `/*/*/ReleaseCheckoutRetireTests/*` | GREEN: 10 executed, 10 passed, `--min-executed 10` |

Suffix check: no other class name starts with `ReleaseCheckoutRetireTests` (grep of `tests/` and `scripts/` on
31c2db190 finds none), so the single-class filter selects only this class.

## Performance budget

Per docs/testing-and-build.md#performance-standards and docs/test-performance-standards.md:
- The class is in-process: temp directories, fake git, no process spawn and no network. Expected under 1 s per case and
  under 10 s for the class. Code records the measured class duration from CP-2's TRX, and the run total in the report.
- Shared setup: one `QualificationWorld` per test (sub-second). No expensive fixture to share.
- Timeouts: no per-test timeout beyond the class default. The CP-2 row timeout is 15 min, which covers the cold
  `Antiphon.Tests` build on server2 (about 170 s, CARD-1629 measurement) plus the run, at about 2x the measured p95 of a
  single-class row there.
- Phases recorded by the checkpoint tool: build, run. No phase is expected over 5 minutes. If one is, report it, and do
  not widen the timeout.
- The production command walks each checkout once to size it (D-4). On a 22 GB checkout that is a one-off walk of
  roughly a minute during a housekeeping run, and it is not part of any test.

## Risks

| Risk | Class | Mitigation |
|---|---|---|
| Deleting the binaries of a run that is still live | availability | the existing `completed` classifier, the newest completed checkout always kept, a 48 h minimum age, guards re-checked at apply time |
| Deleting evidence | data integrity | evidence lives under LogRoot and StateRoot, not in the checkout. `evidence-inside-checkout` refuses otherwise. V-10 shows `task-*`, `state-*` and `candidates` are untouched |
| Deleting a hand repair inside a checkout | data integrity | `tracked-changes` and `head-moved` refusals. Untracked files in a producer-owned clone are already wiped by NightlyRun's own reset |
| Following a link out of the release root | data integrity | `path-shape`: reparse-point and `GetFullPath` checks, exact leaf regex, direct child only |
| Running without authority | authorization | preview by default. `--apply` only from a housekeeping Custom under the 2026-11-20 policy |
| A `git clean` that fails partway, on a locked file | availability (minor) | the content is disposable output of a settled run. Reported as exit 1 and not retried. A later run finishes the job |
| Custody, secrets | none | the command reads no secrets and changes no ownership records |

No session that waits for input is added or changed, so the parking checklist does not apply.

## Stage split

One slice (S1): red commit (tests + stub) → CP-1 red → green commit (implementation + docs + skill bullet) → CP-2 green.
Estimated about 250 lines of production code and 350 of tests.

Out of scope: removing whole release checkouts or their `.git` (an operator decision), the desktop worktree retention
and free-space floor (CARD-2639), task-end deletion of build output (parked, CARD-1895), a stable per-worktree output
(CARD-1629), and the one-off reclaim of the nine current checkouts. After this lands, that reclaim is a desktop Custom
running this command's preview, then `--apply`.
