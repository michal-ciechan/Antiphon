# Testing and build operations

The FailedFirst conservation fixture deliberately creates directories named
`dispatch-schedule.json` to exercise best-effort diagnostic writes. Its caught
`dispatch-schedule-write-failed` warnings are expected, including Windows access
denials from `File.Replace`; inspect the final exception/assertions for exit 1.
Its function-only release-gate import must initialize the fixture and gate timing
counters used by those helpers. `ImportedAuthorityFixtureInitializesTiming` runs
the real authority conservation checks independently of the full replay.

CARD-1210: `ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes`
checks the active repository-wide `*.sh text eol=lf` rule and Git's effective attributes for
every tracked shell script; `Shell_scripts_have_no_carriage_returns` checks raw working bytes
and a scratch `core.autocrlf=true` checkout of the three previously affected fixtures.
For an existing clean Windows checkout, run
`git restore --source=HEAD --worktree -- scripts/fixtures/*.sh`, and if clean tracked working
files still contain CRLF, remove only those working files and restore them from HEAD again
(leave index entries intact), then rerun the byte test, which also exercises this restore path.

The shared C487 PowerShell fixture completion clears read-only attributes on files under its
owned results root before the outer ScriptHarnessProcess joins and deletes that tree. It skips
reparse points, including a linked root, and leaves deletion to the outer owner. This includes
bare Git repositories that are absent from a fixture's checkout registry. Fault hooks that
delete a loose Git object during assertions clear that object's attributes at the fault cut.
The C578 fixture also uses its unique Fx.OutputPath for cancellation runs, so a prior completed
case cannot supply their build output. The forced-Windows witness is `C487ReadOnlyCleanupWitnessTests`, in process
over the C# twin of that cleanup (`NightlyFixture.ClearOwnedReadOnly`). The Windows C1050 and C1210 audits
launch the declaring test DLL with `dotnet exec` and record the executable and argument list in
`child.json`. They require no adjacent apphost. Checkpoint credit requires verified build provenance
for that DLL and the matching source stamp.

CARD-1022 release A: the five PTY assembly guards clear inherited `ANTIPHON_PTY_BACKEND`;
the isolated default is ModernConPty on Windows (both staged files required) and UnixPty
elsewhere. A native Windows qualification with missing prerequisites fails. Explicit legacy
fixtures are retained for release B and excluded from A's nine-row checkpoint manifest.
Typed/paste parity peers explicitly use modern and choose unwrapped/wrapped encoding through
the shared helper; changing the backend alone does not preserve a typed-input experiment.

C1022 backend-launch teardown retains native handles for the test-owned host, child and
OpenConsole before requesting stop. It joins those handles even after an assertion or stop
failure; deletion requires confirmed exit and successful ownership cleanup. Unresolved cleanup
retains the directory and reports PID, process name and elapsed wait, preserving the original
failure. After that join, a Windows-shaped access denial on the staged host directory is retried
for 75 seconds (native rerun e960ffeb saw the staged Antiphon.Agents.Pty.dll released about one
minute after the denied delete, with no process whose image was under that directory). Backoff
is 250ms doubling through 32s. Each denial names the holder: a Linux /proc fd or map, or on
Windows the Restart Manager owner plus a loaded module of the test process. A hold that outlasts
the budget fails with that holder and keeps the original body or stop exception as the first
aggregate inner. `Cleanup_joins_owned_child_even_when_body_or_stop_fails` covers owned-exit joins.
`Cleanup_retries_staged_hold_for_five_seconds_then_deletes` and
`Cleanup_names_holder_and_preserves_original_when_staged_file_stays_open` cover the five-second
and permanent holds. These witnesses do not replace the Windows ConPTY run.

CARD-1049: `AmServiceDeployReadinessTests` uses native loopback and real curl on
Windows. It runs the `deploy-am-service` command in process (unit 50 of the
[remaining-ps1 plan](superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md); no pwsh
child) and only the verification script the command sends runs, under Git's sh; its red
baseline is that script with the retry swapped for the pre-retry single curl. The other
deploy cases are `DeployAmServiceTests` (Unit). The held, non-listening fixture admits raw curl 7/28 on Windows (7 on
Linux); accepted stalls remain exact 28 and HTTP 503 remains exact 22. Its
timeout-then-ready case distinguishes accepted requests from delayed refusal.
Git sh/sleep/cygpath are discovered in one installation's `usr/bin` from supplied
PATH/Git locations, and only child PATH includes them. Curl is resolved first on
the original PATH. Missing Git tools fail; do not edit machine PATH or use WSL.
Every git.exe/sh.exe on the supplied PATH is a discovery root (CARD-1060).
An incomplete earlier installation, such as Grok's bundled Git missing sleep.exe/cygpath.exe, is skipped and named with its missing files in the refusal message.
Run the [plan's exact native lane rows](superpowers/plans/2026-10-04-card-1049-windows-readiness-retry-plan.md#checkpoints)
through the checkpoint tool; the production readiness deadlines/retries are unchanged.


CARD-1613: the rc Linux-only Windows exclusions are pinned `[NativeLinuxOnly]` markers
witnessed by reflection in each of the four suites (`NativeLinuxPolicyWitnessTests`).
`scripts/lib/linux-only-gate-witness.cs` is retired. `ReleaseGatePlatformTests.LinuxOnlyWindowsExclusionPolicy`
derives its census (`LinuxOnlyCensus`) from the shipped rows and the source markers
(CARD-1686) and checks the census gaps. The native child is
`tests/Antiphon.NativeLinuxPolicy.Probe`, built for `NativeLinuxPolicyExecutionTests`.

CARD-0849: the C1192 driver's deadline/go witness projects generated `/fixture` paths
into its private filesystem model and fakes only the `dotnet` restore boundary. It
requires no user/mount namespace, bind mounts or `pivot_root` under WSL. The
`C849_Driver_deadline_witness_does_not_require_mount_namespaces` regression refuses
those tools and checks both the intact deadline and the existing m7 control.
The group INT witness also records whether its handler returns: ordinary refusal
or EXIT cleanup after an interrupted poll cannot satisfy the m6 control. Complete
CID/lease/volume cleanup and the existing accepted exit codes remain required.
`C849_Signal_during_exit_finishes_custody_cleanup` holds ordinary EXIT after both
probe CIDs publish, then delivers TERM or group INT; the actual finalizer must
remove every admitted volume before the handler exits 143/130. Readiness files
fix the ordering. Its 10-second synchronization guards are provisional, about
2x the six loaded full-witness p95 of 5.14 seconds measured by Debug fc629ae4;
the existing production deadlines and custody assertions remain unchanged.

## Performance standards

[Test performance standards](test-performance-standards.md) owns the standing engineering rules.
Any selection, row, batch or run expected or observed over 30 minutes triggers a Debug task with
its timing evidence; retrying alone is insufficient. Per-test/per-row timeouts are about 2x
measured p95 (40 seconds gets at most approximately two minutes). Longer allowances need a
recorded measurement, justification and card. Preserve historical costs and failures.

### Plan format: Performance budget

Every Plan includes `## Performance budget`, even when TestDesign follows separately. State:

- Exact test selection and app/category batches, project graph/downstream coverage, expected
  per-test/row/batch/run duration and measurement source (SHA, host/platform, load, sample and p95).
- Phase budgets for container start/readiness, data preparation, host startup, migrations,
  snapshot/restore/clone, test body and teardown; build and admission/slot wait reported separately.
- Once-per-run/assembly/session setup ownership, per-test isolation and any fresh-start witness.
- Child process starts per test in setup, product code and teardown, including launcher
  children, with the expected cost on Windows as well as Linux.
- The fake-clock seam for each product deadline a test exercises, or how the work fits that
  deadline on the slowest supported host.
- Recording artifact location, per-test/group membership and external-call spans/bounds.
- Every timeout set, its approximately 2x measured-p95 derivation, and card/justification for an
  exception or provisional sample. Reference the Debug task for any duration over 30 minutes.

For no-test plans state that fact and why. TestDesign refines the budget and checkpoint costs
from measurements; this section does not add checkpoint columns or alter receipt schemas.

### Review performance checklist

For each new or changed test or fixture, answer the [R11 Review questions](test-performance-standards.md#review)
against the diff and the Plan budget. Check [R10](test-performance-standards.md#r10-cheap-seams)
alongside setup and timing.

- The budget counts process starts per test across setup, product code and teardown, including
  helpers and launchers. It accounts for Windows costs even when measurements come from Linux.
- Assertions check intent or outcome and allow equivalent implementations. Flag dependencies
  on exact command text or counts.
- Real CLI tests live in a separate CLI contract project and share assertions with the
  in-process implementation. Any real CLI process elsewhere has a stated justification.
- Host speed cannot decide pass or fail. Each product deadline has a fake clock or evidence
  that the work fits on the slowest supported host.
- Expensive AppHost/web-host/container/migration/seed setup is shared once per run/assembly/session;
  per-test isolation uses snapshots/templates/clones/transactions, with explicit startup-test exceptions.
- Test and row timeouts track about 2x measured p95; longer limits and provisional samples carry
  evidence, justification and a card. Cost rows use measurements rather than guesses.
- Per-test duration, exact group/category membership, phase breakdown and individually bounded
  external-call timing are recorded; unknown/remainder and slot wait stay explicit.
- App categories and downstream dependency selection preserve coverage; any over-30-minute
  selection/batch/run has a Debug task and timing evidence. Pending instrumentation stays pending.

Current checkpoint importer defaults described below (including the 15-minute floor and 3x
estimate multiplier) are not the R5 policy: explicit measured budgets or documented exceptions
are required until tooling is updated. CARD-1720 refuses an explicit total below the derivation
(`checkpoint-total-below-derived`) unless an override reason is given. This documentation does not
change those defaults, live qualification, release gate credit or production timeouts.

<a id="review-test-quality-checklist"></a>
### Review test-quality checklist (CARD-1809)

Apply the [threat model](project-context.md#threat-model-operator-decision-2026-11-29) and treat read-side isolation findings between signed-in users as notes.

Apply [KEEP IT SIMPLE (KISS)](orchestration-loop.md#standing-operating-rules). Flag tests that
require redundant checks against outside writers to owned paths. Never require a recheck or
a positive control for that unsupported race.

Operator direction 2026-11-09: the rc run 231f573c test-quality failures become Review checks,
not new code guards or selector rows. These are CARD-1809 R1-R5, separate from the R-numbered
rules in [test performance standards](test-performance-standards.md); why-missed notes are
`docs/investigations/2026-11-09-why-missed-{pty-host-fixture,process-spawn-limit,pre-dispatch-failure-delivery,transcript-prompt-stamp-migration}.md`.
For each new or changed test in the reviewed range, Review checks and cites:

- **R1 Poll covers every assertion.** A test that polls a file, screen or queue and then asserts:
  its done-predicate covers every assertion after it, so the wait ends on the LAST record asserted,
  never the first record of a multi-record turn. Compare sibling tests of the same class.
  Cite: the predicate and the last record asserted (rc group 4, `Card1277PtyHostFixtureTests`).
- **R2 Generated text is line-ending neutral.** An exact-text assertion on generated text (EF
  migration SQL, script output, any `StringBuilder.AppendLine` or `Environment.NewLine` product)
  does not hard-code `\n` or `\r\n`; it uses `Environment.NewLine` or `ReplaceLineEndings`.
  Linux-only Review and checkpoints cannot see this. Cite: the neutral assertion, or a Windows-lane
  owed note the Review asks for (rc group 96, `Card1773TranscriptPromptStampMigrationTests`).
- **R3 Every caller of a changed terminal state.** A change to a service's terminal-state semantics
  (for example Canceled becomes final) names and runs every test class that reaches that service
  through any caller: `git grep` the service and its state enum in `tests/**`, not only the
  name-prefix family. Cite: the Review selection lists the callers it checked (rc group 71,
  `PreDispatchFailureDeliveryTests`).
- **R4 Limiter change runs the limiter census.** A change that adds a test class carrying a
  `ParallelLimiter` attribute, or touches the limiter types, runs `ProcessSpawnLimitTests` in the
  Review selection. Cite: its counts (rc group 2). Keep this check until CARD-1807 lands.
- **R5 A repeated passes-alone red gets a Debug card.** A red that passes alone, seen twice for the
  same method in review or merge reports, is not a load flake to move past: the reviewer files or
  links a Debug card. Cite: the card and both reports (C1759, `RemoteWorkspacePreparerTests` cancel,
  C467_V18 HttpListener bind).

A breach of R1-R4 is a Review defect (Where/Failure/Why/Fix) under the
[Review rounds](orchestration-loop.md#review-rounds) limits. The `stage-review` bundle reaches this
checklist through its `#performance-standards` pointer: the bundle is at its size cap.

**Data-loss repairs (CARD-2507).** When a repair adds or widens a preservation heuristic,
Code (including Custom repairs) must run the proposed rule on the loss case and all four inputs
below. Run the actual decision logic in read-only mode or on disposable copies.

- Use the locked client `npm ci` tree, including Ajv's `lib/refs/` where present.
- Inspect native `dotnet build` output from a project using MVC.Testing such as
  `tests/Antiphon.Tests`. Record the actual reference folder. Non-Windows builds default
  to `compilation-references`.
- Use an existing custom `OutputPath` tree under `bin-<label>/` from before 2026-12-25, or a copy of one.
  [New ones are refused](#build-slots-card-0589), and a checkpoint label never made one.
- Check all tracked `.csproj` stems and containing directory names at the candidate SHA
  using the proposed rule's matching semantics.

Report the tested SHA. For each input, record its provenance, how many items you examined
and how many matched falsely.
Protected data must survive and ordinary output must remain removable without quarantine.
Empty inputs or synthetic names alone leave verification incomplete. Review checks Code's
results against the named witness. Review and Merge use that evidence without replay.

## Run both server test projects

Use `scripts/antiphon test-server` for an ad hoc run of `Antiphon.Tests` followed
by `Antiphon.Agents.Pty.Tests`. Each project builds into its default output and
then runs with `--no-build`. Each build and each test host takes its own build
slot. Keep separate `test-server`, checkpoint and direct invocations of the pair
from overlapping on the same host. The sequence applies within one invocation.

Omit both filters to select both full suites. For a focused run, pass a quoted
TUnit filter for each project.

```sh
scripts/antiphon test-server --server-filter '/*/*/AgentTaskPipelineStatusTests/*' --pty-filter '/*/*/PtyInputEncodingTests/*'
```

In PowerShell, use the generated `scripts\antiphon.exe` for filters containing
`|`. On a fresh checkout, run `scripts/antiphon test-server --help` first to
bootstrap the launcher without a pipe in its arguments.

The command clears inherited headed opt-ins in both test hosts. Pass `--headed`
to make Claude headed tests eligible under their existing gates. Codex headed
tests use their separate opt-in path. The assemblies still own the `Headed`
group and process limiters. Process settings such as `TUNIT_MAX_PARALLEL_TESTS`
continue to apply.

The command reports the project, phase and exit code for each failure. If a build
fails, its test host is skipped and the other project still gets an attempt.
Each phase joins its process tree and confirms release of any granted lease.
An unconfirmed grant or cleanup stops the sequence and returns 1 with a phase
diagnostic. The command budgets five seconds for process cleanup and ten more
for lease release, renewal shutdown and scratch cleanup.
With confirmed cleanup, the shell receives the first nonzero phase code,
including 4 on slot timeout, or 0 when both projects succeed. Cancellation
returns 130 after confirmed cleanup. Check
`$?` in a POSIX shell or `$LASTEXITCODE` in PowerShell immediately after the
command. `--help` returns 0 and invalid arguments return 2.

## Run the Linux-only tests and the Integration lane (CARD-2810)

The Windows rc leaves out the tests that only Linux can run. `scripts/antiphon test-linux`
runs them on a Linux host and says at the end whether everything that had to run did run.
It starts only when somebody starts it: no schedule, rc or nightly run uses it.

```sh
scripts/antiphon test-linux --only linux-only   # start here: the tests the Windows rc cannot run
scripts/antiphon test-linux                     # those and every Integration test
scripts/antiphon test-linux --resume <run folder>
scripts/antiphon test-linux --take-costs <run folder or its class-costs.json>   # runs nothing
```

The Linux-only tests took 72 minutes in three to four lanes when they were run by hand once
(902 methods). The time of the full default is unknown until it has run once.
A run with `--only` or `--suites` says so in its verdict: only a plain `GREEN` is all of them.

It needs a clean checkout, a normal user (as root several tests skip or prove nothing) and
that user's access to the Docker socket. It refuses with exit 2 and says what is missing. To
keep it running without a terminal, start it with `setsid`; it refuses `nohup`, because
test hosts inherit the ignored SIGHUP and a stop test then fails.

- **List:** the compiled tests of the policy's `rc` suites. Owed are the Linux-only tests and
  every `Integration` test, without the profile's other exclusions. Linux-only is a method in a
  `"platform": "windows"` exclusion row of `tests/test-execution-policy.json`, with a compiled
  `[NativeLinuxOnly]`, or with an accepted Windows platform skip in
  `tests/expected-platform-skips.json`. A plain `[LinuxOnly]` is only a property for filters: its
  test runs on Windows too. `LinuxOnlyCensus` asks for a row for every `[NativeLinuxOnly]`. While
  it is red, a marked method without a row still runs here, and the summary names it as a red.
  A Linux-only test without a row, marker or skip entry is not known to this command. What is left
  out is in the summary with its reason and number: the browser tests (`e2e`), other
  exclusions, and the suites outside `rc` with their Linux-only tests by name. `--plan` builds,
  prints the groups, runs nothing and ends with 3; its run folder can be resumed.
- **Run:** one build of the solution, then groups of about 15 minutes by the class costs, in
  four lanes (`--lanes`), each group in its own build slot: more lanes than the runner has
  slots wait for each other. The listings before the groups take no slot. A group is stopped
  after 30 minutes and the others go on; the wait for its slot does not count. One method that
  is planned over 30 minutes gets twice its plan, and the summary names it under "Over 30
  minutes". `--suites` names suites, `--no-docker` skips the socket check, and `--no-slot` is
  for a host without a runner.
- **Second tries:** when every group has run, each test that is red or has no result runs once
  more, alone and one after the other. Green then: it is under "Red once, then green" with its
  first message, and the run is `UNSTABLE`, never `GREEN`. A real race in the product looks the
  same; file a card. Red again: red. All second tries together get 60 minutes of test time,
  without their waits for a slot. With more than 25 such tests there are none: then something
  is broken. A skip, a host that ends badly or a changed checkout gets no second try.
- **Red:** a failed test, a listed test or case without a result, a skip that
  `tests/expected-platform-skips.json` does not explain, a policy row that names no compiled
  test, an assembly without a test, a checkout that changed or moved during the run, and a host
  that ends badly without a failed test. A skip by `NativeWindowsGate` or `[WindowsOnly]`
  counts as explained, but not for a Linux-only test: that one runs nowhere, so it is red. Any
  other "requires Windows" skip is only text, so it is red. The known ones (41 on 2026-12-28)
  stay red until the first full run has shown the rest; then they all get a readable marker
  together, not policy rows one by one.
- **Summary:** `summary.md` and `summary.json` in `logs/linux-tests/<time>-<sha>`: reds first,
  then skips by reason, times per group, the slowest classes and the SHA. Classes without a
  price are marked.
- **Class costs:** `class-costs.json` in the run folder has the measured times of each class
  whose tests all passed, at the latest alone. A run never changes the checkout. `--take-costs`
  merges them into `scripts/lib/linux-class-costs.json`; commit that file. It refuses to
  replace newer times by older ones. Only this command plans with it, and it uses the Windows
  price for a class without a Linux one. The Windows nightly and rc read only
  `nightly-class-costs.json`, so Linux times cannot change their plan. The
  merge-subset plan reads that same file. An `observed-bound` row that also
  carries `mergeWallSeconds` is priced from that complete-class wall; `seconds`
  stays the per-case launch bound.
- **Exit codes:** 0 green, 1 red, 2 refused or usage, 3 it did not run completely, 5 nothing
  stayed red but a test was green only in its second try. 5 is not 0, so `test-linux && ...`
  stops; it is not 1, so a script can allow it by its number; 4 stays the build slot wrapper's
  "no slot". The folder says "not complete" from the start until the comparison is made. Exit 3
  can hide known reds: the summary lists them too.
- **Stop:** Ctrl+C, SIGTERM and a closed connection end the test hosts and their processes,
  release the slots and write the summary. After `kill -9` the hosts end too, and the runner
  reaps the leases. Test databases go about ten seconds later: Ryuk is on for these hosts.
- **Resume:** `--resume` runs only what has no result and sums up all parts together. Each
  group's results are on disk when it ends, after a look at the checkout. A group that Ctrl+C
  or SIGTERM stopped keeps its finished methods. After `kill -9` nobody looked, so the group
  that ran then keeps only its failures and runs again. A red does not run again with the
  groups; it gets its second try if it had none. A test that already had its time without a
  result is `UNSTABLE` when it is green in a later part. A changed checkout stays red: that
  needs a new run. It is refused for another SHA, a changed checkout, another `--only` or
  `--suites`, or another list, and says which differs. Another host is allowed, and the summary
  says so. It builds again, which is quick when the outputs are current. The run folder is in
  the checkout, so it goes when the worktree is removed.

## External tools: fakes and contract suites (owner direction 2026-12-04)

Herdr and the Codex CLI are external tools. They are slow to run for real and rarely change, while our code
that uses them changes daily. So their tests come in two separate tiers:

1. **Our-side tests run against a fake.** A test of our own code that talks to Herdr or Codex (placement,
   delivery, adoption, the database, the dispatcher) uses `FakeHerdrServer` or FakeCodex
   (`tests/Antiphon.FakeCodex`). It stays in the main suites, needs no installed tool, and runs on every change.
   Do not move such a class to an opt-in suite because it is slow or needs the database harness. Switch it to
   the fake instead.
2. **Contract suites check the tool itself.** One suite per tool tests only how the tool behaves, in the ways our
   code depends on: wire shapes, error codes, event replay, composer and launch behaviour. It does not test
   our system. Every row runs the same body twice, against the real tool and against its fake, so a green real
   run also proves the fake is faithful. These suites are opt-in and run rarely: on every tool upgrade, before
   the new version reaches a runner, and whenever a fake-only test looks wrong. A red real row means the fake
   models a tool that no longer exists. Fix the fake first, then whatever our code assumed. Never change the
   row to match.

Neither tier replaces the other. A behaviour our code relies on belongs in the contract suite, so the fake
cannot drift from the real tool unnoticed. A test of our logic belongs on the fake. A real-only class, such as a
real model turn or a real CLI canary, stays opt-in beside its contract suite. Keep these few: each one needs a
reason a fake cannot model.

| Tool | Fake | Contract suite | Opt-in for the real rows | How to run |
|---|---|---|---|---|
| Herdr | `FakeHerdrServer` | `HerdrContractTests`, `HerdrWireContractTests` (`tests/Antiphon.Herdr.Tests`) | `ANTIPHON_HEADED_TESTS=1` and stock herdr installed, or `ANTIPHON_HERDR_EXE` for a candidate | [herdr-sessions.md, Contract tests](herdr-sessions.md#contract-tests) |
| Codex | FakeCodex (`fakecodex`) | `CodexContractTests`, `CodexComposerContractTests` (`tests/Antiphon.Agents.Codex.Tests`) | `ANTIPHON_REAL_CLI_STUB_TESTS=1` and codex installed, or `ANTIPHON_CODEX_EXE` | [agent-kinds.md, Codex contract tests](agent-kinds.md#codex-contract-tests) |

Without the opt-in, the real rows skip and the fake rows still run. How the work was carved up is in the
[Herdr/Codex extraction plan](superpowers/plans/2026-12-02-herdr-codex-extraction.md) (rows 17a, 17b and 18).

<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #18

- **TUnit tests**: Use `dotnet run --project tests/<ProjectName>`, not `dotnet test`. Filter by `--treenode-filter`. **A plan's verify step names the test class(es) the change touched** — `--treenode-filter "/*/*/AttentionServiceTests/*"` — not a namespace. The namespace-wide form (`/*/Antiphon.Tests.Application/*/*`) is for a genuinely cross-cutting change, or for chunking a full `Antiphon.Tests` run into foreground-sized windows (Gotcha #74 has the full-run timing); it is not the default for one service plus its own test file. CARD-0239 is the evidence: a one-service AttentionService change was verified with the 2349-test Application filter (~26 minutes), which surfaced 66 pre-existing CARD-0297 failures that then had to be triaged for nothing — the class filter would have been seconds (CARD-0307). Gotcha #74's full-suite quiet phase is a fact about the full run; it does not license namespace-wide verify on a narrow card. Headed tests need `ANTIPHON_HEADED_TESTS=1` and must be in `[NotInParallel("Headed")]` group. `ClaudeTrustPromptCanaryTests` is the canary that must be re-run whenever Claude's trust dialog changes: `$env:ANTIPHON_HEADED_TESTS='1'; dotnet run --project tests/Antiphon.Agents.Pty.Tests -- --treenode-filter "/*/*/ClaudeTrustPromptCanaryTests/*"` (CARD-0390 §4.4: `j` then Enter on modern ConPTY; inbox conhost does not deliver the Select binding). Process-spawning tests run on one of three lanes. Classes whose only children are `git`, run in repositories the fixture owns, carry `[ParallelLimiter<GitProcessSpawnLimit>]`. That lane is `Clamp(ProcessorCount / 2, 2, 4)` wide, and `ANTIPHON_TEST_GIT_SPAWN_LIMIT` (range 1-8) overrides it. `1` serialises the git lane for bisecting a suspected flake, but the lanes still run beside each other, so it does not restore the pre-CARD-1421 order (CARD-1421). A method joins `[ParallelLimiter<ScriptModelSpawnLimit>]` only when all its children are bash, node, pwsh, jq, git or coreutils running on paths under a root the fixture created for that case, with no port bound, no test-process environment or directory change, and no child with the shared checkout as its working directory that writes there. No file written in the test process may be exec'd on that lane: a concurrent spawn holds a forked copy of the write handle until its own exec, and the exec then fails with ETXTBSY, so such methods create executables with `FixtureExecutable` (CARD-1984 review B-1; `ScriptModelSpawnLaneTests.Wide_lane_methods_write_no_executable_in_process`). Classify by what is spawned, never by name (CARD-1984). Its width reads `ANTIPHON_TEST_SCRIPT_MODEL_SPAWN_LIMIT` (1-8, clamped) first; otherwise Windows is 1; otherwise `Clamp(ANTIPHON_BUILD_SLOT_MAXCPUCOUNT, 1, 6)` when that value parses; otherwise `Clamp(ProcessorCount / 4, 2, 6)`. The value is read once at type initialisation. `1` serialises this lane for bisecting, and it still runs beside the strict lane. A repository invariant (namespace `Antiphon.Tests.Invariants`, `[Category("RepositoryInvariant")]`) whose children only read carries `[ParallelLimiter<RepositoryReaderSpawnLimit>]`. The children it may start are read-only git verbs in the shared checkout, a `--list-tests` listing whose capture and results stay in a root the test owns, and a Linux shell working under its own `mktemp` folder. None of them may write the checkout, its build outputs, its git index or a fixed path under it. That lane is `Clamp(ProcessorCount / 4, 2, 4)` wide, and `ANTIPHON_TEST_REPOSITORY_READER_SPAWN_LIMIT` (1-8) overrides it. On the strict lane these readers took about 113 s of the rc cut's 139 s `tests/Antiphon.Tests` invariant row (laptop, 2026-12-24). `ProcessSpawnLimitTests.Repository_reader_lane_holds_only_repository_invariants` keeps the lane to that namespace and category. Every other spawner (pty, pwsh probe, cmd, dotnet worker, fakeclaude/fakegrok, web host, session runtime) carries `[ParallelLimiter<ProcessSpawnLimit>]`, so at most one runs at a time per assembly (CARD-0050 S5). One exception: the Codex CLI observation classes (`CodexCliObservationTests`, `CodexCliObservationGapTests`), the C1213 world tests in `DelegateBranchDeliveryTests` (queued-branch and old-runner) and the C1065 park-release worlds in `BlockedTaskParkReleaseTests` hold one strict slot and run their independent worlds (own schema, repository, origin and in-process host or fake wire; git is their only child) side by side inside it through `Worlds.InParallelAsync`, `Clamp(ProcessorCount / 2, 1, 4)` at once; `ANTIPHON_TEST_CODEX_CLI_WORLDS` (1-4, clamped; the legacy `ANTIPHON_TEST_C1029_WORLDS` is read when it is unset) overrides that, and `1` runs them one at a time. A class that mixes git with any other child, including one reached through a partial-class sibling file or a helper, takes the strict limiter. So does a class that runs git in the real checkout (except a read-only repository invariant on the reader lane), or one whose assertions read the host-wide git process census (`AgentTaskLandIndexLockTests`). Classify by what is spawned, never by name. `ScriptHarnessProcess` is one such helper: it starts a pwsh (or C# harness) root, and `ProcessSpawnLimitTests.Git_lane_classes_do_not_reach_the_pwsh_backed_link_helpers` fails any git-lane class whose compiled type reaches it (CARD-1421 repair). `DirectoryLink.TryCreate` starts nothing: it makes the Windows junction in process (unit 35 of the 2026-11-22 plan). These limiters are assembly-local and are not shared across test projects. A new class that starts a child must take one of them. The `ProcessSpawnLimitTests` roster tests (strict, git, and script-model) are floors, not censuses: a new limiter class need not be listed, a known spawner must stay listed, and no class may carry two of these limiters. Do not co-schedule `Antiphon.Tests` and `Antiphon.Agents.Pty.Tests`: the in-process lane cannot cap the other exe, and even `--maximum-parallel-tests 2` on `Antiphon.Tests` still left FakeClaude rotating under a concurrent pair. Run the two projects one after the other.

### Preserved Gotcha #19

- **Client vitest suite: run it via `scripts/antiphon test-client`, and NEVER read a Bash pipeline's exit code as the verdict** (CARD-0069). In Bash, `npm test 2>&1 | tail -50` reports **tail's** exit code — always 0 — which is exactly how a merge reported "Exit code 0" over six failing tests; vitest itself propagates exit 1 correctly in every direct invocation (measured 2026-08-19). The command tees full output to `logs/client-tests.log` and prints an unmissable `CLIENT TESTS EXIT CODE: n` line that survives any output capping. The suite has ONE test budget — `testTimeout: 20_000` in `client/vite.config.ts` — replacing 14 per-file `vi.setConfig` overrides; do not add per-file timeout overrides (that is how the .NET flake cast became furniture), and a test that needs more than the global budget is a test to make cheaper, not a deadline to widen. A failing client test is only "flaky" after an isolation re-run (`scripts/antiphon test-client <File>`) actually passes — say which re-run you did when reporting it. See `docs/superpowers/plans/2026-08-19-card-0069-client-flake-cast-plan.md` for the measured evidence. **The filter really does pass through** (`scripts/antiphon test-client attentionVisuals.test` runs one file; a warm run measured 16.8 s on 2026-10-21) — since CARD-0307 it runs `node client/node_modules/vitest/vitest.mjs run <args>`, each argument one argv entry, never `npx vitest`. On Windows `npx` is the installer's `npx.ps1`, which rebuilds argv from the SOURCE TEXT of the calling line, so the literal `@args` reached Node and every scoped run silently became the whole 5–7 minute suite (that is most of why CARD-0239's execute ran 61 minutes against a 25-minute estimate). Do not start `npx vitest` there (`ClientTests` in `scripts/lib/Antiphon.Nightly/ClientChecks.cs`); `TestClientFilterTests` pins it, and a scoped run that takes minutes is the bug back. `test-client` runs the `typecheck-client` gate before Vitest: `tsc -p` on each client project with `--noEmit --incremental` and a `tsBuildInfoFile` under `client/node_modules/.tmp`. The up-to-date decision is that file's content hash, not the input mtime (measured 9.2 s warm on 2026-10-21). A source diagnostic is exit 2. A nonzero typecheck skips Vitest. A direct typecheck outside the checkpoint tool goes through `scripts/build-slot.ps1`. `--typecheck-project <tsconfig>` and `--lint-path <file>` forward to those gates and are not vitest filters. It then runs the `lint-client` gate (`eslint . --max-warnings 0 --cache --cache-strategy content`, cache file `client/node_modules/.tmp/eslintcache`) after that typecheck and before Vitest (measured 65.0 s cold, ~2.5 s warm). The cache key is file content, so a same-size edit with a restored mtime still fails the gate. A nonzero lint skips Vitest. A direct lint outside the checkpoint tool goes through `scripts/build-slot.ps1`. When `vitest`, `tsc`, or `eslint` is missing, `test-client` runs one `npm ci` for all three, holding `logs/client-npm-ci.lock` so a second invocation waits instead of installing beside it. The nightly's client chunk runs the same command (`dotnet exec <cli> test-client --repo-root <clone> --json-result-path <file>`); `scripts/test-client.ps1` is only the thin launcher `scripts/c590-remote.sh` still runs by path.

### Preserved Gotcha #20

- **An E2E browser run builds its own page when `client/dist` is missing or stale.** `UsePrebuiltFrontend = true` serves `client/dist` when it is current: its `index.html` is not older than any file in `client/src` (tests and stories aside), `client/public`, `index.html`, `package.json`, `package-lock.json`, `vite.config.ts`, `postcss.config.cjs`, an `.env*` file or a `tsconfig`. Otherwise `ClientPage` (`tests/Antiphon.E2E/Fixtures/ClientPage.cs`) runs `npm run build` into a new folder under `client/node_modules/.tmp/e2e-page/` and serves that; a later run reuses it only when the content of those files (and `NODE_ENV` and `VITE_REVIEW_API`) is exactly the same. The time rule for `client/dist` cannot see a deleted file or one put back with its old time; delete `client/dist` after such a change.
  - It never writes `client/dist`: the AppHost may be serving it, a qualification run may have recorded it, and Windows cannot replace a folder whose files are open. A folder is served only with its `.built` file, which lists the inputs and follows a successful build, so a killed build is never served. A run holds the folder's `.use` file open while it serves it; a build removes only folders that nobody holds and that were last used more than a day ago.
  - An input saved during the build starts it once more; after a second time the run fails and names the file.
  - It is resolved once per test process, before the runner, the database and the browser start. One run per checkout builds at a time; a second one waits and uses the same page. Waiting for the slot and the lock and building share 4 minutes, one less than TUnit's limit for a hook; a failed or stopped build fails the tests with the end of its output.
  - It needs Node.js and a `client/node_modules` that matches `package-lock.json`. It never installs them: the failure names the command, `npm --prefix "<checkout>/client" ci`. With a `client/node_modules` that links to another checkout it does not build either; `npm run build` your own `client/dist` there.
  - `ANTIPHON_E2E_PAGE_BUILD=never` forbids the build, so that only a current `client/dist` is served. Nightly and rc runs set it for the e2e suite, because they build and record `client/dist` themselves.
  - With `ANTIPHON_TEST_TRACE_DIR` set (nightly and rc runs set it), the spans `client-page freshness`, `client-page slot`, `client-page lock` and `client-page build` record where the time went, waits apart from the build. Every test's `notes.log` names the folder it served.
- **Native Land delivery protocol waits use progress evidence** (CARD-0550). A protocol-bound wait has a 60-second quiet deadline that renews while `protocol-git-*.json` records grow, with a 600-second absolute cap. Its `wait-*.json` record names the evidence, elapsed time, before/after git counts, and whether it renewed. A timeout says `quiet 60s after <elapsed>s; progress <count>`; a stalled protocol still fails after 60 quiet seconds. Scan-count and clock waits keep their plain deadlines.
  Native receipt timeouts also name the awaited kind, task/caller/request/notification identities,
  the last completed Git record, and bounded request/operation/notification/queue/transcript metadata.
  `receipt-timeout-<identity>.txt` under the fixture evidence root retains the diagnostic before teardown.
  Server, child and isolated-runner log paths include timestamp/level tails with fixed categories;
  payloads, Git arguments, raw errors and credentials are omitted. Producer-state collection has a
  separate five-second diagnostic bound. A Git count is completed commands, not a delivery verdict:
  verification, build-slot admission and native delivery can be silent between Git records.
  The C488/C467 polling witness selects attention by task, request and kind because the feed
  collapses Outcome/Aged receipts to the newest notice. Missing or duplicate matches fail
  immediately with ID/kind-only sequence metadata and the same bounded producer diagnostics,
  persisted as `polling-attention-<request>.txt`; no receipt eligibility or wait budget changes.
  The C459 busy-caller queued-outcome wait uses the same protocol-git heartbeat and the same
  60-second quiet window and 600-second cap. A plain wait ignored completed Git commands and
  could fail while the land was still moving. A silent land still fails one quiet window after
  the last Git record. Its timeout keeps the original exception and records the recipient hold
  and release files, the awaited condition, the last Git record and the safe log tail in
  `queued-outcome-<task>.txt`.

### Preserved Gotcha #21

- **Diagnosing a failing E2E test: read `tests/Antiphon.E2E/TestOutput/Logs/<TestName>/`, not stdout.** Wire a test up with `TestDiagnostics.For(context.Metadata.TestName)` in `[Before(Test)]`, set `_appFixture.DiagnosticsDirectory`, call `_diagnostics.Attach(page)` after `NewPageAsync()` and `await _diagnostics.CompleteAsync(page, passed)` in the `finally`. You get `antiphon-<date>.log` (that test's server log alone), `browser.log` (console + page errors + failed requests + 4xx/5xx responses), `page.html` (DOM at the moment of failure) and `notes.log`. Setting `DiagnosticsDirectory` also turns the server's console sink down to Warning (`Serilog:ConsoleMinimumLevel`) so the assertion isn't buried under ~1500 lines of the run's own log. `TestOutput/` is gitignored; screenshots stay under `TestOutput/Screenshots/<TestName>/`.

### Preserved Gotcha #24

- **Integration tests share one Postgres — never assert on a global count.** `TestDbFixture` starts ONE `postgres:16-alpine` testcontainer per assembly run (`antiphon_test`) and every test in `Antiphon.Tests` shares it — it is not the dev database on 17280, but it is just as shared. `[NotInParallel("X")]` only serialises tests in the *same* group, so other groups are writing rows throughout. An assertion over an unscoped query (`supervisor.TickAsync().ShouldBe(1)`, `channels.ShouldHaveSingleItem()`, `.ShouldBeEmpty()`) silently also asserts "no other test has data right now" and fails at random. Scope every assertion to the row the test made (`s.AgentId == agent.Id`, `c.ExternalId == h.ChatId`); use `ShouldBeGreaterThanOrEqualTo` where the count is a sweep total. Three separate "flaky" tests were this. **A test that drives a global sweep needs `[NotInParallel]` with NO group key** — `AgentSupervisionTests` had a key, which serialised it only against itself while other suites' supervisors ticked concurrently; scoping the assertions was not enough on its own.

### Preserved Gotcha #26

On a high-core server2 runner, the combined CARD-0691 attention/census checkpoint
exhausted PostgreSQL's connections during isolated-database cleanup (53300); a
fleet-wide query-count test also observed other fixtures changing between reads.
Run that selection with `TUNIT_MAX_PARALLEL_TESTS=1` when using `run-checkpoint.ps1`.
This preserves the exact class filter and executed roster. It is a test-process
environment setting, not a production database or runner change.

- **A test host that boots the real `Program` launches the check interpreter on the PRODUCTION session-runner unless told not to — and nothing ever kills it** (CARD-0204, measured 2026-08-25: 190 of 201 live `Antiphon.PtyHost.exe` had no `AgentSessions` row, ~4 GB resident, oldest 12 days). `WebApplicationFactory<Program>` runs every hosted service on top of the real `server/appsettings.json`, so `AgentTaskCheckHostedService` → `CheckInterpreterProvisioner.EnsureAsync` provisions the AlwaysOn `antiphon-check-interpreter` in `C:\logs\antiphon\check-interpreter` and starts it AT ONCE through `SessionRunner:BaseUrl` = 17204; with `AntiphonWebAppFactory`'s `test-raw` definition that is a detached pty-host holding an interactive `cmd.exe`, whose 24 h linger clock never starts because the child never exits, while the session row lives in the throwaway test schema. One `HealthEndpointTests` run reproduced it. The diagnose seat (CARD-0352) and output-distiller seat (CARD-0330) are the same leak on a second and third AlwaysOn slug. `ProductionRunnerGuard` (`[Before(Assembly)]`) now sets `SessionRunner__BaseUrl=http://127.0.0.1:1`, `Delegation__CheckInterpreterEnabled=false`, `Delegation__DiagnoseEnabled=false`, and `Delegation__OutputDistillerEnabled=false` for every `Program` boot in `Antiphon.Tests`, and `AntiphonWebAppFactory` additionally swaps `ISessionRunnerClient` for `RefusingSessionRunnerClient` (a launch is a loud exception, recorded). **A new test host that boots `Program` outside this assembly must do the same, or start its own runner the way `Antiphon.E2E`'s `IsolatedSessionRunner` does (CARD-0102).** The reconciler will never reap these (`unclaimed never implies kill`, CARD-0056); `scripts\antiphon.cmd reap-orphaned-pty-hosts` (`scripts/antiphon reap-orphaned-pty-hosts` on sh; dry run by default, `--execute` to kill, `--limit N` for the oldest N) is the operator's census-and-reap, and it kills only a host with no DB row AND a recognised test-launch shape AND a banner-only ansi log AND a live child matching that shape, through the runner's kill endpoint.

### Preserved Gotcha #30

CARD-0691 R2's Windows host work is a separate rollout from the R3 attention feed.
Until R2 lands, the following teardown contract is planned, not a shipped guarantee:
test runtimes set `SessionRunner:PtyHostExitWithOwner=true`; the leak sweep derives its
root matcher from `TestSessionLogRoot.KnownPrefixes`; and
`PtyHostTestSettingsGuardTests.every_linger_override_in_tests_also_exits_with_owner`
guards new runtime fixtures. The linger clock starts at child exit; a live child never
expires from linger alone. R2's opt-in owner watch supplies the test-time bound, while
production retains restart/re-adoption with the default `PtyHostExitWithOwner=false`.

- **Building while daemons run**: the always-on session-runner (and dev server) lock the `bin/` outputs of the checkout they run from. A task worktree is not that checkout: build there in its native default output with no custom output (CARD-1629, see [Build slots](#build-slots-card-0589)). A daemon's own checkout is built by its restart, or in another worktree; a custom output is refused (operator, 2026-12-25). Older builds left `bin-<name>/` folders in about 12 project directories each, gitignored by `bin-*/`: a directory name or age alone does not authorize deletion, and `cleanup-build-junk.ps1` requires producer creation records (see below). Non-git process-spawning tests share a 1-wide `ProcessSpawnLimit` lane (CARD-0050 S5; the Codex CLI observation worlds run up to four at once inside their slot, see TUnit tests above); git-only tests share a 2-4-wide `GitProcessSpawnLimit` lane (CARD-1421). A failure on either lane is a real defect unless it also fails at the base commit (stash and re-run).

- **Restoring a mutation-test source backup with `Copy-Item` preserves its old modification time** (CARD-0412 D4). An incremental build can then reuse the mutated DLL even though the source diff is restored. Update the restored file's `LastWriteTime` or explicitly rebuild, and verify the test output contains the freshly built DLL before treating the restored-green run as evidence.

### Preserved Gotcha #31

- **A build directory whose name ends in a SPACE breaks the ENTIRE build, with an error that names the wrong thing** (live miss 2026-08-10). Symptom, on projects you did not touch:

  ```
  error MSB3552: Resource file "**/*.resx" cannot be found.
  ```

  The repo contains **zero** `.resx` files, so the message is pure misdirection. Mechanism: `Directory.Build.props` excludes `bin-profile*/**` from the default item globs; MSBuild enumerates the match, Win32 path normalization strips the trailing space, the path fails to resolve, the glob crawl aborts, and `**/*.resx` survives as an unexpanded literal — which is what MSB3552 actually reports. It fires only on *leaf* projects that have no clean `bin-profile` sibling (it was `Antiphon.PtyHost.Protocol` and `Antiphon.SessionRunner.Contracts`); everything downstream is skipped, so the two named projects look arbitrary and unrelated to your change. **It is not the `--property:OutputPath=` flag** — it reproduces on a plain `dotnet build <leafproject>`, which is the quickest way to confirm you are looking at this and not at your own edit. `.gitignore`'s `bin-*/` hides these from `git status`, so they accumulate invisibly. Find them:

  ```powershell
  Get-ChildItem C:\src\Antiphon -Recurse -Depth 2 -Directory | Where-Object { $_.Name -match '\s$' }
  ```

  Normal path APIs cannot open them (`Rename-Item` reports "does not exist"), so delete via the `\\?\` prefix: `[System.IO.Directory]::Delete("\\?\C:\src\Antiphon\src\<Project>\bin-profile ", $true)`.

### Preserved Gotcha #73

- **A test harness that registers a frozen-clock `TimeProvider` for the whole server graph hangs the test process forever, at ~0 CPU, on whichever run wins a race** (CARD-0222; `docs/investigations/2026-08-28-card-0222-antiphon-tests-hang.md`): `SessionMessageQueueService` has six poll loops of the shape `deadline = UtcNow() + N; while (…) await Task.Delay(poll, _timeProvider, ct)`. A private `MutableTimeProvider` whose `GetUtcNow()` moves only on `Advance()` — but which inherits the base `CreateTimer`, so the delays run in REAL time — makes the deadline unreachable once the loop is entered, and it is entered whenever the runtime already holds `LastSequence` for the session. `HerdrAlwaysOnChannelParityTests` hung 4/4 on both arms (dumpasync leaf `SettlePostEvidenceAsync → Task+DelayPromise`), and `AgentSupervisionTests` carries the same provider. Rule: a fake clock handed to the queue must be an **offset over the real clock** (`GetUtcNow() => DateTimeOffset.UtcNow + _offset`), a `FakeTimeProvider` with `AutoAdvanceAmount`, or a `ScaledTimeProvider`, which keeps real timers at a fixed multiple; `BridgeQueueHarness.HarnessOptions.ClockSpeed`. Never a frozen instant. Diagnose any "test process alive, no CPU, no output" with `dotnet-dump collect -p <pid>` then `dotnet-dump analyze <dmp> -c dumpasync` — thread stacks show nothing for an async wedge; the chain names the method and the await.

### Preserved Gotcha #74

- **Do not treat 3,893 tests / ~25.5 minutes as a current full-suite duration.** That figure is CARD-0110's 2026-09-03 re-measure (after S2 migrate-once and CARD-0238 connection-exhaustion fix; was ~28 min on 2026-08-29). A newer 2026-09-10 profile discovered **7,072** cases; a clean Unit selection of **1,992** took 70.29s outer wall (1,988 pass, three fail, one skip); a **492-case** broad slice took **94m 23.46s** raw (491 pass, one fail). The 91m 35.3s "adjusted" broad figure substitutes one clean case for a diagnostic pause — arithmetic, not a clean rerun — and shared-host interference affected that sample. A current full-suite wall time was **not** measured. The old 35-minute observation threshold is **not** a kill deadline. TUnit still runs global `[NotInParallel]` last, and `--output Normal` prints nothing for passing tests, so a long quiet stretch is not a hang. Use `--output Detailed` or `scripts\antiphon.cmd run-tests-watched --exe <bin-x>/Antiphon.Tests.exe --detailed` (a stall watchdog: when stdout stops growing and CPU stays idle it records the process tree, `pg_stat_activity`, `dotnet-stack report` and `dotnet-dump collect` under `logs/watched/` before it kills the tree and exits 124). Postgres `53300`/`53200` exhaustion is fixed (CARD-0238). **The local foreground loop is Unit plus named affected integration classes**, not the full assembly (CARD-0475 S5): `--treenode-filter "/*/*/*/*[Category=Unit]"` — a category predicate works; it is not an OR.

### Preserved Gotcha #75

- **A `dotnet build` that sits for 20+ minutes at near-zero CPU is probably reading `obj/…/*.FileListAbsolute.txt`, not hung** (CARD-0222, same doc): every `--property:OutputPath=bin-<name>/` build (refused since 2026-12-25) shared the project's one `obj/` and appended to that ledger, `IncrementalClean` reads/filters/rewrites it on every build and prunes only entries under the CURRENT `OutDir`, so it grew to 228 MB / 770,706 lines for `Antiphon.SessionRunner` and 97 MB for `Antiphon.Tests` (nested `bin-X\bin-Y\…` trees from before CARD-0110's exclude). Measured: 157 s of a 181 s Tests build in `ReadLinesFromFile`+`FindUnderPath`; full graph 21m31s → 1m28s after a reset. `Directory.Build.targets` now deletes a ledger over 2 MB (`AntiphonCleanFileMaxBytes`, `0` to disable) with a warning naming the card. The tell from outside: the outer `dotnet` process has ~1 s of CPU, one MSBuild node ticks at ~10 % of a core in `FindUnderPath` (`dotnet-stack report -p <node>`), and no `Antiphon.Tests.exe` has been spawned yet — there is never a `testhost.exe` under the Microsoft.Testing.Platform runner.
<!-- CARD-0254 preserved source ends -->

## CARD-0459 worktree residue

Ordinary Code/Review builds in the worktree's native default output, runs the named
classes in `docs/superpowers/plans/2026-09-19-card-0459-worktree-cleanup-plan.md`.
`WorktreeResidueScriptTests` covers the operator command (`scripts\antiphon.cmd worktree-residue`). `WorktreeResidue:Execute` stays
false in shipped config. Do not treat `PruneStaleAsync` or a shorter TTL as cleanup authority.
CARD-0452 ignored-content policy is unchanged; residue tests must not add a production override.

CARD-0664 (consumer-slot release) builds to `bin-c664-a/`, `bin-c664-b1/` and `bin-c664-b2/` and
runs the plan's Checkpoints over `WorkspaceReservationLivenessTests` (Unit), `WorktreeRetirementRaceTests`,
`TaskWorktreeRetirementTests`, `WorktreeResidueSweepTests`, `WorktreeResidueRecoveryTests`,
`AgentTaskSettlementRaceTests`, `AgentTaskLandRequestTests`, `AgentTaskLandRefusedRetryTests`,
`SessionGenerationExitTests` and `AgentAttachHerdrTests`
(`docs/superpowers/plans/2026-09-24-card-0664-consumer-slot-release-plan.md`). New `C664_*` tests
age a `Launch` row by writing `CreatedAt`; they never shorten `LaunchGraceMinutes` or switch the
journal to a fake clock. CARD-0801 replaces the historical Linux fake-listener hang with a native
Unix socket listener and a five-second, tokenless readiness deadline. Terminal bind/accept faults
complete every readiness waiter; disposal settles pre-start waits. The exact execution closure is
the eight server classes (110 results) and 24 SessionRunner classes (497 results) in
[`2026-09-30-card-0801-cross-platform-fake-herdr-plan.md`](superpowers/plans/2026-09-30-card-0801-cross-platform-fake-herdr-plan.md).
Run that plan's literal class filters on both Linux and Windows. The original CARD-0801 split decision
gated 48 named Linux results: CP-6 skips 8 for CARD-0863, CP-7 skips 1 for CARD-0871,
CP-9 skips 23 for CARD-0864, CP-10 skips 14 (13 for CARD-0865 and one for CARD-0878),
and CP-11 skips 2 for CARD-0866. The other 599 CP-2–CP-13
results execute on Linux with zero failures; Windows retains all 647 results with zero skips.
CARD-0878 restores the Claude PtyHost missing-target case on Linux, including the runner snapshot check.
`AgentAttachHerdrTests` belongs in the Linux filter. CP-1 covers the original 24 focused cases;
CP-2 covers 39 focused listener and transport results plus the linked classification guard.
Use the plan's separate Windows W-1
at the final Linux-tested SHA; a Linux pass does not prove the Windows named-pipe branch.

## Fast lane (CARD-0110 / CARD-0475 S5)

CARD-0590's Linux image, roster, and session-created stack are in [docker-stack.md](docker-stack.md). Those checkpoints are ordinary Docker evidence. They do not run SourceLanding Mutation. Since CARD-0604 the server2 runner owns a **nested** Docker daemon of its own, so Testcontainers works there unmodified (the mapped port and the test process share one network namespace); `scripts/antiphon verify-card0604-dind-runner --image <tag>` (Windows: `scripts\antiphon.cmd verify-card0604-dind-runner`) is the local harness that proves that image on Docker Desktop before server2 ever sees it.

CARD-0700's 2026-09-25 server2 run reproduced 20 card-file integration failures on
unchanged production code (baseline parent `fbdc3c6e66c7e35d01260cb64f49a404809b55a6`).
CARD-0713 tracks four Git-hook fault cases in `CardFileGitFailureAcceptanceTests`
(hooks lack executable permission), six junction cases in `CardFilePrivacyGitTests`
and `CardFilePrivacyPathTests`, and ten `CardFilePrivacyScriptTests` cases displaying
remote Windows paths through a nonexistent local `C:` drive. This is separate
from CARD-0681's Unit-lane portability work. See the
[measured baseline and checkpoint report](investigations/2026-09-25-card-0700-cached-board-lookups.md).

### Default Code/Review recipe

The [2026-11-30 standing rule](orchestration-loop.md#standing-operating-rules) defines current Code and Review scope: build, then run only the new or changed test classes that directly cover the change, with no guard batches. The previous Final recipe and guard counts below document historical briefs and receipts.

`Antiphon.Tests` uses TUnit reflection discovery. On 1.44 (not re-measured on 1.95.10) its assembly scan rejected any
assembly whose full location contains the case-sensitive substring `ref` or
`runtimes`. Keep checkpoint output names and their parent paths free of those
substrings (for example, `bin-c0824-s2-a/`). CARD-0824 run
`20261105-222447-3643` built successfully into `bin-c0824-ref2-a/` but selected no
assemblies and crashed discovery with `SemaphoreSlim maxCount=0`, before writing
TRX. This is a startup failure, never a passing zero-test row. Change the ignored
manifest's output name while retaining its filters, budgets and source binding.

Build once in the worktree's native default output (no custom output; CARD-1629). Per-task Final runs the plan's closed checkpoint rows, the touched and named classes, the batched guards (policy sweep, mechanical contract, TaskPlatformGuidanceTests, layering rows), evidence-diff, merge-tree, and the red/green plus mutant evidence. The whole Unit lane is owned by the nightly backstop and the rc qualification run, not by per-task Final; a failure there gets a Debug task under the rc run-group repair loop. Execute named affected integration classes together where the pinned TUnit OR syntax allows. Inspect a **fresh TRX** for each intended class/method and nonzero counts. `--list-tests` is not execution evidence on this runner. Do not combine UID and tree selectors. Unit and named integrations may be separate invocations of the same built output; do not invent unverified mixed category/class filter syntax. Combined class-filter syntax lives in [Combined class filters (CARD-0403)](#combined-class-filters-card-0403).

Resolve repository invariant checkpoint rows with `scripts/antiphon impacted-classes --repository-invariants --json` at the expected commit. It emits the same invariant rows the Merge selector uses, one namespace filter `/*/*.Invariants/*/*` per owning project when the entire category is admitted (the selector refuses an invariant class outside that namespace). A project with policy exclusions uses the resolver’s narrower rows. Run the admitted project rows through the checkpoint tool and record native obligations from `windowsFilters` on the named platform. The category includes source and metadata guards such as the Unit-xor-Integration census, Git fixture cleanup and historical checkpoint selection. Preserve other named policy, mechanical contract and platform behavior rows that the brief requires. Keep the broad Unit lane on the nightly and rc runs.

A repository invariant reads tracked files and runs on every Merge. The server-free file scanners (cleanup rules, policy, command and documentation pins) compile in `tests/Antiphon.Tests.Invariants` (suite `invariants`), so their row needs neither the Antiphon.Tests build nor PostgreSQL (CARD-2082 follow-up). Invariants that need server types, the server-tier support library, Antiphon.Tests helpers or sibling test classes, or Antiphon.Tests' own build output stay in Antiphon.Tests with the same namespace and category. A check that reads other test projects' compiled assemblies (their TUnit discovery with expanded arguments, or the attributes of their types) goes in `tests/Antiphon.Tests.AssemblyCensus` (suite `assembly-census`). That project builds every project it lists, Antiphon.Tests among them, and reads each assembly in its own output folder; a listed project that is not built fails the check by name. Antiphon.Tests references and stages no other test project (`AntiphonTestsProjectReferenceGuardTests`), so an edit in a split project does not rebuild with it. The classification, lane-category and guard-union classes named below also stay there. Migration and model checks are not invariants. Their outcome depends only on `server/Migrations/**`, `server/Infrastructure/Data/**` and `server/Domain/**`. They are ordinary `Antiphon.Server.Persistence.Tests` classes in the `Antiphon.Tests.Migrations` namespace, `AppDbContextModelTests` among them. The `persistence-model-checks` row of `tests/impacted-classes.json` names all twelve and selects them when those paths change. `AppDbContextModelTests` also left the fixed Merge subset.

An invariant that reads many checkout files reads them through `CheckoutText` (`tests/Antiphon.Tests.Support.Scripts/TestHelpers/CheckoutText.cs`). It reads each file once per test host, 16 at a time on threads of its own, and shares the text with every later caller. On Windows the first open of a file after a Defender signature update or a fresh copy waits about 15-20 ms for a scan. Guards that read all of `server/` one file at a time, in the same order, queued behind the same scan: cold, four of them took 61 s each, against 3-7 s warm (laptop, 2026-12-24). `CheckoutText.ForEach` and `ReadAll(paths, keep: false)` read the same way but keep nothing, for a walk that runs once in a long-lived host (`Antiphon.Tests`) over more text than it should hold. `CheckoutSnapshot.ParseAll` reads through it. A test that writes a file and reads it back reads it directly.

CARD-2071 binds each historical checkpoint class operand to a test declaration or an exact retirement in `tests/checkpoint-retired-selections.json` by plan path, row ID and operand. Repair affected executable selectors after a move. A stale retirement fails the checkpoint class audit. Use new discovery and TRX identities to verify expanded arguments and linked owners.

The six-class Antiphon.Tests subset is TestClassificationPolicyTests, TestClassificationGuardTests, SlowTestRegistryMergeTests, SlowTestTripwireTests, NativeLinuxPolicyWitnessTests and TestLaneCategoryGuardTests. The six-class Antiphon.Tests subset is 53 results. Do not describe that subset as 78. 78 is the nine-class Antiphon.Tests union of that subset plus MechanicalPcContractTests, TaskPlatformGuidanceTests and C1729LayeringGuardTests. A brief names the subset it ran and quotes that subset's count (CARD-1827).

The brief/verification section must list coverage-to-class and end with the `### Checkpoints` table (below). Code and Review report the filters they ran and the actual expanded counts. Unit-only is insufficient for native delivery, landing, leases or persistence. A broad namespace/full-assembly exception names the affected cross-cutting invariant, the classes that cannot be bounded, and the expected cost **before** the run; missing rationale is a Review defect. CI/nightly keep the broad run. Per-PC Mutation stays method-scoped. Do not silently edit `LandVerifyFilter` or the production verifier as part of a documentation policy change.

Example (directory names are examples — use a fresh empty results directory per invocation). `/*/*/*/*[Category=Unit]` is the nightly and rc definition of the Unit lane, not a per-task Final command:

```powershell
dotnet build tests/Antiphon.Tests -p:UseAppHost=false --nologo
dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -- --treenode-filter '/*/*/(TouchedClassA*)|(TouchedClassB*)/*' --report-trx --report-trx-filename named.trx --results-directory .antiphon/c475-named
dotnet build tests/Antiphon.Server.LandProtocol.Tests -p:UseAppHost=false --nologo
dotnet run --project tests/Antiphon.Server.LandProtocol.Tests --no-build -p:UseAppHost=false -- --treenode-filter '/*/*/(AgentTaskLandAdmissionControlledTests*)|(AgentTaskLandBoundaryControlledTests*)|(AgentTaskLandConcurrencyControlledTests*)/*' --report-trx --report-trx-filename controlled.trx --results-directory .antiphon/c475-controlled
```

### Impacted classes (CARD-1782)

Use the lookup for impact analysis only. Under the [2026-11-30 standing rule](orchestration-loop.md#standing-operating-rules) Code, Review and Merge do not run its rows; rc qualification covers them.

`scripts/antiphon impacted-classes` (the `antiphon-scripts` command; `scripts\antiphon.cmd impacted-classes` on Windows) reads `tests/impacted-classes.json` and names the test classes a high-blast-radius diff puts at risk. The command is read-only. It keeps no cache, so maximum staleness is zero. Code and Review Final scope includes the impacted-classes rows whose globs match `git diff --name-only base..HEAD`. A Merge batch appends the union for the whole batch diff. There is no merge-stage bundle; run the same command on that range:

```sh
scripts/antiphon impacted-classes --range <base>..<tip> --json
```

On Windows, `scripts\antiphon.cmd impacted-classes --range <base>..<tip> --json` (pass SHAs or `HEAD~n`: cmd.exe drops `^`). `--path a,b` takes repository-relative paths, comma separated, and `--file-list <file>` one path per line.

The fixed high-radius subset and the repository invariant rows run on every Merge, including when no impacted row matches. Resolve it with `scripts/antiphon impacted-classes --merge-subset`. With `--range` (or `--path`/`--file-list`), `--merge-subset` unions the fixed subset with every row the batch diff selects, and each `filters` entry carries the `id` of its CHECKPOINT row, so the Merge executes the table instead of only resolving it (CARD-1801). The [Merge process](orchestration-loop.md#merge-process) names the classes, one TUnit CHECKPOINT row per `filters` entry, the Windows lane, and the rc-cut gate.

A malformed table exits 1 and names the row. That includes a root that is not an object, a schema other than 1, an unknown property, a kind with no id, a kind with no globs or added, a kind with no classes, methods, or derive, a methods entry that is not Class/Method, a class that does not end in Tests, a `windows` value other than the string `required` or `only`, an `added.removed` that is not true or false, and a named class that is absent from tests/. `--range` cannot be combined with `--path` or `--file-list` (exit 2).

The JSON object carries `kinds`, `classes`, `files`, one `treenodeFilter` per project in `filters`, and `windowsFilters`. Whole classes use `/*/*/(ClassA*)|(ClassB*)/*`. Method rows use `/*/*/Class/(MethodA*)|(MethodB*)`. A whole class wins when another row would have selected only some of its methods. Under `--merge-subset`, a project row that would name more than four land classes (a class name containing `Land`, which `import` counts) puts them, four at a time in ordinal order, in their own rows instead (CARD-1801 D-1), so no Merge row draws the land-row warning, and the fixed land classes fill the first of those rows. The non-merge output never splits: each project keeps its whole selection in one `filters` row, and the top-level `treenodeFilter` (the printed `treenodeFilter=` line) names every whole class the diff selects in `Antiphon.Tests` (method rows stay their own `filters` rows), which is what a Code or Review stage runs for its diff (R2-D-1); the land-row warning stays advisory there.

Downgrade callers are not stored in the table. When the migration row matches, the selector scans `tests/**/*.cs` for `MigrateAsync(<target>)`, `IMigrator`, `MigrationDatabase`, and `.Down(`. This migrations row is the downgrade selector the Code and Review bundles name. The scan is broad, so `AgentTuiSecretMigratorTests` is included with that row. Timing labels match `tests/Shared/TestTiming.cs`, or a `tests/**` diff that adds `BeginPhase(` or `BeginFixturePhase(`. A test edit that adds neither literal does not select that row. Remote deploy checks and the statement-budget checks stay method-scoped.

The 2026-11-08 why-missed notes (`docs/investigations/2026-11-08-why-missed-*.md`) each proposed a row; CARD-1801 added them. The migrations row also names the downgrade callers those notes found, so a fixture repair that stops matching a derive pattern still leaves the class selected. A kind with `"windows": "required"` (server image-push credentials, the server2 repository mirror script, the CARD-1761 runner read poll, the C0824 slot transport world, and the land-graph land refresh) also lands in `windowsFilters`, printed as `windowsFilter=<project> <treenodeFilter>`. The Linux row of that filter still runs, but it cannot see those Windows causes, so a Code, Review or Merge report lists each `windowsFilters` entry as owed on the native Windows lane, never as passed. A kind with `"windows": "only"` lands in `windowsFilters` only and is omitted from the Linux `filters`. The `linux-only-policy` row matches `tests/test-execution-policy.json` and any `tests/**` diff line that adds or removes `[NativeLinuxOnly(` (`"removed": true`), and selects the A5 pair `ReleaseGatePlatformTests` `LinuxOnlyWindowsExclusionPolicy` and `C1686_LinuxOnlyCensus`.

The card named `scripts/lib/*.sh`, `server/Infrastructure/Data/**Snapshot**`, `server/**/*Routes*.cs`, and `server/**/Dispatch*/**`. Each of those globs matches no tracked file, and the audit fails a glob that matches nothing, so the table cannot store them. The paths that exist today are: migrations `server/Migrations/**` (the model snapshot lives there), `server/Infrastructure/Data/AppDbContext.cs`, and `server/Infrastructure/Data/**/*Model.cs`; contracts `server/**/Dtos/**`, `server/**/*Endpoints*.cs`, `client/src/api/**`, and `server/Migrations/**` (CARD-2016: a migration or model-snapshot edit runs ContractSnapshotTests; the glob sits on the contracts row, not the migrations row, so a shared test-helper edit the migrations row also globs does not run the E2E snapshots); remote scripts `scripts/c590-remote.sh` and `scripts/*.sh`; statement budgets `server/**/WorkspaceReservationJournal.cs` and `server/**/*Dispatch*.cs`.

#### Release-uncapped selection (continuous master to rc flow, gap 2)

The pre-land output caps a hub path: `tests/derived-impact-index.json` keeps its 25 most specific reader classes as edges, and `owed` names the rest without running them. Each capped row also stores the whole remainder as `cappedPaths[].owedClasses` (ordinal). For a qualification, `scripts/antiphon impacted-classes (--range <a>..<b> | --path a,b | --file-list <file>) --release-uncapped --json` returns the complete selection. It holds the pre-land selection plus every owed class, routed through the index lanes as a derived class would be. The pre-land output is unchanged.

The object has `mode: "release-uncapped"`, `schema: 1`, `complete`, `incompleteReasons`, `kinds`, `skippedByCap`, `owed` (each `path`, `count`, `listed`, `classes`), `filters` and `windowsFilters` (uncapped), and `classes`. Each entry of `classes` is one class in one project: `class`, `project`, `assembly`, `lanes` (`portable`, `windows`), `scope` (`class` or `methods`, with `methods`), `owedOnly`, and `reasons`. Each reason has `why` (`table`, `table-added-literal`, `declared`, `derived`, `owed`, `solution-added-project` or `skip-roster`), the changed `path`, and the table `kind`. `summary` counts classes, entries and owed-only classes per project.

`complete` is false when an index row lists no owed classes (`owed-classes-unlisted:<path>`, an index older than this field) or an allowlisted path derives nothing (`allowlisted:<path>`, such as `Directory.Build.props`). The release selector also marks changes to `.csproj`, `.props`, `.targets` and `global.json` incomplete (`build-input:<path>`). A guard that reads a build input cannot establish the full set of suites it changes. Any unplaced path (`unmapped:<path>`) makes the range incomplete even when other paths select classes. Incomplete Impact runs every suite whole.

A cleanup rule can select guards for every C# test file. To narrow a changed test source to individual classes, the release selector also checks the declarations against the compiling projects. A helper, assembly hook or removed file selects every group in each compiling suite. The optional `wholeSuites` array carries these suite IDs to dispatch. Release ranges read both paths of a rename. If the project inventory or the pinned execution policy cannot establish all consumers, including for a shared support library, the selection is incomplete and every suite runs.

`Antiphon.sln` is diff-aware (task 90a1d815, `scripts/lib/Antiphon.Nightly/SolutionImpact.cs`). With a two-ended `--range` (`a..b`, or `a...b` from the merge base) the selector parses the solution at both ends. A change that only adds projects (their `Project` blocks, their `ProjectConfigurationPlatforms` rows and their `NestedProjects` rows) keeps `complete` true (rule `sln-projects-added`): it adds every `*Tests` class declared under an added project's directory (reason `solution-added-project`), and the hand-table rows that glob `Antiphon.sln` keep selecting their guard classes. Every other change stays whole, and its reason is `allowlisted:Antiphon.sln;<rule>`: `sln-project-removed:<name>`, `sln-project-moved:<name>`, `sln-project-renamed:<name>`, `sln-project-guid-changed:<name>`, `sln-project-type-changed:<name>`, `sln-project-section-changed:<name>`, `sln-project-configuration-changed:<row>`, `sln-nesting-changed:<row>`, `sln-configuration-changed:SolutionConfigurationPlatforms`, `sln-property-changed:<section>` (a changed, added or removed solution-level section), `sln-header-changed`, `sln-unparseable:<old|new>:<what>` (fail closed), `sln-unreadable:<old|new>`, `sln-no-range` (`--path`, `--file-list`) or `sln-range-unsupported`. When the range changes the solution the object also carries `solution` (`path`, `whole`, `rule`, `added` with each project's `name` and `path`). The pre-land output is unchanged: it still lists `Antiphon.sln` in `skippedByCap` and selects nothing from it. `tests/expected-platform-skips.json` is diff-aware in the same mode: each roster entry (`platform`, `test`, `reasonPrefix`, `reasonClass`) that the range adds, removes or changes selects its declared class whole (reason `skip-roster`), so a restart runs, rather than carries, a chunk whose skip verdict the range repaired. An end that git cannot show counts as an empty roster, and without a two-ended range every class the current roster names is selected. The pre-land output does not apply this rule. The command does not map classes to rc chunks (`summary.rcChunks.mapped` is false). That mapping belongs to the impact-mode qualification (gap 3). `--release-uncapped` requires `--json` and refuses `--merge-subset`, `--audit`, `--repository-invariants` and `--release-evidence` (exit 2).

#### Restart planner (continuous rc run)

When master moves past a live run's pin, stop the run after its chunk and plan the recut with `scripts/antiphon qualification-plan-restart (--stopped-run-directory <run log dir> | --seed <stopped-run seed>) --old-sha <stopped pin> --new-sha <new master> --output-directory <empty dir> [--carry <previous restart-carry.json>] [--impacted <impacted-classes json>] [--repo <dir>] [--release-root <root>]`. It reads the stopped run through `export-nightly-stopped-run-seed` and selects the failed chunks first, then the unrun ones (never started or torn), then the passed chunks whose classes `impacted-classes --range <old>..<new> --release-uncapped --json` names (computed in-process unless `--impacted` is given). A chunk naming no class, or a selection with `complete` false, counts as impacted. Every other verified pass is skipped and written to `restart-carry.json` with the SHA it passed at. The next restart passes `--carry`, and a carried chunk stays skipped until a later range impacts it. Pass `--release-root` when logs are outside `<root>/candidates/<id>/logs/<run>`. The planner replays the stopped attempt and its ancestry from that store. Only a unique carry row for the ordinal suite and planned case digest can request a verified skip. Its source run, pin, original pass SHA, source chunk and classes must agree with the retained evidence. A missing or contradictory proof repeats the work. An empty intermediate manifest class list preserves the original classes. A conflicting set reopens the group. A new SHA that does not descend from the old one refuses, and so does a stopped run that is not pinned at `--old-sha` (exit 1, one stderr line). The output directory receives `restart-selection.json` (mode `restart`) for `-SelectionMode Impact -ImpactSelectionPath`, `prior-failures-seed.json` with its SHA256 for `-PriorFailuresPath`/`-PriorFailuresDigest`, the carry, and `restart-summary.txt` (counts, the estimated time from the stopped run's TRX durations, and the launch arguments). The summary's `IMPACT` line names the `Antiphon.sln` rule as `solution=<rule>` when the range changes the solution; a pure project addition (`sln-projects-added`) no longer makes the recut whole (see the release-uncapped selection above). The Impact executor runs every chunk of a selected suite except a skipped one. Dispatch matches the suite and case digest. A changed case list or current class obligation runs again.

Even the first restart needs the stopped attempt in the release store. For a fresh pass, the planner verifies the planned UIDs against discovery, the execution diagnostic and the corresponding TRX writer IDs. The class, method, display and outcome must agree. A skipped case must satisfy the Windows skip roster at the stopped pin. A group without this proof returns to the queue as `unrun` with `reason=pass-unverified`. Missing attempt evidence prevents all credit from that attempt. Preflight and admission replay the same checks for claimed passes. If an earlier selection or plan cannot be replayed, start a fresh qualification.

#### Mirrored test projects (CARD-1843)

Each `filters` entry names the test project that compiles the selected declaration. The selector reads C# syntax and the test projects' default, included and removed compile items. A split project can declare `IsTestProject` or be listed under `remainderProjects` in `tests/test-selection-policy.json`. A class with tests compiled in several projects, such as `ProcessSpawnLimitTests`, gets a row in each. Linked helper partials and declarations inside test strings contribute no project. A selected class without a compiling test project exits 1 and names the class. A catalog that does not parse also exits 1. Pinned release indices from before the project inventory retain their historical replay behavior.

An edit to either server2 runner Compose file selects the whole `RemoteScriptContractTests` class, including in mixed diffs and Merge. Ordinary Compose-only selection also schedules the derived readers and render fixtures, promotes readers from the capped remainder and drops the four classes that read neither Compose file. The release-uncapped mode uses its full index.

A split plan carries a `### Checkpoints` table with the columns of the sample checkpoint table in this guide and, at least, these rows. Each project gets its own isolated build:

- `mirror`: build `tests/<Mirror>/<Mirror>.csproj` and filter `/*/*/(<MovedClass>*)|(<MirrorAssemblyTests>*)/*`. It shows the moved classes run in the mirror, with `Min` set to their method count.
- `stayed`: build `tests/Antiphon.Tests/Antiphon.Tests.csproj` and filter the covering classes that stayed in `Antiphon.Tests`.
- `guards`: reuse the `stayed` build with `/*/*/(TestClassificationPolicyTests*)|(C1729LayeringGuardTests*)/*`, and build `tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj` with `/*/*/(ImpactedClassesSelectorTests*)|(TestSelectionCatalogTests*)/*`. That covers policy, layering, this project map and the catalog pins.
- `land-graph`: `scripts/antiphon land-graph-audit --check` (`scripts\antiphon.cmd` on Windows), expect exit 0.

#### Rebasing a branch: `rebase-onto` regenerates the index

Nearly every branch rewrites `tests/derived-impact-index.json`, so nearly every rebase onto master stops on it. Run `scripts/antiphon rebase-onto origin/master` (`scripts\antiphon.cmd rebase-onto origin/master` on Windows) instead of `git rebase`. It does what the land protocol does for a card:

- A stop where the index is the only conflict: the index is checked out from HEAD (the rebased side), regenerated over the tree of that commit, staged, and the rebase goes on. No editor opens.
- A stop on any other file is handed back with the paths named, and the rebase stays where git left it. Resolve and `git add` those files, then run `scripts/antiphon rebase-onto --continue`. It regenerates that commit's index too, also when `git add -A` staged the index with its conflict markers.
- When the rebase has finished, the index is regenerated once more. If two sides merged cleanly as text but the result is not the regenerated index, it is left changed in the working tree and the command exits 1: commit it.

The index driver is built once per call (`--no-build` skips it). `--repo <dir>` rebases another checkout with this one's driver. Exit 0 means rebased with the index current; 1 a stop handed back, a git or regeneration failure, or an index left changed; 2 usage. The code is `scripts/lib/Antiphon.Nightly/RebaseOnto.cs`, tested in `RebaseOntoTests` with real git and a fake driver.

### Offline rolling harness jq receipts (CARD-0983)

The offline rolling roster of the deleted `scripts/test-deploy-server2.ps1` and the
T-20 group of `scripts/test-deploy-server2-jq.ps1` are `Server2RollingDriverTests`
since unit 65; they run the `deploy-server2` command in process. On a jq-expected
host, set `ANTIPHON_REQUIRE_JQ=1` (the drivers' `-RequireJq`) and run the class
through the build-slot wrapper. For example:

```powershell
$env:ANTIPHON_REQUIRE_JQ = '1'
pwsh -NoProfile -File scripts/build-slot.ps1 -Label rolling-required-jq -- tests\Antiphon.Tests\bin\Debug\net9.0\Antiphon.Tests.exe --treenode-filter "/*/*/Server2RollingDriverTests/*" --progress off --no-ansi
```

The marker-reader shell needs jq: native bash on Linux, the default WSL bash on
Windows. Native Windows jq does not qualify WSL. With `ANTIPHON_REQUIRE_JQ=1` an
unavailable probe fails T-20 with `C983_JQ_REQUIRED`. Without it jq remains
optional: an unavailable probe keeps the named `C973_SKIPPED` skip and the other
groups still run.

The sixteen named C1008 host contracts in `RemoteScriptContractTests` and
`RollingVolumeRecycleScriptTests` explicitly require native Linux (CARD-1050).
Their entry guards skip before host setup on other platforms; missing Linux
tools still fail. The five extracted source/ASCII and PowerShell wrapper tests
run on Windows and Linux. Windows coverage requires the exact method/reason
skip audit plus those portable passes; intentional skips are placement evidence,
not a clean zero-skip checkpoint certificate or passing host coverage.

#### jq qualification and bounded consumer proof (CARD-1040)

Qualify these three locations independently:

| Location | Required evidence / owner |
|---|---|
| Test child shell | Resolve bash and jq in the non-login environment inherited by the actual child. Record OS/architecture, uid, executable paths and resolved symlinks, jq version/SHA-256/owner/mode, and any child-only prerequisite adjustment. A login-shell probe with a different PATH does not qualify the child. |
| Executing runner image | Reuse the [CARD-0927 image pin](../docker/session-runner-grok/Dockerfile) and [image contract](docker-stack.md). The outer container's owning host supplies container ID, creation/start times, immutable image ID/digest and selected source provenance, joined to build/activation receipts and runner `buildVersion`. Nested Docker and runner health cannot establish the outer image identity. |
| Outer deployment host | The [CARD-1025 helper and receipt contract](superpowers/plans/2026-10-04-card-1025-host-jq-prerequisite-plan.md), hardened by [CARD-1058](superpowers/plans/2026-10-05-card-1058-host-jq-file-identity-plan.md), requires a single-link canonical jq and hashes/executes it through one retained descriptor. Installed jq must match the pin before execution; functional existing jq records its actual version/digest. Final identity, link and access checks precede the point-in-time receipt. Directory/ancestor integrity, inode contents and toolchain remain trusted; in-place writes, ABA and later pathname use are outside the proof. The unchanged image probe still trusts directory integrity. A runner-image binary does not qualify the host; coordinate this separate prerequisite before recycling. |

For the native Linux CARD-1040 proof, the actual child must resolve the qualified
`/usr/local/bin/jq` (or an explicit alias to that same verified file): `jq-1.7.1`,
SHA-256 `5942c9b0934e510ee61eb3e30273f1b3fe2590df93933a93d7c58b81d19c8ff5`,
root:root mode 0755, executable as uid 1654. A matching user-home copy alone is
provisional diagnostic evidence. Discover jq on the actual non-login child PATH
after clearing command hashing; do not prepend the canonical directory to hide
a shadow. An alias must resolve to the regular, executable, non-symlink canonical
leaf. A canonical spelling that points into home refuses. This trusts canonical
directory integrity; hardlinks and a writer's check-to-use swap remain CARD-1058.
Record missing image identity or activation
receipts as pending obligations; do not install into a standing container or
infer activation from a checkout SHA.

Reuse only the existing [jq-version probe](../docker/session-runner-grok/verify-codex-image.sh)
in a throwaway container of the recorded immutable image: reviewed script mounted
readonly, uid `1654:1654`, `--network none`, no ports/socket and private writable
`/c660-home` tmpfs owned by 1654. Consume the reviewed
[CARD-1054 probe and frozen row contract](superpowers/plans/2026-10-05-card-1054-jq-path-qualification-plan.md#verification-design)
at its recorded source SHA. The [CARD-1054 Code handoff](../.antiphon/task-dfea030e.md)
records the implementation candidate and per-row source receipts for separate
Review before S2 consumes it. Require exit 0 and exactly one physical success row:
`C660_ROW jq-version ok jq-1.7.1 as uid 1654 lookupPath=/usr/local/bin/jq path=/usr/local/bin/jq`
for direct lookup. An approved alias changes only `lookupPath` to the actual
found path, Bash `%q`-escaped with `LC_ALL=C`; `path` retains the canonical target.
Retain the unedited row. Path refusals exit 1 and retain one
`C660_ROW jq-version fail reason=REASON lookupPath=Q(found) path=Q(resolved)`
row, where `Q` denotes that same escaping, not literal output; unavailable
observations are `unavailable`. Reasons are `JqNotFound`, `JqLookupInvalid`,
`JqResolveFailed` or `JqPathUnapproved`. A refused jq must never execute, even to
format diagnostics. Older path-free rows cannot satisfy this updated gate.
These observations supplement the active-container checks; they do not prove
activation. Private CARD-1054 fixtures cannot satisfy the immutable-image or
activation gate. The full image wrapper also runs unrelated provider probes and
is outside this bounded qualification.

The [CARD-1040 Plan/TestDesign](superpowers/plans/2026-10-04-card-1040-jq-prerequisites-and-unit-timing-plan.md#checkpoints)
freezes CP-1/CP-2/CP-3: exactly twelve Remote methods, two Rolling methods and the
one legacy roster method, respectively. Its `After=S1` rows execute **during S2,
after image qualification**; S1 documentation may record the outstanding gate.
Use the checkpoint tool, serial isolated outputs, exact committed expected SHA
and exact frozen filters. Inspect fresh TRX for equality with all fifteen literal
names, exactly 15 passed and zero failed/skipped, plus four driver summaries of
31 assertions each. Present must execute `-RequireJq`, T-20 and 24/66/227 without
`C973_JQ_SKIPPED`; the other three modes retain their optional branches and
23/62/218. Required jq absence remains visible as failure, including production
`RecycleToolsMissing`; optional C912/C973 guards retain their existing contract.
Do not substitute a whole Unit/class/namespace run or change assertions,
deadlines, retries or process limits. PC-1 remains the isolated method-scoped
jq-absence control for post-land SourceLanding Mutation.

Account separately for slot wait, isolated build, host startup, wall interval
between method boundaries and teardown. Preserve source receipts, unedited
CHECKPOINT lines and per-method outcomes; do not sum parallel durations to infer
wall time. The plan's retained red run has zero timeouts/aborts and already
separates these phases. Missing phase evidence is unattributed and does not
authorize another timed probe or a longer deadline.

### Offline Pty provider oracles (CARD-1007)

The Codex `debug prompt-input` and Grok `inspect --json` methods in
`OrchestratorWorkspaceLayoutCanaryTests` require `ANTIPHON_PTY_PROVIDER_ORACLES=1`.
Like the headed canaries, the shared gate accepts exactly `1`; otherwise both skip
with `Set ANTIPHON_PTY_PROVIDER_ORACLES=1 to opt in to offline Codex/Grok provider oracles`
before binary lookup, scratch layout creation or process launch. This flag enables
only the offline probes; headed canaries keep their existing opt-ins. Both original
oracle assertions still run when their existing binary prerequisites are satisfied.

Run the intentional lane from a clean committed checkout (PowerShell):

```powershell
$env:ANTIPHON_PTY_PROVIDER_ORACLES='1'
pwsh -NoProfile -File scripts/run-checkpoint.ps1 -Name provider-oracles -Project tests/Antiphon.Agents.Pty.Tests -Filter '/*/*/OrchestratorWorkspaceLayoutCanaryTests*/(Codex_prompt_input_is_bounded_at_the_nested_checkout_git_root*)|(Grok_inspect_is_bounded_at_the_nested_checkout_git_root*)' -MinExecuted 2 -Expect 'Codex_prompt_input_is_bounded_at_the_nested_checkout_git_root,Grok_inspect_is_bounded_at_the_nested_checkout_git_root' -ExpectedSourceSha (git rev-parse HEAD) -ResultsRoot .antiphon/provider-oracles
Remove-Item Env:ANTIPHON_PTY_PROVIDER_ORACLES
```

The existing resolvers use Windows install paths; `ANTIPHON_CODEX_EXE` can select a
native Codex executable on another platform. An enabled skip for a missing binary
is incomplete oracle evidence. CARD-0596 owns the separate Grok inspect assertion
failure; this gate does not change that assertion or its timeout.

### Alternate-output cleanup safety (CARD-0448)

`scripts\antiphon.cmd cleanup-build-junk` (`BuildJunkCleanup`; `scripts/cleanup-build-junk.ps1` is the
thin launcher the weekly Windmill job starts) removes old `bin-*` outputs only when the producing
process calls `BuildJunkCleanup.Run` in process with its `CheckpointCleanupContext`'s ledger removal.
The shared `CheckpointOutputLedger.Remove` requires that context's creation records and sealed content,
checks tracked/link/changed entries, and removes individual recorded entries. Directory names,
age and disk owner markers alone grant no authority. A context never crosses a process (the
launcher refuses `-CleanupContext`, exit 3), so every CLI run, including the weekly Windmill
invocation, logs a skip and preserves legacy outputs for explicit inspection.
`bin/`, `obj/` and `workspace/` remain outside its candidate pattern. The earlier CARD-0448
inventory-only rewrite was reverted as out of scope; the confirmed opaque-file deletion and
its separately authorized repair are recorded in
[the scripts-lane repair report](investigations/2026-10-27-scripts-lane-product-repairs.md).
The landing verifier writes to a unique external artifacts directory and retains it.
Worktree removal's ignored-content policy remains separate (follow-up CARD-0452).

A `[Category=X]` predicate works in `--treenode-filter` (measured; a single category is not an OR). CI / nightly keep the full run. After a TRX (`--report-trx --report-trx-filename run.trx`), check for new ≥5 s tests:

```
scripts/antiphon test-duration-tripwire --trx path/to/run.trx
```

On Windows run `scripts\antiphon.cmd test-duration-tripwire --trx path\to\run.trx`. Exit 0 is clean, 1 names an unlisted slow or unresolved row, and 2 is invalid input. The allowlist is `tests/Antiphon.Tests/slow-tests-allowlist.txt` (exact simple or fully-qualified class names, case-insensitive; `--allowlist <file>` reads another). A class marked `Slow` must be registered there by fully-qualified name when it is added: `TestClassificationGuardTests.Registry_matches_compiled_metadata` fails with a first line `missing classes:` that names every Slow class absent from that file. A row for a class that is not Slow is `unmarked-registered` and fails the same guard. Every test class is tagged `Unit` xor `Integration` (`TestLaneCategoryGuardTests`).

The `Slow` registry waives whole-class runs under the former Merge selection.
Under [standing rule 8](orchestration-loop.md#standing-operating-rules), compile once,
test hand-resolved conflicts and run the [three Antiphon source scans](orchestration-loop.md#merge-verification-is-short-2026-11-18)
once per final batch SHA. Put broad and repeated checks in rc qualification.

For this Antiphon.Tests registry, `## ` header comments belong only at the top.
Each fully-qualified class row must immediately follow its own single-`#`,
nonempty, qualifying reason comment. Blank lines may separate complete pairs;
they cannot separate a reason from its class. The existing metadata guard rejects
detached reasons, late headers, missing adjacent reasons and duplicate classes,
including case variants. It reads layout and entries from one file snapshot.
The public registry reader and other assemblies retain their existing format.

Only this exact registry path uses Git's built-in `merge=union` attribute
(CARD-1383). Independent appends can merge without a configured driver, but
coalesced reason or class lines can produce invalid pairs: run the metadata guard
on the result. Do not sort or regenerate the registry as a merge step. The rule
must already be on the landing target; a source commit introducing it cannot be
assumed to resolve its own first landing conflict. Other registries and Markdown
files do not use this union rule.

### Docker build inputs

Run `scripts/antiphon check-server-docker-inputs` without Docker. CI and `ServerDockerInputsTests`
check the server and runner publish stages. The guard follows project references (including analyzers)
and imports. It reads the nearest `Directory.Build.props` and `Directory.Build.targets` for each
project, independently, and follows explicit imports from them. It also requires root `global.json`,
`Directory.Packages.props` and `NuGet.config` when present. It resolves a leading
`$(MSBuildThisFileDirectory)` in imports and includes, expands linked file globs and checks explicit
embedded resources, including local ones.

The static check uses each stage's ignore rules and COPY destinations before publish. It skips an
unavailable import guarded by `Exists` on the same path and skips the root targets' tests-only item
group for projects outside that scope. Other conditions are treated as applicable. Other dynamic
paths fail the check, except package content supplied by NuGet at restore. Ordinary project-local
includes such as `Compile` and `AdditionalFiles`, default SDK globs and MSBuild targets that create
inputs are outside this check. A real image build verifies the release pin.

### Repository analyzers (2026-12-26)

`src/Antiphon.Analyzers` holds repository rules that the
compiler checks while it builds, so a test run no longer parses or compiles the checkout a second time to check
them. Each rule is an error with an `ANT` id:

| Ids | Analyzer | Rule | Replaces |
|---|---|---|---|
| ANT1001, ANT1002 | `GitProbeBoundaryAnalyzer` | the cached git probe stays at the discovery sites | `GitRepositoryProbeBoundaryTests` (compiled the server in the invariant row, 30-40 CPU-s a run) |
| ANT1003 | `EfQueryLiteralCallAnalyzer` | no clock read or argument-less call inside an EF query expression (it becomes a SQL literal, so each call compiles a new query) | the source scan of `EfLambdaClockGuardTests` |
| ANT1004 | `TestLaneCategoryAnalyzer` | each test class is in exactly one fast lane, `[Category("Unit")]` or `[Category("Integration")]` | the source census of `TestLaneCategoryGuardTests` |
| ANT1005, ANT1006 | `WorkspaceAdmissionPolicyAnalyzer` | only HTTP handlers select `WorkspaceAdmissionWaitPolicy.Interactive`; the admission entry points default to `Background` | `WorkspaceAdmissionPolicyGuardTests` |
| ANT1007, ANT1008 | `HerdrBoundaryAnalyzer` | non-Herdr server code reaches Herdr through `IHerdrLane` ([herdr-sessions.md](herdr-sessions.md)) | `HerdrBoundaryGuardTests`, `herdr-boundary-allowlist.txt` |
| ANT1009-ANT1011 | `CodexBoundaryAnalyzer` | Codex types and `AgentKind.Codex` branches stay in Codex files; Server.Core and Server.Runners hold no Codex code ([agent-kinds.md](agent-kinds.md)) | `CodexBoundaryGuardTests`, `codex-boundary-allowlist.txt` |
| ANT1012-ANT1015 | `LayeringAnalyzer` | CARD-1729 layer edges, against `src/Antiphon.Analyzers/Layering/layers.txt` and `allowlist.txt` (embedded in the analyzer; RcBoundary reads the same map) | the syntax census of `C1729LayeringGuardTests` |
| ANT1016, ANT1017 | `TestFixtureCleanupAnalyzer` | a tests/ file that sets up Git removes its trees with `ReadOnlyDirectory.Delete`, not a raw recursive delete, beyond the counted rows in `TestFixtureCleanupAnalyzer.Allowed` | the source scan of `TestFixtureCleanupGuardTests` |
| ANT1018, ANT1019 | `BuildSlotClientClockAnalyzer` | a test `BuildSlotClient` with a fake clock or delay and a finite wait also injects the `timeProvider` (CARD-2072) | `BuildSlotClientClockGuardTests` |
| ANT1020 | `PostgresConnectionPolicyAnalyzer` | outside tests/, PostgreSQL connections, data sources and provider registrations go through `PostgresConnection`, except the sites tied to their argument in `AllowedBuilders` and `AllowedRegistrations` | the Roslyn compile of `PostgresConnectionPolicyGuardTests` |
| ANT1021, ANT1022 | `HostedPumpCancellationAnalyzer` | a hosted pump or channel adapter `ReceiveAsync` leaves its loop on a cancellation catch only when the owning token is cancelled, beyond the reviewed `KnownSafeCatches` (CARD-0277) | the syntax scan of `HostedPumpCancellationGuardTests` |
| ANT1023-ANT1027 | `RunnerBoundaryAnalyzer` | session-runner code (`Antiphon.SessionRunner`, `.Abstractions`) names Codex and Herdr backend types only through their ports or the `CodexAllowed`/`HerdrAllowed` rows, and holds no Codex type, `Codex*`/`ICodex*`/`Herdr*` file or `A2A/` folder ([agent-kinds.md](agent-kinds.md), [herdr-sessions.md](herdr-sessions.md)) | the source scans of `CodexRunnerBoundaryGuardTests` and `HerdrRunnerBoundaryGuardTests`, `codex-runner-boundary-allowlist.txt`, `herdr-runner-boundary-allowlist.txt` |
| ANT1028, ANT1029 | `SpecialistRoleAnalyzer` | `AgentTaskRole.Check` is named only in the files that own Check-only semantics; elsewhere `AgentTaskRoles` (CARD-0352) | the server/ text scan of `SpecialistRoleContractTests` |
| ANT1030, ANT1036 | `DelegationHarnessAnalyzer` | tests/ dispatcher and reply harnesses go through `DelegationTestServices` (`AddDelegationWorktreeGraph`), CARD-0244/CARD-0475, beyond the reviewed `ExemptFiles` (the CARD-0418 crash probe) | the text census of `DelegationHarnessCensusTests` (Antiphon.Tests and Antiphon.Tests.Support only) |
| ANT1031 | `E2EArtifactPathAnalyzer` | E2E writers do not target the repository's docs/ | `E2EArtifactPathGuardTests` |
| ANT1032, ANT1033 | `WindowsShellGuardAnalyzer` | a command-interpreter literal in the runner and Herdr tests has an `OperatingSystem.IsWindows()` guard within six lines, beyond the counted `Reviewed` sites (CARD-1652) | `WindowsShellGuardAuditTests` |
| ANT1034 | `RawSourceNeedleAnalyzer` | a multi-line raw literal searched for in a source is newline-normalised (`SourceLines` or `.Replace`) | the tests/ scan in `VolumeRetirementApplyGateTests` |
| ANT1035 | `TestTimingLabelAnalyzer` | a constant `BeginPhase`/`BeginFixturePhase` label is in `TestTimingSession.OperationVocabulary` (CARD-1620) | the tests/ scan in `TestTimingOperationLabelTests` |

The server rules check server compilations only (`Antiphon.Server` and the `Antiphon.Server.*` projects that are
not test projects, `RepositoryScope`): test projects see the server's types and are not held to its boundaries.
Every test project runs the analyzers; ANT1004 holds in the lane projects (`TestLaneCategoryAnalyzer.LaneAssemblies`), and
ANT1016-ANT1019 and ANT1030-ANT1036 in tests/ files (ANT1031 in tests/Antiphon.E2E, ANT1032 in the runner and Herdr
tests), and ANT1023-ANT1027 in the two session-runner projects. Names are bound, so a comment, a string or a local that shares a guarded name
does not count. ANT1008, ANT1010, ANT1013, ANT1017, ANT1022, ANT1024, ANT1026, ANT1029, ANT1033 and ANT1036 report an allow-list row that no
longer matches, so the lists only shrink.
The first full build with the analyzers found three things the scans had missed. When CARD-1546 moved `GitIndexLock` and
`ServerGitProcess` into `src/Antiphon.Server.GitOperations`, six Application crossings went unseen, because the census
read `server/` only; their rows are back in `allowlist.txt` (slice `CARD-1546-moved`). The lane census skipped `partial`
classes and `[Test, Category(...)]` attribute lists. A method inherits its class's category, so three Integration
methods of the Unit class `QualificationTimingTests` ran in both lanes (now `QualificationTimingCaptureTests`), and so
did a Unit method of the Integration class `MatrixDefaultComplexityCreateTests` (now `MatrixDefaultAppliesTests`).
An analyzer sees only the files its project compiles and cannot read the checkout, so the checks that need the
whole tree stay as tests and read paths, not source. `RepositoryAnalyzerTableGuardTests` checks that every file
an analyzer table names exists and that every assembly `LayeringAnalyzer` maps is a project's, and `C1729LayeringGuardTests` that every tracked server file is mapped, no rule is
dead and every row names tracked files. `TestFixtureCleanupGuardTests` checks that every project under tests/ references
the analyzers and `TestLaneCategoryGuardTests` that each lane project does under its own assembly name. Both keep their
names (and the latter its two method names), because the merge qualification preflight selects them.
A project runs the rules through a `ProjectReference` to the analyzer project with `OutputItemType="Analyzer"
ReferenceOutputAssembly="false"`. The server, every project that links `server/` sources, every project under tests/
and Antiphon.Review.Artifacts.Postgres, which calls the PostgreSQL provider, the hosts with hosted services
(Antiphon.AppHost and the three SessionRunner projects) and Antiphon.SessionRunner.Abstractions (the runner boundaries) do. A project that cannot take the reference is covered by its
guard, which runs the same analyzer over that project's sources: `PostgresConnectionPolicyGuardTests` does so for
Antiphon.Nightly, which is in the CLI launcher's input closure (the launcher must not rebuild for an analyzer or the
layering files it embeds), and `HostedPumpCancellationGuardTests` for the published Antiphon.Messaging*
packages and the service image built from their directories alone. Since 2026-12-27 neither guard reads the checkout:
`UnanalyzedProjects` (Antiphon.Tests.Invariants) reads the tracked project files and each guard reads only the sources of
the projects that run no analyzers and whose project-reference closure can reach its API (an Npgsql or PostgreSQL package;
a hosting SDK, framework or package, or Antiphon.Messaging), about 420 and 120 files instead of 4,400. Antiphon.Tests and Antiphon.Tests.Invariants also
reference the assembly as a library, for the analyzer unit tests and those guards.
Cost, measured 2026-12-26 on the laptop (one file touched, one project rebuilt, three runs, `-p:ReportAnalyzer=true`;
"without" drops the analyzer items before CoreCompile). The analyzers run beside the compiler's other analyzers, so their
CPU barely shows in the wall time:

| Compile | Csc with (median) | Csc without (median) | ANT analyzers' CPU |
|---|---|---|---|
| Antiphon.Server | 15.2 s | 14.8 s | 3.1-3.3 s: LayeringAnalyzer 0.9, Codex, GitProbe and Herdr 0.7 each, the others under 0.1 |
| Antiphon.Server.Core | 6.40 s | 6.24 s | 0.85-1.2 s |
| Antiphon.Tests | 60-63 s | 60-63 s | under 0.1 s (TestLaneCategoryAnalyzer) |

The tests they replace parsed or compiled the checkout on every run: the git probe test alone compiled the server
(30-40 CPU-s).
`RepositoryAnalyzerWiringGuardTests` (Antiphon.Tests.Invariants) checks four things. Each analysed project
references the analyzers unconditionally, and no build file sets `RunAnalyzers`. No `#pragma`, `SuppressMessage`,
`NoWarn` or `dotnet_diagnostic` line names an `ANT` id. No build or analyzer configuration file mentions one.
The rules hold where analyzers run: plain builds, the Merge solution compile and the rc-cut rows. Inner-loop
checkpoint rows build with `RunAnalyzers=false` (above) and do not check them. To add a rule:
1. Write an analyzer class and add its ids to the table above.
2. Write unit tests on small compilations in `tests/Antiphon.Analyzers.Tests`.
3. Name each project that must run it in `RepositoryAnalyzerWiringGuardTests.AnalyzedProjects`; add any file
   table to `RepositoryAnalyzerTableGuardTests`.

### Checkpoint manifest (CARD-0585)

Apply the [2026-11-30 standing rule](orchestration-loop.md#standing-operating-rules) when choosing checkpoint rows. Code and Review skip mutant cycles, including negative-control source mutations. Plan and TestDesign may design positive controls, and execution requires a separate operator-requested activity. Code builds and runs only the new or changed test classes that directly cover the change, red on the pre-fix source and green after. Review runs at most the new direct class.

Write task rows for the assigned worktree. Pass committed HEAD as the expected
SHA so the default head mode binds the receipt to HEAD and tracked files.
Reserve strict proof for Merge and rc/nightly qualification. [Checkpoint runner tool](#checkpoint-runner-tool-card-0723)

**Analyzers off in inner-loop rows (2026-11-30).** The checkpoint tool's `row`, `run`
and `start` verbs build with `RunAnalyzers=false` by default, because analyzers cost
41 s of a 231 s `Antiphon.Tests` rebuild (`docs/investigations/2026-11-30-dev-loop-speed.md`).
Source generators, including TUnit's, still run. A build keeps analyzers when it gets
`--analyzers`, names `RunAnalyzers` itself (`--msbuild-property RunAnalyzers=true`, or
the manifest's `build.properties`; that value wins), or selects a Merge or rc-cut
`CP-merge-subset-*` row. `report.json` records `analyzers: on|off`, and the row prints an
`ANALYZERS` line before its trailer, so an analyzer-free receipt cannot pass for a full
build. A `--no-build` row also replays a producer that kept analyzers. The decision is
`tools/Antiphon.Checkpoints/Execution/AnalyzerPolicy.cs`. `Directory.Build.props` is
unchanged, so a plain `dotnet build`, including the Merge's solution compile, still runs
analyzers.

Switching between the two in one worktree stays warm. `Directory.Build.targets` replaces the SDK's
`_TouchLastBuildWithSkipAnalyzers`, which stamped `obj/<project>.csproj.BuildWithSkipAnalyzers` even when nothing
compiled, so an unchanged checkpoint build made the next plain build recompile every project. Now only a project
that was compiled without analyzers is compiled again with them. Guard: `WarmBuildReuseTests`.

**Evidence Git policy (CARD-1015).** Keep generated TRX, JSON receipts, logs,
archives and checkpoint output ignored; the generic slice-commit requirement does
not include them. Under root `.antiphon/` (case-insensitive), permitted formats are
Markdown and the named `approved-json-fixture` exception (CARD-1036), matching the
case-sensitive complete Git path
`\A\.antiphon/fixtures/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.approved\.json\z`.
Both require regular mode `100644`/`100755`, at most 1,048,576 committed bytes,
and no directory component containing `checkpoints` (case-insensitive).
The leaf `checkpoints.md` is allowed. An approved fixture is an intentionally
retained expected input/result consumed by a named regression test; its Code/Review
description identifies that consumer. The guard enforces path/type/size, not semantic
approval or JSON provenance. Keep `.gitignore` defaults and stage each exact reviewed
fixture individually; never unignore or force-add an evidence directory. Receipts,
source JSON, TRX, logs, archives and actual results remain run output, including
inside `fixtures/`; moving or renaming them does not confer fixture approval.
Do not relocate generated payloads elsewhere to evade the rule; the
canonical `.antiphon/reports/` store remains runtime-owned and ignored.

Code and read-only Review run `scripts/antiphon evidence-diff --base <recorded
task base> --head <exact pushed SHA>` over the entire candidate history, including
report-only commits. The checker reads pinned Git objects and every introduced
commit, including side branches/root commits, using no-renames raw records. Exit
0 proves compliance, 1 reports policy violations, and 2 means input/history/Git
cannot be verified. Unchanged legacy entries are grandfathered; introduced or
changed entries must satisfy the rule. The independent Actions workflow enforces
the same CLI; its green result does not establish branch protection.

Continue generating and inspecting structured receipts and fresh TRX. Essential
unedited CHECKPOINT lines, actual tested SHA, counts and provenance belong in the
stored task report. A report commit changes HEAD: freeze tracked reports before
final source qualification, then put later receipt facts in the stored report.
Never relabel earlier receipts. Review writes no source/evidence; SourceLanding
Mutation keeps its stricter external-evidence/no-commit exception.

Ignored output does not dirty source; modified tracked evidence does. Publication
and cleanup remain separate: the registered `FileSystemEvidenceRetention` (CARD-1446)
copies evidence-class ignored files, byte-verified, to `WorktreeCleanup:RetainedEvidenceRoot`
before removal; a protected name still refuses and preserves residue after publication. Completed-card whole-worktree removal is
CARD-1017, outside this policy; raw artifacts gain no new durability guarantee.
CARD-1015's separately marked normal deletion commit is checked by
`scripts/antiphon evidence-deletion` against the independently recorded start-tree rule
inventory, preserving allowed Markdown and proving historical object recovery.
For a later cleanup, pass `--supplemental-cleanup CARD-nnnn` in both inventory and
validation calls. This opt-in uses the later immutable `--inventory-ref` and the
exact `Antiphon-Evidence-Deletion: CARD-nnnn` commit trailer, without requiring the
original 108 entries at that base. It retains inventory count/bytes/digest, exact
deletion-only set, old identities, kept Markdown, final-tree and blob-recovery
checks. Omission preserves CARD-1015's anchored contract; `CARD-1015` is not an
allowed supplemental label. Run the full task-range history guard separately.

`Antiphon.Tests` ScriptHarness invocations own a private Windows Job Object or
Linux process group before running PowerShell. One 300-second deadline covers
launch, logical root exit, stdout EOF and stderr EOF. Every outcome explicitly
terminates the owner, even if the logical root has exited or both streams have
closed; cleanup has a separate total 10-second budget. Native regression cases
use a 5-second execution budget and 2-second cleanup budget. Their portable
helper is `tests/Antiphon.ScriptHarnessHost`, run from its own output. The Windows
owner requires a real `pwsh.exe` path, and the Linux owner requires its confirmed
private-session supervisor. A failed death or pipe observation retains the
invocation's results/control directories for diagnosis.

CARD-1047 Windows qualification uses the plan's four bounded final rows (32
contract/classification, 21 native ownership, 24 checkpoint callers and 18
positively selected slot callers), rather than a whole Unit or assembly run.
Every native Windows test requires an installed regular pwsh.exe and the built
helper. Fixture observations use retained process handles outside harness-owned
paths, nonce-checked readiness and a bounded release barrier; each invocation has
an independent 30-second watchdog (45 seconds for the three-invocation repeat).
Emergency termination/join has five seconds total and any rescued residue fails
ordinary proof. W10 deliberately injects an acknowledged stop with live members,
or failed accounting after real membership: both must fail cleanup and retain
diagnostic paths before independent joins and fixture scratch removal. A job close
or stop acknowledgement cannot replace successful empty accounting and signaled
process observations. W9 refuses WindowsApps path shapes and reparse classification
before native creation, with an installed-executable output control and no installed
alias/privilege requirement. All 20 method-scoped PCs remain a separate post-land
SourceLanding Mutation obligation. See the
[Windows plan](superpowers/plans/2026-10-04-card-1047-windows-script-harness-plan.md).
The W7 child pins the transported handle before opening the nonce-named fixture
event and compares kernel object identity before signaling; a process-local handle
value can identify a different runtime event in the child. W10's independent reap
runs before job close, so fixture termination cannot race kill-on-close; the
already-terminated query-error arm joins its retained observations without another
termination request. Both use the existing five-second fixture cleanup cap.

Use the checkpoint tool for repeated class runs. Before any ad hoc destructive shell cleanup, verify both variable components are nonempty, quote their expansions, and resolve the target inside the intended scratch root; a missing component must exit nonzero before `rm`.

A Plan/TestDesign artifact ends its `## Verification design` with a `### Checkpoints` table: one row per build plus one exact test-filter group, bound to the plan slice it closes, and a Code dispatch runs that table as a **closed list** rather than an ad hoc build/test loop. It removes the extra rebuilds (CARD-0490 ran 19 builds for 8 test runs), the hunting for files the plan already named, and the second Code round that CARD-0459 paid for; it does not shrink the named Slow/native V/R work, which is the coverage itself (investigation `docs/superpowers/investigations/2026-09-20-card-0585-batched-edit-test-workflow.md`).

CARD-0931: plan import and manifest validation refuse a class/method OR operand
without its own trailing `*` as `checkpoint-filter-or-wildcard`; full-path OR,
unparenthesized alternatives and unsupported nested path expressions receive
`checkpoint-filter-or-shape`. This happens before checkpoint builds or slots;
the tool itself may need a separately accounted bootstrap build. Accepted filters
are preserved, including property-expression OR. If a valid TRX executes zero
tests despite a positive Min or missing nonblank roster token, the row retains
exit 3 and reports `zero-tests-executed` in its state and CHECKPOINT reason.
There is no automatic retry or rebuild; independent rows can reuse the build.
Explicit skip-only rows with Min=0 and all named skips retain their result.

Schema:

| Column | Meaning |
|---|---|
| `CP` | `CP-1`, `CP-2`, ... in run order. |
| `After` | Plan slice(s) whose commits must exist first: `S1`, `S1-S3`, `all`. |
| `Build` | `<project>`, for example `tests/Antiphon.Tests`, or `CP-n` to reuse that row's build with `--no-build`, allowed only when both rows share the same `After`. Rows with the same project, `After` and `Repeat` share one build. Older plans add `-> bin-x/` (forward slash, `bin-` prefix); it only names the build. |
| `Group` | Short name, unique in the table, used in results paths and the report line. |
| `Filter` | The exact `--treenode-filter` (CARD-0403 combined-class syntax), or the exact command for a non-TUnit group. |
| `Covers` | The V-n/R-n IDs this row is evidence for; the union of all rows is the whole ordinary scope. |
| `Expect` | Roster rule: `all listed, 0 failed` (default) or `>= N executed, 0 failed` for a lane. |
| `Min` | The integer passed to `-MinExecuted`: a floor on **TUnit executed test results**, and nothing else. `n/a` for a non-TUnit row, which states its own success/assertion count in `Expect` instead. |
| `EstimatedMinutes` | Estimated wall-clock **minutes** for the row, including its build when the row builds; Cost's ordinary floor is the sum of this column. |
| `TimeoutMinutes` | Optional positive row limit in minutes. Blank or `n/a` keeps the derived limit `max(15, 3 * EstimatedMinutes)`. A positive integer is that row's explicit limit and skips the 3x advisory. |
| `EstimatedMinutesWindows` | Optional positive Windows estimate. The importer selects it for the resolved row and deadlines on Windows; Linux keeps `EstimatedMinutes`. Blank or `n/a` inherits the base estimate. |
| `Serial` | Optional `true`/`false` (case-insensitive; blank is false). A serial row runs alone: no other row and no build is in flight while it runs. It does not set TUnit's in-process parallel limit. |
| `Environment` | Optional row-only child environment: `NAME=value;OTHER=value` (plain or one backtick-wrapped list). Blank/`n/a` means empty. Names match `[A-Za-z_][A-Za-z0-9_]*` and are unique regardless of case; values may be empty or contain more `=`. Use YAML for a literal semicolon in a value. |

The nine required columns stay in order; optional columns may follow in any order. Unknown or duplicate headers and rows with too many or too few cells are refused. Escape a literal filter pipe as `\|`. A reused build may be `CP-n` or `CP-n (-NoBuild)` and must point to an earlier filter row in the same `After` group. Repeat the exact filter instead of `same as CP-n`, and put test-host settings in `Environment` rather than after the filter.

`Min` is a count and `EstimatedMinutes` is a time; neither is derived from the other, and a row carries both. A TUnit method that performs 12 internal assertions still contributes **one** execution unless the runner reports separately parameterized results; an argument-expanded test contributes its reported result count, so a six-argument `[Arguments]` method is 6. Internal assertion rows, harness `PASS` lines, matrix combinations, loop iterations, unique source methods and elapsed minutes are separate evidence and are never a `-MinExecuted` floor. `-Expect` checks names; it does not turn assertions or minutes into executed tests.

**Legacy plans.** Before CARD-0617 the `Min` column meant estimated minutes, so plans written then (CARD-0585, CARD-0590, CARD-0594, CARD-0599, CARD-0604, CARD-0606, CARD-0607, CARD-0610) legitimately hold minute values under `Min`. Do not reinterpret those numbers as counts and do not relabel their historical evidence. Before reusing such a plan, rename its time column to `EstimatedMinutes` and derive any execution floor from its own roster or TRX, never by copying the old number across.

Rules:

1. The table is the closed list of builds and test runs for the round. Each row runs once, in order, after its `After` slice is committed; a red row is fixed and rerun as the same row (count the reruns).
2. Any other build or test command is unlisted: it is reported with a reason, never omitted. A compile error found by a row's own build is fixed and the same `CP-n` rerun, not an unlisted run.
3. Every row is reported as one line: `CHECKPOINT CP-n commit=<sha> build=<ok|reused|failed> filter=<filter> executed=N passed=N failed=N skipped=N trx=<path>` with its slot/wait fields and mandatory `dirty=<count> source=<sha>[+dirty:<sha256>] sourceState=<clean|dirty|changed|unknown> buildSource=<verified|unknown|mismatch|notApplicable>` tokens, plus `reruns=k` when k > 0. `scripts/run-checkpoint.ps1` or the checkpoint tool prints the line; preserve it unedited.
4. A new test that cannot go red against the production line it guards (self-compare, constant, no outcome assertion) is a stub, not done; Review rejects it.
5. Review checks the report's lines against the table: a missing row, zero count, unlisted build/test run without a reason, or a broad run without a named invariant and cost is a defect.
6. Nothing in the table is skipped to save time; splitting a row that exceeds one foreground window is done by the classes/methods it already names.

Illustrative example — the class, group and path names below are invented to show the two columns, not lifted from any plan:

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests` | sample-surface | `/*/*/ExampleSurfaceTests/*` | V-1, R-1 | all 3 methods, 0 failed/skipped (between them they assert 12 named rows) | 3 | 9 |
| CP-2 | S2 | n/a | client-lint | `pwsh -File scripts/test-client.ps1 -Lint` | V-2 | 0 errors, 0 warnings | n/a | 2 |

`Min` on CP-1 is **3** because three TUnit methods execute — not 12, which is how many assertions they make, and not 9, which is how many minutes the row is budgeted. CP-2 runs no TUnit at all, so its `Min` is `n/a` and its whole success criterion lives in `Expect`. Cost's ordinary floor for this pair is 9 + 2 = 11 minutes.

Running one row (same illustrative names; add `--no-build` to reuse an earlier row's output), from bash, sh or PowerShell:

```powershell
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --filter '/*/*/ExampleSurfaceTests/*' --min-executed 3 --expect ExampleSurfaceTests --results-root .antiphon/ex-checkpoints --expected-source-sha "$(git rev-parse HEAD)"
```

Plans and briefs written before unit 63 name the launcher form, which runs the same row:

```powershell
pwsh -NoProfile -File scripts/run-checkpoint.ps1 -Name CP-1 -Project tests/Antiphon.Tests -Filter '/*/*/ExampleSurfaceTests/*' -MinExecuted 3 -Expect ExampleSurfaceTests -ResultsRoot .antiphon/ex-checkpoints -ExpectedSourceSha "$(git rev-parse HEAD)"
```

No tool reads either line from a plan: the checkpoint tool, plan coverage and the land validator read the table's cells, and an agent writes the command. New rows and briefs use the `checkpoints row` form (unit 63). A relative `--results-root` is the checkout's; the launcher resolves `-ResultsRoot` from the caller's location.

`scripts/run-checkpoint.ps1` is a thin launcher (unit 20 of `docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md`): it hands every parameter, one to one, to `antiphon-scripts checkpoints row`, the `Antiphon.Checkpoints` row verb (`-Name` `--name`, `-Project` `--project`, `-Filter` `--filter`, `-ResultsRoot` `--results-root` resolved from the caller's location, `-NoBuild`, `-Repeat`, `-MinExecuted` `--min-executed`, each `-Expect` and `-MsBuildProperty`, `-ExpectedSourceSha`, `-DotnetShim` `--dotnet`, `-SlotWaitMinutes`, `-NoSlot`, `-TimingRoot` and `-CleanOutputs`). See [Checkpoint runner tool](#checkpoint-runner-tool-card-0723) for strict and deprecated switches. The first run on a checkout builds the CLI and the tool into `bin-launcher/`; exit **9** means one of them could not be built or started. The row's receipt is `report.json` and `report.md` in its fresh results directory (schema 2, schema 3 with repeat evidence), beside `build.log`, `console.log` (the run's output) and `run.trx`; the `source.json`, `git.txt` and `run.log` files of the PowerShell body are gone. The row builds unless `-NoBuild`, runs the one filter into a fresh results directory, parses the TRX counters and the executed `Class.Method` roster (from `TestDefinitions/UnitTest/TestMethod@className`, never the display name), then prints the `CHECKPOINT` line, one `FAILED <Class.Method>` line per failure, up to 300 `EXECUTED <Class.Method>` lines and a `CHECKPOINT <Name> EXIT CODE: <n>` trailer for transcript inspection; receipt qualification still inspects fresh TRX identities and counts. Exit codes: **0** green, **1** one or more failed tests, **2** invalid input (a non-`bin-x/` `OutputPath`, a results directory that already exists), a dirty tracked tree, a detected tracked change, a failed build, or no TRX written, **3** fewer than `-MinExecuted` executed tests or an `-Expect` token that matches no executed name, **4** no build slot within `-SlotWaitMinutes` (nothing was built or run), **8** reserved legacy code (current detection never attempts recovery), **9** the launcher's CLI or tool could not be built. The row retains build outputs and evidence, uses the supplied filter, and does not call `--list-tests`. Give several `-Expect` tokens as one comma-separated value (`-Expect A,B`): `pwsh -File` binds every argument as a string, so a repeated `-Expect` fails to bind there. Quote characters around the tokens are tolerated (CARD-0615) — `-Expect "'A','B'"` and `-Expect '"A","B"'` match exactly as `-Expect A,B` does, because each split token has its leading and trailing quotes stripped. Only the edges: a quote inside a token stays part of the name and will miss.

**Source qualification (CARD-0835).** Ordinary Code/Review passes the exact committed SHA with `-ExpectedSourceSha`; the checkpoint tool's `run`, `start`, and `row` use `--expected-source-sha`. The default head mode checks HEAD, tracked status and hidden index flags before work and at execution boundaries. It reads them in process too: the toplevel, HEAD, `ls-files -v` and the tracked status come from libgit2 as git's exact output (pinned by `CheckpointHeadSourceInProcessTests`), with no git child; a read libgit2 cannot answer exactly runs git instead (a subdirectory toplevel, an unborn HEAD, a version 3/4 or split index, sparse checkout, a gitlink, a conflict, a staged rename, a `filter=` or `working-tree-encoding` attribute, config the hardened git child reads differently, a racy entry, one in the index file's own second, whose bytes the tool cannot hash the way git re-reads them: not a regular file, holding `$Id`, or holding a CR other than in the CRLFs a checkout of the stored blob writes, `diff.autoRefreshIndex=false`, or a HEAD, index flags or index file that move during the read). Both passes of one capture use the same reader. Strict mode, the Merge and rc source mode, makes the same tracked-file reads and labels the receipt `sourceMode=strict`; it hashes no file and inventories no untracked or ignored path (operator, 2026-12-21: tracked files only, no hashing of files outside git). The script's own git reader (`scripts/lib/checkpoint-source.ps1`, and the tool reads it could borrow through `ANTIPHON_CHECKPOINT_TOOL_ASSEMBLY`) went with the PowerShell body in unit 20. A clean certificate has `dirty=0`, a plain full SHA in `source=`, `sourceState=clean`, `buildSource=verified`, zero failed/skipped tests and a matching `report.json` row. `scripts/validate-checkpoint-receipt.ps1 -Evidence <report.json|source.json> -ExpectedSourceSha <sha> [-Rows CP-1,CP-2] [-ExpectedRepeat N]` is a launcher of the tool's `validate --evidence <file> --expected-source-sha <sha> [--rows CP-1,CP-2] [--expected-repeat N]` (`scripts/antiphon checkpoints validate ...` from sh); it checks that evidence (a `source.json` envelope written by the PowerShell body before unit 20 still qualifies) and exits 2 for incomplete, dirty, changed, unknown or conflicting facts, printing `VALID` or `INVALID ... reason=<code>`. A test row in a report must carry `buildSource=verified`, and a row with skipped tests must name its TRX on its line. A stable dirty run without an expected SHA remains diagnostic. A source-bound `-NoBuild` row requires a matching build record (`<project>/obj/checkpoint-build-source.json`: commit, fingerprint, properties and the length and write time of each `bin/**/<Project>.dll`) before it runs tests. Commit source before the first row and leave it unchanged through the last; a brief edit restored between observations is outside this boundary-based check.

**The land validator (N2, unit 59).** The server qualifies an imported receipt with the same verb. `CheckpointReceipts:ValidatorScript` names a checkout's CLI entry, `<checkout>/scripts/antiphon` (or `scripts\antiphon.cmd`); the older value `<checkout>/scripts/validate-checkpoint-receipt.ps1` names the same checkout. The server starts no PowerShell: off Windows it runs `/bin/sh <checkout>/scripts/antiphon checkpoints validate ...`; on Windows it runs the published CLI that `bin-launcher/antiphon-scripts/current` names with `dotnet exec` and the arguments as a list, so cmd.exe never parses the receipt path, with `ANTIPHON_CLI_CHECK` set as the launchers set it, and with nothing published it first bootstraps the CLI as `scripts\antiphon.cmd` does. It runs in the checkout and gets 5 minutes, enough for a first call that builds the CLI and the tool. A built `Antiphon.Checkpoints.dll` (the tests) runs with `dotnet exec` and keeps 30 s. Any other value validates nothing, so the receipt stays incomplete. `CheckpointValidatorCommandTests`.

Activation note: land pending cards that rely on existing clean Review evidence before restarting AppHost onto this change. After activation, every older Review without `reviewedSourceClean: true` needs a fresh Review before evidence-backed land, including owner recovery. Index paths marked assume-unchanged or skip-worktree make source capture unknown until those flags are cleared; task worktrees here are full checkouts, and sparse-checkout content is not yet independently verified against HEAD.

CARD-1035: the row starts both dotnet children in the checkout root (the folder holding `Antiphon.sln`),
whatever the caller's location, including when the caller used `Push-Location` and its native process directory differs.
Relative `-Project` paths resolve from that root, matching the build-source stamp;
the same child-directory binding applies to `-NoBuild` reuse and the dotnet shim.

**MSBuild properties (CARD-0671).** `-MsBuildProperty Name=Value` is forwarded as `--property:Name=Value` to **both** the build and the `dotnet run`, so a `-NoBuild` row evaluates the same output its build produced. Give several as one comma-separated value (`-MsBuildProperty UseAppHost=false,Foo=bar`), for the same `pwsh -File` binding reason as `-Expect`; a value that itself needs a comma uses MSBuild's `%2C` escape. A token that is not `Name=Value`, or that sets `OutputPath`, `OutDir` or `BaseOutputPath`, exits 2 before any `dotnet` call. Every forwarded property is echoed as a `MSBUILD PROPERTY <Name=Value>` line after the `CHECKPOINT` line. The tool adds no layout properties of its own: a build writes the project's standard `bin/` and `obj/`. `fakeclaude`, `fakegrok` and `fakecodex` build their native executable even under `UseAppHost=false`, because the tests start it. On Windows with no `-MsBuildProperty` the `dotnet` arguments are exactly the pre-CARD-0671 ones. `RowVerbTests` forces either branch with a fake platform (the `C671_PLATFORM` seam of the deleted PowerShell harness is gone).

CARD-0847: the projects that import `tests/Shared/OwnedPtyHost.targets` (`Antiphon.Tests`, `Antiphon.Tests.Tui`, `Antiphon.Herdr.Tests`, `Antiphon.Agents.Codex.Tests`, `Antiphon.SessionRunner.Tests`) also stage a real `Antiphon.PtyHost` apphost: always on Linux and macOS, and on Windows when the build passes `UseAppHost=false`. Their `CopyOwnedPtyHostAppHost` target restores `Antiphon.PtyHost` with `UseAppHost=true` before the inner build, because an outer restore with `UseAppHost=false` does not download the net9 apphost pack. An empty `NUGET_PACKAGES` cache must still build the test project.

The `### Cost` block's ordinary Code floor is the sum of the table's `EstimatedMinutes` column — a time, never the `Min` counts — and `--expect-about` for a Code dispatch is that sum plus authoring time. The Code brief points at the table with one line, `checkpoints: <plan artifact path>@<full plan commit sha> section "### Checkpoints"` — the shape the server already renders for an Interim `selection:`.

**Repeat proof (CARD-0885).** `-Repeat N` on `run-checkpoint.ps1`, and `--repeat N` on checkpoint-tool `run`, `start`, and `row`, request N total executions of each selected TUnit case in one test host; omitted means one. TUnit generates separate native results and runs ordinary hooks. A different N is a different build (its properties differ), so its build record must match before a `--no-build` replay. Qualify a repeated receipt with `-ExpectedRepeat N` or `--expected-repeat N`; the row writes report schema 3, with every ordinal's cases and phase timings. The TRX and receipt must agree; a later pass does not erase an earlier failure. One-host repeats do not prove behavior that needs a fresh process per trial.

`repeat-proof: at most 3 normal + 2 loaded repetitions per unchanged proof selection; none required after green. Exceed only for a flake already demonstrated by Review; cite that Review, filter, reason and revised budget.` Count total executions per case across proof invocations. Changing output paths does not reset the budget. A required first V/R run or a genuine code-change/failure-driven rerun is reported separately. Loaded means recorded ambient host load. CARD-0885's named five-repetition acceptance benchmark is a one-time exception, not a reusable limit increase.

#### Evidence pack content (CARD-2126)

Keep evidence packs to receipts and logs. Leave build outputs and dependency caches in the
producer's assigned worktree. Run these checks before sharing a pack.

```sh
scripts/antiphon checkpoints guard-evidence --evidence /absolute/path/to/evidence
scripts/antiphon checkpoints validate --evidence /absolute/path/to/evidence/report.json \
  --expected-source-sha "$source_sha" --verify-pack
```

The guard admits receipt and log file types, including TRX and the generated test HTML report.
It refuses linked entries, source and output trees such as `bin-*`, `obj`, `node_modules`,
`.playwright` and `.git`, and unsupported artifact types. The defaults are 25 MiB per file and
256 MiB per pack. Set `ANTIPHON_EVIDENCE_MAX_FILE_MIB` and `ANTIPHON_EVIDENCE_MAX_PACK_MIB` to
positive integer MiB sizes for the producing and qualifying processes. Refusals use the
`evidence_forbidden_path`, `evidence_file_type`, `evidence_link`, `evidence_file_too_large` and
`evidence_budget_exceeded` reasons. The guard leaves the pack available to its owner for correction.
An attachment refusal preserves the parsed TRX outcome and names the rejected path in the receipt.
The scheduled run checks the exported pack, including the build logs under `builds/`.
Each build keeps its log at `builds/<bin-id>/build.log`, so that folder is named after the row's
`bin-*` output (CARD-2191). The guard admits it by an exact rule: a direct child of the pack's
`builds/` folder that is an isolated `bin-<name>` id may hold one regular file named `build.log`, under
the per-file limit. Any other entry in that folder (a dll, another file, a subfolder) and any other
`bin*` folder anywhere in the pack is still `evidence_forbidden_path`.
When either receipt would exceed its limit, the writer publishes a compact pair with the row counts,
failure identities and refusal reason. The qualification server runs the pack guard before validating a receipt.
With `--verify-pack`, a row's platform skips are qualified from the pack's own TRX copy
(`rows/<CP>/run.trx` beside `report.json`, or `run.trx` beside a one-row report) and the recorded absolute
path is only the fallback, so a copied pack still validates after the original mirror is retired (CARD-2446).
The copy must agree with the report's row counts, outcomes and TRX counters.
Scheduled retention and exemptions are in the [runner runbook](docker-stack.md#runner-temp-sweep-card-1677-s2-card-2126).

### Checkpoint runner tool (CARD-0723)

Under the 2026-12-08 operator decision for CARD-2368, `tools/Antiphon.Checkpoints`
is internal to Antiphon. It supports only the Antiphon repository. Running it
against any other repository or against a project outside Antiphon's tracked tree
is unsupported.

For ordinary Linux Worktree Review, Code, Debug, Test and Custom tasks, the server supplies
`ANTIPHON_CHECKPOINT_WORKTREE` and `ANTIPHON_CHECKPOINT_HOLD_GIB` on fresh launches.
Run checkpoints only from the assigned mirror. Use ignored `.antiphon/<name>/` for scratch files only.
Keep tracked `.antiphon/review/` unchanged. To inspect a different base use read-only Git objects
or request a separate verification task at that commit. Never build a second checkout in scratch or temp.
Keep projects outside scratch and nested checkouts, and results under `.antiphon/checkpoints/`.
Each manifest checkpoint ID must be a single path segment. Bound `run` and `start` reject
`--baseline` with `checkpoint_baseline_refused` because comparison builds the base outside this worktree.
New starts check the configured workspace hold (normally 20 GiB, zero disables the volume read).
A low or unreadable volume refuses before output or a slot request. No bytes are reserved.
Existing unbound launches and admitted executors continue as before. Outside writers replacing
owned paths after admission are unsupported and can invalidate the checks.

Each bound start charges the current task's existing logical bytes plus the next configured pack
(default 256 MiB) against 1 GiB. The starter uses the admitted owner. A single row uses the launch
task ID for accounting only. The inventory includes all local checkpoint attempts and tool copies,
reports and the task Markdown file, exact task leaves in the general, Review, Code, Merge, Test
and Debug evidence roots, and every retained generation. A short-ID collision conservatively uses
budget. Links, unreadable data or more than 100,000 walked entries refuse with `task_evidence_unknown`.
Record `task_evidence_budget_exceeded` and its lower-bound category totals, requested and allowed
bytes in the task report. Preserve previous evidence. Changing the results folder does not reset
the budget. One admitted run can overshoot before the existing pack checks run.

Run task checkpoints in your assigned worktree with `--expected-source-sha <full SHA>`
set to committed HEAD. The default `head` source mode records HEAD and checks for
tracked changes and hidden index entries from Git's worktree top level, even
when `--repo-root` names a subdirectory. The source observation records that
top level as `worktreeRoot`. It skips inventory and content reads
of ignored and untracked paths. A head-mode receipt with tracked edits fails
commit binding with `report_failed`. The validator prints `sourceMode=head` or
`sourceMode=strict`. Historical receipts without a mode retain ordinary validation
outside the Merge invariant gate.
`--clean-source` and the PowerShell `-CleanSource` switch are deprecated no-ops.

Builds are warm (operator, 2026-12-21: "I trust warm builds in dotnet"). Every build, rc and
nightly qualification included, writes the project's standard `bin/` and `obj/`, so a later build
of another commit reuses MSBuild's incremental state. The `-> bin-<name>/` cell of a row and
`--output-path` only name the build in the receipt, the evidence pack and the build log folder.
Rows of one run that share a project and repeat count share one build. The run owns no build
output and deletes none: `--clean-outputs`, `--clean-on-red` and `--keep-outputs` are accepted
and change nothing. For a clean build, delete the project's `bin/` and `obj/` by hand first.
A `--no-build` row runs what the project's `bin/` holds; the build record in `obj/` says whether a
checkpoint build at this source and with these properties produced it, and a strict replay
(`--expected-source-sha` or `--repeat`) refuses `build_source_mismatch` when it does not.

Merge invariant producers must pass `--strict-source` so their receipts carry
explicit `sourceMode=strict`. Use `--strict-source` (PowerShell `-StrictSource`) for other Merge or rc/nightly checkpoints.
Strict mode takes no value, makes the head-mode tracked-file checks and builds warm, in place, in the caller's worktree.
Its former `detached` value, which built each row in a tool-owned copy of the
commit, was removed on 2026-12-14 (operator: always warm builds, no custom
checkouts); the row verb now refuses it as invalid input, exit 2. Receipts that
value produced still read: the validator keeps checking their `cleanSource` and
`externalInputs` fields. Leftover `<temp>/antiphon-clean-source-*` directories
and their `.git/worktrees` registrations from earlier rows of that mode are no
longer reclaimed automatically: remove each directory by its exact path, then
prune the stale registration with `git worktree prune`.

`report_failed` means the overall report failed even if a selected row was green. A failed
strict report lists the green rows it cannot certify. A strict run over two or more projects also
writes `projects/<project>/report.json`: the run's facts with only that project's rows and builds, and
its own verdict. `validate` reads it like any other report, so one failed project leaves the others'
receipts valid. Failure texts stay in the run's own report. At an rc cut, follow the
[group and lane recovery procedure](orchestration-loop.md#rc-cut-receipts) before retrying.
Use the build log and row state to diagnose the failure. After a refusal, collect a new receipt
from the exact missing row.

TUnit 1.44 reflection discovery (not re-measured on 1.95.10) rejects an assembly when its full path contains
the substring `ref` (not just a reference-assembly directory). Keep checkpoint output
names free of that substring: use `bin-c0824-s5b2-a/`, for example. A rejected entry
assembly can leave discovery with zero assemblies and throw `SemaphoreSlim`'s
`maxCount=0` error before any test or TRX. Changing test concurrency does not repair
this path exclusion. CARD-0824 continuation 3 observed this on the planned
`bin-c0824-ref2-a/` output; the exact test filter and assertions remain unchanged.

CARD-1531 separates admission from execution. `--total-timeout` is the charged
execution allowance (existing selected-estimate derivation when omitted).
A plan may set that allowance with a `totalTimeoutMinutes: N` line in the
`### Checkpoints` section. The default is `max(30, 2*sum+10)`; an explicit value below `2*sum+10` is refused as
`checkpoint-total-below-derived` unless that section also sets
`totalTimeoutOverrideReason`. CLI `--total-timeout` is checked the same way when
a selected row has a positive estimate; `--total-timeout-override-reason` is that
reason. A request that already carries `TotalTimeoutMinutes` is unchanged. An
existing whole-Unit row stays valid. `timeouts.totalMinutes` remains a legacy field
unused by scheduled execution.
Only the union of intervals where every runnable activity waits for broker
admission and no driver/preflight/settlement work runs is excluded. A queued
sibling never extends a running driver's deadline. `build.slotWaitMinutes`
(default 45) bounds each complete acquisition, including pending HTTP calls.
`--hard-wall-timeout` overrides optional positive `timeouts.hardWallMinutes`;
when absent the independent wall cap is execution allowance plus one admission
allowance. Explicit invalid total/wall CLI values or wall YAML values refuse.
Row/build deadlines and source/output custody remain unchanged. Admission expiry
is exit 4, execution/wall/local deadline expiry is exit 5 (including build expiry),
owner cancellation is 7, and direct caller cancellation is 130, after joined cleanup.
State/report `budget` records wall, execution, admission-only union, limits and
terminal reason; nullable row/build `executedSeconds` and `wallSeconds` preserve
unknown timing in old receipts. `CHECKPOINT-TIMING` carries elapsed seconds;
the original `CHECKPOINT executed=` token remains a test count. Partial canceled
waits are retained. Optional baseline comparison shares the remaining budget;
expiry does not grant a fresh cleanup-command allowance. Final receipt and
bounded teardown work may finish after the cancellation deadline.

A child that left the row's process tree (`setsid`, `nohup &`) can keep the output pipe open after the command ended or
the limit was reached. On Linux and macOS the row then ends within a few seconds, with the command's own exit code or the
timeout. `CHECKPOINT-PIPE <row> output pipe held by pid=<pid> name=<name> ended` in the console, the log and `report.md`
names the holder, never its arguments (CARD-0774). Only a process proven to be the row's is ended: a descendant of the
live command, or one that carries the row's `ANTIPHON_CHECKPOINT_CHILD` marker in its environment. macOS hides the
environment of its own programs, so there the row's pipe as stdout or stderr is the proof. Any other holder, and a shared
compiler or build server, is `left running`. A writer that cannot be seen (a setuid program, another user's) is `a process
this user cannot see`; the row ends about ten seconds after its command, once the command's own output has arrived. A row that is canceled or reaches its
limit also ends a daemon that it started first, even one that holds no pipe; the row's log names every process that ended
with the row. Output that cannot be written (a full disk) ends the row at once. Windows rows are unchanged: they keep the
job object and the sweep described below. When the detached executor cannot start at all, `wait` names
`executor-start.log` in the run directory, which has its stderr (not on Windows).

`tools/Antiphon.Checkpoints` (`dotnet run --project tools/Antiphon.Checkpoints -- <verb>`) reads the plan's `### Checkpoints` table and runs it. The command every delegate uses is `run --plan <plan.md>`: that is `start` plus `wait`. `start` validates the table, writes `.antiphon/checkpoints/<run-id>/`, shadow-copies the tool, and launches a detached executor (`setsid` on Linux; on macOS, which has no such utility, the executor calls `setsid(2)` itself first; `CreateProcessW` with `DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP` and never `CREATE_BREAKAWAY_FROM_JOB` on Windows). A checkpoint row is not that launcher: on Windows the row starts with `Process.Start`, then the driver assigns the process to a kill-on-close Job Object on a best-effort basis. Executable test and build rows pass an argument list. A command row passes `cmd.exe /d /s /c` a raw command with one outer quote pair. CMD strips the outer pair so the row's original inner quotes can reach the shell intact. A child spawned before that assignment, or by a package alias such as the MSIX `pwsh` stub, can escape the job; timeout and cancel still sweep the process list and the redirected pipes are abandoned after 10 seconds. Linux and macOS rows prove membership per process instead (`CHECKPOINT-PIPE`, above). `wait` prints one `HEARTBEAT` line a minute and, when the run finishes, the report. An explicit `wait --run` whose resolved directory is missing returns exit 2 with that path. A starter reserves the directory before publishing state, so a reserved directory can still be starting. `wait --max-wait 570s` returns exit 75 while the run is still going; call `wait` again. A foreground call capped near 600 seconds cannot hold a long run, so do not end the turn while `wait` reports running — `stop <run-id>` if you must abandon it.

One run per committed slice group (`--after S1-S3` or `--rows CP-1,CP-2`). Rows overlap (two at a time on Linux, one on Windows). Builds never overlap in one run. Every build of a project writes the same output, so a second build of one project (another `Repeat`) starts only when the rows of the first have ended. A run, and a row that builds, hold `antiphon-build-output.lock` in the worktree's git directory until their last test host has ended; rows with `--no-build` share it. A second run or row waits for it with `BUILD OUTPUT waiting` lines, at most the slot wait, then ends with exit 4 and `reason=output_busy`; nothing is built over a loaded output. A row that a test or a command row starts in the same worktree runs under the hold of the run or row above it (`ANTIPHON_CHECKPOINT_OUTPUT_LOCK` carries the lock file and the holder's token), and such rows take turns; a value for another worktree or from a holder that has ended does not count. An ordinary `dotnet build` does not take the lock. A build's deadline is the largest deadline of the rows that need it, at least 15 minutes and at least `timeouts.rowMinutes`; `--row-timeout` replaces it exactly as it replaces a row's deadline, and `report.json` records it per build as `deadlineMinutes` (CARD-1356; `RunSchedulerTests.build_deadline_is_the_largest_dependent_row_timeout_and_the_row_override_replaces_it`). The scheduler holds one build lane and starts at most one `dotnet build` at a time, in the order rows first need the builds. Rows whose build is done may run beside the next build. `tests/Antiphon.Agents.Pty.Tests`, `tests/Antiphon.PtyHost.Tests`, and `serial: true` rows run alone, builds included; `--serial` makes every row exclusive, so the run does one activity at a time. `report.json` carries `maxConcurrentBuilds` beside `maxConcurrentRows`; `wait` prints a needed pending build as `<id> queued` until the lane is free (CARD-0810). The build is `dotnet build <project> <properties> -nodeReuse:false -maxcpucount:<n> --nologo` and the run `dotnet run --project <project> --no-build <properties> -- ...`, with no output, artifacts or intermediate path: every project, references included, builds into its standard `bin/` and `obj/` (operator, 2026-12-21). On Linux, `Directory.Build.props` names the compilation-reference copy `compilation-references` for every build (CARD-2368: the runner's workspace reset refuses any entry named `refs`). The guarantee is detection and reporting. A qualifying row (an expected SHA, or strict source mode) refuses a dirty tracked tree before the build with `source_dirty`. Both source modes check Git HEAD, tracked status and hidden index flags at the build and test boundaries: a tracked path that the build or the tests modify, delete or stage makes the row refuse with exit 2 and `reason=source_changed`, and its receipt does not qualify. The tool never changes worktree files or index entries to recover source; recovery is manual. Untracked and ignored files are never listed, read or hashed. Receipts use SafeWrite inside the evidence roots, and the build record uses it inside the project's `obj/`. CARD-1254 adds the separate, narrowly bound shadow-copy authority described below.

**Sole ownership (CARD-2590).** A task owns its worktree and a checkpoint run owns its run and evidence folders for their lifetimes. Only git operations the owner runs, such as merges and commits, may touch them concurrently. An outside process creating, linking, staging or replacing files there is [**UNSUPPORTED**](project-context.md#threat-model-operator-decision-2026-11-29) and can cause unexpected state and behaviour at the operator's own risk. Check containment, links and content once when admitting a path for cleanup. Never repeat the check to guard against that outside writer. Delete files individually and directories nonrecursively. Leave unknown or changed paths in place.

CARD-1734: an MSBuild `Exec` that launches a separate `dotnet build` does not inherit
the parent's global artifact properties. The SessionRunner test helper explicitly
forwards `UseArtifactsOutput` and `ArtifactsPath` when enabled. `CheckpointColdBuildTests`
keeps the real-tampering case: a build that changes a tracked file leaves a red terminal
report with `source_changed`.

Strict source per scheduled Merge or rc build (`run`/`start --strict-source`) is the head-mode capture: HEAD, tracked status and hidden index flags before the build, before launch and after the run, labelled `sourceMode=strict` (operator, 2026-12-21). No file outside git is listed or hashed. The write roots are `bin/` and `obj/` beside each statically visible project. `build.admissionHash` (`stat` or `strict`) is still validated for older manifests and changes nothing.

Before the build the write-root preflight refuses `tracked` when a tracked path sits under a build output directory (`OutputCleanupTests.build_refuses_tracked_output_before_the_driver`, `OutputCleanupTests.referenced_project_tracked_output_is_refused_before_the_build`).

The tracked-path question behind that refusal, and behind every guarded write and delete (`SafeDelete`, `SafeWrite`, the output ledger and the tool-copy authority: is any index entry of the owning checkout equal to the path or under it, what `git ls-files -z -- <path>` would print), is asked once per write and once per delete (group-110 round 36, owner decision 2026-12-17): a write asks at its first check, naming the destination (an entry equal or under) and each missing ancestor up to the first existing entry (an entry equal) in that one query (so a deleted tracked file `a/b` refuses a write to `a/b/c`, while an unrelated deleted tracked `a/x` does not refuse a write to `a/y/z`), and its parent walk before the temporary and the CARD-1199 recheck after it repeat every other check (roots, links, existence, creation record) but not the lookup; `CreateFreshDirectory` asks once for the directory, not again for its owner marker; a delete asks at its first evaluation, and the recheck after `beforeDelete`, the ledger's or tool copy's root check and each entry's preflight do not ask again (an entry lies under the root). A path that becomes tracked during one operation is not caught: the accepted residual risk. Custody asks it through one intent interface, `ICheckpointTrackedPaths` (`CheckpointCleanupContext.TrackedPaths`), and never reads git or the index itself. The real answerer, `CheckpointTrackedIndex`, uses a process-wide cache of each checkout's parsed index path set (`TrackedIndexCache` in `src/Antiphon.GitInProcess`): a load opens the checkout with libgit2 (its owner validation and trust decision, git-file and work-tree resolution), reads `<gitdir>/index` and parses it in process (versions 2, 3 and 4, every stage, gitlinks; LibGit2Sharp's own index enumeration is not used, because it reports zero entries for a split, sparse or corrupt index), then disposes the repository, so no handle outlives the load. Each lookup compares a stamp of the index file, the checkout's `.git` entry and the repository config files (size, last-write and change times and file id: the Windows volume serial and file index, the Linux device and inode) and requires that no `sharedindex.*` is present; any difference reloads. A stamp that cannot be read for any reason but a missing name (Windows `ERROR_FILE_NOT_FOUND`/`ERROR_PATH_NOT_FOUND`, Linux `ENOENT`/`ENOTDIR`) refuses the question (`stamp <file> error <code>`), never reads as "no index"; Windows stamps go through the `\\?\` prefix. The file id alone is trusted only on a local NTFS volume (its 64-bit id carries a sequence number; a share that reports NTFS is not local); on any other filesystem (Linux, where an inode can be reused at once, and ReFS, FAT or network volumes on Windows) an index whose change time (ctime, Windows ChangeTime, which a writer cannot put back) lies within two seconds of its load is not reused, a change time of zero (FAT and exFAT, or a statx without `STATX_CTIME`) or one before the last write is never aged into reuse, and with no file id nothing is reused. At most 64 checkouts are cached; the least recently used is dropped. On Windows a path that matches a tracked entry ignoring ASCII case is tracked (NTFS opens `C:\repo\SRC\x.cs` as `src/x.cs`); elsewhere the match is exact. Known limitations, refused (the path is left in place with `tracked-index-refused: <why>`), never answered and never handed to git: a split index; a sparse index; any other required index extension or an index version other than 2 to 4; a checksum mismatch (an all-zero checksum written with `index.skipHash` is accepted, as libgit2 and git accept it); an index of 0 bytes or over 1 GiB; an entry name that is empty, absolute, holds a control character, an empty, `.` or `..` part, or is not UTF-8; unknown extended entry flags; a bare repository; `core.worktree` (submodule git directories included); a `.git` file naming another checkout's git directory, or a work tree libgit2 resolves elsewhere than the checkout (a renamed linked worktree whose `.git` file names its own git directory is read); a reftable ref store; a non-SHA-1 object format; a path outside the checkout as spelled; any repository libgit2 will not open, including `extensions.partialclone` (git 2.56 no longer writes that key for `clone --filter`, so such clones open) and an ownership refusal. libgit2's ownership decision is accepted as is, including a `safe.directory` entry from global or system config; non-ASCII case variants on Windows and case-folding directories on Linux or macOS are not detected. Shallow clones, grafts, replace refs, sparse checkout without a sparse index and worktree config are answered. Git answers instead (the hardened child, `--icase-pathspecs` on Windows plus the Unicode `FoldedMatch` listing) only for a caller that names its own git executable and for a context with no answerer (a test's git runner or modelled filesystem, or `ANTIPHON_GIT_INPROCESS=off`). Custody logic tests answer from the shared in-memory git model (`InMemoryCheckpointGit` as `ICheckpointTrackedPaths`), which refuses any checkout it does not model rather than calling it untracked. `SafeDeleteTrackedPathDifferentialTests` (checkpoint contracts) pins the supported answers against git and each constructible limitation as a refusal; `CheckpointGitFidelityTests.tracked_path_answers_alike` holds the fake to the real answerer.

For a Merge or rc plan, write the manifest with `import --plan <plan> --out <file>` and run it with `--strict-source`.

For acquisition, the 60-second grace starts with the first transport failure or 5xx after the most recent busy answer. A busy 409 resets it; the overall busy wait still uses the configured slot wait limit. A 5xx in the current grace window ends in refusal if no later busy or grant answer clears it.

Exit codes: 0 green, 1 failed tests, 2 invalid manifest/build, missing/malformed required receipt or TRX, or a detected tracked change, 3 `minExecuted` or roster miss, 4 slot timeout, 5 row or total timeout, 6 a recorded executor-crash code or a dead executor whose refreshed state has no `phase=done`, 7 verified terminal owner (owner-ended), 8 reserved legacy code, 9 launcher could not build or start the tool, 10 owner could not be verified (owner-unverified), 11 verified assignment was replaced or its credential revoked (owner-replaced), 75 the wait limit elapsed before a dead observation. A bound owner read has a 12-second HTTP deadline and a three-minute uncertainty budget; each failure is recorded in `executor.log`. Existing work runs during uncertainty, and new launches wait for a live answer. When the budget expires the run is owner-unverified and new launches stay blocked, and the guard keeps reading the owner. Verified settlement or replacement cancels running drivers and releases their slots. A 401 or 403 after a successful task assignment check is credential revocation. A denial before verification refuses admission. Live readers of executor.log, including wait, must open it with FileShare.ReadWrite | FileShare.Delete while the writer still holds the file. The run exit is the highest of 8, 2, 6, 4, 5, 1, 3, 0 for unbound runs; the applicable owner exit takes precedence when bound ownership ends or cannot be verified. Reruns happen only for names passed as `--known-flaky` (or `rerun.knownFlaky`), once, method-scoped, and the report prints `RERUN` lines with `reruns=1`. For failure attribution, `--baseline <ref>` runs a diagnostic in a tool-owned detached worktree at the base commit and labels each failure `INHERITED` when the baseline reproduces it, `UNPROVEN` when its one baseline sample passes, or `NEW` when the test has no matching execution in the baseline result. The report and `baseline/classification.txt` carry the same label. The default samples each affected class once. The task receipt still comes from the assigned worktree. That worktree is `<temp>/antiphon-checkpoints-baseline/<run-id>/baseline-<suffix>`, `<suffix>` being the build id after `bin-` (CARD-1231): `TestLaneCategoryGuardTests` and other repository censuses skip a path with a `bin`, `obj` or `bin-*` segment, so a checkout named after the build id scanned nothing at the base and that historical run mislabeled a baseline failure as `INTRODUCED` (`BaselineComparerTests.red_at_base_census_is_inherited_when_the_census_skips_build_output_folders`). Keep the checkout path free of such segments. The same guard also misread text fixtures as test classes; that is a separate fix (CARD-0507 S1, for the CARD-1155 fixture). The report is `report.md` and `report.json` under the run folder. A red run keeps `failures.md`, the TRX, console logs, `host.txt`, and `git.txt`. A green run with `--clean-outputs` can reclaim unchanged tool-created output entries in the same process. The executor that created a fresh build output root adopts what the build wrote into it when it seals the root after the green build, recording size and SHA-256 then (CARD-1242), only for entries inside the seal-time custody window above (or, for new host-written entries, the custody window ending at the driver-observed host exit, CARD-1368): on Linux an owner-only root, the tool uid, ctime inside the window and mtime not after the exit; on Windows a regular single-link file or directory that is not a reparse after the observed build exit. An entry outside that window, an already recorded entry changed after the seal, a link, a tracked path or a tree over 10,000 entries still refuses and is left for manual removal. The executor never deletes its own shadow copy. `wait` reads `state.json` and observes the executor. When that observation is dead and the phase just read is not `done`, including a missing, empty, malformed, or unreadable state file, `wait` reads `state.json` again. Nonregular state files and malformed row/build identities instead refuse immediately with a named exit 2 before cleanup. Finish can publish `phase=done` after the `done exit=` log line in the same window the process exits, so the first read can still show an earlier phase. When the refreshed phase is `done` and the observation is dead, `wait` returns the recorded exit code, including non-zero codes such as a stored 2 or 6, only after validating both report files, their digest, source and terminal exit binding. Missing or mismatching receipts return 2 with a named reason. CARD-1254 persists the starter's verified creation inventory in `tool-copy-authority.json` before launch intent, with its SHA-256 bound in `ownership.json`. A separate wait process can remove that exact run's unchanged `tool` child after proving executor death. It retains copies with missing, malformed, changed or foreign authority, changed/added entries, links, tracked paths or replaced directory identity. Legacy copies without durable authority still need current-process creation records or manual removal. When the refreshed phase is not `done` and the observation is dead, `wait` returns 6 and prints `executor died without phase=done`. Exit 6 has two origins: that fallback, where a dead executor's refreshed state has no `phase=done`, and a recorded exit code 6 on a `phase=done` state. An executor exception sets `phase=done` and exit code 6 and tries to write that state before returning 6; when the write is what `wait` reads, `wait` returns the recorded 6. When the observation is not dead, `wait` does not return the recorded code or 6; if the wait limit elapses it prints `STILL RUNNING` and returns 75, including when `phase=done` is already stored and the process is still alive, and when the observation is unknown or a reused pid. Tool cleanup for `<run>/tool/` runs on both dead returns; the receipt can report the directory removed, already absent, retained, or failed. `start` retains pre-existing run directories. `clean` prints the directory and requests manual removal; persisted state and generic output ledgers do not confer deletion authority; the run-bound shadow-copy receipt is the specific exception.

CARD-1254 shadow-copy safety boundary: only paths copied and recorded by the starter are sealed; no disk record is imported into SafeWrite's generic creation registry. The cleanup gate, executor-generation check, current-image veto and SafeDelete Git/link/containment checks remain in force. Inventory and bytes are checked before cleanup and again per entry; files are unlinked individually and directories removed nonrecursively. The receipt and ownership journal share the OS-account trust boundary: their hash detects changes to the receipt alone, not an actor able to forge both control records. Cooperating writers use the gate; there is no atomic filesystem transaction against a hostile same-account writer. Linux directories bind device/inode; the portable fallback uses creation time and requires native Windows qualification. A definite native launch refusal now records `not-started`; ambiguous launch or failed custody publication remains retained.

An executor that receives an unassigned result or denial before verifying its
pinned assignment records **10** (`owner-unverified`). The same result after
verification records **11** (`owner-replaced`).

`report --merge` preserves terminal owner codes and reasons from contributing
runs, including when all selected rows passed. The merged verdict orders
**11**, **7**, and **10** before the ordinary row outcomes. Replacement gives the
most specific explanation, and confirmed settlement outranks an unverifiable
owner. For equal owner codes, the latest contributing run supplies the reason.

CARD-1307 caller cancellation returns **130**, with `canceled: caller-requested`.
Work verbs install a `Console.CancelKeyPress` handler for their invocation and
remove it on exit; repeated interrupts cancel the same token. Internal `hold`,
`smoke-write` and `smoke-detach` helpers keep their existing signal behavior.
Canceling `run` or `wait` stops that observer; the detached executor continues.
Keep the printed run ID for a later `wait --run <run>` or explicit `stop`.
Direct `row` cancellation reaches slot probing, acquisition and its driver.
A supported `stop` holds the run's terminal-publication gate while joining the
executor, rereads its last progress, and publishes a canceled `phase=done`
receipt with exit 130 and reason `supported-stop` before releasing a waiter.
The stop command itself returns 0 on successful teardown/publication. Completed
TRX counts remain known; unavailable counts remain null. Direct executor failure
and cancellation reconstruct the same manifest/source/build identity fields.
Reports carry run ownership markers so a stopper can replace its own provisional
report pair; either foreign destination refuses before either half is replaced.
Existing unmarked completed receipts remain readable. Both green-source
validators reject a terminal failure reason even if exit/verdict are forged green.
A directly canceled executor joins scheduler/driver and lease cleanup before
attempting non-green terminal state/report publication with exit 130 and reason
`caller-requested`. Receipt write refusals remain diagnostic failures; an exit
code alone does not prove successful terminal persistence. Cooperative cancellation
may wait for bounded synchronous custody operations. Internal receipt deadlines,
row/total timeouts, owner settlement, crashes and max-wait retain their existing
codes unless the caller token itself is canceled. Exit 130 is an invocation
outcome and is not added to row-result precedence.

CARD-1307 sealed tool removal publishes `<run>/tool-removal-started.json` under the
cleanup lock after dead-owner and full authority admission, before any tool unlink.
It records the run, tool path and authority digest through ordinary safe-write
ownership. Failure to publish permits no tool deletion. The marker stays after
successful removal and records process interruption, not power-loss durability.
If removal fails or a later invocation finds that marker beside a remaining tool,
cleanup returns non-clean `Refused` with `tool-removal-incomplete`, paths and manual
inspection guidance. The tool may be partially removed; the marker can also precede
the first unlink. No retry imports or reseals the incomplete inventory, and marker
presence never grants custody. Invalid or linked markers remain refusals.

To recover, establish executor death and inspect containment, links and the remaining
files before manually removing that specific tool residue. Keep the run receipts,
ownership seal and removal marker. The run directory also retains `.terminal-publication.lock`, the terminal-publication gate left after stop or receipt publication (CARD-1734). When `phase` is already `done`, `stop` and `wait` validate that receipt, including nonempty `report.json` row and build identities, before opening the gate. A refusal returns exit 2 and does not create the lock (CARD-1772). A later `wait --run <run>` can observe
`AlreadyAbsent`; `clean` still requires manual removal. Deleting the marker,
editing/resealing the inventory or importing it into creation records is not recovery.
Legacy unsealed copies retain their current-process ledger behavior.

`import --plan <plan.md>` writes the same manifest as YAML under `.antiphon/` when a row needs `knownFlaky`, `serial`, or a timeout pin. A legacy eight-column table (minutes stored under `Min`) is refused until the time column is renamed `EstimatedMinutes` (CARD-0617). `import` treats 45 minutes as an advisory threshold: imported row timeouts are `max(15, 3 * selected EstimatedMinutes)`, using the platform-selected estimate. Estimate 15 gives 45 minutes without a warning; estimate 16 gives 48 minutes with a warning suggesting a split. Row timeouts are not capped at 45 minutes; positive explicit timeouts are used unchanged, and the optional `TimeoutMinutes` column is how a plan supplies one. Without an estimate the manifest fallback is `max(15, manifestDefault)`. The independent total-run deadline still applies and can stop a row earlier. `import` also warns when a row names more than four land classes. It also warns, without changing the exit code or the manifest, when a row defines a second build equivalent to an earlier one: a different `bin-<x>/` id with the same project (separators, a leading `./`, a trailing `/` and a `<Dir>/<Dir>.csproj` file name normalised, case-insensitive), the same expanded `After` and the same `Repeat`; the warning names the Build cell to write: the earlier `CP-n` id, or the earlier `<project> -> bin-<x>/` cell when that row id is not `CP-<digits>` (CARD-1493). Builds in different `After` groups are never equivalent. A land row stays at about 120 `[Test]` methods. `row` runs one row; `scripts/run-checkpoint.ps1` is its launcher (unit 20). The repo tool manifest does not list this package until a feed exists; prove the package with `dotnet pack` and `dotnet tool install --tool-path`.

**A row whose class moved to another test project.** `run` and `start` send such a row to the project that compiles the class. They look the class up in the sources under `tests/`, read the Compile items of the test projects to find who compiles it, and take only a project that `tests/test-selection-policy.json` lists as an unattended suite. This happens once, after the plan or manifest is loaded and before the run folder exists, so the build, `manifest.resolved.yaml` and the receipt all name the project that ran. `import` prints the same lines and still writes the plan's own rows.

| Row | What runs |
|---|---|
| Every class is in the row's project | The row as written. Nothing is printed and the receipt is unchanged. |
| Every class moved to one project | The same id, filter and `Min` in that project. |
| The classes are in several projects | One run row per project, `CP-7.server.landdelivery.tests` and so on. Each part must execute at least one test, and the row's `Min` applies to their total. A total below it is exit 3 with `redirect-total-below-min`. |
| A class is declared nowhere | The row as written, so it fails. The line says whether `tests/checkpoint-retired-selections.json` lists it. |
| An ambiguous name, a wildcard, another namespace, a class of the same name in a namespace the row's project does not share, a manual suite or a filter that names only methods | The row as written, with a `CLASS-OWNER` line that gives the reason. |
| A strict-source or `--baseline` run, a `CP-merge-*` or `CP-invariants-*` row, a repeated row or a conditional-skip row | The row as written, with a `REDIRECT REFUSED` line. |

Each redirect is a `REDIRECT <row> class=... from=... to=... runs=...` line in the output and in `report.md`, and an entry in `redirects` in `report.json`. `validate --rows CP-7` answers for a split row from its parts and refuses a receipt whose parts or total do not hold. Select a split row by its plan id, not by a part. A stated total timeout is not raised for the extra parts, so a split row can need a larger one. The `row` verb runs the project it is given. Repair the plan when you next edit it; the redirect is for rows nobody has touched since a split. The code is `RowRedirects` in `tools/Antiphon.Checkpoints/Manifest`.

### CARD-1545 CP-30 census scope (CARD-1645)

`scripts/antiphon live-lane-census` (CP-30; until W2-nightly S25 it was `scripts/test-live-lane-manifest.ps1 -Case FullCensusUnchanged`, now `LiveLaneCensus` in `scripts/lib/Antiphon.Nightly/LiveLaneCensus.cs`) is a commission-scoped historical check. It proves that the S1 commission introduced no drift relative to the landing target. It does not compare against a seed of the caller's choosing, and it is not a check to re-run on later trees.

- **Scope line.** The command first prints `census scope=commission not-run-on-later-trees`. The same line names the seed, the pre-S1 base, the head, `target=<ref>@<sha>`, the fixture blob and `fixture=unauthenticated`.
- **The fixture is not authenticated.** It is a committed blob the seed author wrote. A Review compares that blob with an independent CP-27/CP-28 recapture before relying on it.
- **Target ancestry.** The S1a group fetches `origin master`. The census then refuses `pre-not-on-target` when the pre-S1 base is not an ancestor of `refs/remotes/origin/master`, and `target-unresolved` when that ref is absent.
- **Later trees.** The census refuses `later-tree` in two cases. The first is a candidate that has merged target mainline commits from after the seed, for example a subject merged with a newer master; this applies even after a no-ff land. The second is an unlanded candidate whose merge-base with the target is past the seed.
- **Re-seeding.** Do not re-pin the census to make a later tree pass. Re-seed at the merge-base instead.
- **Residual.** A tree that is already on the target, such as the master tip, is not diagnosed. CP-30 is simply not run there.
- **Declared additions.** A declared addition is identified by project, namespace, class and method together. A twin elsewhere is `undeclared-new-uid`, and a declared identity absent from the after set is `declared-additive-missing`.
- **Witnesses.** Synthetic engine and scratch-Git witnesses carry these rules: `LiveLaneInventoryTests.CensusAdditiveIdentity` and `LiveLaneInventoryTests.CensusTargetScope`. `LiveLaneCensusTests` pins the seed lists, the declared pre-S1 base, the policy hash and the refusal without a context.

### Live-lane sink audit residuals (CARD-1645)

`tests/Shared/LiveClaude/LiveClaudeSinkAudit.cs` gates `LiveClaudeEvidenceWiringTests.CanarySinksCannotBypassSanitizer` (Pty canaries) and `LiveLaneEvidenceTests.C680EvidenceIsSanitized` (the C680 watchdog and its diagnostics file). It is a closed allow-list: screen-derived text that reaches a call, a creation, a throw, a ref/out argument or a non-local store counts as `Escape` unless the target is allow-listed. The rules below close the CARD-1645 review round 1 holes:

- **Walked helpers.** A helper is resolved by its declaring type and argument count. A bare or `this.` call reaches the caller's own type or an enclosing local function. `receiver.Name(...)` reaches a helper only when the receiver's innermost visible declaration (local, field or parameter, or `var x = new T(...)`) is a type declared in the walked roots. A same-named method elsewhere never launders `output.Write(...)` or `s_log.Append(...)`.
- **Lambdas and queries.** A lambda that is handed tainted text through the receiver or a sibling argument gets tainted parameters. The one reviewed exception is the `write` callback of `ClaudeBlockingPromptDetector.ClearStartupTrustPromptAsync`, which only ever receives `ClaudeTrustDialogKeys` constants. Query range variables (`from`, `join`, `let`, `into`) over tainted text are tainted too. A method group passed as the delegate of a listed delegate-taking call (`ForEach`, `Select`, `Where`, `Any`, `Exists` and similar) counts unless it resolves to a walked helper.
- **Stores.** An element or member store stays local only through a local that created its object in place, and buffer-mutator exemptions follow the same rule. An alias (`var bag = TestContext.Current!.ObjectBag`), a parameter or a catch variable (`ex.Data[...]`) counts. So does a `ref` or `out` argument that is not a local or a discard, when the call carries taint. A store into a name is local only when the innermost declaration visible at the store is a parameter, local, pattern, loop or catch variable; a same-named parameter or local elsewhere in the walked root never vouches for it, so a field `X` store counts even when another method or lambda declares an `X`. `_` with no visible declaration is a discard only when no member named `_` is in the file: any member named `_` (field, property, primary-constructor parameter) turns `_ = screen` and `out _` into a counted store, while a lambda, local-function or method parameter named `_` shadows it only inside its own body.

Known residuals, each counting 0 today:
- Bool-predicate leaves (`Contains`, `StartsWith`, `Any`, `Exists` and the rest) are matched by name on any receiver, so a sink method that happens to share one of those names is exempt (`s_sink.Contains(screen)`).
- Reviewed screen readers and text transforms are matched by exact call text, so an unrelated type spelled the same way would also match.
- A member store on an object created in place is local, so a property setter with a side effect is not seen (`var h = new Holder(); h.Text = screen;`).
- A method group handed tainted text by a call outside the listed delegate-taking leaves (for example `Aggregate(seed, OtherFile.Log)` on a tainted receiver) is not counted.
- Text that leaves through a `ToString()` override, an operator, an implicit conversion or an event is not modelled. Neither is a `ref` argument of a constructor.
- A field or property named `_` declared in another file (the other half of a partial class, or a base class) is not seen, so `_ = screen` there is still read as a discard.

Fail-closed approximations, which over-count rather than launder:
- Taint is tracked by simple name across every walked root.
- Declarations are resolved syntactically, within the file. A pattern variable's scope is approximated by its nearest block.
- Properties, `using static` members and inherited members are never treated as walked helpers.
- Method roots (the Pty walk) declare no walked types, so every receiver helper call there that carries taint counts.

## OS branch witnesses

For a platform-only test, call `NativeWindowsGate.Require(reason)` or
`NativeLinuxGate.Require(reason)` before any native work, or use `[NativeLinuxOnly(reason)]`
to skip before fixture setup. Keep the reason literal and the release roster and policy in sync.
The gate appends ` [requires:windows]` or ` [requires:linux]` to the TRX reason. Only a skip
for the other host reduces the checkpoint minimum, and at least one test must run.
Receipt validation rejects a row with zero executions even if every skip is on the roster.
Keep missing tools and privileges separate and unmarked. When converting a raw OS skip,
lower that project's ceiling in `PlatformSkipGuardTests`.

For each changed OS-selected production behavior, Code and Review must identify
its real runtime object from the **production factory/property**, the selected
branch and the discriminating input. Inspect the test that drives that object
through production and asserts both setup and observable result. A seam or mock
may supplement this witness but cannot replace it. Audit changed helpers and
their OS-gated callers even when the OS check itself did not change. This is a
changed-behavior obligation, not a repository-wide coverage campaign.

For optional configuration, absent, empty and value are different states. Remove
the key and assert absence before the call; an empty assignment is not removal.
CARD-1525 corrected the CARD-1506 incident premise: the old script already used
real `ProcessStartInfo.EnvironmentVariables`, but every case assigned the opt-out
key. The missing absent-input witness was decisive. CARD-1525 owns the runtime
repair and its reviewed file/method/SHA; do not credit an investigation diagnostic
or bind a speculative method as passing evidence while that repair is pending.

Force an existing OS parameter while retaining the real type when possible.
Native-only APIs require a separately scoped native witness with its exact OS,
source, command and budget; do not add a production bypass for testing. A native
witness not executed stays pending, never a passed skip. A Windows-native test
(DPAPI, ACLs, junctions) needs a runtime `OperatingSystem.IsWindows()` skip plus a
Linux rc exclusion row; `[SupportedOSPlatform("windows")]` only satisfies the CA1416
analyzer and still runs, and fails, on Linux (CARD-1811). Read runtime placement
from `GET /api/runner-defaults` and `GET /api/session-runners`; leave portable work
unpinned and use `--platform Windows` only for the native Windows piece.

Code records the following declaration in ignored JSON, then runs:

```sh
scripts/antiphon check-os-witnesses --base-ref <full-base-sha> --head-ref <full-head-sha> --evidence-path <ignored-json> --plan <repo-relative-plan.md>
```

(`scripts\antiphon.cmd check-os-witnesses ...` on Windows.) Optional `--repository` selects the checkout. Both refs must be full commit SHAs.
The checker reads Git objects at those revisions, including the plan at head;
unstaged source cannot satisfy it. It prints both resolved SHAs and preserves
candidate diagnostics even when a reviewer dispositions them. Exit 0 means
complete syntax/inventory, 1 missing/contradictory obligations, 2 invalid or
unreadable input. It never executes commands from evidence, authenticates a
receipt or proves runtime identity/reachability. Review inspects the diff and
callers, the real test and fresh checkpoint receipts; this lint cannot discover
all indirect OS dependencies. Existing land admission and receipt validation are
unchanged. Missing required execution remains verification incomplete under
[D-2](orchestration-loop.md#d-2-advisory-policy-card-1281); standing rule 4 still
owns `found`. A declaration saying `real-type` alone proves no execution.

The pinned test file must contain the exact declared test method or named script
case, the production type and factory in code, and each optional-input
`setupAssertion` as code (including the absent-key assertion). The bounded
declaration matcher recognizes attributed C# test methods and PowerShell
functions / `It`, `Run-Case`, or `Test-Case` declarations. It strips `//`, `/* */`,
`#` and PowerShell block comments with a deterministic scanner. C# `/* */`
blocks do not nest; PowerShell `<# #>` blocks do. Unterminated blocks refuse
with exit 2 naming the comment kind, including after otherwise valid code.
Quoted assertion arguments are preserved in the comment-free view and masked
in the executable-token view; `/*` or `<#` inside a closed string is literal
text, never a comment opener. C# ordinary/character literals use backslash
escapes, verbatim literals use doubled quotes; PowerShell single quotes double
and double quotes use backtick escapes, selected by the test path extension.
Unterminated literals and unsupported ambiguous forms (C# raw/interpolated
strings, PowerShell here-strings or quoted subexpressions) refuse with exit 2
and a reason. This bounded scanner does not guess where such strings end.
Quoted examples cannot supply executable tokens. This is lexical consistency,
not dataflow proof that the asserted setup reaches production. Review still
checks removal or never-assigned absence before the call and the actual outcome.

Version 1 fields (names and enum values are case-sensitive by convention):

| Record | Required content |
|---|---|
| Root | `version: 1`, `baseSha`, `headSha`, arrays `inspectedPaths`, `witnesses`, object `restartImpact` |
| Each inspected path | `path`, `disposition` (`os-gated`, `portable`, `test-only`, `removed`), nonblank `reason`, arrays `helpers` and `candidates` |
| Each candidate | `revision` (`base`/`head`), one-based `line`, `disposition: witness` with `witnessId`, or `disposition: non-behavior` with a reason |
| Each witness | Unique `id`, `sourcePath`, literal `branchAnchor` present at head, `targetOS`, `witnessKind: real-type`, `productionType`, `factory`, `testPath`, exact `testCase` method/script case, `setup`, `outcome`, `executionMode` (`portable-forced`/`native`), `checkpointId`, `input`, `nativeObligation` |
| Optional configuration input | `kind: optional-config`, `key`, `cases` containing `absent`, `empty`, and `value` states (multiple distinct values allowed); each has `state`, boolean `keyPresent`, nonblank `setupAssertion`. Absent has false and no `value` property; empty has true and `value: ""`; value has true and a nonempty string |
| Other input | `kind: other`, `description`, `setupAssertion`; Review checks that an optional read was not misclassified |
| Native obligation | `status: pending` plus `reason`, or `status: recorded` plus `executionMode: native` and `receiptReference`; both require `targetOS`, exact head `sourceSha`, `command`. Portable-only witnesses may use `status: not-required` plus `reason` |
| Restart impact | Boolean `required`, exact startup-path census `paths`, array `additionalPaths` for reviewed startup dependencies, `reason`; if required, a Windows `nativeObligation` at head |

Supported target OS names are Windows, Linux, macOS, FreeBSD, Android, iOS,
Browser and Other. Source/test paths must be regular files in pinned Git trees.
Removed paths are checked against base; renames retain old and new identities.
Every changed non-document path must be inventoried; only `.md`, `.rst`, `.txt`
are automatically documentation. Unknown extensions are explicitly reported for
classification. `helpers` names additional inspected paths for indirect callers.
Duplicate identities, stale candidates, contradictory dispositions and unknown
checkpoint IDs fail. Candidates are scanned in complete changed files at both
revisions and in named helpers. An unchanged OS guard in a changed file therefore
still needs an explicit disposition, without demanding a new test for unchanged
behavior. Deleted guards use a reasoned non-behavior disposition.

The bounded lexical scan recognizes C# (`.cs`, `.csx`), PowerShell (`.ps1`, `.psm1`,
`.psd1`), shell (`.sh`, `.bash`, `.zsh`) and JS/TS (`.js`, `.jsx`, `.mjs`, `.cjs`,
`.ts`, `.tsx`). Spellings: `OperatingSystem.Is*`,
`RuntimeInformation.IsOSPlatform`, `Environment.OSVersion.Platform`, `$IsWindows`,
`$IsLinux`, `$IsMacOS`, `$env:OS`, OS preprocessor guards with WINDOWS/WIN32/_WIN32,
LINUX/__linux__, OSX/MACOS/__APPLE__, `uname`, `$OSTYPE`, `process.platform` and
`os.platform()`. Comments/strings can be candidates; aliases and other spellings
can be missed. Keep candidate diagnostics and record reasoned non-behavior
exemptions instead of hiding matches.

Check startup impact for either side of a rename/delete touching `DevAspire.cs` (the `dev-aspire`
command since unit 37), `scripts/restart-apphost.ps1`, `scripts/build-slot.ps1`, `scripts/lib/**` (the AppHost commands are
`scripts/lib/Antiphon.Nightly/AppHost*.cs`, the worktree guard among them since unit 49 deleted `scripts/apphost-common.ps1`,
dev-aspire and its `run-apphost` wrapper `DevAspire.cs`), `Antiphon.AppHost/**` or a reviewed dependency.
Document/test-only changes can say not applicable with their actual census and
reason. Other matched paths require a native obligation; pending is valid lint
syntax, not permission for an rc pick. Follow the [native probe and restart
rehearsal](release-gates.md#startup-path-rc-picks) before publication/activation.

### Static plan-to-test coverage (CARD-0891/0901)

`coverage --plan <path> [--tests <literal.cs> ...] [--format text|json]
[--checklist <path>] [--repo-root <root>]` performs a read-only syntax lint. It imports
the checkpoint table through the existing importer, selects C# class declarations
under its named projects and literal Scope/implementation test paths, and binds each
Verification design promise to its named method. Class OR operands and trailing `*`
are supported; partial declarations are included. Unsupported category/command
selection needs explicit files and checklist bindings. Missing plan-selected files,
ambiguous bindings, malformed syntax, stale checklist locations and paths escaping
the repository (including resolved links) remain visible; explicit files do not erase
a missing selection. No driver, build slot, Git process or run-state write occurs in
this verb.

V/R paragraphs and tables, and PC tables, are read inside `## Verification design`;
checkpoint rows and fenced examples are excluded. Backtick methods, assertion/witness
labels and exclusion canaries are bound to their V/test. Unmapped legacy prose is
reported with original line/column coordinates. One inline `plan-coverage-v1` JSON
fence, or an external checklist, can add exact promises and map an exact legacy
clause. Its schema is `{version:1, items:[{id,test,kind,name,planLine,maps?}]}`;
kinds are `method`, `label`, `canary`, `member`, `empty`, `null`, `value`.
`test` is class-qualified; mappings supplement extraction and cannot remove a label
or canary. The empty string is a valid expected `value`, but never a label.
For prose expectations, map each exact original clause with `maps`, its current
`planLine` and the row's bound `test`; use separate typed items for a member and
its expected value. Remove code formatting from input spellings only. Keep labels
and canaries as obligations and distinguish future mutation errors from baseline
assertions. Stale clause text or coordinates refuse the checklist.

A PC table's separate detecting-filter cell binds one literal method using
`/*/*/Class/Method` or `/*/Exact.Namespace/Class/Method`. Qualified class names
are supported. Wildcards in class/method, OR/category/command selections, multiple
filters and conflicts with explicit methods remain binding findings. Mutation
cells supply no promises; target coordinates still refer to the expected-red cell.
Legacy explicit-method and V-reference bindings remain supported.

Declared V/R census promises are checked against distinct successfully bound method
obligations for the same ID, including continuation rows and additive checklist items.
In the class cell, `<class>` in a code span followed by `(N results)` counts results;
`(N existing)` counts methods. The literal sentence `All N class-qualified methods
in the checklist are required` declares the ID's total method count. Class counts
use the resolved declaring class; qualified/unqualified aliases count once. A class-cell
count is checked only when at least one method binds for that ID and class; a class-only
whole-class run census is skipped. The ID-wide total is still checked with zero bindings. A deficit
or surplus emits `CHECKLIST_COUNT_MISMATCH` at the declaration and exits 1. Result
counts support single-result methods and method-level `Arguments` attributes. Dynamic
data sources, Matrix/Repeat or class/parameter expansion emit
`CHECKLIST_COUNT_UNMAPPED` (exit 1); syntax cannot invent their execution census.
This checks the declared promise set. It does not infer that every current method
selected by a class filter belongs in an older frozen checklist. No declarations are added to the JSON report schema,
and a matching census adds no output records.

Version 1 checklists may explicitly promise `selectedClassCensus: true`, in either
the inline fence or the external checklist. Absence and `false` preserve legacy
behavior and report bytes. The optional key accepts only JSON booleans; duplicate
keys, unknown keys, malformed values and conflicting checklist sources remain
`CHECKLIST_INVALID` (exit 2). Upgrade/rebuild the reader before adding the flag to
a plan; older readers reject it. Historical plans remain unchanged.

The promise compares the union of directly declared TUnit test methods selected
by whole-class checkpoint rows with distinct successfully bound checklist
`method` items across V/R/PC IDs. It compares declaration identities, rather than
counts or display aliases. Prose, labels and canaries do not supply roster members;
helpers and unselected methods are extra members. Parameter expansion contributes
one declared identity; declared-result count validation remains independent.
`CLASS_CENSUS_MISMATCH` (exit 1) identifies each missing/extra method and its source
location. Missing members retain the earliest selecting CP's original location;
extra members retain the checklist requirement's location. A match adds no records
and does not prove PC reachability or change the missing-assertion count.

Static census supports assembly `*`, namespace `*` or an exact namespace, literal
or OR class operands and trailing class wildcards, and method segment `*`.
Project boundaries, nested class identities and partial declarations are retained;
loading a file does not select its siblings. Recognized `Test`/`TestAttribute`
spellings include TUnit.Core and global qualification. Command/category/method
selection, unsupported filter syntax, aliases/shadowing, unresolved/inherited-test
base chains, generated/conditional declarations, Skip and Explicit eligibility
produce `CLASS_CENSUS_UNMAPPED` (exit 1). A proven test-free base chain is admitted
without adding supporting files to serialized sources. An opted-in pure analyzer
without trusted checkpoint selection context is unmapped. Census never executes
discovery or loads an assembly; malformed manifest/path/source inputs remain exit 2.

Roslyn parses syntax only. Supported Shouldly signatures distinguish the actual,
expected, Case and custom-message arguments. Setup/comments/another method cannot
satisfy an assertion. Literal aliases, interpolated literal segments, literal-array
loops and uniquely bound local helpers supply bounded evidence; unknown assertion
syntax/helper dispatch is unmapped. A member must occur in the asserted actual;
a canary must occur in an exclusion assertion; an expected value must occur in the
expected expression. Null and empty are separate obligations. No general dataflow,
whole-object expansion, semantic compilation or helper execution is performed.
Called local functions expand in place, resolving the nearest enclosing block
including declarations after the call. Uncalled bodies, sibling blocks and other
tests supply no evidence; local names shadow class helpers and member-access calls
cannot bind local functions. Block/expression bodies, literal positional/named/
default arguments and terminal params arrays (zero, explicit array or multiple
trailing arguments) are supported. Captured literal aliases and parameters retain
lexical ownership and shadowing. Cycles, depth overflow and ambiguous dispatch
remain findings. Class/partial helper expansion and the test census are unchanged.

A packed PC label prefix is the known leading text of the message expression, up to its first colon. A string literal, a verbatim literal, or a raw literal contributes its value as complete text. An interpolated string contributes the text before its first hole and is incomplete at that hole. Parentheses contribute the inner expression. A conditional contributes each branch as a separate candidate, so an alternative whose prefix is valid binds that alternative's labels. Concatenation appends the next operand while the candidate is complete. An identifier, member access, invocation, cast, array or collection creation, object creation, element access, null-coalescing expression, switch expression, or other form contributes no text and ends the candidate. When every whitespace-separated token of that prefix matches the plan reader's hyphenated label shape `^[a-z][a-z0-9]*(?:-[a-z0-9]+)+$`, each token is bound. When the known text has no colon, or a prefix token does not match that shape, the candidate binds the labels the literal-segment reading binds, including a message such as `target-label before`.

Every PC prints its method/target and predecessor findings. Unlabeled predecessors
are issues; earlier different stable labels are advisories. Every PC, including
`static-labeled`, carries `reachability=unproven`. **A static pass means the syntax
checks passed, not that a mutant reached its intended assertion.** SourceLanding
Mutation remains the separate method-scoped proof.

Exit 0 means no missing/unmapped obligations or PC issues (advisories may remain),
1 means completed analysis with findings, and 2 means invalid input/analysis. Text
uses JSON-quoted string fields, a `PLAN-COVERAGE` header and `PLAN-COVERAGE-END`
footer; JSON is a separate schemaVersion 1 report with selected paths/classes,
SHA-256 digests, obligations/matches, exclusions, diagnostics, PC statuses and counts.
Neither form includes timestamps, source bodies or environment values.

The derived inline checklist uses LF separators on every OS, preserving its final
newline, blank lines and per-line whitespace. Its digest is therefore independent
of the host's native newline. Plan, selected source and external checklist digests
still hash the original decoded text as UTF-8: LF and CRLF inputs have distinct
provenance. Comparing complete report bytes across OSes requires identical input
bytes; the combined input digest includes the checklist digest. The seven raw
coverage golden fixtures are individually pinned to LF in `.gitattributes`, with
their provenance hashes unchanged (CARD-1013).

Code builds the changed tool once through a leased bootstrap, then runs the verb
before final ordinary checkpoints. For example:

```powershell
pwsh -NoProfile -File scripts/build-slot.ps1 -Label coverage-tool-bootstrap -- dotnet build tools/Antiphon.Checkpoints --nologo
dotnet run --project tools/Antiphon.Checkpoints --no-build -- coverage --plan <plan.md>
```

Paste the **complete** text output before final CHECKPOINT lines and give a disposition
for remaining advisories. If findings cause a tracked edit, commit/push and regenerate
coverage/checkpoint evidence at the resulting source. Review builds at its reviewed
source, reruns the same plan/selection/checklist, and compares digests/diagnostics;
it does not accept Code's paste as its own run. Lint findings are evidence to reconcile,
not an independent Final Review gate: the operator's regression/fail-open standard
continues to govern.

### CARD-0490 phone-home runner and native PC-28–31

Opt-in Linux Grok phone-home is `docker-compose.runner-grok.yml` plus `scripts\antiphon.cmd verify-phone-home-grok` (`PhoneHomeGrokVerify`; `VerifyPhoneHomeGrokScriptTests` run it in process on a fake platform). It never publishes a runner port and never targets production 17202–17205. `PhoneHome__ServerOrigin` is launch env only (`PHONE_HOME_SERVER_ORIGIN`); compose/Dockerfile do not hardcode it. V-7 allocates an isolated server/Postgres, writes `.antiphon/card0490-live.json` (example: `tests/fixtures/card0490-linux/card0490-live.example.json`), and tears the instance down. Local Docker injects `http://host.docker.internal:<isolated-port>`. `-Placement server2` injects `http://<desktop-tailscale-ipv4>:<isolated-port>` (this desktop is `100.79.51.37` / `desktop-ktlkpif`; `host.docker.internal` on server2 is server2 itself). The image installs Grok 1.0.41 by downloading `https://x.ai/cli/grok-1.0.41-linux-x86_64` and verifying SHA-256 `9ce03ed23e16ea01072b4496263d6213a27899e1e3e107f008d36edf82e70407` before install (CARD-0989; version pin from CARD-0575) and does not `COPY` credential files. Grok OAuth is a **copy** of primary `GROK_HOME` `auth.json` (optional `config.toml`, `version.json`) into a throwaway directory, bind-mounted **read-only** at `/state/grok` via `PHONE_HOME_GROK_HOME`. Session writes use `PHONE_HOME_GROK_SESSIONS`. Never live-mount the primary store. Not `XAI_API_KEY`. QEMU `assets.lock.json` pins are a native-lane obligation and do not block the isolated container.

A silent phone-home peer for one operation is `PhoneHomeScriptedPeer.SilentFor(operation)` (that operation's reply is null; every other operation keeps its scripted or default reply). CARD-0633's preparer and starvation tests use it for `WorkspaceMirror`.

`verify-phone-home-grok` drives the live turn through isolated Postgres, an isolated local SessionRunner, an isolated server, then the phone-home container. (1) `SessionRunner:BaseUrl` is that isolated runner, never the dead `http://127.0.0.1:1` guard and never 17204. (2) The server starts first, the standing Grok agent is created (and the server restarted with its id if needed), then the container, so both phone-home epochs are 1. The harness waits for `dispatchEligible=true`, not merely `available`. (3) The first standing start is `fresh: true`. It then waits for `liveSession.status=Running` (not `agent.status`, which is Running as soon as launch is queued) before queueing `Reply with PHONE_HOME_OK_<nonce> and do not use tools.`

What blocked V-7 was CARD-0594's launch deadlock, not a mount or visibility problem ([investigation](investigations/2026-09-22-card-0594-linux-pty-host-launch-deadlock.md), [plan](superpowers/plans/2026-09-22-card-0594-linux-pty-host-launch-deadlock-plan.md)). `LaunchDetachedAsync` waited for the intermediary's stdout **and** stderr EOF, which the detached host kept open through duplicate descriptors of the inherited stdio, so the runner's `Connect` only began after the host had already exited at its 30s launch timeout and then spent its 15s budget retrying `ECONNREFUSED` against the orphaned socket file (30 + 15 = the 45s the launch took). Three fixes: `PosixProcessSpawner` closes every descriptor above 2 that aliases the original 0/1/2, `PtyHostLauncher` gates on the intermediary's exit plus its pid line, and `PtyHostServer` disposes the listening stream on the cancelled accept so the socket file is unlinked. The evidence was `scripts/verify-card0594-linux-launch.ps1` (Docker Desktop only, never bound 17202-17205; deleted 2026-11-23 with the other unreferenced scripts, see git history): it graded a real `POST /sessions`, the intermediary's pipe EOF against a live host, and the orphan socket file a timed-out host leaves behind. The live V-7 turn itself is still to be re-run. Do not treat agent.Status=Running as a ready Linux host.

`LinuxPtyHostLauncherTests` (and the other `RequireLinux()` classes) still have no execution lane on this Windows host until CARD-0605 gives them one, so every method in them skips; CARD-0594's Windows-executing launcher and server tests are written platform-neutral so that lane runs them unchanged.

#### The production `server2` runner (CARD-0604 Cut A)

The persistent deployment is `docker-compose.server2-runner.yml` (project `antiphon-runner`) on
server2, registering with the **production** desktop server over
`https://antiphon.desktop.codeperf.net`. The phone-home runner is a standing Antiphon process there.
A host Postgres service (`docker-compose.server2-postgres.yml`, project `antiphon-server2-postgres`)
exists beside the runner and is not yet the control plane. There is no Antiphon server process on
server2. CARD-1742 adds `docker-compose.server2-staging-server.yml` (project `antiphon-server2-staging`)
as files only; test runs do not start it, and `scripts/antiphon deploy-server2` does not deploy it.
The throwaway stack a session needs is still the nested child it creates itself.
The CARD-0490 `grok-linux` canary keeps working unchanged against its own isolated server through
the `verify-phone-home-grok` command; that harness's settings block now carries `AllowDelegatedTasks=false`,
because a canary is one pinned agent and nothing else.

Turning it on is an operator step and a production change, not something a test run does. In the
**main checkout** (`C:\src\Antiphon`, never a worktree):

The user-secrets go in the **`antiphon-server`** store (`dotnet user-secrets set <key> <value>
--id antiphon-server`), not the AppHost's. The AppHost forwards exactly one key
(`AntiphonMessaging:BootstrapServers`) to the server process; a `PhoneHomeRunner:*` key set against
`--project Antiphon.AppHost` is silently inert. Set the POSIX-path values from PowerShell, not Git
Bash - MSYS rewrites a bare `/work` argument into `C:/Program Files/Git/work` (CARD-0604 CP-6a).

1. `git pull --rebase`, then set the user-secrets in the `PhoneHomeRunner:Runners` map (CARD-0727
   D-2). `Runners:server2` carries the production entry: `AllowDelegatedTasks=true`,
   `HostWorkspaceRoot=C:\src\Antiphon`, `RunnerWorkspace=/work`,
   `RunnerRepository=/work/repos/antiphon`, `MaxCapacity=10`, the child homes, the probe flags,
   `CallbackOrigin=https://antiphon.desktop.codeperf.net`, and `SharedSecret` from the value
   `deploy-parent` generated on server2 (see [agent-credentials.md](agent-credentials.md) §5 — it
   never crosses the SSH bridge into a script or an evidence file). `Runners:server2-temp` repeats
   those same values, including the same `SharedSecret`, with `DisplayName` `server2 (temp)`. The
   temp entry stays configured: offline it is unavailable and costs nothing. Also
   `PhoneHomeRunner:Enabled=true`. The legacy `AllowedRunnerId` key is only the import the catalogue
   normalises when the map is empty; do not keep a second shape beside the map.
2. `scripts\antiphon.cmd restart-apphost`.
3. Confirm `GET /api/version` is the SHA you just built, then
   `GET /api/session-runners` lists `desktop`, `server2` and `server2-temp`.
   `GET /api/session-runners/server2/status` reports `available: true` and
   `dispatchEligible: true` within ~120 s of the runner reconnecting. Before `server2-temp`
   connects, its status is 200 with `available: false`, `dispatchEligible: false` and null
   `runnerStoreId`, `processBootId` and `buildVersion`. An id that is not in the map is 404, and
   that 404 is not eligible (CARD-0729). A passing `/health` is not that confirmation.

Once eligible, `scripts/antiphon delegate create --runner server2 --worktree ...` routes an ordinary Grok or
Claude task there (Claude needs the runner's `CLAUDE_CODE_OAUTH_TOKEN` or the fallback login first;
see [agent-credentials.md](agent-credentials.md) §5 and `GET
/api/session-runners/server2/provider-auth/claude`). The **desktop** worktree is still created and stays canonical: the branch is pushed to
origin, the runner mirrors it at that exact commit, the session works and pushes, and settlement
fast-forwards the desktop worktree (`--ff-only`; a divergence or a dirty desktop tree is a warning,
never a reset). Landing, retirement and residue accounting are unchanged. Card-backed starts,
OnAgent, Shared, ReadOnly, pins and SourceLanding are all refused at create.

An explicit `--runner server2` may also carry `--kind Codex` for a Worker task (CARD-0660).

CARD-0812 permits `--worktree` for another project when its desktop checkout's `origin` is under
the runner's `PhoneHome:AllowedCloneSources` prefix (default `https://github.com/michal-ciechan/`)
and fetchable. The runner clones it under `/work/repos/<repository-name>` and
advertises `workspaceRepositoryV1`. Before making a secondary mirror, the default probe uses
`git push --dry-run` through the push URL; a receive-pack refusal returns
`phone_home_repository_push_unauthorized` with a safe category and remedy. CARD-0817 keeps the
exact Antiphon primary URL on its SSH deploy key; other admitted HTTPS repositories share
one token through the baked credential helper and read-only `RUNNER_GITHUB_TOKEN_DIR`
directory bind on both runners. The same helper can answer an admitted private fetch's
authentication challenge. Ordinary checkpoint fixtures use inert files and test-owned repositories;
provisioning, rollout and live acceptance remain operator-owned (see
[agent-credentials.md](agent-credentials.md)).
CARD-0710 places a supported Codex worker by the runtime runner defaults: per-kind, then global,
then the built-in fallback. `Delegation:DefaultRunnerId` is an import input only. The first
missing runtime-defaults row copies it once; after that row exists, including an explicit null
global, editing the key or restarting does not change placement. Settings > Routing and
`GET`/`PUT /api/runner-defaults` are the live control. Do not seed a Codex desktop exception.
`PhoneHomeRunner:ChildCodexHome`
(default `/state/codex`, POSIX absolute, never `/tmp`) is projected as `CODEX_HOME` and needs no
user-secret while the runner's compose home agrees. `PhoneHomeRunner:CodexAuthProbeEnabled`
(default true) asks that runner at create and retry, and a definite signed-out answer is 409
`provider_sign_in_required` with `agentKind: Codex`, `codexHome`, `runnerId` and the
`codex login --device-auth` remedy. The local `codex` definition (`codex.cmd`) is unchanged; the
projection maps it to the image's native `codex`.

PC-28 through PC-31 run in an inherited QEMU/TCG guest via the native host, one PC and phase per invocation: `dotnet run --project tests/Antiphon.Card0490.NativeHarness -- -Pc <PC-28..PC-31> -Phase <baseline|red|green> -SnapshotRoot <dir> -AssetProfile tests/fixtures/card0490-linux/assets.lock.json -EvidenceRoot <dir>` with `-Ordinary` or `-BindingFile <file>` (`NativeInputPolicy.Admit` refuses a missing value with exit 2). Ordinary Code uses `-Ordinary -Phase baseline` only. Sourced Mutation requires `-BindingFile` and must not downgrade to ordinary. Asset pins live in `tests/fixtures/card0490-linux/assets.lock.json`; any `pending-operator-pin` there refuses the lane with exit 4.

QEMU itself is the pinned weilnetz `qemu-w64-setup-20241220.exe` bundle (9.2.0); extract it and point `CARD0490_QEMU_DIR` at the result. The boot disk is **built, not downloaded**: `scripts\antiphon.cmd build-card0490-bootdisk --qemu-dir <dir> --smoke --write-lock` (`Card0490BootDisk`; `Card0490BootDiskTests` pins its bytes and steps without starting QEMU) generates a 512-byte MBR from a table in the class, pads to a 64 MiB raw image and converts it with the pinned `qemu-img`, so the bytes are identical on every machine. It refuses to run if the QEMU binaries do not match their `assets.lock.json` hashes. The image carries no application source, no compiled Antiphon assemblies, no credentials and no saved VM memory. Its guest contract on COM1 is: emit `CARD0490-BOOT-OK`, echo every received byte, and on `q` emit `CARD0490-HALT` and power off through ACPI. `--smoke` asserts all three through the plan's own `-blockdev`/`virtio-blk-pci` overlay invocation. That boot disk proves the guest boots and is drivable; it does **not** yet carry the SDK `10.0.204`/net9 runtime/offline NuGet payload that sourced PC-28–31 execution needs.

### Simulating a stale `index.lock` (CARD-0543)

Only inside `ScratchGitRepo`, `LandingGitFixture` or `LandingSafetyHarness` temp directories.
Resolve the path with `git rev-parse --path-format=absolute --git-path index.lock` in the
checkout under test; create it with `File.WriteAllBytes(path, [])`; age it with
`File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(1))`. Never read or
write `C:\src\Antiphon\.git`. Coverage: `AppHostCommonTests`, in process
(`AppHostWorld`: a temporary root and a faked `git`; it never touches the checkout's `logs/apphost.*.lock`).

### CARD-0443 Windows cleanup qualification

Run the explicit Windows class against the same native build, with fresh results:

```powershell
$c443WindowsResults = Join-Path '.antiphon' ('c443-windows-' + [Guid]::NewGuid().ToString('N'))
dotnet run --project tests/Antiphon.Server.Git.Tests --no-build -- --treenode-filter '/*/*/WorktreeLockDiagnosticsWindowsTests/*' --report-trx --report-trx-filename run.trx --results-directory $c443WindowsResults
```

The [CARD-0443 plan](superpowers/plans/2026-09-14-card-0443-receipt-backed-cleanup-plan.md)
requires eight named methods. The current [Code checkpoint](investigations/2026-09-14-card-0443-code-checkpoint.md)
implements only the two native-probe methods: owned file and root-directory holders,
actual sharing error 32, unchanged bytes/attributes, and joined child release. These
work without Handle elevation. A green two-case run does not qualify the other six.

The remaining Git/Handle cases require an isolated receipt-backed repository, owned
holder children, an explicitly configured trusted Handle executable, existing elevated
access and completed license setup. Record file/directory calibration and PID/start/path
evidence. Do not auto-elevate or accept the license during a test. Intact transient retry
and partial removal are separate outcomes: retained partial residue cannot count as
intact recovery. Report unavailable prerequisites, missing methods and actual expanded
counts separately. Ordinary qualification uses restored production code; deliberate
PC cycles remain method-scoped work for post-land SourceLanding Mutation.

### Lazy PostgreSQL and restart preflight cache (CARD-0476)

`TestDbFixture` constructs no container for a selection that never reaches a default-store member (`ConnectionString`, `CreateDbContextOptions`, instance `CreateDbContext()`, or `CreateIsolatedSchemaAsync()`). When the selected tests do reach one, `[Before(Assembly)]` awaits that single readiness task before any test runs, so the synchronous getters are already complete and do not hold thread-pool threads across startup (CARD-0646). Explicit connection strings passed to `CreateDbContextOptions` and `new TestDbFixture()` stay inert; `CreateDbContextOptions` is one method, so a call that only passes an explicit string still counts as reaching it, and the CARD-0476 db-free probe defers warmup instead. A CARD-0476 probe whose mode is not `mixed`, and worker children, still construct no container. Assembly teardown is a no-op when the database was never requested. A Unit class whose tests or hooks reach a default-store member is absent: `TestLaneCategoryGuardTests.No_unit_class_reaches_the_shared_store` names any that do, so the full Unit lane does not start PostgreSQL. `ProductionRunnerGuard` and `PtyBackendEnvGuard` stay eager and independent of the lazy task. Every owned-child worker mode (`CodexStartupDeliveryWorker`, `PostLandMutationDeliveryWorker`, `LandQueueRaceWorker`, `CheckCompactionCrashWorker`) is dispatched from the one list in `TestWorkerModes`, inside `TestDbFixture.InitializeAsync` and ahead of the warm-up, so the skip does not depend on assembly-hook ordering; worker children use a parent-owned connection and must not start a private database, and `TestDbFixtureLazyInitializationTests.A_worker_child_exits_before_the_shared_store_warmup` asserts `dbLifecycle=never-requested` per mode. A new `*Worker` with a `Marker` constant must join that list (`Worker_mode_list_names_every_owned_child_worker`).

**Cached test schema (CARD-1420).** The shared store no longer replays every EF migration in each test process. Bootstrap computes a key, the SHA-256 (32 hex characters) of a format constant, a fingerprint of the migrations themselves (`TestMigrationFingerprint`: each migration ID and the Npgsql operations its `Up` emits, serialized and hashed, about 0.35 s; a server edit that touches no migration keeps the key), the image `postgres:16-alpine` and the EF Core Relational and Npgsql provider versions, and looks it up under `ANTIPHON_TEST_SCHEMA_CACHE`: unset uses `<temp>/antiphon-test-schema-cache` (host-wide for the user, shared by every worktree), `off` (any case) always migrates and never reads or writes, and any other value is the root directory (a relative path is made absolute). On a hit the snapshot (a plain `pg_dump --no-owner --no-privileges` of the migrated `antiphon_test`, schema and data, taken by the container's own `pg_dump`) is replayed with the container's `psql -v ON_ERROR_STOP=1 --single-transaction`, and the restored `__EFMigrationsHistory` must equal the assembly's migrations. On a miss the process migrates, captures and publishes `<key>/schema.sql` plus `manifest.json` through an atomic temp-directory rename; a concurrent loser keeps its own store. A failed restore drops and recreates `antiphon_test` and migrates; a failed capture is logged and ignored, so a cache defect costs time, never a red run. Only the process's own container and only `antiphon_test` are touched; no configuration connection string is read. Each bootstrap writes one stderr line, `C1420 schema-cache <hit|miss|off|fallback> key=<key> ms=<elapsed>`. After a publish the cache keeps the 8 most recently used entries, drops entries unused for 14 days and stale `*.tmp-*`/`*.bad-*` directories older than an hour; deleting the root is always a safe reset. The CARD-0476 probe children run with the cache `off`, so their `migrate == 1` contract still describes the migrate path. Migration correctness stays covered by every miss, `TestSchemaSnapshotTests` (restored parity against a fresh migration, with a dropped-table negative control) and the `*MigrationTests` classes, which migrate their own databases.

**Baked Postgres image.** On top of the cache, each key gets a local Docker image `antiphon-test-pg:<key>` whose data directory already holds the migrated `antiphon_test` and the protected `antiphon_tmpl`. Bootstrap asks Docker for that tag (about 0.15 s) before it creates the container; on a hit it starts the image, checks `__EFMigrationsHistory` against the assembly's migrations and skips migrate, restore and template creation (`C1420 schema-cache image`). Anything else (wrong history) drops both databases and migrates (`image-fallback`). On a miss the process takes the cache path above and then bakes in the background from the SQL it already holds: a throwaway container with `PGDATA=/pgdata` (the base image's `VOLUME` would be dropped by a commit), restore, template, clean stop, `docker commit` with the Testcontainers session labels overwritten so the reaper leaves the image alone. A per-key lock file under `<temp>/antiphon-test-pg-bake` keeps one baker per host, teardown waits up to two minutes for the bake, the newest 4 tags are kept, and a bake failure is one `C1420 pg-image bake failed` stderr line. A started image does not run Postgres from `/pgdata`: its entrypoint first copies it (~85 MB) into the base image's anonymous volume `/var/lib/postgresql/data` and runs there, because on the committed overlay layer every first read-write open of a relation file is a copy-up that a signal turns into `XX000 could not open file "base/16384/…": Interrupted system call` (rc/2026-11-03 group-78; `TestDbBakedImageDataDirectoryTests`). `ANTIPHON_TEST_PG_IMAGE=off` disables lookup and baking; the CARD-0476 probe children run with it off.

**No Ryuk for test Postgres; owner sweep instead.** Testcontainers' reaper container (Ryuk) costs ~1.4 s per process to start, so the fixture and bake containers opt out of it (`WithCleanUp(false)`) and carry `net.codeperf.antiphon.test-db-owner=<host>/<pid>/<process start ticks>`. Teardown removes the container and its anonymous volume explicitly. A process killed before teardown leaves its container running; the next bootstrap on that host runs a background sweep that removes labelled containers whose owner process is gone (pid plus start time, so a reused pid is not mistaken for the owner; an unreadable process is treated as alive). Traces show it: `db-create start` carries `antiphon.reaper=owner-sweep|ryuk`, `db-container sweep` carries examined/alive/removed/foreign counts, and a removal writes `C1420 pg-container sweep removed=…` to stderr. `ANTIPHON_TEST_PG_RYUK=on` puts Ryuk back for these containers. Other Testcontainers users (Redpanda) still use Ryuk.

**Clones use `STRATEGY FILE_COPY`.** `CreateIsolatedSchemaAsync` clones `antiphon_tmpl` under a per-process lock (4 wide, below). Postgres 15+ defaults to `WAL_LOG`, whose first clone on a fresh container took ~1.1 s (later ones ~60 ms); `FILE_COPY` takes ~50–80 ms every time. Under parallel load (three DB-heavy classes, 241 clones) total clone time fell 19.7 s → 17.7 s and lock queueing 11.8 s → 7.4 s. Laptop numbers for the whole change: DB setup from 12–16 s (migrate) or ~7 s (cache hit) to ~1.3 s, and a one-class process from ~16 s to ~5 s.

**A background pool keeps 20 clones ready, filled 4 at a time.** Once the store is ready, `TestDbClonePool` clones up to `ANTIPHON_TEST_PG_POOL` (default 20; `0`/`off` disables) databases and refills each one a test takes, so a hit costs under 1 ms instead of a clone plus queueing. `cloneLock` is `ANTIPHON_TEST_PG_CLONE_WIDTH` wide (default 4), with one filler per slot. The template refuses connections and concurrent `CREATE DATABASE … TEMPLATE` only share-locks it: in the baked container 16 FILE_COPY clones took ~120 ms in parallel against ~800 ms serially, with no errors, and every clone had the template's 132 tables. The width stays capped because each clone holds a maintenance connection and checkpoints. The test container also runs with `max_connections=500` (`ANTIPHON_TEST_PG_MAX_CONNECTIONS`; Postgres defaults to 100), because every clone has its own Npgsql pool (see Preserved Gotcha #26). Unused pooled databases die with the container. Fillers run without the first test's execution context, so their clones appear as root `db-pool fill` spans and are never charged to a test; each `db-create pool` span carries `antiphon.pool=hit|miss` and the depth, and `db-create start` carries `antiphon.pg.max_connections`. On AgentTaskPipelineStatus, a burst of 71 parallel clones, misses fell from 39 to 4 and the tests' clone-lock queueing from 5.0 s to 0.3 s against width 1 with a 10-clone pool; ChannelInboundRecovery hit 49 of 50 and AgentTaskDispatchBaseGuard 120 of 120. Injected test operations run without a pool unless given a capacity.

The runner restart cases run in process (unit 30 of the 2026-11-22 plan): `RunnerRestartHealthTests` and `RunnerMilestoneReaderTests` drive `RunnerRestart` on a fake platform with a fake clock, `RunnerRestartOsTests` the production platform on a temporary root and loopback stubs, and `DaemonSupervisorTests` the `run-daemon` supervisor with a recording launcher. No child shell starts, so the CARD-0476 AST preflight cache (`RestartFixture`) and its shell identity resolver are gone with the scripts they guarded.

### Application Postgres JIT (CARD-1886)

`TestDbFixture` publishes the shared application connection with startup `jit=off`. The maintenance connection (database `postgres`, pooling off) is derived from the raw container string before that policy, so `SHOW jit` stays `on` there. A `psql` session inside the container can still report `on`. Production uses `Postgres:DisableJit` (default true) on the server EF and health-check connection only. Changing it needs a process recycle so pools renew. Do not reset `pg_stat_statements`. After qualification run `97150a0b` ends, record a window with `scripts\antiphon.cmd postgres-jit-window --execute --container <observed-postgres-container> --out-dir <owned-dir>` (`scripts/antiphon` on sh). The default invocation prints the plan and does not call docker.

### dotnet-ef from the repo tool manifest (CARD-0677)

`dotnet-ef` is a repo-local tool pinned in `.config/dotnet-tools.json`, not a machine-global install. Before any `dotnet ef` command in a worktree (Windows or the server2 runner), run `dotnet tool restore` from the repo root, then `dotnet ef migrations add <Name> --project server`. The pin is an exact version whose major matches the server's `Microsoft.EntityFrameworkCore.Design` reference (both pinned `9.0.20`); bump the pin together with an EF Core major move. `DotnetToolManifestContractTests` guards the exact pin and the major match. The runner image needs no extra layer: restore writes to the runner user's `~/.nuget/packages` and reaches nuget.org the same way package restore does.

### Additive migrations (operator rule, 2026-11-07)

See the [database migrations guide](database-migrations.md) for the developer workflow and the owner’s 2026-11-28 testing policy. The selector and fixture procedure below describe the existing lane while the dedicated migration lane is being implemented.

Operator rule (2026-11-07, reaffirmed 2026-11-08, restated 2026-12-01 for the [major upgrade contract](release-gates.md#major-versions-and-upgrades)): "Migrations expand within a major and contract only at a major cut." Within a major, minors roll out and roll back against one database, so a migration adds storage beside the old shapes and the previous build keeps working on the new schema (expand). Drops and renames of old shapes (contract) wait for a major cut and are listed in that major's release note. The earlier clause "Down must fail safely" is not enforced: production never runs Down, no check reads Down bodies, and some Down methods drop populated columns. Prefer a Down that throws where applying it would lose data. Each new migration is also sorted after master's latest migration: if master gains a newer migration first, remove and re-add the branch migration so its timestamp ID sorts last. A migration whose Down throws makes every test that rewinds a tip clone fail. Build the predecessor schema forward with `MigrationDatabase.ClonePredecessorAsync(<target>, ct)` instead of downgrading a latest clone. The downgrade selector greps `tests/` for `MigrateAsync(<target>)`, `GetService<IMigrator>().MigrateAsync(`, `MigrationDatabase.ClonePredecessorAsync`, `.Down(`, and `CreateIsolatedSchemaAsync` followed by a backwards `MigrateAsync`. Fix those fixtures or list them as owed, and report red/green counts. Also run the migration and model classes. A reviewer who only reruns the new migration tests has not reviewed the migration. That selector is the migrations row of `tests/impacted-classes.json`, read by `scripts/antiphon impacted-classes`.

### NuGet version pins (CARD-1229)

Package versions in `.csproj`, `.props` and `.targets` files must not float (`9.*`, `9.0.*`, `*`). A floating reference takes the highest matching version on the feed, so a feed that publishes one package of a family before its siblings can break restore on a branch that changed no project file: on 2026-10-13 Microsoft.Extensions.Logging.Console floated to 9.0.21 before Microsoft.Extensions.Options.ConfigurationExtensions 9.0.21 was listed, the transitive floor resolved 10.0.0, and restore failed with NU1605. Apart from the two exceptions below, the repo's package references use plain versions such as `9.0.21` (Review d93e4ca3's audit of 2026-10-13; no test requires it). In NuGet syntax a plain version is a minimum, not an exact constraint; NuGet picks the lowest applicable version available, so it resolves to the named version whenever that version is on the feed (otherwise the next higher one, with NU1603).

What `PackageVersionPinContractTests` (`/*/*/PackageVersionPinContractTests/*`) enforces, and no more: it reads the raw XML of every file whose extension is exactly `.csproj`, `.props` or `.targets` under the repo root (skipping `bin`, `bin-*`, `obj`, `node_modules`, `.git`, `.antiphon` and `workspace` directories), and fails on any `PackageReference`, `PackageVersion` or `GlobalPackageReference` whose `Version` or `VersionOverride`, as an attribute or a child element, contains a literal `*`; `Detector_flags_star_versions_in_attributes_overrides_and_child_elements` proves a star is flagged in a `Version` attribute on each of the three item types, in a `VersionOverride` attribute and in a child `<Version>` element, and that a plain version and a bracketed range are not; a child `<VersionOverride>` element goes through the same code but has no fixture case. It does not require an exact version. A non-floating bracketed range passes: `Antiphon.Messaging.Gateway` keeps `Confluent.Kafka` at `[2.6.0,3.0.0)`, which the lowest-applicable rule resolves to 2.6.0 while 2.6.0 is on the feed (a newer 2.x is taken only if it is not); restore resolves 2.6.0 today. MSBuild properties are not evaluated: a `$(Name)` reference passes unless its own text contains `*`, so a property defined elsewhere as `9.*` is not caught. `samples/EchoGateway` takes `Antiphon.Messaging.Gateway` from `$(AntiphonMessagingVersion)`, which defaults to `1.0.0` and can be overridden with `-p:`. `.config/dotnet-tools.json` is outside this scan; `DotnetToolManifestContractTests` owns it.

Pins follow the latest-stable policy and are bumped deliberately, not frozen: list candidates with `pwsh -NoProfile -File scripts/build-slot.ps1 -Label pin-bump -- dotnet list Antiphon.sln package --outdated --highest-patch` (drop `--highest-patch` for a deliberate minor/major move), move one package family per bump to one version in every project that references the packages you move, restore with `dotnet restore Antiphon.sln --force-evaluate --no-http-cache` through the build slot and accept the bump only with zero NU1603/NU1605 diagnostics, then build the affected projects. No test checks that a bump followed this procedure, or that a family shares one version; today versions differ within families (EF Core packages sit at 9.0.21, 9.0.20 and, in the Messaging projects, 9.0.4). Keep the `dotnet-ef` manifest pin above on the same major as `Microsoft.EntityFrameworkCore.Design`. Disclosure: `Microsoft.EntityFrameworkCore.Design` 9.0.21 is now on nuget.org, but the server's Design pin and the `dotnet-ef` pin both stay at `9.0.20` on purpose; move them together in a deliberate EF bump. CARD-1229 took the other pins from a clean restore of the earlier floating references; for Design its Code report says 9.0.21 was not yet listed, which Review d93e4ca3 could not independently confirm (the 9.0.21 catalog entry is dated during that work), so this one pin is not proven to match what the floating reference resolved before.

### Test projects and the solution (CARD-2207)

Every committed test project (`IsTestProject` true, the same census `tests/test-execution-policy.json` accounts for) is an `Antiphon.sln` member, or it has a reason in `tests/solution-test-project-exclusions.json`. `TestProjectSolutionMembershipTests` (Antiphon.Tests.Invariants) fails on any other one, and on a stale exclusion. A project outside the solution is never compiled by the rc Full build and shows as `not-built` in `land-graph-audit`. Solution membership is not a suite: a child project whose sources a primary suite already compiles (`Antiphon.IO.WriteBehind.Tests`, `Antiphon.IO.ReadThrough.Tests`, `Antiphon.TimeoutAudit.Tests`, compiled into Antiphon.Tests) is built by the solution and runs only through its consumer. A new primary test project still needs its suite and policy rows.

### Host stats (CARD-0718)

Each session runner samples host health every five seconds into a 360-slot, 30-minute memory
ring; the server polls every five seconds and keeps only the latest snapshot. No sample is
written to PostgreSQL. The server exposes `/api/hosts/stats`, the runner exposes `/host-stats`,
and the Hosts page joins SignalR group `hosts` for `HostStatsUpdated`. A missing observation is
null, not zero. On Windows, the displayed page-file figures are commit charge and commit limit.

The 2026-09-26 server2 baseline measured 0.143 ms per read of `/proc/stat`, `/proc/meminfo`,
`/proc/loadavg` and two volume stats; a full `/proc` process sweep measured 1.17 ms and is
deferred to Round 2. CP-4's full sampler check compares runner process CPU with the sampler on
and off across two 60-second pairs; its acceptance is under one percentage point of one core.
On this Linux lane on 2026-09-26, CP-4 measured off `0.233, 0.267` %, on `0.800, 0.967` %,
and mean delta `0.633` percentage points (24 cores; `on-samples=15`, disabled route 404).

| Process | Setting | Default / purpose |
|---|---|---|
| runner | `SessionRunner:HostStats:Enabled` | `true`; `false` answers host-stats 404 / unsupported |
| runner | `SessionRunner:HostStats:IntervalMs`, `RetentionMinutes` | `5000`, `30` |
| runner | `SessionRunner:HostStats:ProcessSampling`, `Volumes` | `true`; current directory and session log volume unless overridden |
| server | `HostStats:Enabled`, `HostStats:PollIntervalMs`, `HostStats:StaleAfterMs` | `true`, `5000`, `15000` |
| server | `HostStats:RequestTimeoutMs`, `HostStats:SeriesTimeoutMs` | `3000`, `5000`; single-attempt reads |

CARD-1893: durable collection uses `SessionRunner:HostStats:HistoryPath` when
configured; it must be an absolute directory. Absence resolves local application
data with `SpecialFolderOption.DoNotVerify` (the directory need not exist yet),
then absolute user-profile `.local/share/antiphon/host-load` if local data is
unavailable. It never falls back to the application directory or a temporary
store. A failed configured store is never silently replaced. Provision private,
writable persistent storage separately; this default does not activate a volume
or repair physical-host binding or the shared admission broker.

The existing runner `/host-stats` and `/host-stats/history` responses carry
`collector` process-local metadata (also on history's unavailable 503 problem).
Phone-home host stats/history use the same objects. `accepted` counts successful
queue admissions, `dropped` and `droppedByReason` count queue overflow and failed
sample processing, `appended` counts completed durable appends, and
`cursorAdvances` counts successfully persisted acknowledgement advances in this
collector process, once per advancing request, never on duplicate replay.
`authorityUnknown` counts observations without known authority; it does not imply
sample loss. Disabled collection does not admit or count samples. Retention loss
continues to be represented by the existing spool gaps.

`lastAppendErrorClass`, `lastAppendErrorAt` and at most eight `recent` records
distinguish resolve/open/loss-ledger/authority/append/storage-stats stages. Records
contain only fixed path classes, error classes, actions, timestamps and writable
state (false on failed open/permission, otherwise unknown). Check the configured
history directory's access for `check-history-directory-access`; use an absolute
private persistent path for `configure-absolute-history-directory`. Warnings
coalesce globally to one per minute per collector while `failures` keeps counting.
Neither the records nor warning lines include raw paths, exception text, sample
payload, cursor or ledger secrets. Diagnostic state is available without opening
the spool, so an operator can inspect a startup failure while live sampling runs.

### The CLI entry (cached launcher)

`scripts/antiphon <command>` (sh; from PowerShell the generated `scripts\antiphon.exe`, below), `scripts\antiphon.cmd <command>`
(cmd) and every `.ps1` launcher (through `scripts/lib/antiphon-cli.ps1`) run `antiphon-scripts` (`scripts/lib/Antiphon.Scripts`) from their own checkout. Since
unit 57 (N0 of the [PowerShell-to-C# plan](superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md)) a warm call starts one
process, `dotnet exec <published build> <arguments>`, with no msbuild. Arguments, stdin, stdout, stderr and the exit code
pass through untouched. Exit 9 with one stderr line (`antiphon-cli: ...`) means the CLI could not be built or started.

- **Cache** (`bin-launcher/antiphon-scripts/`, ignored): `current` names the published build the launchers run. Each
  `<identity>/` folder (24 hex characters) is one complete build, with its manifest `cli-identity`, the hashes of its
  files `cli-content` and its lease `cli-inuse`, and is never written again. `build/` is the shared incremental build, which nothing runs from;
  `build.record`, `build.content`, `build.lock` and `build.log` sit beside it. A process running a published build holds its lease. So a
  nightly that holds its dll for hours keeps its folder, and the next build publishes beside it.
- **Identity**: SHA-256 over the build recipe, the OS and every build input's name and bytes. The inputs are read from
  the disk, tracked, dirty and untracked alike:
  - the project graph from `Antiphon.Scripts.csproj` (Antiphon.Nightly, Antiphon.LiveLane, Antiphon.CliLauncher,
    `src/Antiphon.IO.WriteBehind` and `src/Antiphon.IO.ReadThrough`): every file in each project folder except the top-level `bin`, `obj`, `bin-*` and
    `workspace` and dot-folders;
  - the files the project and build files name (Compile links, imports);
  - `Directory.Build.*`, `Directory.Packages.props`, `global.json`, `NuGet.config`, `.editorconfig` and `.globalconfig` in
    each project folder and above it. Package versions are in the project files.
  `CliInputs`, `CliIdentity` (`scripts/lib/Antiphon.CliLauncher`); `CliLauncherTests`.
- **Protocol**: the launcher sets `ANTIPHON_CLI_CHECK=<checkout>` and runs the build `current` names. Before any command
  the CLI removes the variable from its own environment, so children never inherit it, and compares the checkout's inputs
  with its manifest. The size and time of each input are the fast path; a mismatch falls back to the bytes, and a time
  within 3 s of the hashing is never trusted. When they match, the command runs in that process. When they differ, the
  CLI publishes the current inputs' build (or finds it) under `build.lock` and runs it as a child with the same arguments,
  console and directory, then exits with the child's code. No exit code is reserved, so none can collide with a
  command's own; `build-slot` passes its command's code through. Without the variable nothing is checked: tests, children
  and a direct `dotnet exec` are not affected.
- **Build and publish** (`CliPublisher`): one build at a time under `build.lock`. A caller waits up to 15 minutes, then
  gets one line. The build is `dotnet build ... -c Release --artifacts-path build/` (two nodes, no reused nodes or
  compiler server, without the caller's `MSBuild*` variables, output to `build.log`, never stdout). Its output is copied
  to `tmp-<guid>/` with the manifest and lease, then renamed to `<identity>/` in one step. Inputs that change during a
  build are built again. The shared build is incremental only when every input whose bytes changed is newer than the
  last build's end and no build file (anything but a `.cs` source) was added or removed. Otherwise `build/` is removed
  first, so a change that keeps an old time never publishes stale code.
  Off Windows each build, the first run's launcher build included, has its own `TMPDIR` inside the cache (`tmp-<guid>/`,
  `boot-<n>/tmp/`): SDK 10 leaves an empty six-character folder there on every build, which had filled server2's `/tmp`.
- **Kept between tasks**: on Linux a workspace slot's warm reset keeps `bin-launcher/` (`WorkspaceSlotResetPolicy`), so a
  task in a used slot starts with the last published CLI and an incremental `build/`. A cold reset removes both. The kept
  build may come from a branch whose own input check is broken, so `scripts/antiphon` checks it before any code in it runs:
  - It hashes the CLI's inputs itself (its `inputs` list; a test compares that with `CliInputs`) and compares the digest and
    build (its name and content list) with `sources`, which it wrote after its last bootstrap. A changed, added or deleted input, or a build that
    another CLI published, bootstraps as in the first run. That also covers a build whose .NET runtime left with an image change:
    a new target framework is a changed input.
  - A bootstrap reuses a published build, and builds on `build/`, only as the last bootstrap left them (`bootstrapped`). A
    broken publisher on a branch can leave a stale build under the right identity, so anything else is built from clean.
  - It compares every file of the published folder with `cli-content`. A changed, missing, added or half-written file gives
    one stderr line and a new build.
  - `.antiphon/launcher/<cache>` records the check. Every reset removes `.antiphon/`, so each task checks once.
    `antiphon-cli.ps1` off Windows asks `scripts/antiphon` for the CLI (`ANTIPHON_CLI_RESOLVE`).
  - The publisher and the `checkpoints` command make the same content check, and `build/` is built on only when it matches
    `build.content` (`CliContent`).
  - A known limit: a task that breaks the publisher's own input check, builds, and then restores the files with their old
    times can leave its CLI or checkpoint tool for the next task in the slot. A later change of those files, or a cold reset, ends that.
  - This finds damage and stray edits. It does not stop a task that rewrites the list too: all tasks of a runner have one
    user, which can also write the kept `bin/` and `obj/` and the shared clone's Git hooks. That is also why there is no
    cache shared by the slots: a changed build there would reach every slot at once.
  - A Windows reset removes `bin-launcher/`, because `antiphon.cmd` and `antiphon.exe` make no such check.
- **Pruning**: after a publish, the current build and the two newest others stay, plus any build in use (its lease is
  held). Leftover `tmp-*` and `trash-*` go, `boot-*` folders after an hour, and the old launcher's `run-*` copies and
  in-place `bin`/`obj` after 7 days.
- **First run**: with nothing published, the launcher builds the dependency-free `scripts/lib/Antiphon.CliLauncher` into
  a fresh `boot-<n>/` folder (a few seconds). It runs `Antiphon.CliLauncher publish <checkout>`, then the published
  build. Concurrent first calls each build their own launcher and then share one CLI build.
- **Tests**: `ANTIPHON_SCRIPTS_DLL` names a built dll for the `.ps1` launcher, which runs it in place and unchecked.
  `AntiphonCliLauncherTests` covers the launcher contract, `CliLauncherTests` the identity, protocol, lock, publish and
  pruning in process.
- **The checkpoint tool** (unit 59): the `checkpoints` command publishes `tools/Antiphon.Checkpoints` the same way
  (`CheckpointTool.Product`, a `CliProduct`): its inputs from its own project graph by the same rules, its cache
  `bin-launcher/antiphon-checkpoints/` with the same pointer, manifests, lock, incremental build and pruning, and its own
  recipe in the identity, so it never shares a build with the CLI. A warm call compares the pointer's manifest with the
  inputs by size and time instead of hashing every source. The `checkpoints` process holds the tool folder's lease while
  the tool runs, so a long row keeps its build. A source-hash folder from before unit 59 is not reused and goes once it
  has been untouched for 7 days. `CheckpointToolCommandTests`.
- **The land validator** (unit 59, N2): the server starts the CLI's `checkpoints validate` directly, with no PowerShell
  (`CheckpointValidatorCommand`; see "Source qualification" under the checkpoint manifest).
- **server2 containers** (unit 68): `scripts/c590-remote.sh` runs Antiphon code inside the containers of its C849 steps from
  this cache on the server2 host. It calls `$CHECKOUT/scripts/antiphon` once with umask 022 (so uid 1654 can read the build;
  an unreadable one is refused, not changed), reads `current`, mounts `bin-launcher/antiphon-scripts/<identity>/` read-only at
  `/opt/antiphon-cli` in every helper it starts, and runs `dotnet exec /opt/antiphon-cli/Antiphon.Scripts.dll <command>` from
  sh without `ANTIPHON_CLI_CHECK`, so nothing is checked, built or restored inside a container (the C849 cases measure those
  containers' NuGet caches). A running runner, which cannot take a mount, gets a root-owned copy in its `/tmp` for the step,
  removed after it. The image's .NET 9 runtime runs the framework-dependent `net9.0` build. The steps: the C849 smoke, the
  refill, the fixture restore race and the warm control, each `build-slot --label <label> -- <command>` (they had run
  `pwsh -File scripts/build-slot.ps1` with only that file mounted, which could not load `lib/antiphon-cli.ps1`), and the
  saved-donor import, `c849-import-saved-donor --source /saved --stage /stage` (`scripts/c849-import-saved-donor.ps1` under
  pwsh until unit 68).
- **The PowerShell entry** (unit 63, N1): from PowerShell `scripts/antiphon` resolves to `scripts\antiphon.exe` ahead of
  `scripts\antiphon.cmd` (`PATHEXT`), and PowerShell hands a native program its arguments as it hands them to `dotnet`: a
  `|` in a TUnit or VSTest filter, an empty argument, inner quotes and cmd.exe's metacharacters reach the CLI unchanged,
  where cmd.exe broke them. The exe is generated, never tracked (`/scripts/antiphon.exe` in `.gitignore`): the launcher
  project published as one framework-dependent file (`dotnet publish -r <RID> --no-self-contained
  -p:PublishSingleFile=true`, about 200 KB) into `bin-launcher/antiphon-entry/<identity>/`, with the same identity, lock,
  incremental build and pruning (`CliEntry.Product`), then copied into `scripts/`.
  - **Run**: as `antiphon.exe` the launcher's `Main` is the entry (`CliEntry.Run`). The checkout is the folder above the
    exe's. It runs the published CLI `current` names with `dotnet exec`, the arguments as a list and `ANTIPHON_CLI_CHECK`,
    on its console and in the caller's directory, and exits with the CLI's code. It ignores Ctrl+C and Ctrl+Break, which
    the CLI gets too (no cmd.exe "Terminate batch job" prompt). With nothing published it publishes the CLI in process
    first, as the `.cmd`'s bootstrap does. Exit 9 with one stderr line: the CLI could not be built or started.
  - **Refresh**: the CLI keeps the exe current (`CliEntry.Refresh`, CliGate's hook, Windows only). Once per published CLI
    build (`bin-launcher/antiphon-entry/checked`), it publishes the entry for the launcher project's inputs (a build only
    for a new identity, about 8 s) and installs it when it is missing or differs. A running entry cannot be replaced, so it
    is renamed to `trash-<guid>.exe` first (Windows renames a running program) and deleted once nothing runs it. A refresh
    never waits for another one (`install.lock`) and never fails the command: a failure is one stderr line and waits for
    the next CLI publish.
  - **Before it exists**: in a new or cleaned checkout (`git clean -fdx`, a workspace slot's reset) PowerShell runs the
    `.cmd` until the first CLI call has made the exe, so that first call should carry no `|`.
  - **Rejected**: a tracked `scripts/antiphon.ps1`. PowerShell binds a script's arguments itself, which drops `--` and the
    `-x:` of an unquoted `-m:2`, and piped input never reaches the CLI. A patched apphost whose DLL lives in
    `bin-launcher/` breaks for good when `bin-launcher/` is deleted. `CliEntryTests`, `AntiphonCliLauncherTests`.

Measured on the laptop (warm, unchanged tree; median of 10): `scripts\antiphon.cmd --help` 2,190 ms before, 97 ms after;
`scripts/antiphon --help` (Git Bash) 2,299 ms before, 136 ms after; `pwsh -File scripts/build-slot.ps1` (a usage error)
2,714 ms before, 458 ms after (pwsh's own start is about 220 ms). The identity check adds about 12-17 ms to a 55 ms
`dotnet exec`. A call after an edit in the launcher project took 11 s (a 7.5 s incremental build). The first run in a
checkout took 24 s (launcher plus a full CLI build); a first run whose identity is already published took 4.7 s.
Unit 59, warm `dotnet exec <published CLI>` with `ANTIPHON_CLI_CHECK` (the server's Windows entry; median of 10, refused
inputs so nothing builds or runs): `checkpoints validate` 168 ms before, 149 ms after; `checkpoints row` 173 ms before,
157 ms after (the tool's warm check no longer hashes its sources); `pwsh -File scripts/validate-checkpoint-receipt.ps1`, the
server's old entry, 540 ms.
Unit 63, warm from pwsh 7.6 (median of 10; in parentheses the same calls against a CLI that only echoes its arguments):
a usage error through `scripts\antiphon.exe` 131 ms (137), through `scripts\antiphon.cmd` 93 ms (104),
`pwsh -File scripts/build-slot.ps1` 464 ms (532), a prototype `scripts/antiphon.ps1` (85); `build-slot --no-slot -- cmd
/c exit 0` 176 ms through the exe and 512 ms through `build-slot.ps1`. The exe's extra cost is its own runtime start.
A first entry publish took 5 s, an install from the cache 0.1 s.

### Build slots (CARD-0589)

CARD-0825 removes inherited production listener, runner, database, messaging,
and credential configuration before launching a checkpoint row child or a
build-slot command. `scripts/run-checkpoint.ps1` uses the same row driver.
Explicit checkpoint row and fixture environment settings are applied after the
scrub. Run authenticated `scripts/antiphon card`, `delegate`, and task-bound
`checkpoints run` from the delegate shell. Those commands need the API origin
and authentication from that shell. A build-slot child starts without inherited
`ANTIPHON_API`, `ANTIPHON_TASK_TOKEN`, or the alternative Antiphon credentials.
The built-in qualification launcher explicitly supplies its nightly reporting
controller with the configured API origin and operator token-file path.

CARD-1506: Windows build/test children use the single policy in
`scripts/lib/BuildDriverEnvironment.cs`: shared compilation, server/concurrent GC,
MSBuild server use and node reuse are disabled before child startup. The build-slot
wrapper, checkpoint tool/script, land verifier, nightly native/exact runners and
watched-test launcher apply it. AppHost and daemon builds use the wrapper; their
subsequent runtime launches retain the caller's normal environment. Linux is
unchanged. Set `ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT=1` in the invoking environment
to bypass this policy (existing graph-evaluation/node-reuse protections remain).
No process is stopped and no machine/user environment is modified. Incremental
Windows builds may be slower. After the reviewed rc pick, restart the rc AppHost
and desktop session runner when the active qualification permits it; a master
land alone does not activate the compiled land-verifier helper.

Nothing else bounds how many `dotnet build` / `dotnet run --project tests/*` drivers, MSBuild worker nodes, compilers and test hosts run at once across the sessions on one host; the outage behind CARD-0589 had 203 build processes and 1.1 GB free. Three layers do, cheapest first. Plan: [2026-09-25-card-0589-build-fanout-cap-plan.md](superpowers/plans/2026-09-25-card-0589-build-fanout-cap-plan.md).

**`Directory.Build.rsp` at the repo root** carries `-nodeReuse:false`, so every invoker (a delegate's raw command, the wrappers, the land verifier, the nightly, the `run-daemon` supervisor's rebuild) leaves no MSBuild worker node behind. CP-1 measured it on the server2 Linux runner (SDK 10.0.401, 24 cores) building `tests/Antiphon.Messaging.Tests --no-incremental`: nine worker nodes at peak, every one started `/nodeReuse:false`, zero alive ten seconds after the driver exited (before this file, 17 orphaned `nodeReuse:true` nodes held 4.7 GB for up to 3.3 h). A `-maxcpucount:2` line in the rsp was **ignored**: the SDK prepends its own bare `-maxcpucount`, the diagnostic log still showed `MSBuildNodeCount = 24` and the peak stayed at nine. On the command line `-maxcpucount:3` gave `MSBuildNodeCount = 3`. So the rsp holds no count (`DirectoryBuildRspTests` pins that) and the per-build count comes from the grant. `UseSharedCompilation` stays on (the shared `VBCSCompiler` idles out after ten minutes).

**The build-slot broker manages the host budget for build/test drivers** at `/build-slots`. The desktop uses its session runner at `http://localhost:17204/build-slots`. On server2 use `ANTIPHON_BUILD_SLOTS_URL` and the [shared broker probe](docker-stack.md#shared-build-slot-broker-probe). The server2 runner loopback reports only its local broker state. One lease is one driver invocation, held by the wrapper process that asked for it: `POST` grants `{ leaseId, maxCpuCount, occupied, budget, expiresAtUtc }` or answers 409 `build_slot_busy` (`occupied`, `budget`, `queuePosition`, `retryAfterMs`) or 409 `build_slot_memory_floor` (`availableMb`, `floorMb`); `DELETE /build-slots/{leaseId}` releases (404 `build_slot_unknown` once gone); `GET /build-slots` lists budget, occupancy, live memory, leases (`holderAlive`) and waiters. `GET /build-slots/metrics` (CARD-1489) is a read-only lifecycle summary over the last three hours: grants (once per lease, however often the holder re-asks), explicit releases, reaps, dropped silent waiters, busy and memory-floor refusal polls (per-minute counts, not queued jobs), acquire-wait and held mean/p95/max and releases per hour. It keeps at most 4096 lifecycle records and says so (`truncated`, `droppedRecords`, `windowStartUtc` at the oldest retained record); `partialWindow` means the broker started inside the window. Reading it neither sweeps nor changes admission. A broker built before CARD-1489 answers `GET /build-slots/metrics` with 405 and `Allow: DELETE`: the method check on the `/build-slots/{leaseId:guid}` route runs before its guid constraint. The shared server2 broker answered that on 2026-11-02. The likely reason is that `scripts/c590-remote.sh` writes `BUILD_SLOTS_SHA12` into the stack env once, when it first creates the broker, and later rollouts keep that pin (CARD-1627). Getting metrics there needs an operator to move the pin to a commit that contains CARD-1489 and follow the [shared broker recreation procedure](docker-stack.md#shared-build-slot-broker-probe). Waiters are served in FIFO order and a waiter silent for 60 s loses its place. A grant is refused while live available memory (`GlobalMemoryStatusEx` / `/proc/meminfo` `MemAvailable`) is below the floor, even with a free slot; the memory floor never revokes a held lease. The runner reaps a lease whose holder pid died or was recycled, or that is past its 90-minute TTL, on every acquire and every 30 s, and logs each reap. It kills nothing. A pid-liveness broker (the desktop default) keeps a lease past the TTL while its holder pid still runs with the start time recorded at grant, within 1 s (CARD-0851): a 4.5-hour full-suite row or a 17-30 hour qualification run keeps its slot, stays in `occupied` with `holderAlive: true` and a past `expiresAtUtc`, and the broker logs `kept past its ttl` once. CARD-1713 adds an absolute grant-age bound: `SessionRunner:BuildSlots:LeaseMaxHoldHours` defaults to 48 hours (absent and zero select the 48-hour default; negative values refuse startup). At or beyond that age the next sweep, acquire or renew reaps even a live matching holder and logs one Warning containing `absolute max hold <hours>h exceeded`, the lease, holder and held seconds. Renewing or re-acquiring does not reset grant age. Inside the bound, the live matching holder keeps its slot past TTL. Earlier exit, pid reuse or an unreadable start still permits the existing reap. The 48-hour default is above documented 17-30-hour qualifications and the longest completed lease in the surviving server2 checkpoint history measured on 2026-11-05: 2702.101 seconds across 207 completed leases in 68 logs (see the CARD-1713 plan for exact coordinates). For an operator-confirmed stuck holder, `DELETE /build-slots/{leaseId}` is the manual release escape; it releases only the lease and kills no process. A renew-liveness broker (the shared server2 broker) keeps the TTL unchanged. A broker change reaches the desktop only when its session runner restarts.

Settings `SessionRunner:BuildSlots` (`Enabled`, `MaxConcurrent`, `MaxCpuCount`, `MinAvailableMemoryMb`, `LeaseTtlMinutes` 90, `LeaseMaxHoldHours` 48, `RetryAfterMs` 15000, `WaiterSilenceMs` 60000, `SweepIntervalMs` 30000):

| Host | `MaxConcurrent` | `MaxCpuCount` | `MinAvailableMemoryMb` | Where |
|---|---:|---:|---:|---|
| desktop | 2 | 4 | 6144 | code defaults (`BuildSlotSettings`) |
| server2 | 4 | 6 | 16384 | `docker-compose.server2-runner.yml` `SessionRunner__BuildSlots__*` ([docker-stack.md](docker-stack.md)) |

**How a delegate takes one.** A checkpoint row (`scripts/antiphon checkpoints row ...`, or its launcher `scripts/run-checkpoint.ps1`) takes a slot itself for every row (its row verb's `BuildSlotClient`: a wait line per new reason and once a minute, FIFO order, a 60 s unreachable grace that builds unleased at `-maxcpucount:4`, exit 4 on a timeout, exit 2 on a definitive broker refusal), `-NoBuild` rows included (the test host and its Postgres are the memory), after input validation and the fresh results directory, builds with the grant's `-maxcpucount:N`, and releases after the run; its `CHECKPOINT` line ends `slot=<granted|unleased|unlimited|skipped> waited=<s>s`. In a grouped run (`run`, `start`) every build and every row takes its own slot, with one exception (operator, 2026-12-23): a finished build hands its lease to the first row that runs on it, if that row can start at once and the broker still confirms the lease (`BUILD SLOT carried lease=<id> label=<row> from=<build> waited=0s`). Otherwise the lease is released at once and the row queues. The broker's listing keeps the build's label for a carried lease, and `--observe-builds` runs carry none. Any other driver goes through the wrapper:

```powershell
scripts/antiphon build-slot --label mutation-shard-1 -- dotnet build tests/Antiphon.Tests '-p:UseAppHost=false' --nologo
```

It adds the grant's `-maxcpucount:N` to `dotnet build|test|publish|pack|msbuild` unless the command already names `-m`/`-maxcpucount`, runs the command in the foreground and exits with its exit code. It never adds the switch to `dotnet run`: measured on SDK 10.0.401, `dotnet run -maxcpucount:2` hands `-maxcpucount:2` to the program as an argument. A wrapped `dotnet run` is leased and prints a `BUILD SLOT note:` line; build first and run with `--no-build` to cap its nodes. Under `pwsh -File` the wrapper reads its own raw command line after `--`, because the PowerShell binder splits `-m:2` into `-m` and `2`.

Since unit 34 of [the PowerShell-to-C# plan](superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md) `scripts/build-slot.ps1` is a thin launcher (Windows PowerShell 5.1 or PowerShell 7) of the `build-slot` command, `scripts/lib/Antiphon.Nightly/BuildSlot.cs`: `antiphon-scripts build-slot --label <what> [--slot-wait-minutes 45] [--no-slot] [--holder-pid <pid>] -- <command...>`. The launcher keeps its parameters and exit codes, hands the command over verbatim (`Invoke-AntiphonCli -Verbatim`), and passes its own PID as `--holder-pid`, so the lease still names the process its caller started; exit 9 means the CLI could not be built or started (the first call in a checkout builds it into `bin-launcher/`, later calls cost about 2 s). From bash, sh and PowerShell, `scripts/antiphon build-slot --label <what> [--slot-wait-minutes 45] -- <command...>` is the same command with no PowerShell launcher, and agent texts name it (unit 59 for bash and sh, unit 63 for PowerShell): every argument shape agents use (a TUnit `--treenode-filter "/*/*/(A*)|(B*)/*"`, `-m:2`, `--filter "FullyQualifiedName~A|B"`, a path with spaces, an empty argument, inner quotes) reached the CLI unchanged from Git Bash, from Linux `/bin/sh` (dash) and from pwsh 7.6, where `scripts/antiphon` is the generated `scripts\antiphon.exe` ("The CLI entry" above). Windows PowerShell 5.1 still drops an empty argument and inner quotes for every native program, the launcher included. Without `--holder-pid` the lease names the CLI process, which lives as long as the command. Until a checkout's first CLI call has made the exe, PowerShell resolves `scripts/antiphon` to `scripts\antiphon.cmd` through `PATHEXT`, and cmd.exe breaks `|` (a pipe to a command named `(B*)/*` or `B`), mangles `^ % &` and receives no empty argument (pwsh drops it for a batch file). Other checkouts, plans written before unit 63 and the server2 harnesses run the launcher by path. A PowerShell session (pwsh 7.6 and Windows PowerShell 5.1 alike) splits an unquoted `-x:y` token after `--` into `-x:` and `y` before any child starts, for every native command (`-m:2`, `-p:UseAppHost=false`), `scripts\antiphon.exe` and `pwsh -File scripts/build-slot.ps1` alike: from PowerShell, quote it (`'-p:UseAppHost=false'`). In-process callers run it without a child: the `run-daemon` supervisor's rebuild (label `daemon-build`, output captured into the service log), `qualification-launch` (its lease spans the whole `nightly-run.ps1`) and the post-land lane (`post-land-early-warning`).

The command starts native executables through `ProcessStartInfo.ArgumentList`, passing each argument literally and setting the child's working directory to the caller's location (the launcher starts the CLI in its PowerShell location). This avoids a shell expanding a Linux TUnit filter such as `/*/*/*/*[Category=Unit]` into filesystem matches before `dotnet` starts. A bare name resolves as PowerShell's `Get-Command` did: in each `PATH` directory `<name>.ps1`, then `PATHEXT` on Windows (the bare name elsewhere); a name with a directory part resolves against the caller's directory. A resolved `.ps1` target runs under `pwsh` (found on `PATH`) with `-NoProfile -NonInteractive -File`, the script path and unchanged argument tokens. The child binds named parameters, inherits environment and console streams, and returns its process exit code (explicit `exit N` gives N; normal completion gives 0; a terminating or binding error gives 1). It does not inherit parent PowerShell functions, variables, aliases, preferences or live objects. Scripts that need a failing exit after a nonterminating error must throw or exit nonzero. A Windows `.cmd`/`.bat` starts directly (Windows runs it under `cmd.exe`). A command that resolves to nothing runs nothing and exits 1 (`build-slot: '<name>' is not a command, script or executable on PATH`), after the lease is released. The command polls for completion; Ctrl+C or SIGTERM kills a still-running child tree, releases the lease and exits 130. `test-client` hands its arguments to `node` unchanged, with no shell in between; an unquoted glob is expanded by the calling shell before the command sees it.

CARD-1981: on Linux, a wrapper command whose first token is `dotnet` (including `dotnet run --no-build`, `-NoSlot` and the unleased fallback) gives that child its own `TMPDIR` of `/tmp/aslot-<8 hex>` (19 characters, mode 0700). SDK 10.0.404 `RestoringCommand` creates one empty six-character directory in `TMPDIR` on every build, publish, pack, test, and run; no environment variable stops it, so the directory has to move. The wrapper removes that directory when the lease ends. SIGINT and SIGTERM (Ctrl+C, `timeout`, a tool limit) stop the child and then remove its directory, in `build-slot`, the checkpoint tool and the commands below. Any other command that exits on SIGTERM kills the processes that still use its lease and removes it. `checkpoints stop` removes the leases of the executor it killed: the `.lease` marker ends with the owner's pid. The CLI does not pass SIGTERM on to the checkpoint tool: `timeout` signals the whole process group, but after a signal to the CLI process alone the tool finishes its row and then removes its lease. A lease still stays behind when its owner is killed outright by something else, when `checkpoints stop` kills a descendant of the executor that owned one, or when SIGINT ends a command that runs its build slot in its own process and does not handle it. Removal accepts only the directory it created, refuses a symlink, and never fails the build. `TEMP` and `TMP` stay unchanged, and the parent process environment stays unchanged. Windows `%TEMP%` is unchanged. `scripts/run-checkpoint.ps1` creates one directory for the whole slot, including `-NoSlot` and `-NoBuild`, and applies it in `Invoke-Dotnet` only. `dotnet msbuild` graph evaluation, `dotnet --version`, and the slot hold process keep the ambient temp directory. `regenerate-derived-impact-index`, `land-graph-audit` and `land-graph-precheck` start their own `dotnet` builds, so each gives them such a directory itself. The land verifier copies the same directory onto its `dotnet` children only while a build slot is held, through an async-local value, never the server process environment. The runner temp family `dotnet-sdk-empty` matches `^[A-Za-z0-9]{6}\z`, requires an empty mode-0700 directory owned by uid 1654 and older than one hour, and ships with `DefaultEnabled: false`. Temp sweep stays disabled; a later sweep that names only `claude-scratch` does not delete these directories. The producer note is on CARD-1981.

On Windows, a resolved `powershell.exe` child is the one environment exception (CARD-1048): the wrapper removes only that child's `PSModulePath` before launch, so Windows PowerShell 5.1 reconstructs its own default paths and can autoload `Get-FileHash`. Executable leaf matching is case-insensitive. The wrapper/caller's environment, every other variable, and PowerShell 7 children retain their inherited values. Process-only custom 5.1 module roots must be set inside the child script; no user, machine or registry settings are changed. Indirect command-shell descendants and renamed executables are outside this exception.

A command under a slot, and a checkpoint row's children, get `ANTIPHON_BUILD_SLOT_LEASE` (the lease id, or how it runs without one: `unlimited`, `unleased`; a row passes its slot state). A build that such a command starts itself belongs to that slot and must not ask for a second one, which could wait for its own holder. The [E2E page build](#preserved-gotcha-20) reads it: inside a slot it takes none; in a run started without one it takes its own, waits at most 2 minutes, and always takes the slot before the checkout's page lock. `--no-slot` sets nothing.

Keep one slot-owning layer: run a checkpoint row directly (`scripts/antiphon checkpoints row ...`, or `scripts/run-checkpoint.ps1` with `pwsh -NoProfile -File`) because that driver takes its own lease. Do not put it behind `build-slot`; a child checkpoint would wait for a second lease while the wrapper holds the first. Use the wrapper for script targets that rely on it to acquire their lease, quoting each path or value containing spaces in the caller's shell.

Never chain a second driver after the gated command with a shell operator: the lease ends when build-slot.ps1 returns, so `-- dotnet build ... && dotnet exec ...` runs the exec unleased and Review flags it.

**One lease per build (CARD-1627).** A loop of builds, such as a reviewer or Mutation mutant loop, re-leases per mutant build: the loop calls `build-slot.ps1` once for each build and once for each run, and never runs inside one wrapper. On 2026-10-31 two `bash loop.sh` leases on server2 held two of four slots for 14 to 38 minutes while 7 to 9 waiters queued, and one looped `dotnet build` ran 23 MSBuild nodes on a 6-node grant (`docs/investigations/2026-10-31-server2-session-runner-profile.md` on task 32df662c's branch). The wrapper can put `-maxcpucount:N` only on a dotnet command line: MSBuild (SDK 10.0.403) honours no environment variable for its node count, and a `Directory.Build.rsp` would reach every build in the tree, not just the wrapped one. So a wrapped non-dotnet command (`bash`, a `.ps1`, `npm`) runs unchanged under the lease, receives the grant as `ANTIPHON_BUILD_SLOT_MAXCPUCOUNT`, and the wrapper prints `BUILD SLOT warning: maxcpucount=<n> is not applied to <command>: a dotnet build inside it runs at the default node count unless it passes -maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT; lease each build separately, never one lease around a loop`. A dotnet command keeps its argv rules and gets neither; `-NoSlot` exports nothing. Witness: `BuildSlotScriptTests.C1627_WrapperCapUnenforcedWarns`.

**Native output for direct builds (CARD-1629).** A direct build is any build or test run you start through the wrapper rather than as a checkpoint row. It uses the worktree's native default output, each project's own `bin/<Configuration>/<TFM>/` and `obj/`: pass no `-o`, `--output` or `OutputPath` to `dotnet build`, and pass the same properties to the `dotnet run --project <X> --no-build` that follows it. Every task has its own worktree, and a pool slot keeps its worktree between tasks, so the native output is already stable for the whole task and MSBuild stays incremental. Never choose an output name per build.

The reason is measured. On server2, building `tests/Antiphon.Tests` with the same obj:

| Build | Share of a cold build's CPU | Source |
|---|---:|---|
| Rebuild with no changes, same output | 4% | [2026-10-31 investigation](investigations/2026-10-31-incremental-builds-and-worktree-reuse.md) |
| One-line test edit, same output | 59% | same investigation |
| Same build with a new output name | 97% | same investigation |

A new output name changes every project's reference paths, so almost everything recompiles, and switching between two names recompiles on every switch. CARD-1629 measured the same pattern with a custom output (216.6 s cold, 15.8 s unchanged, 117.4 s under a new name) and then with the native default output (220.3 s cold, 15.2 s unchanged).

Hazards, and how each is handled:

- **Another configuration**: the native output is per configuration (`bin/Debug/`, `bin/Release/`), so `-c Release` uses the default output of that configuration. Another `-p:` set (`DefineConstants`, a probe property) shares the same native output and `obj/`: MSBuild recompiles what the change affects, and again when you switch back. Keep one property set for the task where you can.
- **`UseAppHost=false`**: pass it identically on the build and on every `--no-build` run. A run without it looks for the apphost the build never wrote.
- **A commit or checkout**: MSBuild decides what to rebuild from input timestamps and its `CoreCompileInputs` cache, so it rebuilds whatever a commit or `git checkout` in the worktree changed. The exception is a restored file that keeps its old modification time. After restoring a mutation, set that file's `LastWriteTime` (CARD-0412 D4, the bullet under "Building while daemons run") or rebuild with `--no-incremental`.
- **A crashed or killed build**: run the same build again; it redoes whatever is out of date. If that still misbehaves, rebuild with `--no-incremental`.
- **Another operating system**: a build without a RuntimeIdentifier keeps only the building platform's native libraries (CARD-2707), so its output no longer runs on another operating system or architecture, for example a Windows build started from WSL. Build again there, or publish with `-r <rid>`.
- **Concurrent builds**: run one build at a time per worktree. A build slot is a share of the host budget, not a lock on a worktree or a label, so a second direct build in the same worktree races the first on the same `bin/` and `obj/`; only checkpoint runs and rows wait for each other. PC shards use their own worktrees.
- **Cleanup**: the native `bin/` and `obj/` belong to the worktree and are ignored residue; leave them for the next build (worktree retirement removes them). Delete anything else you create, such as a scratch worktree, by its exact path.

**A custom output is refused (operator, 2026-12-25).** `Directory.Build.targets` fails any build whose output is not the project's own `bin/` (`AntiphonRefuseCustomBuildOutput`), so `-o`, `--output`, `--artifacts-path`, `OutputPath`, `OutDir` and `BaseOutputPath` are errors on a build. A publish directory (`dotnet publish -o`) is not a build output and stays. `CustomBuildOutputGuardTests` refuses new custom outputs in scripts, tools, sources and project files, and lists each exception with its reason:

- **Checkpoint rows** build into the native `bin/` and `obj/` like any other build (since 2026-12-21, warm). `--output-path` and `-OutputPath` of older command lines are accepted and ignored, and the row says so in one `OUTPUT PATH` line. A `--no-build` row runs the output only as its build record describes it: under an expected SHA or a repeat it is refused when the source, the properties or the built assemblies differ. A clean build means deleting `bin/` and `obj/` by hand.
- **Installed tools** build aside and publish by content, because a running tool cannot overwrite itself: the CLI, its entry and the checkpoint tool under `bin-launcher/`, and the land-graph evaluator under `bin-land-audit/`.
- **Land verification** builds into a cache outside the land worktree (`land-verify`), because that worktree is deleted after each land and the next land reuses the build.
- **The native pty-host**: on Linux some test projects build its apphost into `ptyhost-native/` inside their own default output.
- **Never run a direct build in a worktree while a checkpoint run is in flight there.**

The land-graph evaluator (`scripts/antiphon land-graph-audit`, `scripts\antiphon.cmd` on Windows; it replaced `scripts/audit-land-verification-graph.ps1`) still defaults to `bin-land-audit/Release/net10.0/`, and keeps that DLL current itself: `LandAuditTool` (`scripts/lib/Antiphon.Nightly/LandAuditTool.cs`, formerly `scripts/lib/land-audit-tool.ps1`) hashes the tool's sources (both LandGraphAudit projects and the shared build files) against the `land-audit.source-hash` stamp beside the DLL and rebuilds it (about 10 s, under a lock, into a fresh folder swapped in only after success) when the DLL is missing, unstamped or stale; a failed rebuild refuses with `built evaluator missing:`. An explicit `--tool-path` is used as given and never rebuilt. The command (`LandGraphAuditRun`) is thin: it resolves that DLL and runs its `audit` command as a child process, the former script's body ported to `tools/Antiphon.LandGraphAudit.Core/LandGraphAuditGate.cs` (same steps, messages and exit codes; canary removal in `LandGraphCanaryRemoval.cs`), which runs the emulation pre-check in process and the MSBuild evaluation as its child process. When the DLL must first be rebuilt or cannot be found, the command runs the opening HEAD and source checks itself before resolving it, as the script always did. The flags are `--check`, `--update`, `--repo <dir>` (default: the checkout the CLI was built in), `--tool-path <dll>`, `--evaluation-budget-seconds <n>` and `--land-refresh` (only for `land-graph-land-refresh`); the tool's messages still name the audit modes `-Check` and `-Update`. The emulation pre-check (`scripts/antiphon land-graph-precheck [--check | --update] [--manifest-path <file>]`, formerly `scripts/audit-land-verification-precheck.ps1`) runs that same DLL as its `precheck` command (its rules are `tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs`); an unknown command word exits 64 (`unknown command ... rebuild it`), which the command refuses, rather than reading like a usage or git failure. The tests call `LandGraphPrecheck.Run` and `LandGraphAuditGate.Run` in-process; the end-to-end, kill, timeout and land-refresh tests run the commands in process (`LandGraphAuditRun`, `LandGraphLandRefresh`) over the real tool and git, and no test runs a `.ps1`. Ignored output inside a project folder (an E2E run's `tests/Antiphon.E2E/TestOutput/`, a `bin-<name>/`) does not refuse the evaluator by itself: its second, differential pass evaluates a copy that holds no ignored file and tolerates only that file's own missing item row, while an item whose condition reads an ignored file still refuses. The copy set and the full tolerance rule are in the land verification build graph section of [the orchestration loop](orchestration-loop.md) (the differential canary paragraph).

**Helper programs run in place (operator, 2026-12-25).** A test that starts a helper program, or loads a helper's assembly, uses it from the helper project's own output folder; nothing copies it beside the test assembly. The test project references the helper with `ReferenceOutputAssembly="false" Private="false"` and imports `tests/Shared/TestHelpers.targets`, which writes each helper's path to `test-helpers.txt` in the test output, and the test asks `TestHelperOutput.PathOf("<project name>")` (or `AppHost` for the native executable). The path comes from MSBuild, so another framework, assembly name, configuration or the land cache's layout needs no code. A helper that is not built, or not referenced, fails with its path and the project to build. Several test projects read one helper folder at once, so a test never writes there: give the helper a results directory or a copy in an owned temp folder. `StagedHelperGuardTests` refuses a new copy and lists the two that stay, the native pty-host and the MarkdownPdf fake browser.

**The assembly teardown waits for class teardowns.** TUnit can start After(Assembly) while the After(Class) of another class still runs. A test project that has an After(Class) and the shared database links `tests/Antiphon.Tests/TestHelpers/ClassTeardownTrackerHooks.cs` and disposes the database through `WebTestAssemblyBootstrap.DisposeAsync`, which waits up to 60 seconds and names the classes that are still open. What the run shares besides the database goes in as its argument. `ClassTeardownWaitGuardTests` checks every test project.

CARD-1629 step 2 (reusing a checkpoint build at the same commit) is separate and is not part of this rule.

The wait is visible in the transcript: `BUILD SLOT waiting label=<l> position=<n> occupied=<o>/<b> elapsed=<m>m` (or `reason=memory_floor available=<a>MB floor=<f>MB`) on each new reason and once a minute, then `BUILD SLOT granted lease=<id> waited=<s>s maxcpucount=<n>` and `BUILD SLOT released lease=<id> held=<s>s`. The wrapper and broker log labels as `build`, `test`, `index`, `checkpoint row` or `other`.

- **Invalid request** (HTTP 400) ends the wrapper with **exit 2** after one refusal. It never retries or runs the command unleased.
- **Timeout** (busy or below the floor for the whole `-SlotWaitMinutes`, default 45): `BUILD SLOT timeout after 45m position=<n>`, **exit 4**, nothing built and no `dotnet` call. Report the row as not run, or end `blocked`; never retry it unleased or with `-NoSlot`.
- **Unreachable runner** (connection refused, a timeout, or an old runner answering 404 on `/build-slots`) for 60 s, or for about 1 s when `ANTIPHON_BUILD_SLOTS_URL` is unset on a host that is not Windows and the default address refuses the connection twice in a row (the checkpoint tool's probe has the same rule): the command runs unleased at `-maxcpucount:4` and prints `BUILD SLOT unleased reason=runner_unreachable maxcpucount=4 last=<no answer|http 404>`, so Review can tell a budgeted run from an unbudgeted one. A delegate stalled behind a restarting runner is the CARD-0448 shape; the outage needs many concurrent builds, which nothing dispatches while the runner is down.

`ANTIPHON_BUILD_SLOTS_URL` overrides the endpoint (an isolated runner; the tests' loopback broker). `-NoSlot` (`BUILD SLOT skipped by -NoSlot`, no lease, no `-maxcpucount`) is for an operator shell only. `SessionRunner__BuildSlots__Enabled=false` makes every acquire answer `unlimited` (`BUILD SLOT unlimited maxcpucount=<n>`, nothing held): the rollback lever, with deleting `Directory.Build.rsp` the other. A raw driver typed outside the gate still runs (with `-nodeReuse:false`); Review flags it as a checkpoint defect, the same shape as an unlisted run.

**The desktop land verifier** takes a slot through the local runner (`SessionRunnerBuildSlotGate`) for its build and test run with the same rules: it waits at most `Landing:BuildSlotWaitMinutes` (30; a timeout is a `build-slot` verification failure with nothing built), builds with the grant's `-maxcpucount`, and an unreachable runner is never a land failure: it builds unleased at `-maxcpucount:4` after `Landing:BuildSlotUnreachableGraceSeconds` (60). CARD-1461 option C adds a bounded wait for the memory floor alone: once the runner has answered `memory_floor` for `Landing:BuildSlotMemoryFloorFallbackMinutes` (default 0, off: the floor counts toward the wait and times out as above), the verifier builds unleased at `-maxcpucount:<Landing:BuildSlotMemoryFloorFallbackMaxCpuCount>` (default 2, clamped to at least 1) and reports `BUILD SLOT unleased reason=memory_floor_fallback available=<a>MB floor=<f>MB waited=<s>s maxcpucount=<n>`, logged at `Warning` where every other `BUILD SLOT` line is `Information`. The window is measured from the last answer that was not a floor refusal (zero at the start of the acquire; a busy answer or a missed answer restarts it), so a busy broker never falls back and the unreachable grace is unchanged; the timeout check comes first, so a window at or above `Landing:BuildSlotWaitMinutes` never fires. The fallback build is unbudgeted: it holds no lease, other waiters do not see it, and there is nothing to release afterwards. Its `BUILD SLOT` lines go to the verifier observer and the server log with the land correlation. The nightly joins in CARD-0589 Round 2, with a detect-only build watchdog and the phone-home read/set of the budget.

Offline seams, tests only: `C589_SLOT_WAIT_SECONDS`, `C589_SLOT_RETRY_MS` and `C589_SLOT_GRACE_SECONDS` (the command; the server2 harnesses set the wait). The checkpoint row's client reads none of them: `RowVerbTests` drives it with a scripted broker, a fake clock and a fake lease holder. `C589_SLOT_SHIM` and `scripts/fixtures/c589-slot-shim.ps1` were read only by `scripts/lib/build-slot.ps1`, the PowerShell client deleted with `run-checkpoint.ps1`'s body in unit 20; the fixture stays (owner-gated) with no reader. Harnesses: `BuildSlotScriptTests` runs the command in process (a scripted broker and a recording child on one timeline with a fake clock; real children for literal argv, interruption and Windows PowerShell; the real broker routes in process), `BuildSlotLauncherTests` the launcher (its raw command line, an in-process caller's arrays and location, exit 9), and the cross-process proof is `BuildSlotEndToEndTests` against a loopback broker, never a production runner.

CARD-1379 changes the verifier's repository-lock lifetime, not its slot or
compiler policy. The land-execution lock remains held; the repository mutation
lease and its read cache are released before artifact preparation and slot
waiting. Only matching live verifier journals can be ignored by a typed
preflight from that same live coordinator. Child exit and both output drains
precede closing the window and reacquiring a genuine repository lease.
Interrupted Prepared operations verify again. A completed artifact generation
is never a publication receipt.

#### Checkpoint build observation (CARD-2103 S0)

Build observation defaults off. Add `--observe-builds` to a normal
`scripts/antiphon checkpoints run --plan <plan.md>` or
`scripts/antiphon checkpoints row ...` invocation. Each finalized journal is under
the checkpoint run's results directory at
`build-observation/runs/<UTC-date>/<run-id>/<attempt>/events.jsonl`. A grouped
producer's lease covers the build. A standalone composite lease covers build
and test, and a standalone replay uses an existing output. Producer-only hold
measurements exclude both standalone invocations.
Replay reports a producer hold duration only when broker authority, lease, task,
attempt, run and build match and authenticated broker grant telemetry confirms
the producer role. Otherwise coverage is `unknown` and the duration is absent.

For local replay in PowerShell 7.6 or later, run the following from the checkout
that supplied the checkpoint tool. Set `$runDirectory` to the absolute results
directory for one checkpoint run, the parent of `build-observation`.

```powershell
$runDirectory = [IO.Path]::GetFullPath('<run-results-directory>')
scripts/antiphon checkpoints --version
$cache = Join-Path $PWD 'bin-launcher/antiphon-checkpoints'
$identity = (Get-Content -Raw (Join-Path $cache 'current')).Trim()
$tool = [Reflection.Assembly]::LoadFrom((Join-Path $cache "$identity/Antiphon.Checkpoints.dll"))
$replay = $tool.GetType('Antiphon.Checkpoints.BuildObservationReplay', $true)
$read = $replay.GetMethod('ReadAsync', [Reflection.BindingFlags]'Static,NonPublic')
$result = $read.Invoke($null, @($runDirectory, [Threading.CancellationToken]::None)).GetAwaiter().GetResult()
$result | ConvertTo-Json -Depth 10
```

Replay can import finalized stages into the journal, so use a task-owned run
directory. A populated `CoverageReason` means coverage is incomplete. For
example, a batch may have stopped before publication finished, a staged entry
may have been refused, or replay may have reached a quota or deadline. Retained
events can still describe observed attempts. Leave the measurement unknown
where coverage is incomplete.

The standalone project digest is unsalted SHA-256 of the caller's
slash-normalized spelling. Obvious paths remain guessable, so treat the digest
as advisory data and keep secrets out of project arguments. Task-owned journals
and client-supplied broker labels provide correlation only. Qualified
opportunity rates require independently authenticated broker lease history and
as-of output custody evidence. Broker history and metrics returned HTTP 405 in
the S0 readback. Live qualification is pending activation.

## Host-independent cache disk readings (CARD-0997)

`RemoteScriptContractTests` reaches `c849_budget_gate` with fake free-space readings, and `C849SavedDonorImportTests` reaches the `c849-import-saved-donor` command (`C849SavedDonorImport`, `scripts/c849-import-saved-donor.ps1` until unit 68) the same way. The shell gate's `df` is a fixture-local function that accepts only `df -Pk <DockerRootDir>` and never calls the host `df`. The command's `AvailableFreeBytes` seam defaults to `DriveInfo.AvailableFreeSpace` for the stage path it is given; its space gate still compares that reading with 20 GiB plus the validated package and npm byte totals. `c849_saved_copy` passes no reading, so it keeps the real disk admission. These Unit tests do not lower either threshold and do not skip when the host disk is low.

## Combined class filters (CARD-0403)

For one invocation covering several named classes on the pinned TUnit runner (1.95.10; the rule was measured on 1.44), use
`/*/Antiphon.Tests.Application/(ClassA*)|(ClassB*)/*` and verify each intended class in the
fresh TRX. Each OR operand needs its own parentheses ([TUnit filter syntax](https://tunit.dev/docs/execution/test-filters/)).
On 1.44 the trailing wildcards also kept its source-generated discovery from treating
the entire OR expression as one literal class name ([pinned hint extractor](https://github.com/thomhurst/TUnit/blob/42e3be6d99bb637d21e1dac711d76991a99e49c3/TUnit.Engine/Services/MetadataFilterMatcher.cs#L164)).
Check that the suffix patterns selected only the intended classes; do not infer coverage from
exit zero. A failed filter can produce a fresh TRX with zero tests (native exit 8).
When a land test injects a Git fault, scope it to the target-branch observation, because CARD-0488's resolver observes the source branch first (CARD-0567 groups 1 and 4).
The method-segment OR form `/*/*/Class/(MethodA*)|(MethodB*)` works on TUnit 1.44 and 1.95, while a bare `|` between two full paths does not: on 1.44 it silently ran the whole `AgentTaskLandRefusedRetryTests` class in one case and zero tests in another; on 1.95 it runs nothing when the first path names no class, and more than the first path names when it does (`/*/*/FilterHostTests/alpha|/*/*/Nothing/zzz` runs `alpha` and `beta`; `RerunFilterHostTests`).

Import and manifest validation enforce the canonical suffix on **every** class
or method operand (CARD-0931). All-bare OR has demonstrated zero discovery;
mixed starred/bare OR is refused by canonical-form policy even though one
wildcard can suppress this pin's literal discovery hint. Single exact methods
need no suffix. OR inside square-bracket property expressions is preserved.
Use separate exact-method rows sharing one build if suffix matches are too broad.

`--list-tests --treenode-filter ...` is not scoped-execution evidence: on 1.44 CARD-0403
observed all 5389 discovery entries even with a single-class filter, and on 1.95 the narrowed list is still a listing, not a run. Require actual executed
method names, outcomes and nonzero counters in the execution TRX. A positive-control red run
must contain the expected assertion failures; a build failure, fixture error or zero-test run
does not satisfy it.

When restoring fixed source after a baseline red run, refresh its last-write timestamp.
PowerShell `Copy-Item` preserves the backup's older timestamp, so an incremental build can
reuse the baseline DLL even though the source contains the fix. Verify the new method in
the test output's DLL before accepting the green run (CARD-0412 D6).

## Mutation-stage positive-control execution (CARD-0451)

The default is Code ordinary V/R -> separate ordinary Review -> confirmed land -> SourceLanding
Mutation. Review checks the pending PC design and ordinary evidence; it does not require executed
PCs. Follow the companion commissioning and triage recipe in docs/orchestration-loop.md. Sourced
snapshots never commit/push amendments; keep evidence externally and request separate repair work.
Use local inherited execution only; never grant snapshot access to an external executor, broker,
remote service or pre-existing process. Literal eligibility checks are in docs/mechanical-pc-contract.md.

There are two supported producers (CARD-0604 D-17/D-19). Windows local inherited execution is
`windows-job-v1`. The persistent server2 runner is `linux-cgroup-v1`:
`scripts/antiphon delegate create --role Mutation --runner server2 --worktree --source-landing <operation>` creates the verification snapshot **on the
runner** at the exact landed sha, runs the battery inside a root-owned cgroup the session cannot
leave, and writes `restoration.json` to the runner's own evidence root under
`/work/repos/antiphon/.git/antiphon/verification/<operation>/<task>/`. The desktop filesystem is
never consulted for such a task: its custody read, its restoration read and its worktree removal
all go through the bound runner. Neither backend is a substitute for the other -- a binding whose
backend is not the one the executing runner advertised is refused at the runner, and a receipt
whose observation method is not the one that backend produces is refused at the server.

A Mutation dispatched to server2 can still fail to start for a reason that is not about custody at
all: `provider_sign_in_required` means the runner's Grok store has no usable session (the operator
runs `grok login` once inside the container, D-16). That is a launch refusal to report, not a
reason to reroute the Mutation to another runner or to the local lane -- the execution is bound to
the runner whose store the reservation named.

Each PC-n still needs red-then-green evidence: apply the planned mutation, observe the
expected assertion failure, restore the fixed source, and observe green. Scope **every** phase
to only that PC's specific test method. Run a baseline before editing and give baseline,
red and restored green separate output and results paths in the task's external verification
evidence root. For a parameterized method, use its method prefix and a trailing wildcard;
inspect the individual argument rows in that phase's fresh TRX. A literal parameter suffix
can select zero tests even when the build completed successfully.

Sweep-weakening positive controls of `PwshPrivateCache.SweepStale` (CARD-1813 A-1) run inside
the test host's module initializer, before any test method. Set `TMPDIR`, `TMP` and `TEMP` to
the same private directory on that test-host process. A private directory on a probe child
does not contain the initializer's sweep. `ANTIPHON_PWSH_CACHE_ROOT` also confines the
initializer; the cache tests remove it from probe children and set it only when a test is
proving the override, so a Mutation host may set it as well as the temp variables. The
override must be an existing ordinary absolute directory. A relative path, a missing
path, a symlink, a file, or an unreadable path skips the sweep and creates the cache
under the process temp root. The sweep does not create a missing override.

Use the unchanged local `scripts/run-checkpoint.ps1` driver for each phase. It is a launcher of the checkpoints row verb
(unit 20): the CLI and the tool it starts are built from the checkout's own sources into `bin-launcher/`, keyed
by the content identity of their build inputs, so start one run before mutating source and the mutation of product code reuses them. The
row runs in the checkout root, so its test fixture still reads the source under test. For each phase,
set the following values from that PC and invoke the driver once:

```powershell
$phase = 'baseline' # then 'red', then 'green' after exact source restoration
$methodName = 'ExactTestMethod'
$methodFilter = $methodName + '*' # use the method prefix for parameterized rows
$resultsRoot = Join-Path $evidenceRoot "pc1-$phase"
pwsh -NoProfile -File $driver -Name "PC-1-$phase" `
  -Project tests/Antiphon.Tests `
  -Filter "/*/*/ClassName/$methodFilter" -Expect "ClassName.$methodName" `
  -MinExecuted 1 -ResultsRoot $resultsRoot
$phaseExit = $LASTEXITCODE
```

Await each complete driver and its owned child before editing source or starting another
build in the same SourceLanding worktree. Inspect that phase's `report.json` (the row's
build state, exit and counts), its `build.log` and fresh `run.trx` before
accepting its verdict. A row without its `report.json` is an incomplete run,
even if its log contains ordinary compiler output. An actual failed build or missing TRX is
driver exit **2**; an empty or wrong executed roster is exit **3**. Neither is a PC red.
An intended red is driver exit **1** with the named assertion failure in the fresh TRX;
baseline and restored green are exit **0** with the expected executed roster and nonzero
count. Keep logs and results in the external evidence root, never committed source.
The class-scoped verification guidance above is for regression verification, not individual
PC cycles. For a batch, select only the exact methods for those PCs (separate method-filtered
invocations are fine); never widen to a class, namespace or suite to combine them.

Batch genuinely independent mutations that touch **different files and methods** and cannot
interfere with one another: apply them together, run their specific tests red, restore all,
then run those same tests green. Keep a result for every PC-n in the stage report. Controls
that share a file/method or affect one another must run separately, not in the same batch.
Refresh restored source timestamps/rebuild as described above so green uses restored code.
Each mutant build and each mutant run takes its own build-slot lease (one lease per build, CARD-1627, under Build slots); never wrap the mutant loop in one lease.

For large plans (roughly >15-20 PC rows), the Mutation delegate may create one or more additional
worktrees **off the same task branch** and shard independent controls across them concurrently.
Start from the same committed branch tip, using detached worktrees or temporary branches
from that tip; do not force a branch to be checked out twice. Each shard has its own source,
build outputs and results, and can use method-scoped batches. This is local test concurrency,
not permission to sub-delegate. Own and await every run before ending the turn.

Concurrent `Antiphon.Tests` shards rely on per-test DB schema isolation and the existing
assembly-local `ParallelLimiter<ProcessSpawnLimit>`, `GitProcessSpawnLimit`, `CheckpointToolSpawnLimit`, and `ScriptModelSpawnLimit` model. Each limiter serializes its own lane within one assembly process, not across processes, and a wider lane does not widen the strict lane; do not co-schedule these shards
with `Antiphon.Agents.Pty.Tests`/FakeClaude. Controls depending on shared external state
without isolation must remain serial. Restore all temporary mutations. Production/test repairs return to Code for ordinary V/R
and a new post-land SourceLanding pass; sourced Mutation keeps amendments in external evidence.
A SourceLanding task has one recorded managed snapshot: do not create extra unbound snapshot
worktrees or temporary branches. For legacy explicitly commissioned unsourced sharding only,
remove owned extra trees after preserving evidence. The sourced tree remains for explicit guarded
CleanupVerification, never normal landing.

While a long run is in flight, avoid tight identical-command polling loops. Space status
checks out and use the wait to read/investigate the next planned fix. CARD-0450 still applies:
do not edit source in a running worktree; wait for its run to finish or stop it before editing.
Commit before each big run and record the commit and temporary PC mutations it exercised.

## Hand-built ServiceCollections and the delegation worktree graph

- **A test harness that builds its own `ServiceCollection` and resolves `AgentTaskDispatcher`, `DelegationWorktreeService`, `AgentTaskReplyService`, `DelegateBindRefusalRecovery` or `AgentReviewCheckpointService` registers the git graph through `DelegationTestServices` (`tests/Antiphon.Tests/TestHelpers/DelegationTestServices.cs`), never by hand** (CARD-0297). `services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = … })` is the one registration for `IOptions<GitSettings>`, the real `WorktreeManager` and `GitService`, `GitWorkspaceService` and the scoped `DelegationWorktreeService`; `services.AddGitWorkspaceService()` is the reply-only / card-service form. Both are `TryAdd`, so a harness that already holds a fake `IWorktreeManager` (as `BridgeQueueHarness` does) keeps it, and calling the helper twice is a no-op. Do not add `AddSingleton<GitWorkspaceService>()` next to a local `CreateDispatchHarness`, and do not register `GitSettings` separately when the helper is called — pass it in. The helper assumes `AddLogging()` and a `TimeProvider` are already registered, which every dispatcher harness has. Evidence: when `DelegationWorktreeService` gained a `GitWorkspaceService` constructor dependency (c4d7e0d, 2026-08-26), eight copied harnesses went red at `GetRequiredService<AgentTaskDispatcher>()` with `No service for type 'GitWorkspaceService' has been registered` — `PinnedAgentKindTests.T3` was the one that got noticed — and seventeen more each grew their own one-liner with a CARD-0230 comment. `DelegationTestServicesTests` pins the contract: logging + a clock + the helper resolve the whole graph, and a prior one-liner or fake is not duplicated. `DelegationHarnessCensusTests` fails a new dispatcher or reply harness that skips the helper, and names the file (CARD-0244).
- Seeded settlement turns must end with `DelegationReportFormatter.ReportToken(id, "done")` unless the test is about the nudge.

## Nightly

When a new attempt uses a closed run on the same candidate, dispatch treats a
passing chunk with exit 8 and `processExitTolerated: true` as passed for ordering.
The original run checked each skip against `tests/expected-platform-skips.json`.
The prior-failure exporter accepts the chunk's nonempty, all-`NotExecuted` TRX
under that same verdict. An unmarked exit 8, a failure, a timeout or incomplete
coverage still needs attention. Ordering grants no execution credit.

A stopped-run seed orders the next run and grants no execution credit. The operator's
order is failures first, then the oldest things which have not run, then the other
chunks of a class that failed (affected by the same fix) before everything that passed.
Failures first means the failing tests. Match class plus method, and ignore a
parenthesised parameterised-case suffix, which is how the seed stores the method.
A chunk whose node list contains a failed method leads. A whole-class chunk, and any
chunk whose node list is missing, also leads when one of its classes has a failed
method, so a regrouped plan cannot drop a failure out of the front by omitting nodes.
The other chunks of that class run after the never-run and unfinished chunks.
Never-run and unfinished work resumes each lane in place (CARD-1633), like the
previous-run order: a lane starts at its first interrupted chunk (started, not
completed), or after its last passed chunk when none was interrupted, and wraps to
earlier holes. Every lane's interrupted chunks run before any lane's untouched chunks.
The final order is failed-method chunks, interrupted chunks, untouched chunks,
siblings of a placed failure, then passed; known timestamps run oldest first within
the failed, sibling and passed bands. The schedule's `lanes` names each lane's
`resumeChunk` and `lastPassedChunk`. The exporter counts a chunk complete when its only
not-executed rows are explicit skips (`NotExecuted`, which is how MTP writes `[Skip]`,
or `Skipped`) under a run summary that finished; any other outcome, or skips under an
aborted summary, leaves it unfinished. A failed
method the new plan does not contain is ignored. A failed method that moved follows
the chunk that now contains it. The schedule stays a permutation. A bad `sourceSha`,
`sourceRunId`, seed marker, or a wholly unmapped plan restores the original order
with the same reason as before.

For local rc inspection, emergency manual stop and evidence-preserving stale-lock
recovery, use [Inspecting and stopping a qualification](release-gates.md#inspecting-and-stopping-a-qualification).
The shared `native-run.lock` serializes native work across lanes and is never
automatically reclaimed; the state root's `run.lock` has separate reclaim rules.
A dead recorded owner alone does not prove its children have stopped.

Since MTP 2.4 a `--report-trx` run is a test-host controller that runs the tests in a child process; each writes a
`.diag` with the same prefix and the controller's (no records) usually finishes last, so the readers take the child's
(`NightlyCoverageParts.TestHostDiagnosticLog`, by its logged `--internal-testhostcontroller-pid`). `--list-tests` stays
one process. The pinned TUnit 1.95.10/MTP 2.5.3 diagnostic adapter (a header naming any other pair is refused) reads unescaped human-readable
records, not a general serialization. It selects the unique identifier/location-to-state
transition and validates exception boundaries against the explanation echo. Ordinary
quoted headers, braces and delimiters are preserved. A complete competing transition
keeps execution Failed; an ambiguous explanation split omits Message. TRX still owns
the suite verdict. See [CARD-1325 fixtures](../scripts/fixtures/nightly/d13-diagnostic-records.json)
for captured, derived and reflected provenance. The original bounded 2026-10-20
CARD-1325 timeout and cancellation probes both emitted Error; their controls
establish reflected-shape parsing only. The subsequent
[CARD-1375 captures](../scripts/fixtures/nightly/c1375-provenance.md) supply real
Timeout and Cancelled producer records: an elapsed `[Timeout]` with detailed
stack traces, and local cancellation followed by TUnit's public result override.
The latter does not establish automatic classification of external cancellation.
These native records have empty exception fields and an empty Timeout value;
an empty cancelled explanation remains absent Message. Changing
`lib/nightly-coverage.ps1` correctly invalidates an authority bound to its old script
digest; this changes no authority-refresh or release procedure.

**Deployment audit, 2026-09-11 (CARD-0487): the named Windmill script and schedule
are absent.** A read-only census of the live Windmill database found no matching
script, schedule or retained job. The latest local `last-run.json` is a failed
September 4 client-only feature-branch run. The current script also omits
SessionRunner, PtyHost and Messaging test projects. Do not credit this as an
operational full-suite backstop. See the
[audit and prerequisite plan](superpowers/plans/2026-09-11-card-0487-scoped-dispatch-testing-plan.md).
This finding does not activate that plan's reduced-dispatch policy.

The nightly does not run on a schedule. `scripts/nightly-run.ps1` remains a manual
bootstrap; Windmill has no `u/lndcobra/antiphon_nightly_tests` registration, and a
weekly Linux run is being prepared and is not in place. Checked-in
payloads live under `scripts/windmill/`. Do not add a local Windows Scheduled
Task. Each qualification chunk retains `<LogRoot>/<suite>-<chunk>.timing.json`
and `LogRoot/summary.json` carries `timingRoot`, `timingChunks`, and
`suiteTimeline`, as described under
[Opt-in per-test phase timing](#opt-in-per-test-phase-timing-card-1514).
**Reduced dispatch verification stays inactive** until S4 qualification
(a manual full unattended green plus a real subsequent 00:30 scheduled green,
independent health monitor, and recorded notification receipt).

CARD-0487 S1-S3 (landed, policy inactive): `tests/test-execution-policy.json`
is the execution universe (now schemaVersion 2 plus a recomputed `policyHash`).
Default unattended suites are `antiphon`, `session-runner`, `pty-host`,
`agents-pty`, `messaging`, `client`, and `scripts`. `e2e` is a manual exception
in the nightly lane. CARD-0599 added `profiles.nightly` (those same seven) and
`profiles.rc` (those seven **plus `e2e`**); the selected profile is authoritative
for required suites, an unknown profile refuses, and in a profile lane `OptIn`
alone no longer excludes a case - only a declared exclusion row with a reason and
an owner does. Owner: [release gates](release-gates.md).
Producer-owned `StateRoot` defaults to `C:\Antiphon\nightly` (Windows backslash
paths). Lock acquisition is atomic (`FileMode.CreateNew`); a live owner is never
replaced by age. A reader of `run.lock` opens with `FileShare.ReadWrite` so
Windows can read it while the owner holds `FileAccess.Write` and `FileShare.Read`.
`dead-owner-rebooted` applies only when both boot ids are registry `BootId`
decimals. A Linux boot-id UUID change stays `lock-held`, and a lock whose
`bootId` is still a `LastBootUpTime` string stays `lock-held` across one Windows
reboot; both need the stale `run.lock` removed by hand. If the shared reopen
after a reclaim publish fails, the winner still owns the lock and the run logs
`reclaim-shared-reopen-failed`. `last-run.json` is the last attempt; `last-complete-green.json`
advances only for scheduled master runs with `coverageComplete`, `testsPassed`
and `reportDelivered`. Unchanged-SHA skipping is removed.

CARD-0545: independent outage detection and notification belong to the **nightly
watchdog** ([owner doc](nightly-watchdog.md)), a systemd-supervised process on an
operator-chosen host outside both the Windows host and Windmill's failure domain,
named only in an untracked deploy profile. The former Windmill health-monitor
definition is deleted. `scripts/nightly-health.ps1` is now the Windows-side local
readiness evaluator, `u/lndcobra/antiphon_nightly_readiness` (desktop tag, every 30
minutes, `-ReadinessConfigPath C:\Antiphon\nightly\readiness-config.json`); it folds
the watchdog snapshot into `Health` (`watchdog-unreachable`, `watchdog-stale` beyond
20:00, `watchdog-malformed`, `watchdog-identity-mismatch`, `watchdog-outage-open`) and
records `Identity.WatchdogInstanceId`/`WatchdogHeartbeatAt`; the server reader requires
the receipt's `watchdogInstanceId` to equal it. Its notification ledger
(`NightlyHealthNotifications.cs`) remains only as test-guarded logic: the production
notification sink is null. Since W2-nightly S05 the evaluator is C#
(`scripts/lib/Antiphon.Nightly/NightlyHealth*.cs`, `antiphon-scripts nightly-health`) and
`scripts/nightly-health.ps1` is its 5.1 launcher (the cached launcher's published build under `bin-launcher/`; exit 9
when the CLI cannot be built or started, leaving `last-monitor.json` to go stale).

CARD-0544 D-6 readiness (`NightlyHealth.Evaluate`): `ReadyForDeferral` is
health plus a valid **scheduled** green for the London due date, never the age of
`completedAt`. A green is a scheduled Windmill job whose result names the native
run and due date (jobs/list rows map through `NightlyHealthWindmill.ConvertJob`:
queued/running/success/failed/unknown; string booleans or a missing result are
unknown) and whose native state (`last-run.json` or `last-complete-green.json`) is
that run, `trigger=scheduled`, master, coverage complete, tests passed and report
delivered. Before 08:00 London the previous due day's green bridges while today's
run is pending (a run with activity in the last 60 minutes is pending; older is
`stale-progress`); a newer failed/incomplete completed attempt or failed scheduled
job revokes it at once; at/after 08:00 only today's green counts. Start grace is
overdue at exactly 30 minutes. Manual runs never stand in for the scheduled run.
Monitor freshness is the server reader's check on `last-monitor.json` `RecordedAt`
(0-60 minutes); the monitor also records `Identity` (repository, project, policy
and script hashes, scheduled run ID, job native run ID, Windmill job ID) from
`-RepositoryPath`/`-ProjectId` or `ANTIPHON_NIGHTLY_REPOSITORY_PATH`/
`ANTIPHON_NIGHTLY_PROJECT_ID`. CARD-0545 D-10: `nightly-run.ps1` prints, as its last
stdout line on every exit path (refusals included), one compact JSON record
`{nativeRunId, sha, ref, trigger, localDueDate, policyHash, coverageComplete,
testsPassed, reportDelivered, exitCode, summaryPath}`, which Windmill stores as the job
result; `last-run.json` and `last-complete-green.json` carry `localDueDate` (the London
date of the run start). `jobs/list` rows carry no result, so the production adapter
fetches `jobs_u/completed/get_result/{id}` for at most the five newest completed
scheduled rows and derives `scheduledFor` from `localDueDate`; an unfetched,
unfetchable or incomplete result stays `unknown`. `-NoReport` never claims delivery.
Interim verification stays disabled (`InterimVerification:Enabled=false`) until the
operator-run qualification publishes its receipt.

It syncs an **isolated** clone at `C:\Antiphon\nightly\checkout` to
`origin/master` (never `C:\src\Antiphon`, never a worktree), builds (the client install,
`npm run build`, client lint, `dotnet build Antiphon.sln`), then runs the
policy suites sequentially (native project groups one at a time). The sync's
`git clean -fdx` keeps `bin-launcher/`, every project's `bin/` and `obj/`, and
`client/node_modules`, so the build is warm, and removes everything else untracked.
The client install reuses `node_modules` when a verified install of the same
`package.json`, `package-lock.json` and node version left its stamp
(`node_modules/.antiphon-install.json`). Otherwise it runs `npm install --no-save` in
place, never `npm ci` (which deletes `node_modules`), and the installed tree must then
match the lock, or the run stops with `prerequisite-failed:npm install`. Keeping
`node_modules` keeps `tsc -b`'s build info warm, and the client lint writes the cache
`lint-client` reads (`node_modules/.tmp/eslintcache`), so the client suite's own lint
gate does not lint again. Each install clears that cache. Logs live
under `<StateRoot>\logs\<yyyy-MM-dd-HHmm>-<runId>\` (`summary.json`, per-suite
logs, `build.log`). Headed/live opt-in names are cleared in child environments;
`ANTIPHON_BROKER_TESTS=1` is set only for the messaging suite.

On red it files or updates **one** Antiphon-board card labelled `nightly`
(plus `build` or `tests`). A second red night patches that card; it does not
open another. Green auto-closes the card only when it is still in Backlog and
unassigned; otherwise it posts a discussion line and leaves the card where a
human or agent put it. A missing morning card is **not** evidence of green —
check `last-run.json` and the Windmill run list (the job can die before it
files).

Re-run one failing test from the card's "Re-run one:" line, typically:

```
tests/Antiphon.Tests/bin/Debug/net9.0/Antiphon.Tests.exe --treenode-filter "/*/*/ClassName/method_name"
scripts/antiphon test-client BoardPage.test
```

The clone is already at the sha the card names; or pass that filter against any
checkout of the same commit. Headed tests and `Antiphon.E2E` stay off the
nightly schedule. `-Suites e2e` is **not** a way to run E2E: `nightly-tests-impl.ps1`
skipped `mode=manual` unconditionally, so the selection was accepted and then
dropped. Use `nightly-run.ps1 -Profile rc`, which requires E2E and runs it with
real Playwright/bundle prerequisites - a missing browser or stale bundle is red or
incomplete, never a skip. See [release gates](release-gates.md). Per-project Slow registries are
`tests/<Project>/slow-tests-allowlist.txt` (FQN plus adjacent reason). Slow is
a cost marker, never Skip. The watchdog deploy's offline cases (`C545_Deploy*`, `C545_HostAgnosticAssets`) run
in-process in `NightlyVerificationContractTests` (unit 10 of the remaining-ps1 plan deleted
`scripts/test-deploy-nightly-watchdog.ps1`; the deploy is `antiphon-scripts deploy-nightly-watchdog`). The run
and tests cases run in-process in `NightlyRunTests` and `NightlyTestsRunTests` (W2-nightly S17 and S20 deleted
`scripts/test-nightly-tests.ps1` and `scripts/test-nightly-run.ps1`; the run is `antiphon-scripts nightly-run`, which
`scripts/nightly-run.ps1` launches under Windows PowerShell 5.1). The run card's cases (T1-T10, C487_G077-G104) run
in-process in `NightlyReportTests` (W2-nightly S06 deleted `scripts/nightly-report.ps1` and
`scripts/test-nightly-report.ps1`; the report is `antiphon-scripts nightly-report`). The readiness evaluator's cases (C487_G099-G126,
C544_*, C545_JobResultFetch/WatchdogFresh/WatchdogStale/ReadinessRouting) run in-process in `NightlyHealthTests`
(W2-nightly S05 deleted `scripts/test-nightly-health.ps1`). `NightlyVerificationContractTests` runs the remaining C545
harness cases and, in-process on `C545World`, the watchdog's carried CARD-0544 notification controls;
`NightlyWatchdogCoreTests` covers the watchdog core (clock, evaluator, ledger, body, snapshot, transport, reader).

Expected duration is one seconds number on the class-cost row. The roster beside PlatformTaxonomy is a projection of that file.
An ExpectedDuration attribute, when present, must equal the roster seconds for that class.
The class-cost row is `scripts/lib/nightly-class-costs.json` and the roster is
`tests/Shared/expected-duration-roster.json`; re-run
`scripts/antiphon export-expected-duration-roster` (`scripts\antiphon.cmd export-expected-duration-roster` on Windows) after a class-cost refresh,
or `ExpectedDurationSyncTests` stays red (CARD-1842).
A class-cost refresh is `scripts/antiphon refresh-nightly-class-costs --trx-path <a.trx,b.trx> --host-id <host>
--os <windows|linux> --measured-run-id <run>` (`--set-platform`, `--source <text>` and `--output-path <json>` are
optional): each class in the TRX files becomes the sum of its result durations on that host, a TRX from the other OS
is kept as the row's `otherSample`, and classes the TRX files do not name keep their rows. A measured row
loses its `source` text, which described the replaced seconds. To keep the date, host and project on the row, write a
new `source` by hand after the refresh.

### Windows rc watchdogs and gate lanes (2026-10-18/19)

**Windows rc profile watchdogs.** `tests/test-execution-policy.json` `watchdogs` are `antiphon`
3600000 ms, `session-runner` 1800000 ms and `e2e` 7200000 ms. The cap applies per generated
launch; profile-aware rc suites can have multiple class/method launch groups. A class with some
methods excluded runs its other methods in one launch, except a method whose name prefixes a
sibling's (its filter would run the sibling too), which launches alone. A watchdog kill
deletes that launch's process before TUnit writes its TRX, so a timed-out launch is
`missing-trx` / `coverageComplete=false` whatever its tests did. The numbers come from the
2026-10-18/19 gate logs. Session-runner went from 20 to 30 minutes because the expanded suite
(about 1,550 UIDs) was still admitting its last test at the 20-minute kill while its longest
returned test is under three minutes, so 30 minutes writes the TRX. `e2e` got its own key at 120
minutes because the suite had been using the shared 60-minute fallback and the serial
`AgentTaskLandDeliveryE2ETests` class alone needs about 90 minutes. `antiphon` stays at 60
minutes because raising it is not the remedy: the one-slot `ProcessSpawnLimit` lane admits about
46 UIDs a minute (a figure from before CARD-1421 moved git-only classes to the wider `GitProcessSpawnLimit` lane) and neither 90 nor 120 minutes reaches the end of the census. Do not read a
silent `InProgress` in the `--no-progress` diagnostics as a hang: keep the last state per UID and
treat a `Duration` as returned. Records: [watchdog sizing](investigations/2026-10-19-rc-watchdog-sizing.md)
on `feat/card-task-210e914f`, [hangs](investigations/2026-10-19-rc-windows-hangs.md) on
`feat/card-task-5b8ad483`, [live reds](investigations/2026-10-19-rc-windows-live-reds.md) on
`feat/card-task-93971d09`.

The [2026-10-22 group-10 remeasurement](investigations/2026-10-22-rc-group-10-timeout-debug.md)
corrects the earlier single-line diagnostic interpretation: group 10 kept completing tests
until its watchdog killed the underpriced launch. The
[measured-budget plan](superpowers/plans/2026-10-22-card-1404-group-10-measured-budget-plan.md)
prices its two complete classes from the slower complete sample and labels Publication's
partial-sample price as provisional `pace`. Existing method splitting gives seven launches
under the unchanged 60-minute cap. CARD-1514 S3 subsequently separates the two real
CheckpointMatrix worker cases from its 41 Git-only cases: the split projection has eight
launches, and each split class conservatively retains the full historical 1560-second
bound as `pace` until Windows per-method measurements exist. The original 43-node
measurement and raw listing remain historical evidence. Historical failures and
missing-TRX coverage remain incomplete.

**Gate lanes run beside other work on server2.** The Linux rc roster shares the host with Code,
Review and other gate tasks, and must tolerate that: run it in its own detached worktree and
output path, and read slot wait and memory from the broker rather than assuming an idle host. The
`rc/2026-10-18` re-gates flipped between green and red with no source change, and neither flip was
a neighbour's build. The five `CheckpointConfinementLedgerTests` reds came from the gate driver
unsetting `ANTIPHON_TASK_TOKEN` while leaving `ANTIPHON_TASK_ID` set, so `TaskOwnerGuard`
answered `owner-unverified` (exit 7) before the scheduler ran; unset the task id and token
together, as the final gate did, or pass `EnvironmentLookup = _ => null`
([ledger nondeterminism](investigations/2026-10-19-confinement-ledger-nondeterminism.md) on
`feat/card-task-5151af90`). The one load-sensitive red is the `/proc/<pid>/stat` registration
race: a short-lived `git init` can be reaped between `Process.GetProcessById` and the stat read,
and the resulting `DirectoryNotFoundException` is treated as "process gone" by neither
`CheckpointTestScope.Register` nor `ProcessIdentityProbe.Observe`; it is a flake (40 of 40
isolated passes) whose fix is those two catch sites
([/proc flake](investigations/2026-10-19-rc-proc-stat-flake.md) on `feat/card-task-75ae5020`).
What still couples a gate to its neighbours is the build-slot lease held for the whole roster,
the 16 GB memory floor, the shared git object directory and one roster test that deletes
`/tmp/grok-download` ([gate lanes beside other tasks](investigations/2026-10-19-test-concurrency-isolation.md)
on `feat/card-task-047e36c5`). The final green roster ran with zero competing leases and a
one-minute load average up to 25 ([Linux final](investigations/2026-10-19-rc-linux-final.md) on
`feat/card-task-aaee7f74`).

## Asynchronous outcome delivery verification (CARD-0467)

StageTestDesign requires a producer/destination/persistence/recovery/receipt inventory,
joined by a durable identity. Real queue tests cover busy and already eligible callers
and each crash/enqueue boundary; session receipt is a matching complete UserPrompt.
StageReview rejects missing producer-to-recipient evidence. See
[the standing bundle](../server/Bundles/stage-test-design.md) and its
[review audit](../server/Bundles/stage-review.md). Text checks protect this rule;
they do not prove transport delivery.

## Verification restoration contract (CARD-0478)

The SourceLanding brief names O/L, task and creation IDs and the external root
`<canonical-common-git-dir>/antiphon/verification/<O:N>/<task:N>/`. Keep full reports, PC matrices,
logs and restoration evidence there; do not use symlinks/junctions or paths inside the snapshot.
The authoritative full report is the stored task Result (including any reporting block/token
that settlement retained), independent of distilled completion text. Await all owned commands
and restore exact tracked/index bytes before writing restoration.json. Never forge a runtime
receipt: the worker record only describes files, outputs and test disposition.

The UTF-8 JSON object uses camelCase:

```json
{
  "schemaVersion": 1,
  "source": { "taskId": "<task-guid>", "sourceOperationId": "<O-guid>", "landedSha": "<L>" },
  "creationId": "<creation-guid>",
  "restored": true,
  "disposition": "<complete clean, finding or failed battery; evidence references>",
  "reportSha256": "<uppercase SHA256 of exact UTF-8 stored task Result>",
  "outputs": [{ "relativePath": "<exact task-owned output file>", "sha256": "<uppercase file SHA256>" }]
}
```

After settlement, the caller verifies the full Result and its digest against the external report
before completing/reconciling this record; do not hash a distilled notification or reworded report.
Outputs are exact files, never directory globs. Use `[]` when none remain. Tracked paths, escapes,
reparse points, unlisted ignored/untracked files and unknown empty directories refuse removal.
Already-removed exact outputs allow idempotent retry. Evidence remains outside cleanup.

Cleanup seals the durable task attempt set under the reservation lock, then separately obtains
native sealed receipts for every accepted generation. Receipt import checks binding, source,
creation, expected runner store, original host/container, successful zero accounting and drained
I/O; status/PIDs/kill acknowledgements cannot substitute. NeverReserved is a separate proven
empty history. The fresh DB evidence reader and Git/filesystem checks run under the genuine
repository lease before output/ref/tree deletion. Unknown custody remains residue. Terminal-task
CleanupVerification can terminate Linux containment; a Windows seal does not terminate, and the
existing linger and kill-on-close job remain. The task orchestrator invokes that cleanup after
Succeeded, Failed, or Canceled settlement and retries unresolved residue. It is not periodic and
it has no age deadline. Dead-host recovery kills only the recorded container and stays Unknown.
A live host that adoption could not take stays alive until the operator stops that exact host.
Missing or unreadable accounting is never zero. Prolonged Draining and unresolved Unknown are
warnings only. A successful kill is not a receipt and is not a source-clean verdict.
Publication, report disposition and cleanup are independent verdicts. Deploy all source/custody/
cleanup/contracts together and directly inspect loaded selector, bundle hashes and runner/host
tracking before commissioning the feature's own PCs; caller-owned rollout cannot be fixture proof.

## Checkpoint temp custody and usage (CARD-0804/0805)

CARD-1264: every lifecycle-host caller passes `--results-directory` pointing to
`TestResults` under its owned temp sandbox, rather than beside the host's DLL.
The two C# callers and the orphan-usage script also set TMPDIR/TEMP/TMP to that
sandbox and join the child before removing it. TUnit keeps its generated entry point.
This keeps HTML reports out of the build output.
CARD-1272 applies the same rule to the filter host (`RerunFilterHostTests`)
and repeat host (`CheckpointRepeatHostTests`): each launch passes a results directory
in its owned sandbox and sets TMPDIR/TEMP/TMP to it.

Checkpoint tests allocate `c723-<guid>` roots through `CheckpointTestBase.TempDir()`.
The per-test TUnit hooks register a marker and root index before returning the path,
join registered work and exact child processes, and remove owned roots after each test.
A failed teardown is a test failure. A linked tree, live or uncertain nested executor,
or failed delete leaves the marked root visible for a later guarded retry. Do not use
`CheckpointFixtures.TempDir()` or an unmarked test root.

Where the roots live (group-110 round 30, `CheckpointTestTemp` in `CheckpointTestScope.cs`): on Windows the default
scope puts them in `%SystemDrive%\antiphon-checkpoint-tests` (one level below the drive root) instead of the per-user
`%TEMP%`, because every custody write check walks each ancestor to the drive root. The folder is shared by every
checkpoint test host of the user, as `%TEMP%` is, and keeps the same marker, `.checkpoint-temp-roots` index and sweep
rules. It is used only when the temp root is still the per-user default (a host whose TEMP names a sandbox keeps the
sandbox), the folder and its ancestors are plain directories (no link), no `.git` exists at it or above it (checked
before the folder is created), the folder is owned by the user (token user or its default owner), and its ACL is
protected and allows nobody but the user, the token's default owner and SYSTEM. A missing folder is created with that
ACL in one call, so it never inherits the drive root's Authenticated Users grant. Anything else, including any error,
keeps the roots in `%TEMP%` as before; a refusal of the folder itself (not the opt-out or a sandbox TEMP) is written once to stderr
(`checkpoint test roots stay in %TEMP%: <reason>`). Set `ANTIPHON_CHECKPOINT_TEST_ROOT=0` to keep `%TEMP%` (the A/B
baseline), or to an absolute folder to use that folder under the same checks (created the same way when missing).
Linux and macOS keep `/tmp`. An elevated session's default owner is the Administrators group, so a folder it creates is
refused (falls back to `%TEMP%`) in a later non-elevated session; an elevated session admits a non-elevated session's
folder, which the user owns. The assembly startup hook sweeps both `%TEMP%` and an existing admitted folder; it never
creates the folder. `inspect-temp` without `--temp-root` prints a stderr hint when the folder exists; inspect leftovers
there with `inspect-temp --temp-root %SystemDrive%\antiphon-checkpoint-tests`. Other test scratch
(`antiphon-owned-*`, `c835-*`, `c1199-*` and similar) stays in `%TEMP%`.

The assembly startup hook admits a bounded sweep every five minutes. Registration
uses one independent index file per marked root under `.checkpoint-temp-roots/`, so
allocations do not wait for the shared sweep lock. Disposal removes its index file;
stale entries for absent roots are removed when visited. A test that deliberately
makes teardown retain a root releases it with a second scope disposal after clearing
its veto, never a bare `Directory.Delete`, so the root's index pointer leaves with it
(CARD-1063). The sweep checks the
persisted interval before trying the lock. An older shared JSONL index is migrated
under that lock, with disposed entries discarded. It considers only exact indexed direct
children of the temp directory it sweeps (the OS temp directory or the shallow folder above), waits ten minutes from
marker creation, and requires confirmed owner and nested executor death. Before
taking a root lock, a validated marker excludes young roots and live or uncertain
owners so their nested runs can register without sweep contention. This preflight
never authorizes deletion: after acquiring the root lock the sweep freshly checks
marker identity, grace, owner death, containment, inventory and nested custody.
One pass
is bounded by 512 index entries, 10000 descendants per root, 16 completed roots,
256 MiB of payload and two seconds. A partially deleted root keeps its marker and
is rechecked on resumption. Unknown identities, linked paths, malformed/unmarked
roots and launch attempts without a proven executor outcome remain visible.

CARD-1254 uses a dedicated marker transition while holding the root gate: the
sweep rechecks the exact marker identity and dead owner, then atomically replaces
only that marker with state `deleting`. It does not grant general overwrite
authority to files created by another process. The test scope records its own
exclusive marker creation through SafeWrite so same-process marker changes also
retain their creation provenance.

`scripts/antiphon.cmd checkpoints inspect-temp` (the checkpoints tool's `inspect-temp` verb; `scripts/antiphon` on
Linux) inventories candidates without deleting them: the `c723-<32 hex>` roots under the temp root, each with its
marker verdict (`legacy-unmarked`, `marked-identity-unverified`, `marker-invalid`, `marker-unreadable`), a bounded
sample of its descendants and logical bytes, and `linked-descendant` for a reparse point below it, which is never
followed. `--temp-root` scopes inspection to a test-owned sandbox; `--output-file` writes the JSON inventory outside the
candidates; `--max-entries` (1-10000, default 512) and `--max-descendants` (1-100000, default 10000) bound it. It replaced
`scripts/inspect-checkpoint-temp.ps1` in unit 20. Never infer a cleanup verdict from name or age alone.

The CARD-0804/0805 plan's CP-9..CP-13 usage verifiers (`scripts/verify-checkpoint-temp-usage.ps1`,
`scripts/verify-checkpoint-orphan-usage.ps1`, `scripts/checkpoint-orphan-owner.ps1` and their
`scripts/lib/checkpoint-usage.ps1`: the allocated-byte sampler, the roster/TRX/event gates and `Get-NamespaceCensus`)
were deleted in unit 20 with run-checkpoint.ps1's body: nothing ran them but that plan's completed rows and their
own tests. The roster the test assembly writes when `C804_ROSTER_FILE` is set (`CheckpointRoster`) stays, with
`CheckpointTempUsageTests.full_roster_excludes_explicit_cases`. Re-running that evidence needs a port of the
verifiers first.
CARD-1199 receipt readers inspect file types without following links before opening required state,
report and build evidence, then recheck the retained handle. Linux uses nonblocking opens so a
FIFO substitution cannot block an open. Unsupported required receipt file types (links, directories, pipes, sockets, devices) and invalid
row/build identities refuse with a named reason and exit 2. Report/terminal receipt validation also
returns named exit 2 for missing serialized facts and invalid shapes. Wait retains its documented
dead-executor exit 6 for other missing, empty, malformed or unreadable state reads; if death is
unconfirmed it continues until its wait limit. Nullable diagnostic fields may be null; empty collections are valid
when no entries are required. Receipt reads have a 64 MiB bound. Markdown digests hash exact bytes.

CARD-1199 source-ledger stamping and receipt reads open regular files only through the verified native reader. CARD-1532 regular-file stamps stream every byte into SHA-256 with a 1 GiB inclusive content bound and retain `file|length|lowercase-sha256`; receipts retain their separate 64 MiB cap (documents 4 MiB, source text 1 MiB). CARD-1601 runs each read on a dedicated thread. Native Linux reads execute synchronously on that thread. Windows keeps its overlapped, no-follow opens and waits on that overlapped event on the same thread, so a pool worker is not required to complete the read. Bytes that return after the three-second silence window are still a stall; the window is not widened. A zero-byte stall before any byte is retried once inside the overall budget. A clean end of file is accepted only when the bytes read equal the inspected size and a re-inspect of the retained handle shows that size unchanged; otherwise the reader refuses with `read-truncated: <got> of <size> bytes; retained size <observed>`. A terminal stall refuses with `read-stalled: <got> of <size> bytes; no progress within 3s` and appends `; holder=<name>` when a holder is known. Caller cancellation stays cancellation. A live child that cannot be assigned to a Windows job is `git-custody: process custody unavailable`. An already-exited child keeps its result. A child that does not finish inside the git deadline stays `git-timeout`. An independent overall cap is 30 seconds plus one second per rounded-up MiB of inspected content (31 seconds for a tiny receipt, 1054 seconds for a 1 GiB stamp). The cap budgets at least 1 MiB/s after a fixed allowance and never restarts on short reads; expiry says `read-deadline-exceeded`. The three-second silence budget removes CARD-1599's six-second scheduling stopgap because Linux reads no longer wait for pool workers. `CheckpointReceiptStallBudgetTests.healthy_receipts_complete_with_every_pool_worker_occupied` (Linux) proves it for the library reader in a `script-harness-host` child (`checkpoint-pool-witness`) that caps its own pool at four workers and occupies all four with receipt reads (unit 62 of the 2026-11-22 remaining-ps1 plan dropped the arm for the copy `scripts/lib/checkpoint-file-reader.ps1` embedded, with that file). A cancelled operation gets at most 100 ms, within the remaining overall cap, to unwind and perform the retained-handle EOF check. A syscall that cannot be cancelled retains its handle, buffer and sink on its owning thread until it returns; the caller refuses without waiting for it. Initial oversize and growth past the content bound refuse; no whole-file buffer is used for stamps. Links/directories/absent paths contribute metadata-only shape stamps; unsupported special files and unreadable regular contents are unprovable. Strict source inventory covers ignored prior `bin-*` and `obj` files. Write roots determine when that evidence is captured. Settlement lists changed/unprovable paths and leaves the resulting filesystem shape and index untouched. Import and coverage refuse blank checkpoint identities before writing a manifest or reporting clean coverage; build identities are derived from nonblank isolated output syntax.

Windows checkpoint reads use `FILE_FLAG_OVERLAPPED` in `CheckpointFileReader` (the copy the deleted`
`scripts/lib/checkpoint-file-reader.ps1` embedded did too, until unit 62). `WindowsReadStream`
derives from `Stream` and does not construct a `FileStream`, so the caller-owned
handle is not bound to the thread-pool completion port. The read waits on its own
overlapped event on the dedicated thread. After `CancelIoEx`, `GetOverlappedResult`
with `bWait` true returns before the event is closed or the buffer is unpinned; a
read that does not complete keeps that buffer on the `checkpoint-file-read` thread.
Keep the no-follow and sequential flags alongside the overlapped flag. A chunk that
returns bytes after the silence window is still a stall. A zero-byte stall before
any byte is retried once inside the overall budget, and that retry still refuses a
file shorter than the inspected size. The terminal refusal names `holder=<name>`
when the holder is known. `CheckpointWindowsReadModeTests` models unavailable
workers with controlled time and checks the digest open's reparse, sequential and overlapped flags.
These portable witnesses supplement native Windows qualification; they do not
establish the scheduling state of a historical Windows run.

### Checkpoint contracts suite (group-110 round 16)

`tests/Antiphon.Tests.Checkpoints.Contracts` (suite `checkpoint-contracts`) holds the checkpoint tool's real-git and real-build contract classes: the tests that check the git adapter, the build driver and the MSBuild evaluator against real `git` and a real SDK, and that keep the in-memory git model and the scripted build fake honest. It holds `CheckpointGitFidelityTests`, `CheckpointGitExecutableTests`, `CheckpointGitEncodingScriptTests`, `CheckpointSourceStateTests`, `CheckpointHeadSourceInProcessTests`, `SafeDeleteTrackedPathDifferentialTests`, `CheckpointScriptedBuildFidelityTests`, `CheckpointCrossShaParityTests`, `CheckpointOutputConfinementTests`, `CheckpointRepeatBuildIsolationTests`, `CheckpointColdBuildTests` and `EvidenceFolderGitContractTests`, plus the real halves of four split classes (`CheckpointAdmissionGitContractTests`, `CheckpointTrackedBaselineBuildContractTests`, `CheckpointCleanSourceBuildContractTests`, `CheckpointWarmBuildContractTests`). The namespace stays `Antiphon.Tests.Checkpoints`, so moved classes keep their test UIDs; the project compiles its own `Checkpoints` folder and links the shared fixtures from `tests/Antiphon.Tests/Checkpoints`. The logic classes stay in `Antiphon.Tests.Checkpoints` on the in-memory git model and `ScriptedBuildProcessFactory`.

Group-110 round 21 applied the same rule to the file-system and process boundaries. Classes whose subject is real NTFS or Linux custody (links, junctions, sharing, file identity, atomic replace, held handles, hashing large real files) or a real process boundary (the lifecycle, repeat and filter helper hosts, tool-verb and `wait` children, native recovery children, FIFO and process-group witnesses) moved whole: `CheckpointLargeStampTests`, `CheckpointStatePublicationTests`, `CheckpointShadowCustodyTests`, `CheckpointOwnedOutputTests`, `CheckpointHeldHandleTests`, `CheckpointWindowsReadModeTests`, `UnsafeDeleteRecoveryTests`, `AnchoredPathDeleteWitnessTests`, `CheckpointWindowsAnchoredDeleteTests`, `CheckpointWindowsAnchoredPathDeleteWitnessTests`, `TempRootSweepAnchoredDeleteTests`, `CheckpointRecoveryWindowsTests` (with `CheckpointRecoveryFixtureTests`), `CheckpointRecoveryLinuxTests`, `CheckpointTempLifecycleTests`, `CheckpointRepeatHostTests`, `RerunFilterHostTests`, `CheckpointTerminalReceiptTests`, `CheckpointFixtureGitEnvironmentTests`, `CheckpointFixtureProcessTests`, `CheckpointBoundedReaderTests`, `CheckpointSourceGitBoundsTests`, `SafeDeleteProcessBoundaryTests`, `DetachedLauncherTests` and `C1981LeaseTempDriverTests`. Their Linux-only rc exclusions name the `checkpoint-contracts` suite. Selection by change: `checkpoint-custody-contracts` (`src/Antiphon.HostCleanup/Checkpoints/**` and the tool's custody files, Windows required), `checkpoint-windows-custody-contracts` (the Windows-only custody classes, Windows only), `checkpoint-process-contracts` (the whole tool, the driver and git adapters, `CheckpointProcessRunner.cs`, the helper hosts and the fixture process helpers, Windows required) and `checkpoint-linux-process-contracts` (the Linux-only process classes on the same globs).

Group-110 round 22 split three more mixed classes the same way, method names kept (the historical case selections map each new class back to the original): `OutputCleanupContractTests` (the Windows seal change-time, DACL, hard-link, junction and sharing-violation witnesses, the junction out of the isolated root, and real git on corrupted metadata), `TimeoutProcessContractTests` (the Windows row children: pipes, argument list, chatty output, the `start /b` grandchild sweep) and `CheckpointStepDeadlineProcessContractTests` (the real pwsh step child); the custody witnesses of `CheckpointWarmBuildTests` (hard-linked props, props symlink, hard-linked run lock, the exclusive create handle) joined `CheckpointWarmBuildContractTests`. Selection by change: `checkpoint-output-custody-contracts` (the custody globs plus the git adapter and fixture git helpers, Windows required), `checkpoint-fixture-process-contracts` (the process globs, Windows required) and `checkpoint-windows-process-contracts` (the same globs, Windows only).

When it runs: rc Full requires the suite (`profiles.rc.requiredSuites`; a host git or SDK upgrade changes behaviour with no repository diff). The master nightly profile and the default suites leave it out. Merge and rc Impact select its classes by change through the `checkpoint-git-contracts`, `checkpoint-build-contracts`, `checkpoint-custody-contracts`, `checkpoint-process-contracts`, `checkpoint-windows-custody-contracts`, `checkpoint-linux-process-contracts`, `checkpoint-output-custody-contracts`, `checkpoint-fixture-process-contracts` and `checkpoint-windows-process-contracts` rows of `tests/impacted-classes.json` (the git and driver tool sources, the msbuild evaluator, `CheckpointProcessRunner.cs`, `GitIndexFlags.cs`, the HostCleanup custody code, the tool sources, the helper hosts, the fakes and the shared fixtures) and the derived impact index. Run it with `scripts/antiphon build-slot --label checkpoint-contracts -- dotnet run --project tests/Antiphon.Tests.Checkpoints.Contracts`, or one class with `-- --treenode-filter '/*/*/CheckpointGitFidelityTests/*'`; on the HP laptop the whole project takes about 1.5 minutes of TUnit time (254 tests after round 23; 2.7 minutes wall with the build-slot probe).

Group-110 round 23: `EvidenceFolderGitContractTests` holds `EvidenceFolderTests.git_snapshot_read_in_process_agrees_with_git` (about twenty real git children against the snapshot's in-process reading; method name kept, selected by the `checkpoint-git-contracts` row). In the main project, `CheckpointSelectedOutputTests` and the `CheckpointCleanSourceFixture` repositories are set up in process (`FixtureGitInProcess`, held to git by `CheckpointFixtureGitEnvironmentTests.fixture_setup_in_process_leaves_what_git_would`), and `CheckpointSelectedOutputTests` writes fixture host and git snapshots. Taking the six spawn-free or fixture-git-only classes off `CheckpointToolSpawnLimit` was measured (interleaved A/B on the 4-core HP laptop, 2 runs each) and dropped: the window did not move (105-110 s both ways), the moved classes' summed time rose 30-70% from contention, and a fixture `git update-index` child hit its 30 s bound; on that host the lane still pays for itself as a kernel-contention throttle.

### Warm compiler for real-build checkpoint test classes (group-110, operator 2026-12-06)

The operator allowed warm build state for the checkpoint test classes whose rows run real `dotnet build`s, as long as every build still runs and asserts the same outcome. No shim, fake or copied output. `CheckpointTrackedBaselineTests` and `CheckpointShapeConflictTests` take their row runtime from `CheckpointWarmCompiler.ToolRuntime` (`tests/Antiphon.Tests/Checkpoints/CheckpointWarmCompiler.cs`); `CheckpointOutputConfinementTests` did too until the confined layout was retired (2026-12-21). Since 2026-12-14 the remaining real builds in the project are warm too: `CheckpointCleanSourceTests`' head-mode rows and `CheckpointFixtureGitEnvironmentTests` use a `ProcessDriver` with `TestStartOverride = CheckpointWarmCompiler.ApplyAsync`, and `CheckpointCrossShaParityFixture.Build` applies the warm compiler to every leg, the fresh oracle included, as global properties because its fixture projects set `UseSharedCompilation=false` (each leg is still a real build into its own root). `CheckpointColdBuildTests` runs only on Linux, where the warm compiler changes nothing, and keeps the shared `CheckpointFixtureGitEnvironment.ToolRuntime`. On Windows a `dotnet build` child then gets `UseSharedCompilation=true` and a `SharedCompilationId` pipe private to the test process. The C# compiler server is started by an unjobbed warm-up build of a one-file project, once per test process and again after an idle exit, because a server started inside a driver child's kill-on-close job would die with that build. `[After(Assembly)]` in `tests/Antiphon.Tests.Checkpoints/AssemblyHooks.cs`, with a `ProcessExit` fallback, kills each server it started through the process handle pinned when the server was found, so a reused PID is never touched. Each server is found as the warm-up build's `VBCSCompiler.exe` child; connecting to the pipe without a request makes the server shut down. Warm-ups are serialised by a semaphore that honours the test's cancellation token, and a warm-up past 90 s or cancelled is killed. Any warm-up failure other than the caller's own cancellation leaves that build and the rest of the process cold; it never fails the test. `ANTIPHON_TEST_WARM_COMPILER=0` forces the cold path for A/B timing or for bisecting a warm-only failure.

Measured on the HP laptop with the four classes (`CheckpointTrackedBaselineTests`, `CheckpointShapeConflictTests`, `CheckpointOutputConfinementTests`, `CheckpointRecoveryWindowsTests`; 50 tests; lane width 2), cold then warm, same build. The TRX window fell from 192.6 s to 126.1 s and summed test time from 370 s to 239 s. Out-of-proc `csc` starts fell from 24 (82 s) to 0, with one compiler server. `dotnet build` child time fell from 181 s to 84 s over 28 builds, including the warm-up. Each confinement case fell from 36-50 s to 20-24 s. The remaining per-row cost is product behaviour: about 1 s per `dotnet msbuild -getItem` graph evaluation and about 0.6 s per git child.

The product hook is `ProcessDriver.TestStartOverride`: internal, set only by tests, run after the Windows build policy. Production rows keep the cold policy: no node reuse, no MSBuild server, no shared compilation. `CheckpointWarmCompilerTests` pins that the default driver still applies the cold policy and that the hook runs after it. Linux is unchanged. MSBuild node reuse and the MSBuild server stay off for these classes too. A further probe measured about 1 s more per small build with the MSBuild server, but that server keeps evaluation and NuGet state across rows, so it is not enabled.

### CARD-1199 repair 13j reader qualification

The admitted content/Git/graph readers added or changed by CARD-1199 are the project XML preflight, the four BuildConfinement/run-checkpoint Git/graph readers (CP-21) and SafeDelete.RunGit, the cleanup and output-write Git preflight (CP-22 plus the CP-1/CP-7/CP-8 contract cases); [the scoped reader inventory](superpowers/plans/2026-10-13-card-1199-inherited-readers.md) classifies the process launches that its repair 13k census command finds. The inventory gives the command and its limits so a reviewer can rerun it. Eight repaired fixture sites run through CheckpointFixtureProcess and the shared runner (CP-23): OutputCleanupTests.Git and its parent-symlink and wrapper-preflight pwsh probes, the CheckpointTaskOwnershipTests ownership-loss `git init`, CheckpointOutputConfinementTests.Git and SeedBuild, CheckpointShapeConflictTests.GitOut/Git and CheckpointTrackedBaselineTests.GitOut/Git; the other CARD-added fixture launches and their gaps are in the inventory's [repair 13k census](superpowers/plans/2026-10-13-card-1199-inherited-readers.md#repair-13k-census-and-fixture-qualification). The pre-existing unbounded readers, unchanged-master origins, reproductions, identity exceptions and accepted diagnostic/staging/execution-loader exclusions are listed in [the scoped reader inventory](superpowers/plans/2026-10-13-card-1199-inherited-readers.md). In particular, inherited SourceSnapshot.RunGit and Get-CheckpointGitBytes bound process exit but retain unbounded output drains. The new project preflight uses the existing regular-file/size/cancellation boundary; the four added Git/graph readers and SafeDelete.RunGit share CheckpointProcessRunner, whose 15/30/120-second deadline covers config inspection, exit and both drains, with fsmonitor, hooks, optional locks, global/system config and named filter/textconv drivers disabled. Linux process groups retain descendant custody after direct-child exit. Windows job assignment is attempted after launch. A still-running child that cannot be assigned is `git-custody: process custody unavailable`. An already-exited child keeps the finished result. A real deadline expiry stays `git-timeout`. Native qualification of that race remains R-2.

Tool import/coverage and strict receipt admission refuse whitespace row/build IDs. The inherited PowerShell -Name boundary admits whitespace because Name@Project is nonblank; broker label admission does not supply a whitespace-name guard. The standalone Invoke-Dotnet and legacy acceptance-harness output loops have no local deadline.

CARD-1363 ported the CARD-1358 design to the PowerShell path: `scripts/lib/checkpoint-file-reader.ps1` embedded a copy of the reader (`ConfinedFileReader`) behind `Read-CheckpointBytes`. Unit 62 of the 2026-11-22 remaining-ps1 plan deleted it with `scripts/lib/checkpoint-process-runner.ps1`, its last loader (the C487 harness; the stamps and settlement it once served moved to the tool with run-checkpoint.ps1's body in unit 20), so the compiled `CheckpointFileReader` (`src/Antiphon.HostCleanup/Checkpoints`; `ConfinedFileReader` is its facade in the tool) is the one reader. It uses dedicated-thread, three-second silence and size-proportional overall budgets (CARD-1601), including cancellation, retained-handle EOF reinspection, and the clean-EOF size check. Neither deadline requires a thread-pool callback. Its clock and I/O are the cleanup context's seams: `CheckpointLargeStampTests`, `HostCleanupCheckpointReadDeadlineTests`, `CheckpointReceiptStallBudgetTests` and `CheckpointEofStallTests` pace a manual clock inside an injected stream (no wall-clock sleep), and `CheckpointWindowsReadModeTests` checks the Windows open. The row's settlement (`BuildConfinement`) classifies a refused read: an entry whose recorded or current stamp is unreadable is `refused: unreadable` with an `UNREADABLE <path>: <reason>` line per entry and no restore command, since no content difference was observed; a readable difference beside it is still `refused: tampered`, with the `UNREADABLE` lines listed before the restore line. Both exit 2. `CheckpointLargeStampTests.C1363_unprovable_entry_is_unreadable_apart_from_tampered` proves the two kinds with a second hard link outside a fixture repository (Linux and Windows); `CheckpointStampSafetyTests` (Linux) settles a tracked file replaced by a FIFO, a symlink, a dangling link or a directory in the staged script harness host (`checkpoint-stamp`), killed at four seconds if a read blocks.

CARD-1532: regular-file stamps stream through `Digest`; receipt and text consumers stay on `ReadBytes`. Both share the verified-handle consumption loop. As in CARD-1369's .NET reader, an EOF stall succeeds only after reinspection of that same handle proves its size is unchanged and every initially inspected byte arrived. Growth, shrink, failed reinspection and caller cancellation cannot certify complete content. The loaded tool's compatibility facade forwards digest calls to the same .NET implementation. `CheckpointLargeStampTests` covers real 70 MiB files, a one-byte edit at 69 MiB with restored mtime, independent full hashes, separate bounds, a deleted covered file and custody, and the 1 GiB and 64 MiB bounds, growth, stalls and end-of-file checks through the injected stream. The launcher stays ASCII (`CheckpointLauncherTests.The_launchers_are_thin_ascii_and_parse`) and requires PS7 at runtime; there is no Windows PowerShell 5.1 parse witness. Unit 62 deleted the reader library (`scripts/lib/checkpoint-file-reader.ps1`) and `EmbeddedCheckpointReaderTests`, which ran the same cases on its embedded copy.

The compiled facade in `tools/Antiphon.Checkpoints/Coverage/ConfinedFileReader.cs` forwards `Digest` to `CheckpointFileReader`, the library owner of the verified read. Until unit 62 the reader library `scripts/lib/checkpoint-file-reader.ps1` embedded a copy with the same members, compiled only when that facade was not already loaded; both are one reader now.

### Unit lane checkpoint shards (CARD-1573)

The whole Unit lane is owned by the nightly backstop and the rc qualification run, not by per-task Final; a failure there gets a Debug task under the rc run-group repair loop. A receipt for that lane is a set of checkpoint rows that share one build. The selection `/*/*/*/*[Category=Unit]` on `tests/Antiphon.Tests` remains the nightly and rc definition of that lane. Its wall time is past 30 minutes, so one row exhausts the default execution allowance from `RowTimeout.DeriveTotalMinutes` (`max(30, 2 * sum(EstimatedMinutes) + 10)` when `--total-timeout` is omitted). An `EstimatedMinutes` above 15 makes `DeriveRowMinutes` return more than 45, and `PlanTableImporter` warns above `RowTimeoutAdvisoryMinutes` (45).

Each shard row:

- Names `tests/Antiphon.Tests` with the same repeat count. The tool builds it once, warm in the project's standard output, and every shard row reuses that build with `buildSource=verified`.
- Sets `EstimatedMinutes` to at most 15, so the derived row timeout stays on the 45-minute advisory.
- Uses a [combined class filter](#combined-class-filters-card-0403): `/*/Antiphon.Tests.<Namespace>/(ClassA*)|(ClassB*)/*`. Every class in the row carries `[Category("Unit")]` on the class. A class with another category stays in its own non-Unit row. The shard rows partition the Unit classes, each class in one row.
- Selects only that class-level tag. A method-level `[Category("Unit")]` on a class with another category is outside these rows. `tests/Antiphon.Server.TaskCreate.Tests/Application/MatrixDefaultComplexityCreateTests.cs` is `[Category("Integration")]`, and `The_stamp_predicate_excludes_specialists_orchestrators_agents_explicit_asks_and_ignore_model_disabled` at line 130 is `[Test, Category("Unit")]`. The full lane filter `/*/*/*/*[Category=Unit]` still selects that method. A class shard does not.
- Is split again when a measurement would put `EstimatedMinutes` above 15.

Set `--total-timeout` to at least the derived execution allowance for the whole shard set. Do not set an explicit total below that derivation: `totalTimeoutMinutes: N` below it is refused as `checkpoint-total-below-derived` unless `totalTimeoutOverrideReason` is set (CARD-1720). Each shard writes `rows/<id>/run.trx`. A later total-budget kill still reports a shard that already flushed that file. Shard runtimes are UNMEASURED, so those `EstimatedMinutes` values stay provisional under R5 and are not a measured p95. The killed run 20261105-013711-58df reached 535s on one whole-Unit row and wrote no TRX; that duration is not a p95. Because those runtimes are unmeasured and the shard rows omit method-level Unit tests, those rows do not yet demonstrate a complete Unit-lane receipt.

Measured shard cost (CARD-1728, [investigation](investigations/2026-11-07-debug-unit-shard-completion.md)): a shard is bounded by its serial `ParallelLimiter<ProcessSpawnLimit>` chain (Limit 1 per host), not by its test count. On loaded server2 the A-L class-letter shard ran 2,177 cases in under a minute, then spent about 37 minutes running one process-spawning case at a time. 1,904 s of that was `Antiphon.Tests.Checkpoints`. The shard hit its 45-minute cap with no TRX. Discovery depends on the filter shape: 47 s to the first test for a namespace filter, 116 s for `/*/*/*/*[Category=Unit]`, and 261-419 s for a 12-operand class OR filter. Size shards by measured serial seconds and prefer namespace or single-prefix filters to OR lists. A killed or SIGTERMed host writes no TRX. Only the CARD-1514 phase journal (`ANTIPHON_TEST_PHASE_ROOT`) keeps per-case attribution. CARD-1748 turns that journal on for every `tests/Antiphon.Tests` checkpoint row. A cap kill or a host exit with no TRX prints one `JOURNAL-DIAGNOSTIC` line with completed, pending, and outcome counts. That line is not a receipt: `executed`/`passed`/`failed`/`skipped` stay `n/a` or the no-TRX zeros, and a killed row stays non-green. The reader has no cache; a kill can omit at most one torn final line. Pending means a case the journal started and did not complete. The script removes every inherited `ANTIPHON_TEST_PHASE_*` variable from the dotnet child before it enables the journal, then points that child at the row's own `phase` directory. A checkpoint script started inside a journaled host does not read or write that host's root.

CARD-1747 gives those checkpoint-tool classes `CheckpointToolSpawnLimit` when their children run in a fixture-owned root. Its width is `Clamp(ProcessorCount * 3 / 8, 2, 3)`: 2 below eight logical processors, 3 from eight (capped at 3: wider was slower once CPU saturated, and a shared host such as server2 overlaps checkpoint runs; measured 2026-12-07 on 8 logical: lane span 647 s at 2, 422 s at 3, 495 s at 4, where CPU saturates). An occupant is mostly one real cold fixture build; the slots-off `-maxcpucount:4` is a ceiling a one- or two-project fixture does not reach, and the lane does not take the host build slot. `ANTIPHON_TEST_CHECKPOINT_TOOL_SPAWN_LIMIT` (1-4) overrides that width and is read once when the limiter type initializes; there is no later cache. A class whose child uses the shared checkout as its working directory stays on `ProcessSpawnLimit` and carries `[SharedCheckoutChild]` beside that limiter (CARD-1807). `CheckpointLaneCensusTests` (`tests/Antiphon.Tests.AssemblyCensus`; its counterexamples are in `ProcessSpawnLimitTests`) derives the Checkpoints census from those attributes for every class in `Antiphon.Tests.Checkpoints`, a sub-namespace of it, or a nested class of either (CARD-1810), with no roster. A limited class carries `CheckpointToolSpawnLimit` unless it carries the marker, and then it must carry `ProcessSpawnLimit`. A marker on a `CheckpointToolSpawnLimit` class, on an unlimited class, or outside that namespace fails, and so does `ProcessSpawnLimit` without the marker. A class whose source assigns `CheckpointFixtures.RepoRoot` to a `ProcessStartInfo` working directory must carry the marker even when both attributes are absent. That check is a Roslyn walk of the object creation and of a simple assignment whose left side is `WorkingDirectory` on a `ProcessStartInfo` (a local, field, property, or parameter declared or created as that type) or on a `.StartInfo` member (CARD-1816). A call to a method that does that assignment counts the caller, and so does a call that passes `RepoRoot` to a parameter which that method assigns to the working directory. The walk covers the Checkpoints namespace, including a class whose file lives outside `tests/Antiphon.Tests/Checkpoints`. A path read of `RepoRoot`, a `WorkingDirectory` on another type, a `using static` bare name, a ternary, and `Path.GetFullPath` do not count. A new class adds only its own attributes. The `spawn-limit-rosters` row of `tests/impacted-classes.json` selects `ProcessSpawnLimitTests` for a diff that touches a limiter, the marker, `tests/Antiphon.Tests/Checkpoints/**`, or adds a `ParallelLimiter<` line under `tests/Antiphon.Tests/`.

In a whole `Antiphon.Tests.Checkpoints` run, TUnit 1.44 starts tests roughly in class-name order, and a test waiting on its limiter holds a TUnit worker. So queued checkpoint-tool waiters fill the worker pool, and later classes start only when the run reaches them. This applies to unlimited classes and to the strict lane, which starts about 190-230 s into the run. The wall time is set by the checkpoint-tool lane's summed time divided by its width, plus the `[NotInParallel]` tail (`RunSchedulerTests` C2103 and the timing journal classes, about 30 s, run alone at the end). To shorten the run, reduce the summed time on that lane. Reordering classes does not help: `[ExecutionPriority(High)]` on the six strict classes was measured slower on 2026-12-07 (401 s against 378-402 s on 8 logical processors). Their 27 waiters held the pool, and the tool lane started 26 s late.

Round 7 (2026-12-14) moved six classes that run no build, no tool process and no test host off the checkpoint-tool lane onto `CheckpointGitSpawnLimit` (width 2, `ANTIPHON_TEST_CHECKPOINT_GIT_SPAWN_LIMIT` 1-4 overrides; defined in `tests/Antiphon.Tests/TestHelpers/CheckpointToolSpawnLimit.cs`): `CheckpointHeadSourceInProcessTests`, `SafeDeleteTrackedPathDifferentialTests`, `CheckpointConfinementLedgerTests`, `CheckpointLargeStampTests`, `CheckpointSourceStateTests` and `CheckpointAdmissionContractTests`. Their children are git on fixture-owned repositories, a cmd or sh one-liner (SafeDelete's junction, SourceState's touch), and, in `CheckpointConfinementLedgerTests`, `CheckpointLargeStampTests` and where `CheckpointAdmissionContractTests` prepares a build row, the `dotnet msbuild -getItem:ProjectReference` graph evaluations of `BuildConfinement.Prepare`; their rows run on fake or in-process drivers. Those three set `HostSnapshotText`/`GitSnapshotText` so a run does not start `dotnet --version` or the git snapshot children. Measured on the 8-logical HP laptop, whole project: 301 s before; no limiter on them 332 s (dozens of their tests ran at once and the real builds slowed); git lane width 1 364 s (that lane became the critical path); width 2 287 s; width 3 285 s. Raising TUnit's worker pool (`TUNIT_MAX_PARALLEL_TESTS=64`) was 366 s: the default pool of four per logical processor, filled by lane waiters, is also what keeps the unlimited classes from oversubscribing the CPU. `ProcessSpawnLimitTests` knows the git lane: a Checkpoints class or method on it may not also carry `CheckpointToolSpawnLimit` or `ProcessSpawnLimit`, a `[SharedCheckoutChild]` class may not be on it, and `CheckpointGitSpawnLimit.Resolve` pins the default of 2 and the 1-4 clamp. It does not check what a git-lane class spawns. A new class may use the git lane when its children are git on fixture-owned repositories, short cmd/sh one-liners or `dotnet msbuild` graph evaluations; anything that runs a real build, the checkpoint tool as a process (`dotnet Antiphon.Checkpoints.dll`), `pwsh` or a test host stays on the tool lane. Keep a limited class's queued test count well under the worker pool: `CheckpointHeadSourceInProcessTests` had 37 scenario cases, and while their waiters filled the 32-worker pool the tool lane sat idle for 10-25 s, so its scenarios now run in six groups (each scenario still on its own repository, every failing scenario named); that took the run from 287 s to 275 s.

Round 26 (2026-12-16) re-checked the lanes with a job-object census (every process a whole-class run starts, counted by image). `CheckpointSourceExecutionTests` had kept `[SharedCheckoutChild]` and `ProcessSpawnLimit` since its pwsh receipt validators became in-process `Program.RunAsync` calls (unit 20); its children are `git` in its own temp roots and a cached `dotnet --version`, so it carries no limiter. `CheckpointSelectedOutputTests` starts no child at all and carries no limiter. `CheckpointWarmBuildTests` (scripted builds and graphs, four `git` children) moved to the git lane. The rest of the tool lane still starts `dotnet` tool processes or lease holders (`CheckpointReceiptSafetyTests`, `CheckpointSlotExecutorTests`, `CheckpointTrackedBaselineTests`, `CheckpointExecutorLogTests`) or many `git` children (`CheckpointCleanSourceTests`).

### Post-land early warning (CARD-1784)

The post-land warning runs the shard manifest one shard at a time through the build-slot gate, skips a docs-only batch, and is not a per-task Final and not a replacement for the Windows Full run.

## Test traces (OpenTelemetry-style spans)

For a slow chunk or class, use the [antiphon-test-trace skill](../.claude/skills/antiphon-test-trace/SKILL.md)
and the [test tracing runbook](test-tracing.md) for per-process JSONL and the phase breakdown.

Fixtures emit `Activity` spans from the `Antiphon.Tests` source (`tests/Shared/TestTrace.cs`). Every
`TestTiming.BeginPhase`/`BeginProcess`/`BeginFixturePhase` call is also a span, and the shared choke
points add their own: `harness create`/`harness di-build`/`harness dispose` (BridgeQueueHarness),
`git-repo create`/`git-repo delete` and one `git <verb>` span per ScratchGitRepo command. A span
exists only while something listens; the CARD-1514 recorder below is unaffected and stays a
no-op without `ANTIPHON_TEST_PHASE_ROOT`.

- TUnit's HTML report (`bin/<config>/<tfm>/TestResults/*-report.html`) already nests these under
  each test's trace, together with Npgsql and HttpClient spans, up to `TUNIT_OTEL_MAX_EXTERNAL_SPANS`
  external spans per run (default 100).
- For a whole run, set `ANTIPHON_TEST_TRACE_FILE` to a file path: every completed span from every
  source is appended as one JSON object per line, uncapped. Then
  `scripts/antiphon summarize-test-trace --path <file> [--test <name>] [--min-ms 25] [--top 25]`
  (`scripts\antiphon.cmd summarize-test-trace ...` on Windows; `TestTraceSummary` in the compiled core)
  prints tests by duration, span names by self and total time, and with `--test` the span tree.

Span names and tags are code-supplied labels. Never put prompts, bodies, credentials or
argument lists in them (the git span names the verb only). Npgsql spans carry the SQL text and the
test connection string of the throwaway container.

## Opt-in per-test phase timing (CARD-1514)

S1 and S2 record where a test spends time when a run opts in. The sole runtime enable is `ANTIPHON_TEST_PHASE_ROOT`. When that variable is unset or blank the recorder does nothing: no file, no stopwatch, no redaction, and no default path. Metadata variables are `ANTIPHON_TEST_PHASE_RUN_ID`, `ANTIPHON_TEST_PHASE_GROUP_ID`, `ANTIPHON_TEST_PHASE_ATTEMPT`, and `ANTIPHON_TEST_PHASE_SUITE`. Missing or invalid metadata disables only that recorder (`phase-metadata-missing`, `phase-root-invalid`). A failed append disables the sink with `phase-sink-failed` and leaves the test outcome unchanged. Discovery, npm, lint, dotnet build, and ordinary child wrappers do not receive the variables. Ordinary CI and dev runs stay off unless the root is set.

Nightly and rc qualification, including the release cut (`scripts/release-cut.ps1`), retain a timing root for every chunk. An explicit `-TimingRoot` wins. Otherwise the root is `<LogRoot>/timing-<RunId>` when a run id is set, and `<LogRoot>/timing` when it is not. The release cut (`release-cut.ps1`, the launcher of the `release-cut` command) preserves a sealed attempt's timing root, including a blank one, and resolves that default only when it seals a new attempt. `nightly-run.ps1` resolves it only when no selection attempt is already sealed, so an older attempt whose `timingRoot` is blank still matches the hop check. The sealed attempt file is not rewritten. When that sealed value is blank, `summary.json` copies the resolved root onto its in-memory `selection.timingRoot`.

Every chunk writes `<LogRoot>/<suite>-<chunk>.timing.json` beside the TRX path, including native chunks, e2e class splits, client, scripts, an e2e prerequisite failure (`chunk` `prereq`, `why` `e2e-prerequisite-failed`), and a suite the build or preflight never started (`chunk` `unstarted`). A copy is also placed under the timing root when that directory is different. The sidecar written before the long process (`lastPhase` `run`, `lastPhaseUtc` set) comes from the call arguments only. JSONL shards, TRX-derived durations, and sidecar content are read only after that chunk process has exited and its exit code is recorded. TRX results and JSONL shards are streamed: memory is capped per start tag and per JSONL line at 256 KiB, and per captured StdOut at 16 KiB, while the shared post-exit stopwatch still stops the read at 200 ms. The stream does not cap the file size or the result count. The timing.json sidecar keeps a 256 KiB whole-document cap. A refused or budget-expired read leaves the phase fields empty and sets `why` to `timing-read-refused` when the chunk did not already have a why. It does not change the chunk exit code. A timeout keeps `lastPhase` `timeout` and `why` `timeout` and does not invent `completedAt`. A chunk with no TRX still has a row: `missing-trx`, `no-trx:client`, `missing-client-json`, `no-trx:scripts`, or `script-failed`. A timing write failure does not change the suite verdict.

`LogRoot/summary.json` lists `timingRoot`, `timingChunks`, and `suiteTimeline`. Each chunk row has queue wait, build, discovery, and run wall seconds, per-test p50/p95/max, the slowest 20 tests, `lastPhase`, `lastPhaseUtc`, and `why`. `suiteTimeline` is the per-suite start and end in UTC (minimum `startedAt`, maximum non-empty `completedAt`). The qualification wrapper does not take a build slot, so `buildSlot` is `not-used` and `buildSlotWaitSeconds` is null. Output distillation is not a phase of this wrapper, so `distillationSeconds` is null. Fixture setup, fixture teardown, process spawn, and process wait come from the JSONL phase spans when a matching complete record exists, and stay null when they do not. Unknown stays null rather than zero. Native children, including e2e splits, receive `ANTIPHON_TEST_PHASE_ROOT` set to that timing root. JSONL shards are `cases-<pid>-<nonce>.jsonl` in `chunk-<sha256>/` under the timing root. The hash is SHA-256 of the length-prefixed chunk, run id, attempt, and suite. The owner sidecar in that directory is `own-<same hash>-<pid>-<nonce>.txt`. The post-exit read lists only that directory, so another chunk or an earlier attempt is not enumerated. A journal there with no matching sidecar is attributed from its first record, and a sidecar for a different identity does not hide it. The planned manifest and `timing/summary.json`, `timing/tests.csv`, and `timing/summary.md` are written at the timing root. The executed manifest is a journal under `groups-executed.journal/`. Its flat `groups-executed.json` is projected once at the terminal boundary (success, failed run, timeout, or orchestration error) and on an explicit snapshot or `scripts/antiphon summarize-test-phases --run-directory <LogRoot> --recover-executed-manifest` (add `--timing-root <dir>` when the timing root is elsewhere). It is not rewritten after every chunk. Live publication progress is the accessor tuple `(generation, lastCommittedSequence, recordKind, publicationQuality)`, also printed by that summarizer (without `--recover-executed-manifest` it only reads the journal and rewrites `timing/summary.*`). A stable flat file or a directory timestamp is not that signal. A gap, or a missing or mismatched `groups-executed.state.json`, makes the timing summary `complete=false` and does not change the coverage ledger, receipt, or qualification verdict. The publication plan is [docs/superpowers/plans/2026-10-30-card-1514-incremental-manifest-publication-plan.md](superpowers/plans/2026-10-30-card-1514-incremental-manifest-publication-plan.md). Historical log-mtime notes elsewhere in this document describe log finalization, not this progress contract.

TRX stays authoritative. Sidecars are private and are not release-gate inputs. The JSONL `testId` is the TUnit native id (`TestDetails.TestId`), also printed as `C1514_NATIVE <phase> <id>` and copied into TRX StdOut. The TRX `testId` attribute is a different GUID. Join a JSONL row to the TRX row whose StdOut contains that native id. Do not join on the TRX GUID, class, method, display name, or time order.

The plan lives on master at [docs/superpowers/plans/2026-10-23-card-1514-test-timing-instrumentation-plan.md](superpowers/plans/2026-10-23-card-1514-test-timing-instrumentation-plan.md). Windows CP-8 (real Windows, Windows PowerShell 5.1, and the paired overhead preflight) is owed and is not claimed from Linux. S3 (remaining process, filesystem, and shared-fixture choke points, V-14/V-15) is deferred.

Linux supervisor-death custody is a known gap. The setsid, watchdog, and stdin-pipe portable launcher was removed. `Invoke-NightlyOwnedProcess` again calls `Start-NightlyNativeOwner`, the Windows Job Object owner. On Linux that owner throws `Nightly native custody requires Windows.` A killed Linux supervisor does not take the chunk or its descendants with it. The 24-hour qualification that uses this recorder runs on Windows, where Job Object custody is the boundary.

### Ref-only producer witnesses (CARD-0824 F1-F4)

The producer acceptance classes are C0824RefOnlyProvisionTests, C0824RefOnlyPreparationTests
and C0824RefOnlyProducerLifecycleTests, in tests/Antiphon.Server.RunnerSettlement.Tests. They
dispatch new tasks through the production gate
and preparer against scratch Git and the shared isolated test database. The legacy gate-off
and retained-Checkout cases, expected-absence local/remote races, committed claim boundary,
restart with closed admission, exact settlement CAS, late land and moving-origin artifact
reads are behavioral witnesses. They must never use a production runner or repository.

C0824RefOnlyNativeTests, in the same project, contains three actual Windows witnesses. Run CP-8 from the
2026-11-14 CARD-0824 all-roles plan on Windows with the exact committed source SHA.
Linux skips do not discharge these methods. Record Windows source, counts and timings
before producer activation. The portable checkpoints and all method-scoped positive
controls remain separate obligations; SourceLanding Mutation owns deliberate defects.
