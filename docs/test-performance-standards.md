# Test performance standards

These are standing engineering instructions from the operator (2026-10-23), applying to
Plan, TestDesign, Code, Review and release qualification. MUST is mandatory; SHOULD requires
a recorded reason when omitted. Preserve historical timings and failed receipts; they do not
authorize repeating expensive work or crediting missing verification.

## Rules

1. **R1 - Debug runs over 30 minutes.** Any test selection, batch, checkpoint row or complete
   run expected or observed to exceed 30 minutes MUST trigger a Debug task with timing evidence,
   exact selection, source SHA, host/load and run identity. A retry alone is insufficient;
   split or repair based on the findings. A healthy long run is not automatically a hung process.
   Rationale: investigate expensive work before repeatedly paying its cost.
   Enforcement: Plan performance budget, orchestrator standing rule 10 and Review's Debug check.

2. **R2 - Separate slow components.** Design SHOULD consider extracting slow sections into
   their own projects and test categories, with explicit dependency direction, so changes select
   those sections and their downstream dependents. CARD-1545 owns scoped rc qualification;
   CARD-1546 owns extracting the git operations handler into its own csproj.
   Rationale: independent components make selective testing defensible.
   Enforcement: Plan architecture/selection decision and Review checklist; automated scoped rc
   qualification is not yet enforced: CARD-1545; git project extraction: CARD-1546.

3. **R3 - Share expensive setup.** AppHost, web host, database container, migrations and seed
   data MUST be set up ONCE PER RUN (or once per assembly/session), never per test or class.
   Per-test isolation MUST use snapshots, template/cloned databases or transactions rather than
   replaying shared setup. Tests whose subject is startup, migrations or teardown MUST record
   why a fresh instance is necessary and measure that work explicitly.
   Rationale: preserve isolation without repeatedly paying infrastructure startup costs.
   Enforcement: Plan fixture lifetime/isolation design and Review checklist; remaining fixture
   optimization is not yet enforced: CARD-1514.

4. **R4 - Record where time goes.** Every test run MUST retain per-test durations, exact
   batch/group membership and phase timings for container/Docker start, readiness waits, data
   preparation, web-host start, migrations, database snapshot/restore/clone, test body and teardown.
   External-call timing MUST distinguish database, IO/filesystem, HTTP, CLI/process and other
   calls. Record unavailable phases as unknown and unattributed time as remainder, never zero;
   report wall time separately from nested/parallel span totals. Join records by run/test/group,
   source SHA, platform, host and category; separate build/slot waits from execution (CARD-1531).
   The live application MUST expose comparable startup phases through ActivitySource/OpenTelemetry
   spans and structured logs, without secrets or payload contents. Before the NEXT full rc run,
   instrumentation and the planned/executed group manifest MUST be ready to capture per-test time,
   membership and phase attribution; retain the resulting evidence before crediting that run.
   Rationale: comparable lab and live measurements locate the cost instead of guessing.
   Enforcement: Plan recording design and Review evidence checklist; complete instrumentation is
   not yet enforced: CARD-1514; duration analysis: CARD-1314. The requested plan entry point is
   `docs/superpowers/plans/2026-10-23-test-timing-instrumentation-plan.md`; CARD-1514 names its
   implementation plan `docs/superpowers/plans/2026-10-23-card-1514-test-timing-instrumentation-plan.md`.
   Link these when landed; neither exists at this document's initial source revision.
   The next Windows nightly or rc qualification emits, from the run directory alone:
   `summary.json` `timingRoot`; `timingChunks` (queue wait, build, discovery, run wall,
   per-test p50/p95/max, slowest 20, `lastPhase`, `lastPhaseUtc`, `why`); and `suiteTimeline`
   (per-suite start and end UTC). Per-test JSONL lives under that timing root. A sidecar
   `<suite>-<chunk>.timing.json` sits beside each TRX, including chunks that time out or
   produce no TRX. Fixture and process-wait seconds stay null when the JSONL has no matching
   complete record. The qualification wrapper does not take a build slot and does not distill
   output, so those two fields stay null (`buildSlot` `not-used`). Linux supervisor-death custody is a known gap: the portable launcher was removed and Linux chunks use the Windows Job Object owner, which refuses on Linux. See
   [testing-and-build.md](testing-and-build.md#opt-in-per-test-phase-timing-card-1514).

5. **R5 - Measure timeout budgets.** Per-test and per-row timeouts MUST be about 2x measured
   p95 duration, not generous by default: a 40-second test gets at most approximately two minutes.
   A longer timeout MUST carry a recorded justification, measurement reference and tracking card.
   Checkpoint and test-execution-policy cost rows MUST derive from measured durations (CARD-1404).
   A small or missing sample MUST be labelled provisional, with a bounded collection plan and a
   card; it is not a measured p95. Queue admission and execution budgets MUST be reported separately
   (CARD-1531), with finite bounds for each.
   Rationale: detect regressions promptly without hiding them behind inflated estimates.
   Enforcement: Plan performance budget and Review checklist; automatic measured timeout
   derivation is not yet enforced: CARD-1404. Existing importer defaults are implementation facts,
   not compliant budgets; record exceptions until changed through the ordinary pipeline.
   The Unit lane has no measured p95. Incident 20261105-013711-58df reached 535s on
   `/*/*/*/*[Category=Unit]` and was killed with no TRX; that kill is not a p95. Shard
   EstimatedMinutes stay provisional. Budget the run from `DeriveTotalMinutes`, not an explicit 30.
   A `totalTimeoutMinutes: N` line below that derivation is refused as `checkpoint-total-below-derived`
   unless the same section gives `totalTimeoutOverrideReason`. The importer 15-minute floor and 3x
   estimate are not this policy (CARD-1720).

6. **R6 - Bound external calls.** Tests and live startup MUST measure external database, IO,
   HTTP, CLI/process and other calls individually, with cancellation/deadlines appropriate to
   each measured operation, including readiness polling, process exit/output drain and teardown.
   SHOULD use correlated spans and structured duration/outcome fields shared with R4.
   Rationale: a whole-test timeout alone cannot identify or contain a slow dependency.
   Enforcement: Plan call-boundary inventory and Review checklist; broad timing coverage is
   not yet enforced: CARD-1514.

7. **R7 - Categorise the monorepo.** Every project and test MUST belong to an app category;
   run manifests MUST map every test to its batch/category and capture the direct ProjectReference
   graph plus transitive downstream dependents. Categories MUST distinguish messaging, server,
   Claude runner, Codex runner, shared pty runner and git operations. A change to messaging selects
   messaging plus affected dependent batches. Unknown ownership/graph inputs MUST fall back to
   Full; scoped rc gate credit requires the separate CARD-1545 qualification policy, not this doc.
   Rationale: project boundaries and downstream closure preserve coverage while reducing work.
   Enforcement: Plan category/dependency inventory and Review selection audit; complete app batches
   and graph-based rc selection are not yet enforced: CARD-1545 (ordinary selection: CARD-1313).

8. **R8 - Design and review the budget.** Every Plan MUST contain a `## Performance budget`
   stating expected test/row/batch/run duration, phase budgets, fixture lifetime/isolation,
   recording location, measured p95/sample provenance and the timeouts it sets under R5.
   Plans without tests MUST explicitly say so. TestDesign MUST refine this budget into the
   checkpoint costs. Review MUST check new/changed tests for per-test/per-class setup that should
   be shared, timeouts beyond about 2x measured p95 without justification/card, missing phase or
   external-call recording, category/dependency gaps and any over-30-minute Debug obligation,
   plus the R10 checks: process starts per test, assertions on exact command text, real CLI
   processes outside a CLI-contract project, and pass/fail that depends on host speed.
   Rationale: make performance a design and acceptance concern on every change.
   Enforcement: [Plan format and Review checklist](testing-and-build.md#performance-standards)
   and source Plan/Review bundle pointers; this is a human review obligation, not a new guard.

9. **R9 - Act on routine speedups.** Routine reversible actions such as stopping an owned stuck
   run through its supported stop command (and joining cleanup), dispatching Debug for a batch
   over 30 minutes or rerunning a preflight MUST NOT wait for operator permission. The orchestrator
   MAY stop an abandoned or uncreditable qualification after preserving evidence and proving
   process ownership. This does not authorize killing another session or bypassing custody.
   Destructive/one-way actions, secret handling and publish/promote/tag actions still require
   their existing explicit authorization; task-branch commit/push authorization remains valid.
   Rationale: remove routine delays while preserving ownership and publication boundaries.
   Enforcement: orchestrator standing rule 10 and existing operational/custody gates.

10. <a id="r10-cheap-seams"></a>**R10 - Count process starts; keep tests host-speed independent.**
    Child processes (git, dotnet, shells, CLIs) are usually the cost of a test, not its body: on
    the slowest Windows hosts a git start cost about 0.6 s (example, measured 2026-11-27), so a
    test's time is roughly its starts times that. A TestDesign SHOULD estimate the starts each new
    or changed test spends, setup and code under test alike, and keep them proportional to what
    the test proves. Plan owns the seams and budgets this needs; a TestDesign that finds one
    missing records the gap and routes back to Plan rather than redesigning the fix.
    - Build fixture state in process or once: use the library (libgit2), a per-run template that
      is cloned, or a shared world. Fixtures SHOULD NOT replay a CLI script per test.
    - When the code under test asks one question through several commands, the design SHOULD
      prefer an intent-level seam that the implementation answers the fastest correct way (for
      example `IGitRepository` from `ILandingGit.Open`: libgit2 first, git as fallback). It is
      correct enough when it agrees with the slow path on the caller's decision; it need not
      match byte for byte. A differential test pins that agreement, including the fallback cases.
    - Most of the repository's tests SHOULD use that interface rather than the CLI. Use a fake
      when the behaviour under test is ours. Use the in-process (libgit2) implementation when real
      repository state matters. Build on libgit2 by default, so tests stay fast.
    - Assert on intent, not command text. A test that counts or matches exact command lines
      blocks every speedup; record the question asked, or the outcome, instead.
    - Code under test that has a wall-clock deadline or budget MUST NOT make a test pass or fail
      by host speed. Fix the time with a fake clock, or make the work fit the budget on the
      slowest supported host. Raising the product budget for a test is not a fix.
    - Real CLI processes belong only in tests whose subject is the CLI behaviour. Those tests live
      in their own top-level test project, so they form their own slice. An interface's behaviour
      is pinned by one shared contract: the same methods, the same expectations and shared
      assertions. One project runs the contract against the in-process implementation; a separate
      project runs it against the real CLI. A design that keeps a real process elsewhere says why.
    Rationale: process count, not assertions, decides whether a chunk fits its budget, and
    intent-level seams let the implementation get faster without rewriting tests or losing
    coverage.
    Enforcement: Plan seam and budget design, TestDesign Cost section (stage-test-design bundle)
    and the R8 Review checklist; no automated guard.

<a id="r11-stage-checklists"></a>
## R11 - Find the cost at design time

For new or changed tests, answer your stage's questions using the fixture, the code it
calls and available timings. Group cases with the same answers. TestDesign records estimates
in Cost and sends missing seams or budgets back to Plan. Code compares the implementation
with those estimates. Review checks the diff and results. No extra runs or gates are needed.

CARD-2591 found that Linux timings hid the cost of starting children on Windows. Count
`git`, `dotnet`, `pwsh`, `bash` and other CLI processes, including children of launchers.
For a first estimate on a slow Windows host, allow roughly **0.6 s per start**. The
Git for Windows launcher started **three processes per git call**. A measured command
duration already includes its children. In one Windows trace, 547 git calls took 330 of
355 seconds (`1c5bcf5bd6`). Use measurements for the actual path and platform under R5.

### TestDesign

1. How many child processes will each test case start in setup, the code under test and teardown,
   and what does that cost on Windows compared with the Linux estimate?
2. Which expensive setup repeats per test or class, and how could one repository template,
   database snapshot, broker or host serve isolated cases across the run?
3. Can setup create the required state directly with files, seed data or libgit2, or does
   the assertion depend on replaying the history that produced it?
4. What is the smallest fixture that still exposes the defect, in paths, bytes or iterations?
5. Which fake clock drives each product deadline, and which event can replace a sleep or poll?
6. Which decision can a fake or in-process implementation exercise, and which cases need a
   real CLI contract and shared assertions under [R10](#r10-cheap-seams)?
7. Where might two steps ask the same question about unchanged state, and which result can
   they share?
8. If the input doubles, which per-item scans or nested walks could quadruple the work?
9. Which independent cases can run side by side, and what state must each own to do so?
10. Which children and shared resources justify the chosen parallel limiter and its width?
11. How many cold builds does the selection require, and which rows can share a verified build?
12. What is the narrowest selection that still covers each outcome and affected caller?

### Code

1. How many processes does each case actually start, including helper scripts, launchers and
   cleanup, and how does the Windows cost compare with the design budget?
2. Which expensive setup still runs in a constructor or per-case hook instead of once per run?
3. Where can the fixture write the final state directly or call compiled logic in process
   instead of spawning a shell to replay setup?
4. Which files, rows, bytes or loop iterations can you remove while keeping the same failure
   observable?
5. Which sleeps or polling delays remain, and can you advance each deadline with the planned
   fake clock or wait for a signal instead?
6. Do assertions check the decision or outcome without pinning exact command text, with real
   CLI behaviour confined to its contract project?
7. Where do the fixture and product code repeat a read, hash or git query before anything
   relevant can change?
8. Which loop rescans a collection or tree per item, and can one pass or an index replace it?
9. Which serial awaits or global locks make independent cases wait for each other?
10. Does the limiter fit the children actually reached through all helpers, or does a narrow
    lane still serialize work that now runs in process?
11. Which rows or fixture calls rebuild identical inputs, and can they reuse one verified
    output for the same source and build properties?
12. Does the executed filter select just the intended classes and cases, including parameter
    rows and any matches introduced by wildcards?

For CARD-2908 the first green Linux trace at `53d2d99974` counted 16–26 Git
processes including helpers per trim or quarantine case and 17–48 per recovery
case. A detached fixture adds one Git checkout outside the trace, or one
`mkfifo` for the cold-reset variant. Windows skips the Linux trim suite and
reaches only the unsupported branch in the recovery cases. Replaying the
Linux path on Windows would cost roughly 29 seconds for 48 starts alone,
before any launcher overhead. Keep the 60-second Git floor. The assembly's
width-one process limiter serializes real worktrees. Setup copies one shared
LibGit2Sharp template per process. Teardown removes the private tree in process.
Sparse lengths test the observed size and the first byte above the inventory
limit. A fake clock and phase cuts model interruption without sleeping. The
tests check files, locks and ledger outcomes. Git supplies exact ignored roots
in the existing status query. The native inventory looks up each directory in
a set and carries the decision to its descendants. No file payload scan or
per-file Git call is needed. Each checkpoint group shares one build per project.
The focused filters expanded to 19 recovery and 11 output cases. Final selects
the changed classes, impacted readers and relevant repository guards.

For CARD-2897, the phase and recorded cleanup cases start zero child processes on
either OS. They use a fake time provider, a held worker and one private directory
with a nested read-only file. The existing command witness uses a recording
launcher. The real evaluator and CLI cases retain their existing Git fixtures,
process limit and integration timeouts. The two-project probe case starts one
evaluator and one Git inventory before refusal using an in-process fixture seed. The held
worker uses a signal and fake time. The copy keeps independent bytes for ordinary files and
prepares each destination parent once. Each pass shares path and import checks
within its own filesystem view, with at most six project workers. The pin and
expression checks share parsed definitions and one tracked-file inventory. Both passes
share same-path parsed MSBuild XML and retain separate graph proofs. The checkpoint filters select
the changed methods for red and the named classes for Final. Each group shares
one build per test project. Native Windows still owes the copy and read-only
deletion witnesses.

The CARD-2897 repair advances one fake clock through two exact deadlines and a
400 ms overrun before the delayed callback. It adds no child or real wait.
The kill case seeds one SDK project with LibGit2Sharp. Its one evaluator and
two Git inventories cost about 4.2 s in Windows starts (one dotnet and six Git
processes). The startup hook signals on stdout and blocks on redirected input.
The parent kills and joins the child, then uses the published record directly.
No polling or second record is needed. The two-project refusal costs about
2.4 s in Windows starts. These estimates exclude SDK discovery inside dotnet.

The existing CLI timeout cases each use an in-process gate for the real update
(ten Git calls including the inventories, two dotnet invocations) and a check
up to the held evaluator (seven Git calls, gate, SDK query and evaluator).
The Linux shim answers the SDK query and holds the evaluator on a FIFO.
The startup hook waits on that FIFO for direct Linux launches. Both paths
avoid a sleep child. The Windows gate uses
an event, with about 34 s for starts across both launches. Each refresh failure
argument still seeds and changes its own history to prove pin restoration and
unchanged HEAD. That costs 23 Git calls including five from the refresh and
about 41 s for Windows starts per argument. The recording launcher replaces
the tool for those fixture steps. There is no extra teardown child.

The Release process limiter admits one such case at a time, including the
in-process clock methods in the same partial class. Each has private state.
The two independent evaluations and the worker link check retain their existing
reads. No repair loops rescan the tree per entry. Only final CP-13 adds a project
build for the custody helper impact. CP-3 includes the repair methods and the
original clock and cleanup cases. The late-output regression passes two
in-process phase transcripts to the gate with no fixture I/O or child starts.
CP-4 includes the refresh arguments. CP-11
shares the policy build. Review 29b42891 measured 7m24s for CP-6 against its
provisional four minutes. The repair keeps all deadlines.

CP-4's file-lock witness uses the shared Windows gate before opening a fixture.
Its recording launcher starts no process. CP-15 checks the decreased raw skip
counts with the existing checkout scan and shares CP-5's build. This marker
repair changes no native assertion. The Linux receipt still owes Windows.

For CARD-2295, the Linux publication witness uses one private socket-fixture root and
starts the actual fake launcher and one short-lived leaf. The success path starts
one `mv` for exact-target publication and removes the old `dirname` child. The
socket and fresh-launch cases reuse their existing per-case pipe and launch setup.
Generation capture runs in process. Cleanup uses a pidfd when the kernel has
one, and otherwise reads the start time again before signalling that process.
Both stay in process with the existing assembly-local limiter. The Windows
lane has no fake-launcher process cost.

For CARD-2521, the Windows canaries keep one loopback stub and private Codex home
per launch. The incident comparison runs a short control and a long turn. The
npm route starts Node and Codex, and the native override starts Codex directly.
The rollout check reads the completed fixture in process. Residue checks use WMI
with a five-second observation window and 250 ms between samples, with no new
CLI starts or per-case setup. The legacy batch case still tests the stock npm shim.

For CARD-2893, the changed cases start zero child processes in setup, execution
and cleanup on either OS, so they add zero Windows launch cost. They share the
existing PostgreSQL template, clone once per direct case and share one TestServer
across the HTTP cases. Direct seeds need one board, one eligible card and at most
two context scopes for the claim race. The fake handler supplies the existing page
cap without creating hundreds of issues. A save interceptor, recorded HTTP
outcomes and a request gate replace crash replay and sleeps. Assertions check the
saved claim, remote issue count, resulting link and HTTP outcome.

The normal run keeps the existing two active listings and adds one staged read of
claims for the export candidates. A board with an unresolved claim shares one
bounded all-states listing across its pending cards. Marker matching indexes the
cards and makes one pass over each listing. Direct cases own their clones and
fake HTTP state. The endpoint cases share a host and run serially under their
existing class guard. The selection needs one build per project at each proved
SHA, with incremental reuse across SHAs. The two-case red filter and the named
Final class filters keep execution to the regression and its affected callers.

CARD-2888 uses private, in-process queues and fake clocks with no database,
build, global lock or child. Two leases and a silent waiter exercise the logs.
One extra write forces ring wrap. A broker process check adds only a GET.
Each table or CSV export starts one staged dotnet child (about 0.6 s on
Windows), groups each stream once and checks a host-only minute and a gap.
The invalid holder runs a shell and dotnet (about 1.2 s on Windows). It checks
one refusal, exit 2 and zero command children. Red took 1.92 s on Linux with
0.2 s unreachable grace. The paired wrappers still run pwsh, the CLI and a
helper per holder. Exit and queue state signal completion. Child cases retain
local limiters. Docker cases share the seed and Compose render.
Linux broker pair and CSV timings were 1.48 s and 0.43 s, then 1.06 s and
0.30 s on replay. Four-build red runs took 282 s and 421 s (69 s admission
in the latter). Splitting two 15-minute timeouts kept each deadline and one
build per project per run. TRX covered 22 host and 30 receipt cases exactly.

CARD-2883 adds zero child starts per case in setup, execution or cleanup on
either OS. The existing shared database fixture isolates seeded rows by schema.
Other cases use in-process stores, HTTP handlers and a scripted WebSocket.
Up to three owners expose whether the first blocks the rest. The silent HTTP
List measures the real three-second limit. Other deadlines use exceptions or
a cancellation signal without sleeps. Assertions check state, visits and
cancellation. No CLI replay, new limiter or global lock is needed. Delivery
retains its existing serialization. Owner state lasts one scan, so later
sessions skip a failed probe and the next scan gets fresh evidence.
The initial red filters build three projects. The additional probe cases
require one changed test project build. Green class filters share a single
analyzer build per project, with TRX inspection for wildcard and parameter
coverage. The two dispatcher stop cases use those same fixtures and one
build per changed revision. The recovery selection limits a 381-case class
to C2756 stop decisions and the existing statement budgets.

CARD-2883 repair 6f715c85 also starts zero child processes per added case on
both platforms. It reuses isolated schema fixtures and the existing exclusive
orchestrator fixture with its fake adapter. The latter waits for the queue's
idle signal. The launch fixture seeds the dispatch time directly. Get and
cancel represent deadlines by exceptions. Four sessions and two passes
expose starvation beyond the two-call limit. The pool test shares the
three-attempt fixture with the unconfirmed-stop case. Checks cover the
stored outcome, caller note, attention, attempts, claims and delivery.
The tick shares its local list and the reconciler shares the deadline
count per owner. Neither stores an answer across ticks. No shell replay,
sleep, new global lock or process limiter is needed. The repair uses one
build per project per checkpoint group, with exact class or method selections
and TRX inspection. The wider caller inventory is split by project and the
large dispatcher class by method family to bound the cost of a failed row.

The [CARD-1852 Linux hook cases](superpowers/plans/2026-12-29-card-1852-linux-hook-custody.md)
use private copies of the Git template. A landing case needs one commit and the hook
shell, intermediate shell, orphan sleep and PID publication by mv. The hook execs a
bounded sleep unless the case requires Git to exit first. Common-directory resolution
can add one Git process. The unconfirmed case calls the recovery reader twice to
check preview and execute. The card case adds one seed and runs the six mutation
guard commands, two index reads, add, diff and commit. Worktree creation adds a
seed, the real add and variable discovery and rollback calls. Shared-helper cases
use one exec in place and one private sleeper. Fake UID and PID cases start no
children. The Linux-only cases add no Windows starts. The three changed C1076
shell fixtures keep their original setup and budget. The timeout case no longer
needs two recovery calls after a successful join.

The hook writes one PID and waits independently of host speed. A 10 ms readiness
poll sees exec, signal state or Git exit before cancellation. The 25 ms cleanup
poll observes real process changes within the existing two-second grace. Only
in-process identity tests can substitute scripted reads. The assertions cover
process lifetime, cancellation, journals and lock release. The census reads procfs
once per pass and revalidates only candidates because exec, UID and PID can change.
There is no nested process-table walk for each member. The assembly's single
process slot contains the real hooks and their rescue. Isolate the hook method
and the unreadable later holder from concurrent starts in the test host. Every
such start can inherit the same child lock and interfere with last-close assertions.
The unchanged Git-only roster still owns C1076.
The red hook arguments took 1.09 to 6.82 seconds on Linux in 20261229-164712-6719.
These provisional samples include fixture teardown. The final class filters reuse
one analyzer build per project. Inspect the parameter rows separately in fresh TRX.

The CARD-1852 repair uses the same single process lane and isolates each native
case from competing spawns. CP-10 on two CPUs started 150 Git readers on one
template copy. They block on stdin until one cancellation. No per-reader seed,
shell or rescue process is needed. Each cancellation can walk the whole host,
so simultaneous cancellations can cost quadratic work. The orphan sweep now uses
the name already in stat for ssh-agent, signals as it goes and accepts a complete
empty pass without a second scan. The partial-pass test advances a fake clock
between two entries and starts no processes. The gate test starts one shell
which execs the blocking command and queues one entrant.

The push adds one two-command commit to a seeded copy, a push, an SSH script
that execs Perl, an advertisement, pack-objects and an independent receiver.
The same saved request proves the positive outcome. Git may also resolve the
common directory and start unpack or connectivity helpers. Each agent case
uses one commit and hook, a launcher and daemon and a blocking exec. The
unrelated launch adds a shell. The cleared-environment case replaces the agent
with one child. The detached SSH test execs setsid and SSH, connects to a
private loopback listener and starts one private control. No new Windows starts or shared services are
needed. PID, packet and socket readiness use 10 ms polling. The tests assert
process state, ref contents and journal ownership without matching command text.

On Linux the first repair reached the unchanged 30 s stress limit with 61 busy
workers. In 20261229-211809-bfd4 the 150-reader case took 19.19 s, including
18.62 s cancelling. The other six took 0.06 to 1.18 s each. Use these provisional
samples and the next rc sample for CARD-1404. Keep the 30 s ceiling. The Final
class filters include every parameter, reuse project builds and add the exact
caller and impact selections from the repair brief.

CARD-2874 and CARD-2876 add zero process starts in setup, execution or cleanup
for their changed witnesses on Linux and Windows. The guard fixtures write one
small build-file tree per case and call the guard in process. The snapshot
publication and job tests reuse the existing recorded Docker and sender calls.
The watchdog uses one private temporary folder per test, a fake clock and an
in-memory alert recorder. It reads a few final names and writes no real alert.
Cases share no mutable fixture state and need no spawn limiter, sleeps, Git
queries, databases, brokers or real server hosts.

The guard reads an applicable XML file once per consuming project and image,
since relative items and optional imports depend on that context. The real
checkout's warm CLI check took 1.690 seconds on the loaded Linux runner against
the five-second budget. The watchdog enumerates only the backup directory's
top level until it has that day's verdict. It uses finalized filenames and
file metadata, avoiding dump reads, hashes, Docker and status-file polling.
Tests check exit codes, missing paths, publication order and alert outcomes.
The checkpoint design uses method filters for red witnesses and one native
analyzer-enabled build per named project for Final. The full Unit lane stays
with nightly and release qualification.

The CARD-2876 repair keeps the zero-child budget on Linux and Windows. Each
watchdog case owns one temporary folder and one in-memory alert store and
advances the fake clock through 08:00, the deadline, and recovery as needed.
The cleanup witness seeds tiny partial files directly, uses a 4 KiB fake dump,
and uses the recorded Docker calls. There are no sleeps, native children,
shared fixture locks, or repeated host or database setup. Each watchdog tick
scans the top level once while the day is unresolved. It reads filenames and
metadata. The publisher scans the admitted destination once for old partials
and deletes only exact matching files. The checks assert alerts, log reasons
and preserved or removed files through the production entry points. The red
selection uses the watchdog class and the exact cleanup method. Final uses
one analyzer-enabled build per named project and shares the invariant
project's build between the fixture and snapshot-source guards.

**CARD-2889.** The captured replay reads six lines (9,610 bytes). Each adoption
case writes one private line and refreshes the same probe after changing only
the input log. The parser scans the enclosing lines once. The channel, specialist
and verdict checks use in-memory state. These cases start zero children on
either OS. The queue cases seed rows directly in the existing bridge fixture
and advance the queue clock with SkippingTimeProvider. The moved-file cases
reuse the land fixture and its isolated database clones. Each test host that
needs PostgreSQL shares its baked database and clone pool. No per-case Git,
shell, database server, build, broker or real model is needed.

The busy terminal contract uses one FakeClaude child through PtyAgentRunner
(about 0.6 seconds of start cost on Windows, plus ConPTY hosting). It retains
the assembly process limiter, waits for the echo and transcript write and
uses the existing 50 ms gap between bursts. The Linux red case took 0.94 s.
The 11 queue cases took 12.38 s inside a 63.42 s host. The 33 pointer cases
took 48.82 s inside an 84.52 s host. Group the expanded arguments and adjacent
classes by project, sharing one build and host per green row. Only the queue
fixture's existing shared state and the terminal fixture need serialization.
The receipt checks assert persisted outcomes and typed bodies. Doubling the
prompt size adds linear work. No extra snapshot, subprocess or timeout change.

The [CARD-1973, CARD-1952 and CARD-1966 regressions](superpowers/plans/2026-12-29-old-cards-f-repairs.md)
add no per-case Git, Docker CLI or .NET child. The PostgreSQL witness reuses the
assembly's single test server. Each of three switch forms opens the original and
rewritten connections. The two initial Linux red case bodies took about 0.55 seconds each,
and their row took 50.285 seconds including the test host and fixture. The unknown
switch and rollout ordering run in process. The isolated rollout world writes its
initial state directly and uses a fake clock. It asserts the refusal diagnosis,
zero drain requests, zero seed calls and the original retirement state.

The saved-settings contract starts one Bash driver for all five file states, ten
awk children (readers stop on the first invalid setting), and the setup and cleanup commands
`mktemp`, `unlink` and `rmdir`. Bash subshells isolate each probe and capture the
reader's result. Windows adds the WSL launcher, estimated at 0.6 seconds before
Linux startup and children. The contract keeps the existing process limiter. Each
case owns its file or database schema. PostgreSQL startup is shared per assembly,
and the attention regression clones one isolated schema and directly seeds the
rows. A first page of one reaches the split with two sessions and two reads. There
are no new sleeps, polling deadlines or shared fixture locks.

The rollout wrapper checks saved intent once before its first mutation. The
separately callable host deploy case validates the file it will use. Operator edits
between these two calls can cause a later refusal, so the settings file should be
stable through the phase. Attention aggregates counts per session and resolves
owners in batches, using the same ownership and channel checks for page bodies
and the census. Cost grows with eligible sessions and the requested page size.
Final rows share one analyzer-enabled build per .NET project. The two server-stack
rows share their project build. The plan names the affected classes and methods
and keeps assembly-wide coverage in nightly and rc.

The [runner fault tests for CARD-0872, CARD-0857 and CARD-0878](superpowers/plans/2026-12-29-runner-faults.md)
use one local endpoint or synthetic home per case. The new Herdr request and Grok
configuration cases start no children. A request signal gates the fake clock, and
the assertions check cancellation, availability, event delivery and peer identity.
The owned peer case reuses one pwsh process for two calls, about 0.6 seconds of
Windows startup. The original endpoint guard checked the socket and its parent once. Grok
fixtures create an empty repository in process with libgit2. Only the separate
offline comparison needs a shell and two CLI inspections.

The [CARD-0872 repair](superpowers/plans/2026-12-29-card-0872-reply-repair.md)
checks the connected peer once. The queue case uses one clone of the shared
PostgreSQL template, an in-process HTTP host, one seeded pane, one message and
two flushes. It waits seven real seconds from receipt of the body to exercise the
production deadline. The Linux red case took 20.63 seconds including setup.
Phone-home uses one loopback peer (1.91 seconds). The other deadlines use the
request signal and fake time. No new case starts a child on Windows or unprivileged
Linux. A privileged Unix test starts one Perl listener as nobody. The transport
class keeps its existing process limiter for native children. Independent endpoints
and session IDs need no new lock. The checks inspect a bounded request list and
the stored attempt without repeated setup, filesystem scans or retries. The final
client and caller rows share one analyzer build, as do the queue and its policy
and roster checks. The other projects cover skip policy and dispatcher impact.

The [CARD-2872 image proof tests](superpowers/plans/2026-12-29-card-2872-release-image-proof.md)
own tiny repositories and candidate folders. LibGit2Sharp seeds the pin in
process. Setup and cleanup launch no children. The two early refusals start
none. After the round 1 repair each build or admission that reaches input
comparison starts two Git processes, one recursive tree listing and one
`cat-file --batch` for the pinned rules and, for a build, the selected blobs.
Failed proofs and corrupt receipts stop before a second read. A successful
build with one comparison uses four calls, with two comparisons six. Allow
3.6 to 10.8 seconds for two to six calls on slow Windows including its launcher.
The first Linux
green case bodies took 0.01 to 0.22 seconds each. The Git-only limiter allows
two to four isolated cases by default. There are no sleeps or global locks.

The Docker stand-in observes the staged bytes, build order, container isolation
and tag cleanup. Failure cases change one observation. One archive serves all
four builds. Compile the two contexts' patterns once per pin. Each tracked path
visits at most the two sets of rules, and receipt comparison uses dictionary
lookups. The release tests and Shadow hop share one analyzer build. The original
eleven cases grew to twenty with the repair. The separate CLI signal witness
uses a Docker stand-in to interrupt the second leased build.

The round 2 repair adds two cases. Each starts two Git children on Linux
and uses the same 3.6-second slow Windows estimate. The bare negation witness
reads one adjacent ignore file and refuses before the archive or Docker work.
The interrupted probe uses the existing four small builds in the stand-in,
holds the runner image until its named container is removed, and refuses
admission from the red receipt before a second Git read. Both cases seed files
in process and use private paths. Docker cleanup and its timeout are observed
through the fake launcher. The separate CLI witness delivers signals to a private
process group. The repair runs the two exact red methods, then shares one
analyzer-enabled Release build across the 22 cases in the changed class. The
tracked-file cleanup and index invariants build in their own small project.

The [CARD-2869 snapshot tests](superpowers/plans/2026-12-29-card-2869-snapshot-staging.md)
start zero native children on either OS. Independent cases own their temporary
paths. The fixture writes a synthetic ACL and a one-word target directly. A
recording launcher supplies the Docker and sender outcomes. The snapshot only
needs a writable ancestor, a sentinel file and a 1 MiB fake dump. The real
platform case reads the selected path without creating it. Existing fake time
covers the job clock. The cases add no sleep, limiter, global lock or repeated
tree scan. Admission, cleanup and sender behavior are asserted by their
outcomes. The child argument assertion covers the scheduler's override contract.
The two red methods shared one analyzer-off build (76.6 s) and took 0.28 s and
0.19 s of test time. The final snapshot classes share one analyzer-on build.
The named impact and guard classes use their own projects. Native Windows
evidence is pending.

Standing recovery keeps its isolated database state and existing process limiter.
Each trial needs a fresh PtyHost and FakeClaude to exercise process exit, matching
the 1.2 second Windows startup estimate before database work. Native Windows timing
is pending. The 30 Linux trials took 76.8 seconds of test time in one host. They
reuse the adapter's snapshot, wait for launch queue idle and advance the supervisor
clock. No new sleeps, repeated tree scans or global locks are needed. Fresh TRX
confirmed the selected methods and named classes. CP-6 through CP-8 reuse CP-5's
analyzer build. After repairs only the affected projects were rebuilt.

CARD-2860 retains the existing telemetry, OIDC, SQLite and YAML fixtures.
The twelve new cases start zero children on Linux and Windows. They use
short strings with one nested value or empty collection and call the real
readers. Only eval suite validation needs two tiny input files in a private
folder. The workflow uses in-memory tables and a fake file store. Each case
owns its state and can run independently. No host, database, polling, clock,
process limiter, repeated query or global lock is added. Assertions cover
parsed values, validation problems and the retained active version. The
guard scans events once before materialization. Eval validation reuses
that guard for the unknown-field walk. No per-level rescan is needed.

The six focused filters executed exactly twelve cases at 178a2d24ed27.
They took 5 to 648 ms each on Linux including both argument rows at each
of the two parameterized entry points. There is no Windows timing sample.
The separate AppHost model probe uses one PowerShell driver and one
dotnet child per version, outside the test cases. The
[CARD-2860 selection](superpowers/plans/2026-12-30-card-2860-dependency-verification.md)
shares a native build per project and source in each run. Existing process
and database suites keep their limiters. One analyzer-enabled solution build
covers the full graph. The earlier 52m17s serial batch needs R1 follow-up.

The CARD-2860 alias repair adds four flow cases and two reader cases. Each
starts zero processes on either OS and owns its input and result. The flow
uses 124 or 125 wrappers around one alias to reach depths 128 and 129. The
reader uses five or six expanded nodes with smaller caller limits. No file,
host, clock, wait, shared setup or limiter is needed. The guard uses its
existing dictionary lookup. The success case walks the parsed path once.
CP-40 and CP-42 selected all six alongside six existing cases. Before repair
the new cases took 64 to 209 ms each on Linux, including three failures.
There is no Windows sample. CP-14 and CP-19 cover the full classes at Final.

#### CARD-2023 landing index regeneration

The [custody cases](superpowers/plans/2026-12-29-card-2023-index-custody.md) replace SDK work
with the compiled test assembly at the process boundary. Each of the three commands starts
one waiting dotnet root and one payload. Completion uses six starts. Cancellation and
timeout each use four plus one PowerShell leaf. Restart adds one crash worker and one
leaf to the six starts. PID reuse uses one unrelated PowerShell process. These add about
3.6, 3, 4.8 and 0.6 seconds of Windows launch time respectively. The pre-fix Linux tests,
without waiting roots, took 1.39, 2.06, 1.17, 25.92 and 0.23 seconds in that order.
Only restart pays for landing through rebase with a private copy of the repository
template and one schema from the shared database fixture. Budget up to 100 Git commands
there including registration, local transport and observation, about 180 seconds on
slow Windows. The other cases write two tiny inputs directly into separate scratch
repositories. Their journal lookup caches the common directory after one Git call.
Teardown uses process handles and fixture disposal without a shell.

ProcessSpawnLimit admits one native tree per assembly. Readiness comes from a file
event. A fake clock expires the build budget and cancellation uses the caller token.
The tests check the live processes, journal identity, lease directory and outcome.
The existing artifact cases cover the argv decisions. One journal spans the three
commands and the slot wait. Recovery walks the process table only for a recorded live
root. There is no repeated Git scan per child or per file. Final builds each named
project once with analyzers and reuses the main build for its Git and policy rows.
The original custody filter selected four methods, including both stop arguments.

The Review repair keeps the six starts in the completed index case. Its payload
adds four environment reads per invocation to the observation it already writes.
The verifier witness adds one dotnet payload and one Git common-directory lookup
using a private copy of the same scratch-repository template. Budget about 2.4
seconds for the four Windows process starts including the Git launcher children.
The pre-fix Linux checkpoint executed six cases in 61.5 seconds on the busy host,
with four passes and the two SDK settings assertions red. Slot wait and build time
are separate from that measurement.

The Linux lease fixture still starts one peer, one host and one child. It reads
only the reported child's command line until exec within the existing test token.
It adds no child starts, setup replays or host scans. Disposal still has to stop
the owned tree and leave the peer running. The SDK settings are applied once to
each launch in the shared verifier launcher. The pinned analyzer build supplies
all rows for each project. The assembly census builds its declared references once
and runs only the impacted census class. The full Invariants project has no server
or database setup and includes the index byte comparison and fixture cleanup.

#### CARD-2858 owned child join

The [CARD-2858 checkpoint plan](superpowers/plans/2026-12-30-card-2858-owned-child-join.md)
uses the real verifier observer and a single short shell process per fast-exit argument.
A private scratch repository comes from the shared template. Common-directory resolution
can add one Git launch before its cached answer serves the next lease. Allow roughly
2.4 seconds of Windows launch time for one shell and the three Git launcher processes.
The two pre-fix Linux arguments took 0.59 seconds together, excluding the build and slot wait.

Each worktree argument copies the same seeded template, writes one short hook and adds
one real worktree. The hook starts one shell and one compiled pipe holder. Allow up to
20 Git commands in setup, creation and rollback on the CLI fallback, or about 37 seconds
of Windows launch time including the hook and holder. The one-time cold template build
adds its own Git setup and local seed push. The two existing Linux cleanup paths took
4.37 seconds together on the pre-fix test slice. No new case uses a database, runs a
compiler payload, or walks more than its single worktree registration in fixtures.

The tests wait on the child handle, the holder's pipe handshake and the journal deletion
event. A fake clock expires the existing Git deadline. Other worktree tests can freeze
metadata time while the Git deadline continues against wall time. They keep admission and verdict
assertions on the real lease and verifier. Teardown joins the fixture holder without a
helper CLI. The existing one-wide process limiter and the nonparallel worktree cases
keep other test spawns out of the inherited lock. The release path shares one join with
LandingGit and adds no Git query. The observer uses the journal's start-identity sample. Final reuses one checkpoint
build per project and runs one analyzer build of the two changed test projects. The
selected filters name the touched classes, affected callers and required guards.

The Linux rollback arguments `stranger` and `hidden` took 4.6 and 2.4 seconds. The first waits
out the two-second drain grace twice, because its holder is not Git's to stop.

#### Old-card repair witnesses

The [six-card verification design](superpowers/plans/2026-12-29-old-card-repairs.md) groups the
selector, receipt, seat and handoff cases by the project that compiles them. The selector cases
run in process from path inputs and reuse the checkout's cached source texts. The Merge argument
writes one temporary impact row. Project ownership adds one scan of immediate test-project folders
and literal compile links per command. The selector groups linked owners once before emitting rows.

The carried receipt and seat cases seed one isolated database per argument from the shared fixture.
They use stored rows and scripted transcript input with zero per-case CLI starts. The receipt's age
is set on the row, and the handoff endpoint uses the pilot's fake clock. The cold receipt red run
recorded about 19 s per argument, including shared setup. The child POST reuses the in-process HTTP
host and seeds one mismatched child. Its existing scratch repository fixture starts six Git commands
per case after the template is ready, with three Git commands once for template initialization.
At three Windows processes per Git command and 0.6 s per process, the per-case start budget is about
11 s before Git work. The request returns from the recovery path before child dispatch.

The two Linux-only nested Git cases copy the class's published repository template. Each copy starts
one shell, two copy commands and one Git command. Nested setup starts one shell and two Git commands.
The file and symlink are written in process. Preview runs the real retirement audit once per variant
under the class's existing six-seat maximum, with private paths, Docker shim state and Git stores.
The proof checks refusal, the absence of the disposable classification and an empty removal list.
The Windows lane has no nested-preview process budget.

The Linux Final rows build each selected project once with analyzers enabled. The policy batch reuses
the main integration build. The new cases leave timeouts and limiter widths at their existing values.
The checkpoint TRX resolves each parameterized witness and the named affected classes.

The [CARD-0825 child environment witnesses](superpowers/plans/2026-12-29-card-0825-build-child-environment.md)
exercise two checkpoint start records in process and one real slot child under
the existing assembly-local limiter. Windows start cost for that child is about
0.6 seconds before its work. Setup sets synthetic values in the test host and
restores them in a finally block. Each environment test runs isolated while those
values are set. The fixtures use a small map, an empty scratch directory or the
existing slot fixture, and one child JSON line. The slot broker uses a fake clock.
There are no added sleeps, service starts, repository reads, or repeated child
environment scans. Assertions observe absent keys, explicit replacement, and
the retained PATH or lease marker. The two manual entry points reuse cached tools
and each starts one shim. The qualification report witness inspects the
controller's actual start environment with no additional child. Red builds select
the three methods. Final shares each
project's analyzer-enabled build across its named tests and excludes the full Unit
lane. The measured counts and timings come from fresh TRX and checkpoint receipts.

The [CARD-2862 and CARD-2864 regressions](superpowers/plans/2026-12-29-card-2862-2864-follow-ups.md)
reuse the slot broker and its one echo child, about 0.6 seconds of Windows start cost.
The scripted checkpoint driver and shell branches inspect prepared start records without
starting children. The environment fixtures restore their synthetic keys after isolated
execution. Each A2A case uses one isolated loopback host, the in-memory SDK store and
scripted agent turns. There are no added sleeps, polling loops, repository queries or
per-case builds. Assertions observe child settings, diagnostics and the stored terminal
state. Final shares one analyzer-enabled build per project. The assembly census can
compile its referenced test projects, with a 15-minute estimate, and selects only the
limiter census. The named checkpoint contract classes can start shells and fixture builds.
The delegate and unbound smoke cases reuse the Final outputs and select one case in each
checkpoint project per environment.

The [CARD-2862 delegate parity follow-up](superpowers/plans/2026-12-29-card-2862-delegate-parity.md)
extends the existing process-driver and command-row fixtures without starting children.
Each broken-stderr variant starts one staged dotnet child, about 0.6 seconds of
Windows process-start cost, with a fake broker and the existing process limiter.
Only the synthetic environment keys need setup and restoration under isolation.
The A2A assertions reuse the loopback host, in-memory store and fake launchers.
They check warnings and the saved outcome without another turn, sleep, loopback request
or rebuild. The exact red filters cover the IDs, three cleanup regressions, three
stderr variants and four A2A arguments. The two whole checkpoint projects are
required for binding parity. Their existing real Git, native process and compiler
fixtures dominate the cost. Final uses one analyzer-enabled build per project and
the unbound parity rows reuse those outputs. The checkpoint receipts record actual
slot, build and host timings for each selection.

The [CARD-0770, CARD-0769 and CARD-0764 checkpoint repairs](superpowers/plans/2026-12-28-checkpoint-three-repairs.md)
reuse the checkpoint fixtures. Each new portable case starts zero children and creates only the
directory, console log or scripted TRX needed for its assertion. The wait cases use a zero wait
limit and the baseline cases write their sample directly. No constructor launches expensive
setup. The native witness uses the contracts project's process limiter and starts one cmd.exe
and one pwsh, about 1.2 seconds of Windows start cost before workload and teardown. The witness
asserts stdout and the exit code. Only the portable transport case inspects the raw command,
since it exercises the launch boundary in process. The changes add one directory check at
wait admission and no repeated scan, lock, or baseline sample. Each checkpoint group builds
each selected project once and uses exact method rows or named class rows. The case counts and
timings come from the run's TRX and checkpoint report.

The [cold evidence and quota cases](superpowers/plans/2026-12-29-evidence-and-capacity-lock-order.md)
exercise Git's actual partial-clone and shared-alternate behavior. Each isolated two-blob
case uses 14 Git calls for the complete fixture, 11 to make and inspect the cold input,
one more for the evidence-only warm variant, three to discover and fetch missing objects,
and 17 to set up and read the borrowed fixture. That is 45 or 46 direct Git starts.
On Windows, allow roughly 81–83 seconds for 135–138 launcher processes at the initial
estimate, plus transport children such as upload-pack, pack-objects and index-pack.
The malformed-size history adds eight Git calls. The deletion diagnostic adds a three-call
inventory and one fixture tree read. The in-process policy and filesystem cleanup add no
launcher. The existing Git limiter admits two to four cases. Each owns its refs and
index. The real historical tree needs one shared inventory per host and at most one
batch fetch, with no checkout, per-blob loop or repeated scan for each missing object.
The cold input inspection proves absence independently of the fixture under test.

Each of five lock cases seeds one task and one transcript in a clone of the shared
Postgres template. There are no per-case CLI starts. One case omits the capacity wait
to isolate the standalone fence. The serial capacity group protects the shared provider
key. The existing bounded 20 ms poll observes PostgreSQL blockers before the competing
acquisition. No fake clock can drive a database deadlock. Assertions check lock ownership,
SQL failures and persisted outcomes. The red body wall time was 19.4 seconds including
four real aborts. Final uses one analyzer build per project and shares the main test build
between the named guard and claim rows. The two cold cases took 0.69 and 1.03 seconds
on Linux. The five passing lock cases took 0.57–14.26 seconds each. These samples from
run `20261229-025616-0acc` are provisional. Its 12 TRX files contain 495 named results.

The [CARD-1600 settlement repair](superpowers/plans/2026-12-29-card-1600-settlement-repair.md)
adds ten database cases with zero per-case CLI or runner starts on either OS. Check,
pickup and phone-home use in-process adapters. The shared PostgreSQL template supplies
an isolated clone per case. A single seeded task and session suffice except for the
two-ID probe. The existing lock probe polls the blocking PID every 20 ms for at most
30 seconds. PostgreSQL's detector order determines the victim, with no product
deadline or sleep to advance. The pickup fixture uses its fake clock. Assertions
inspect locks, terminal state, ownership, incident count and retire calls.

The capacity group serializes the competing transactions across cases. No process
limiter is needed. The census groups tasks by session once. Check rereads membership
after waiting because a competing settlement can change it. The first red run
had five fixture errors. On the corrected Linux red run `20261229-042315-61f0`,
ten cases took 29.1 s of the provisional 60 s body budget, plus 32.1 s startup
and 9.1 s teardown. The build took 202.7 s after 25 s admission. Native Windows
timing is unknown. Final uses the named repair and caller selections, sharing one
analyzer-enabled build per project. Check the next rc sample under CARD-1404.

The final CARD-1600 repair reuses that serial group, shared template and bounded
blocker probe. Each overlap seeds one child task and two sessions, attaches the
in-process queue to the parent and waits for two database lock events. Both
detector orders are necessary. No case starts a child on Linux or Windows.
Read failures use a table rename in the private clone. Save failures use the
existing constraint. Each retry checks a changed state. The tests verify the
committed stamp, queue row and reset, and the original expiry without waiting
for it. No new limiter, sleep, nested scan or repeated setup outside the clones
is needed. CP-27's five arguments took 17.7 s against 30 s estimated on Linux
(`20261229-071814-3410`), plus 206.1 s build, 27.1 s startup and 8.1 s teardown.
Windows timing remains unknown. CP-16 and CP-28 share the analyzer builds of
CP-7 and CP-12 respectively.

The [CARD-2868 reconciliation tests](superpowers/plans/2026-12-29-card-2868-session-reconciliation.md)
start no per-case children on either OS. The eight cases run concurrently in isolated
clones of the assembly's PostgreSQL template. Each seeds one session directly, or two
to expose inverted lock order. An in-process runner signals the refresh. The two
contention cases poll PostgreSQL every 10 ms under a 30-second cancellation deadline.
Only a confirmed blocked writer incurs the 12-second runner delay. There is no product
clock to advance or process limiter to add. The tests check the database wait, lock
mode and order, persisted state and events. The existing sweep class remains serial
because it also exercises a shared database.

The sweep indexes runner replies once and sorts only possible corrections. The reload
under each lock covers a concurrent write. Five discovery budgets each dropped two
statements. On Linux the writer took 12,168 ms in the red run `20261229-093133-b999`
and 222 ms in `20261229-094101-ee30`. These are single samples. The green main build
took 600 seconds after 21 seconds of admission and served CP-3 through CP-5. The
reconciliation row took 81 seconds including 28 seconds of test wall time. The 82
seconds reported for the exit evidence class sum concurrent cases. The five green
rows selected 106 reconciliation cases, all 14 budget arguments, 86 policy and
contract checks, one fixture guard and five phone-home cases. Windows time is unknown.

The [five old-card repairs](superpowers/plans/2026-12-29-five-old-card-repairs.md)
use named classes and exact red methods. The rollout and repeat guards read bounded,
named files in process. The repeat check decodes the Code bundle once and matches the
orchestrator guidance directly. The image command uses its existing in-memory files and
launcher, with zero child starts. The image shell contract exercises the actual script
with 17 small probe invocations, fake SDK and apphost children, and isolated scratch files.
Its cost comes from the shell tools and per-case cleanup. The added net10 restore refusal
needs one new fixture invocation. The healthy path keeps one SDK selection and one
cleared NuGet configuration for both projects. No Docker image build runs in the tests.

The timeout stand-in starts one PowerShell process under the assembly limiter. Its 250 ms
capture limit ends the child on the green path. The child's three-second self-exit bounds
the red path. The existing T-20 success and three refusal cases start one shell discovery
and five reader children, which in turn run the existing shell tools. Windows adds six
`wslpath` calls for two shared script paths and four per-scenario markers. The twelve
Windows-facing launches in T-20 represent about 7.2 seconds of start cost at the initial
R11 estimate, before WSL and its Linux children. Native timing stays pending. Each reader
drains both streams concurrently under the existing 30-second limit. The cases own separate
marker paths and have no new shared lock. The Final group shares the Scripts output with
the impacted nightly row. A rolling-fixture repair rebuilt only the Scripts project.

The [CARD-2865 restart cases](superpowers/plans/2026-12-29-card-2865-completion-restart.md)
start one owned dotnet child per hard stop under the assembly's one-process limiter.
Six starts cost an estimated 3.6 seconds on Windows before the workload. The complete
Linux cases took 17.8 to 35.9 seconds each, with 156 seconds of test wall time for
all eleven cases. Ordinary restart and stopped-caller tests start no children.
They can run concurrently. Each case takes an isolated database from the shared
fixture and seeds two sessions, one task and the necessary turns directly.
There is no shell setup or cleanup. The process boundary needs a real kill.
A file event signals the committed save and a fake clock advances the inspection
deadline. Fresh hosts reuse each case's data to check queue identity, submitted
prompt and receipt after successive restarts. Each scan observes a different
delivery state. The updated retention case uses the same in-process scanner.
The named classes share one analyzer build per project and source revision.
The settlement class runs in method groups to keep TUnit traces below 25 MiB.

The CARD-2865 repair adds eight in-process cases. Each uses a shared schema
template with its own clone. A Fresh start adds one standing owner and a
successor session with a fake adapter. Its real launch path queues a boot
probe when recovery has no message to carry. An EF fault cuts the first insert.
Two isolated hosts share a task only for each contention case. A save barrier
and PostgreSQL blocking evidence release the writer, without a fixed sleep.
Only deadline scans use the fake clock. The queue needs its ordinary clock
to observe a real submitted prompt. Assertions compare events, immutable notes,
attempts and receipts. No new child, shell, global lock or limiter is involved.
First attempts lock the selected tasks in ID order in one query per batch.
The original red measurements for Blocked, Failed, Succeeded and Canceled
were 38, 42, 36 and 29 EF commands, including immediate reconciliation.
The first repair run measured the same counts. The Final rows share one
analyzer build per project, with exact method partitions for the large
settlement class and the dispatcher receipt file and statement budgets.

The last CARD-2865 repair adds seven in-process cases with no additional
child launches on either OS. Each independent schema comes from the shared
template. Only the superseded case needs a review node and only the helper
case needs another delegate. Seed the conflict rows directly and run the
helper settlement in process. The runner stop signals a second connection
to edit one task. The 500 ms lock budget on that writer bounds a regression,
with no sleep or load prerequisite. Fresh runs from the insert interceptor.
Advance the recovery deadline on the fake clock. Each scan checks a new
delivery stage or another restart, with no tree walks or shell setup.
The existing limiter still covers just the six crash children. CP-40 selects
the ten stop, conflict and replacement cases before repair. CP-2 includes
them in the one analyzer-enabled Final build shared by the main rows.

The CARD-2865 carry keeps six real crash workers and adds no child process
for expiry, first-send retirement, wake or spill cases. The eleven retirement
arguments seed one caller and one to three tasks in a cloned database. Only
spill arguments pad a body by 1,100 characters to cross the 1,024-character
threshold. A fake courier binding covers remote staging. A barrier at the
first task lock coordinates two servers without a sleep. Assertions inspect
attempts, emitted warnings, staged bytes and confirmed prompt sequences.
A competing server can change queue ownership during composition, so the
claim reads it under ordered task locks. Every extra flush pass requires a
committed removal and reads the remaining queue again. Repeated retirement
of one row at a time could make total work quadratic. No new global lock
serializes independent callers. A single Final checkpoint group shares one
analyzer build per owning project and partitions the large classes by method.
The TRX files are the source for actual counts, durations and skipped cases.

The [five old faults pack](superpowers/plans/2026-12-29-five-old-faults.md) keeps the cache
seed witness in the shell contract project. Each parameter row starts one Bash harness
on Linux (WSL starts it on Windows) and about 14 filesystem and Bash executable starts
including cleanup. Shell subshells and WSL internals add platform-specific work. The
fixture writes a few bytes into private directories and injects exits at the post-copy
gate. Docker and the donor copy boundary are modeled, while the seed, signals, stage
deletion and exit receipt are real. The existing volume ownership fixture adds real
npm and UID checks because the Linux permissions are the contract.

The Git roster and name-format tests start zero children. Each Git integration case
starts 9–24 sequential Git calls, five for its own repository setup and the rest for
the real contract. Windows startup alone is estimated at 16–43 seconds per integration
case using the three-process Git launcher estimate above. Teardown uses filesystem
operations. The private repos allow the assembly's Git-only limiter to admit up to
four concurrent cases at the default ceiling. The limiter changes scheduling without
adding starts or sharing mutable Git state.

The changed checkpoint witnesses use in-process drivers, a cancellation receipt, and
an append gate, with no external test processes or added waits. The append cancellation
case uses a canceled token before the producer starts, so it can assert gate release
without depending on disposal or elapsed time. The report case supplies one selected
and one unused build record, then just the unused record. Counting the selected builds
adds one linear pass over the existing receipt entries. Red-first builds use exact
methods. The final analyzer-enabled checkpoint group shares each project's native
build across its named method or class rows and does not include the full Unit lane.

The [cache and receipt repairs](superpowers/plans/2026-12-29-cache-and-receipt-repairs.md)
use a single shell harness per cold-marker case. It writes one eight-line marker,
stubs Docker and checks the actual exit and diagnosis. Preview starts 17 external
utilities on that path and prune starts 16, including fixture setup and cleanup.
The existing saved-donor fixture adds 15 jq evaluations across the zero and refusal
cases. The Bash harness and its tool starts are local on Linux. Windows needs WSL with
Linux jq, so the Windows process-start estimate is provisional. The existing
assembly-local limiter bounds each shell case, and the jq availability probe is
shared across the run.

The new receipt cases and the two slot cases start no children. The receipt tests
allocate one report per case and change one input. The slot tests use the existing
in-process broker, with one host per case to isolate mutable leases. The broker's busy
reply now orders the release and retry. The test keeps the existing 60-second bound.
The diagnostics identify the broker status and reason without another request. The
new cases add no repeated Git query, growing scan or global lock. The checkpoint
group shares one analyzer-enabled native build per selected project and selects named
classes or methods. TRX records the parameter cases and their durations.

#### Capability, receipt, land and review repairs

The [five repairs](superpowers/plans/2026-12-29-receipts-landing-review.md)
add zero child starts per case on Linux and Windows. The capability pin reads
the same two instructions. The skip guard scans each source once and keeps its
existing repository snapshot. The two Linux contracts retain their Git limiter
and skip before native work on Windows. Each build selector case owns an empty
directory with at most two empty files. It records the selected file or checks
refusal before any child call. The root scan ends on a root target. Otherwise
each candidate directory is visited once. The existing worktree failure test
needs one deliberately broken project and one real dotnet child to reach the
build failure path, about 0.6 s of Windows startup before MSBuild.

Each charge case scripts two responses in memory. Each callback case shares
the class web host and PostgreSQL fixture, seeds one run, advances a fake clock
and joins the old callback through the repository lock. The existing serial
review group protects the shared rules and scripted host. The two variants
distinguish moving and capped deadlines. The admission uses fields already on
the run. The existing reads at callback start and after refresh cover different
states because refresh can start a round or hold a new head. No extra query,
sleep, timeout change or new limiter is needed.

Red uses exact methods or the seven new target cases. The added bare-array and
capped-deadline cases share a ReviewWeb build. Final shares each project's
native analyzer build across its rows, including the policy and worktree rows.
The compiled census requires its project graph. The class filters and fresh
TRX give membership, argument counts and timings. Windows costs remain provisional.

**CARD-2894.** The remote script scheduling repair adds zero child starts per
case. Text guards run in process. Portable shell cases start Bash directly on
Linux or use one WSL launch per invocation. Native host fixtures start Bash
and use a child shell to create the executable Docker shim. Their models call
jq, Git, Node and filesystem utilities, with counts set by the scenario.
The C957 loop control starts no shells. Observe and receipt each start two
to exercise the scratch mutant and restored bytes. Windows retains the
one-slot limiter, WSL private jobs and the existing launch budget.

CP-1 measured 511 cases in 39m 36s on Linux. The 463 stdin Bash invocations
accounted for 946 case-seconds. Direct process sampling captured at least
1,249 more shell seconds. The 361 isolated model cases took 2,175 case-seconds
with peak concurrency one. Pristine source and extracted blocks are cached
within the run. The shell contracts still need real Bash, private fixture
roots, directly seeded files, and fresh state where the assertions exercise
changes to that state. The change adds no scans, repeated reads, polling,
deadlines or shared fixture state.

TUnit's explicit limiter takes precedence until registration clears it.
Linux clears it only for opted-in models and uses the existing up-to-six
worker limit there. Signal cases and shared-path replays retain the strict
lane. With six model workers the first candidate ran in 10m 16s. A 269-second
recycle case began about 346 seconds into the run and finished last. The
five late native cases that took over 90 seconds now enter the queue first.
They use the same workers and fixtures. CP-2 selects one parameterized
method to observe overlap. CP-3 runs
the exact class and compares all expanded TRX names with CP-1. CP-4 reuses
the analyzer-enabled build for the stack lane guard. The policy and platform
guards share the main test build.

For CARD-2906, each probe case starts no child process on either operating
system. It clones one migrated schema from the shared PostgreSQL template and
seeds a few hundred rows in process. There is no sleep, poll, Git call, or
shell. The sequential-scan comparison is one `EXPLAIN` on that schema with
index scans disabled for that connection only. The fifty-thousand-task case inserts in process on one cloned schema, builds
the four indexes, and a second run keeps the same index identities. Independent cases each own a schema. One build of
the session-queue test project covers the class. Windows owes no separate
filter: the cases talk to PostgreSQL.

### Review

1. Does tracing one case through setup, product code and cleanup support the claimed start
   count, including launcher children and the cost a Linux-only budget would miss on Windows?
2. What proves that costly repository, database, broker or host setup runs once and each case
   still has isolated state?
3. Which assertion needs the fixture's setup history, and could direct construction reach
   the same state more cheaply?
4. What boundary justifies the fixture size, and would a smaller input still catch the bug?
5. Could a slower host flip the verdict through a sleep, polling interval or real deadline,
   and where does the test control time or observe completion?
6. Would an equivalent in-process implementation pass the assertions, and what justifies
   each real CLI call outside the dedicated contract project?
7. Which supported change between reads would invalidate the first answer and require a
   second lookup?
8. Which loops or repeated queries would make the walk quadratic as the fixture grows?
9. What shared state or ordering requirement prevents the longest serial steps from overlapping?
10. Do the actual children and resource use justify any time spent waiting in a narrow
    limiter lane under the [test concurrency rules](testing-and-build.md#preserved-gotcha-18)?
11. Does each cold build have distinct inputs or a build-specific behaviour to prove?
12. Which invariant needs every selected class, and do the filter and fresh results agree
    on that scope?

## Existing work and measurement provenance

### CARD-1945 and CARD-1983 selector and handoff witnesses

The selector assertions call the selector in process. The direct-path, queue path and
Compose cases share the checked-in test input texts once per test process. The no-owner
case writes a project file, one declaration and a table to its own scratch root and deletes
them on exit. These cases start zero child processes. The Merge queue variant uses pinned
inputs and does not need Git. Historical range cases in the selector class still use Git.
The source census reads each C# file once and uses up to six workers for syntax analysis.
The repository census guard keeps its 10-second bound.

The handoff witness shares the suite's PostgreSQL instance and uses one isolated schema
and the in-process HTTP fixture. It inserts the bound child directly to reach the recovery
check, with no wait for a runner or session. The existing fixture initializes a private
repository and cleans it on disposal. The test adds no child launch, timeout or polling.
The native C540 witness uses the existing Windows land-delivery fixture and its real pty
backend. Its launch and cleanup costs require a Windows receipt.

One native build per selected project serves all its rows. The Linux red selector row
ran five assertions in 21.95 seconds, with a 188.65-second build and 142 seconds waiting
for the slot. The Final filters bound syntax/ownership, selector compatibility, handoff,
index and policy checks by class or method. The per-path audit reuses pinned inputs and
the selector's initialized census. Neither verification requires a full test assembly.

### CARD-1983 and CARD-2881 repair

CP-9 ran the three Round 2 red cases in 18.17 seconds. The last repair's CP-11
ran two red cases in 30.78 seconds, with 100.13 seconds building and 192 seconds
waiting for the build slot.

The cross-class reader fixture writes a project, a table, an index and two source
files into one owned directory. The direct reader and its sibling calling a helper
make the omission observable. The live-lane and prefix cases use in-process rows.
The shipped-policy cases share one lazy source census. The new cases start zero
children on Linux or Windows, so child startup adds zero to the Windows estimate.
They need no Git history, service setup, clock, polls or sleeps. Cases own their
state and need no extra limiter. Existing range cases retain the class's process lane.

Both pricing paths match the emitted filters with Microsoft Testing Platform.
The selector retains source texts only for pricing. Removing the Compose trace
eliminates extra syntax walks and cross-method scans. Pricing checks that each
rewritten row covers its methods once. CP-2, CP-5 and CP-10 share one Scripts build.
CP-12 shares the Antiphon.Tests build with the handoff and policy checkpoints,
executing the ten ordinary live-lane cases from the repaired cut filter.

The Antiphon board was checked on 2026-10-23; reuse these cards rather than filing duplicates:
CARD-0856 (270-minute Windows full run; integration DB/git dominate, contended historical sample),
CARD-1314 (duration buckets), CARD-1313 (change-aware ordinary selection and timing), CARD-1404
(measured cost packing), CARD-1514 (slow fixtures and next-run timing instrumentation), CARD-1531
(admission versus execution deadlines), CARD-1545 (app batches and downstream scoped rc), and
CARD-1546 (git csproj). Their presence is not evidence that their implementation has landed.

CARD-1563 supplies an opt-in [timeout audit lint](timeout-audit.md): inventory declarations,
join retained TRX/checkpoint timings, propose rounded 2x observed p95, and fail `--check`
for sufficient comparable history exceeding the recommendation without an exact recorded
exception. Small/unknown-context samples and legacy class totals remain provisional with
a bounded collection obligation. It does not tighten existing watchdogs or qualify release
coverage; apply measured proposals through an ordinary reviewed change.

### CARD-2886, CARD-2884 and CARD-2887

R11 for the new queue cases. No per-case CLI children on Linux or Windows, so the Windows process-start allowance is zero. The bridge uses the existing shared PostgreSQL template and clones one schema per case. A private inbox and in-process adapter let the cases overlap without a process limiter or shared queue lock. Seed the refunded row and the interrupted Sent state directly. Only the Fresh case needs an actual standing start. Two messages expose the batch fault. The 540-character suffixes cross the byte ceiling only together. The blocked disk uses handoff signals around one real filesystem deadline, set to one second in the test, without a sleep or poll. The assertions inspect bytes, attempts, sequences, attention and durable receipt outcomes. There are no Git calls or repeated file probes in the fixture before the outcome changes. The batch query reads the one wire in queue order once per note, so settling N notes can process N squared member texts. Delegation's character budget bounds each batch. The two direct rows share their project builds with caller rows on the same source. Compare the exact red methods and green class selections, including their argument rows, in the checkpoint TRX.

### CARD-2896 task deletion hold

The six new cases start zero CLI children on either OS (zero Windows launch allowance).
They use the existing assembly's shared PostgreSQL template and serial bridge fixture.
Only the deletion witness needs an isolated schema. It directly seeds one eligible task and
one expired quota observation, then checks the same task with a positive override. Each
query observes a new decision or a changed state. The seed is well beyond the cutoff.
No timer tick, sleep, polling, process limiter or per-item scan is needed. The other cases
read each shipped file once or exercise settings and hosted startup in process with the
timer disabled. The focused pre-fix row took 4.18 seconds of test time, including 3.97
seconds for the database case. Reuse the final retention build across the focused rerun
and the direct classes. Inspect the two file arguments and both startup arguments in TRX.

### CARD-2902 and CARD-2901 restart and Impact credit

The 13 planner cases use a Git delegate, private files and at most three stopped
runs. One extra group proves that rejecting one duplicate preserves independent
passes. The ten credit and writer cases share the existing four-pin history.
History setup makes 18 Git calls once (five setup, twelve for the pins, one
policy blob). At three starts per Git for Windows call and 0.6 seconds per start
that budgets 32.4 seconds per class. The new cases use a recording launcher,
pinned inputs, a fixture clock and the installed reporter in process. They add
no per-case shell or test-host starts on either OS. The history lock and process
limiters still cover the static exporter and the existing real Git cases. Each
credit case owns its evidence directory and can overlap the others.

Each attempt validates its retained chain once per admission. Group membership
and pass lookups use suite and case digest. Diagnostic results consume a single
index of TRX IDs. No poll, sleep, timeout change, database or host setup is
needed. The first Linux run of the repaired cases took under 0.09 seconds per
planner case and 3.17 seconds for the three-run rehearsal. The rehearsal checks
the emitted schedule and final credit after replay. The Release class row and
its invariant row share a build. Inspect both argument pairs by distinct TRX
IDs because each pair shares a display name.

### CARD-2900 Hangfire JSON compatibility

Both cases use the test host without starting CLI children on Linux or Windows
(zero incremental Windows launch allowance). The existing assembly fixture
prepares PostgreSQL once. Only the storage case clones its template and installs
the Hangfire schema. Three enqueues exercise the real writer. A single ordered
aggregate compares both stored columns with the 11.0.1 capture. One insert
replays the three jobs for Hangfire's reader and in-process performer.
Two production methods take cancellation tokens. The extra method carries
a date, enum and null they cannot take. One directly seeded runner and a
fixed clock make the retirement update observable without waiting or starting
a worker. Each reader fetches a different job. There is no per-item rescan,
poll, shell, Git call or new process limiter. Hangfire configuration uses
process-wide storage, so its class runs alone.

The pre-pin replay took 4.61 seconds of test time including the version case,
20.31 seconds of host startup and 5.82 seconds of teardown on Linux. The
initial capture, the independent replay and the upgrade differ in source or
dependencies. Reuse the native build across each project's Final rows. CP-1
selects just the two methods. CP-2 selects the two recurring-job methods.
Inspect their TRX and the expanded direct, impact and invariant selections in
the [verification plan](superpowers/plans/2026-12-31-card-2900-json-packages.md).

### CARD-2944 caller receipts and carried outcomes

The queue fault and six land cases start zero children on either OS. One schema
clone per case uses the shared PostgreSQL template. A constraint interrupts one
report stamp. The land harness cuts one real enqueue after insert, moves that row
and seeds at most one prompt. A fresh context reads the committed state. Independent
land cases run together. The queue cases keep their class's MessageQueue exclusion.
The HTTP checks extend the existing in-process TestServer settlement with no
additional fixture, process or Git work. Its ProcessSpawnLimit still covers the
scratch repository's three add/commit pairs, three rev-parse calls and two checkouts
(11 Git calls plus three once per empty template, about 19.8 s plus 5.4 s on slow
Windows at three starts per call). Cleanup uses the filesystem.

The fake land clock starts at the retry deadline and advances eight days for expiry.
The HTTP test advances C544Clock past the lease. Neither path sleeps or polls.
Assertions read durable ids, status, debt, receipt sequence and rejection after
state changes. The locked session read covers a stop while waiting for the queue.
Generation filtering costs one pass over at most 50 leased rows. Existing result
ordering can compare up to 50 by 50 ids. Acknowledgement projects distinct source
task IDs once and takes at most 50 ordered task locks. The two lock-order tests use
one or two reports and two connections in an isolated schema. The holder polls
PostgreSQL every 10 ms until the acknowledgement waits on its task, with a 10 s
hang guard. It probes the second row with `SKIP LOCKED` and releases the first
before awaiting acknowledgement. No deadlock timeout or victim selection is needed.
On the loaded Linux host the first green fault took 8.46 s, the land cases 0.70–15.92 s each
and the extended HTTP case 19.35 s. The red methods and green classes use warm
project builds across commits, sharing each project's build for same-source rows.
Check the expanded C2719 and C0747 cases in the checkpoint TRX alongside the
destination scan and task completion restart classes.

### CARD-2937 checkpoint history

The Linux red run `20270101-232013-5830` at `5aa9849beb` took 2.64 s
for the 60-row writer case. With one build per row, four build updates and
three row updates, the old writer appended 423 full states. The first,
30th and last row added 301,609, 455,177 and 614,176 bytes respectively
(mean 457,837). Total history was 27,601,867 bytes, above the 25 MiB
per-file cap. This is one sample for CARD-2937. The first green run
supplies the comparison. No new timeout uses this as a p95.

To read `state.history.jsonl`, start at a full snapshot. This includes
every line in older runs. On a line with `"delta":true`, replace each
supplied property, including explicit nulls. For `rows` and `builds`,
an object replaces individual elements by zero-based index and an array
replaces the list. A new writer or an interrupted append starts a fresh
snapshot. The writer reserves room for `{"historyLimitReached":true}`
and stops diagnostic appends when the next event would use that space.
It leaves an existing file alone if even the marker cannot fit. Read
`state.json` for current progress and the report and TRX for proof.

**R11 Code.** The new RunStateStoreTests cases start zero children in
setup, writing and cleanup on either OS, so the Windows launch allowance
is zero. They need no host, shared setup, process limiter, deadline, sleep
or global lock. Each owns its own state. Three small cases seed virtual
files and faults directly, including 100 bytes of remaining space at the
smallest configurable limit. Only the 60-row case uses real appends in
an isolated directory because the virtual file copies its entire prefix
on every append. It checks the pack, each transition and the final state
in process. No assertion depends on speed or command text.

The writer reuses the published JSON and one prior snapshot under the
existing publication lock. It accounts for existing bytes once per writer
and compares array entries in one pass. Doubling both rows and events
still roughly quadruples the work of publishing and comparing full states.
With fixed changes per event the journal grows linearly. The red selection
is RunStateStoreTests alone. Reuse each project's native build within
each Final batch. The requested whole checkpoint logic assembly covers
state readers, scheduler, recovery and evidence producers. Inspect the
TRX for all five writer methods, expanded cases and the separately
selected contract, impact and repository invariant rows.

The first green writer class at `d20cc6ce3c` recorded 259,341 bytes
(mean 3,602 per row) and 5.30 s for the 60-row case. The sample shows
a size reduction and establishes no speedup. The full assembly's six
Windows skips included five unmarked cases absent from the skip roster.
Three ACL cases and two compiler cases now use the shared Windows gate.
This changes only skip reporting. The gate starts no children, adds no
setup or delay and keeps the same Windows tests and opt-out behavior.
The compiler tests capture starts in process. The ACL cases still need
native isolated directories. PlatformSkipGuardTests keeps the same
checkout scan and checks five fewer permitted raw skip sites.

### CARD-2949 delivery alerts

**R11 Code.** Each new case starts zero CLI children in setup, delivery
and cleanup on Linux and Windows. The extra Windows process allowance is
zero. The bridge shares the PostgreSQL test fixture and seeds one attempted
row and at most one prompt or notice. The existing reply and supervision
tests reuse their settlement fixtures. The tests read persisted state and
adapter inputs. They need no live terminal, sleeps, polling or new limiter.
QueueTestClock skips delivery delays. The existing MessageQueue group
serializes bridge cases. Two immediate sweeps expose duplicate pages.
The six late-prompt cases took 11.9 s of test wall time on the first green
host, with 20.3 s startup and 7.0 s teardown. Separate test hosts repeat
that startup, so the Final selections group classes by project and share
each verified native build. Red rows select only affected methods.

Task status is read once per session for distinct task IDs before grouping.
Receipt lookup reads the prompts after each brief's own attempt floor.
Doubling both unresolved briefs and candidate prompts can quadruple text
comparisons. A single receipt cannot be shared across attempts. The paging
window bounds discovery of attempted briefs to one day. Check actual class
and argument counts from the checkpoint TRX, including the open-task and
human controls and the existing live failure writers.

### CARD-2953 retirement advertisements

**R11 Code.** The desktop table and the writer and live control cases
start no children on either OS. The coordinator uses an in-process peer,
a fake clock and one private proof directory per case. The Linux consumer
needs Bash to exercise the real parser. One shell handles 17 small proofs
written directly into a temporary directory. Each has one or two rows and
a five-byte bundle. No Git history, Docker host or database is needed.
The fixture calls the production parser with a fixed date. It compares
decisions and redacted diagnostics without sleeping or polling.

Counting executable starts from that path gives 82 on Linux. Bash and sed
start once, stat, grep, sha256sum and cut run for each proof, and six
accepted proofs run sha256sum and cut again for advertisement coverage.
Shell substitutions and isolated cases also fork subshells. Windows skips
this Linux-only case before setup. At 0.6 seconds per executable, a Windows
replay would spend about 49 seconds on starts alone. The existing content
limiter admits at most six independent fixtures. There is no shared lock.
The parser visits each row once, indexes duplicate names in a set and
retains the desktop sort. No per-ref process or extra Git query was added.

In Linux checkpoint 20270102-111815-3296 the four focused results took
0.28 seconds of test wall time, including 0.26 seconds for Bash.
The six retirement rows shared one analyzer-enabled build. The focused
filter matched the two readers and both coordinator arguments. The broader
rows exercised their callers. These are single observations. No timeout
changed.

### CARD-2954 reused process numbers

**R11 Code.** Each new owner-look case starts one Bash process. The
injected presence check and the injected read are functions in that shell.
The read runs in the command substitution that captures its ticks. The
presence checks run in the caller, so the test can count them. There is
no sleep, poll, Git, Docker or dotnet child. A process that disappears is
the first presence check succeeding and the read then failing. The second
presence check is a Bash test. The diagnosis case is in-process: one result
file and a matched refusal line. It starts no child on either operating
system. Windows skips VolumeRetirementCloseExemptionTests before setup
because the class is NativeLinuxOnly, so the Windows start allowance for
those cases is zero.

A PATH count on this host, adding the test's own Bash to every executable
it started, was 31, 20, 14, 11 and 20 for disappearance, a living owner, a
damaged lifecycle, the wrong directory owner and a read that fails while
the process remains. The disappearance case is the heaviest: 12 jq, 8 stat,
3 readlink, 2 cat, and one each of sed, rm, mktemp, mkdir and an inner Bash
for the script extract. Those jq and stat calls are the existing lifecycle
and custody checks. The receipt-less exemption reads the same journal
again. The new presence test does not add an awk process. At 0.6 seconds
per executable, replaying the heaviest case on Windows would be about 19
seconds of starts before the work. The five shells took 97, 59, 41, 37 and
63 milliseconds. The class of 20 tests took 4.3 seconds of test wall time.
The bridge class of 8 tests took 1.7 seconds. Cases share one analyzer
build per project. The process limiter is the assembly's existing
ProcessSpawnLimit. No timeout changed. These are single observations.
