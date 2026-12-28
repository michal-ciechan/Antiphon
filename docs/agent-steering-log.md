# Agent steering log

Where the owner had to steer an agent away from what it did or recommended, why the agent chose that,
and the simpler direction the owner preferred. The purpose is to improve `AGENTS.md`, the bundled
prompts and agent briefs so the next agent starts where the owner already is. Each entry records:

- **Context**: the work in progress.
- **What the agent did or recommended.**
- **Why the agent picked it**: the reasoning at the time, stated honestly, including the instinct behind it.
- **What the owner preferred**: quoted where possible.
- **Principle**: the general rule behind the correction.
- **Candidate guidance**: wording that could go into `AGENTS.md`, a bundle or a brief.

Append new entries at the bottom, newest last. When a principle has been promoted into `AGENTS.md`, note it on
the entry rather than deleting it. A steer is recorded even when the owner picked a non-recommended option in a
multiple-choice question, since that choice is itself a steer.

## Summary: how the owner prefers things structured

Distilled from the entries below. These are the candidates for standing guidance.

1. **Build the end state; do not build bridges to the old one.** PowerShell is being retired in favour of
   compiled C#. A port is complete when the PowerShell is gone: no wrapper functions kept for call-site
   compatibility, no PowerShell loops orchestrating compiled pieces, no fallback paths for hosts without the
   compiled code, no second implementation kept in sync by a parity test.
2. **Prefer the simplest design that is correct, even if it changes behaviour or configuration.** A config
   change (switching a scheduled job from `powershell` to `pwsh`) beats a compatibility bridge (re-running
   under pwsh and marshalling results back). Standard toolchain defaults (`bin/` and `obj/`) beat a custom build
   layout plus the patches the custom layout then needs.
3. **When a fix compensates for something odd, remove the odd thing.** If a change needs an extra exclusion, a
   loader patch, a fixture that copies sources around or a bridge, ask what forced it and remove that cause
   instead of adding the compensation.
4. **Correct and fast beats byte-identical.** Outputs may change shape when the result is still correct. Prove
   correctness with tests, not with byte-for-byte parity against the code being replaced.
5. **Do not optimise for rare cases at the expense of simplicity.** A cost that only appears on a fresh clone,
   a cold machine or a legacy host is acceptable if the common path is simpler.
6. **Tests call the code in-process.** Tests do not launch `.ps1` scripts or child pwsh processes to reach logic
   that can be called directly. Entry points are invoked directly by their callers; the entry `.ps1` files go
   away rather than surviving as shims.
7. **Do routine maintenance without asking.** Re-recording digests, accepting output changes that follow from
   an agreed direction, and similar bookkeeping do not need sign-off. Ask only about genuine decisions.
8. **Do not argue against the stated direction on local cost/benefit grounds.** "Small remaining gain" or
   "adds risk" is not a reason to stop short of the direction the owner has set.
9. **"Update" means existing things.** When the thing to update does not exist, report that and stop. Do not
   offer to create new live state (jobs, schedules, registrations) as the default way to satisfy an update.

---

## 2026-11-05 - Re-record the land build-graph digest without asking

**Context:** A build-file change broke the land verification build-graph digest
(`C1385_RegistryMatchesNarrowGraph` / `unrecognized-build-graph`).

**What the agent did:** Treated the re-record as needing operator approval and asked first. Earlier commits had
labelled it "operator-approved", which made it look like a sign-off step.

**Why the agent picked it:** The digest guards what the land verification builds, so changing it looked like
weakening a safety check; the "operator-approved" wording reinforced that.

**What the owner preferred:** "Re record, always, no need to ask me".

**Principle:** Bookkeeping that follows mechanically from a change you were asked to make is part of that change.

**Candidate guidance:** "When a build-definition change (csproj, `Directory.Build.*`, `global.json`) breaks the land
build-graph digest, re-record it (`scripts/antiphon land-graph-land-refresh --base <batch-base>`, which re-runs `scripts/antiphon land-graph-audit --check`) and commit it
with the change. Do not ask. A bare `--update` outside that land path stays forbidden."

The 2026-11-05 wording named `scripts/audit-land-verification-graph.ps1 -Update`, then `-Check`. That script is gone. The current command is [land-graph refresh](orchestration-loop.md#land-graph-refresh) (CARD-1753).

---

## 2026-11-13 - No PowerShell 5.1 fallback for ported code

**Context:** Porting nightly PowerShell into the compiled core (`scripts/lib/Antiphon.Nightly`).

**What the agent did:** Kept the PowerShell bodies as a fallback for hosts where the core cannot load (Windows
PowerShell 5.1, a script copy without the project, no SDK).

**Why the agent picked it:** Some scheduled entry points ran under Windows PowerShell 5.1, and a fallback looked
like the safe way to keep them working without auditing every caller.

**What the owner preferred:** The core may replace the PowerShell bodies; the 5.1 fallback is dropped.

**Principle:** One implementation. A fallback is a second implementation that must be kept correct forever.

**Candidate guidance:** "Ported code keeps no PowerShell copy. Where something still runs where the core cannot
load, move that caller, don't keep a fallback."

---

## 2026-11-19 - Port to C#, don't tune PowerShell

**Context:** Speeding up nightly chunk timing; `New-NightlyDispatchSchedule` was slow.

**What the agent did:** Tuned `New-NightlyDispatchSchedule` in PowerShell and said that porting the rest "would add
risk for little gain".

**Why the agent picked it:** It weighed the local trade-off: the hot spot was fixed by tuning, the remaining port
looked like small marginal speed-up for a large diff and some regression risk, and a small diff felt like the
conservative, reviewable choice.

**What the owner preferred:** "Ultimately I want to move everything to c#".

**Principle:** The owner's direction (retire PowerShell) outranks local marginal-gain arguments. A PowerShell
speed-up that stops short of a port is a half step.

**Candidate guidance:** "When speeding up or changing script logic, port it to the compiled core instead of
optimising the PowerShell. Do not argue against a port on 'small remaining gain' or 'risk' grounds."

---

## 2026-11-19 - Correct and fast, not byte-identical; no cmdlet, no fallbacks, warm builds, don't ask

**Context:** `RcStoppedRunSeedTests` took about 90 s; investigating and optimising it.

**What the agent did:** Several things, all from the same instinct:
- kept ported outputs byte-identical to the PowerShell and `ConvertTo-Json` output, with differential checks;
- kept a `ConvertTo-Json` cmdlet path in the JSON writer;
- built the core cold for each source version (a new cache folder per source hash);
- kept PowerShell fallbacks for hosts without the core;
- asked before accepting changes that moved output.

**Why the agent picked it:** Byte parity made the port provably equivalent and easy to review. The cmdlet and the
fallbacks kept every legacy path working. A fresh folder per source hash was the simplest correct cache. Asking
before output changes avoided surprising downstream readers.

**What the owner preferred:** "Output doesn't need to be byte identical, just fast and correct. And drop the
cmdlet. Make sure we are always warm rebuilding. Don't have fall backs. Just accept any changes."

**Principle:** Correctness is proven by tests, not by parity with the old code. Keep one code path. Builds should be
incremental. Changes that follow from the agreed direction do not need approval.

**Candidate guidance:** "A port need not reproduce the old output byte for byte; it must be correct and tested.
Remove the old path (cmdlet, fallback) in the same change. Keep builds incremental. Accept output changes that
follow from the agreed direction without asking."

---

## 2026-11-19 - No PowerShell loops around compiled pieces

**Context:** Porting the stopped-run seed and dispatch code.

**What the agent did:** Ported the inner computations to C# but left the PowerShell loops that iterate over rows and
call the compiled pieces.

**Why the agent picked it:** Porting leaf functions first kept each step small and kept the PowerShell call sites
and tests unchanged; the loops looked like harmless glue.

**What the owner preferred:** "Make sure we are not using powershell for these loops. Just move it all into c# and
achieve the same result (even if output slightly different)." Then: "anywhere we have a script doing multiple thing
that should also be going into c#".

**Principle:** The unit of porting is the whole operation, including its loops and sequencing. PowerShell ends up
as a thin entry point at most.

**Candidate guidance:** "Port whole operations: loops, sequencing and multi-step script logic go into C#. Leaving
PowerShell to orchestrate compiled pieces is not a finished port."

---

## 2026-11-19 - One C# call, not a wrapper library

**Context:** `nightly-stopped-run-seed.ps1` after the first port pass.

**What the agent did:** Kept the PowerShell function names as thin wrappers over the C# methods (433 lines down to
80), so callers and tests kept calling the same functions.

**Why the agent picked it:** It avoided touching every call site and every test in the same change.

**What the owner preferred:** "nightly-stopped-run-seed.ps1 is down from 433 lines to 80, all wrappers. Can we just
move the whole thing to 1 c# call?" Then, for `nightly-failure-history.ps1`, which had been partly ported:
"Move this to c# as well".

**Principle:** Rewrite call sites to call the compiled code directly and delete the wrapper library. Wrappers are
compatibility layers, and compatibility layers are not wanted.

**Candidate guidance:** "After porting, rewrite callers to call the compiled code directly and delete the
PowerShell file. Don't keep wrapper functions for call-site compatibility; an AST-based rewrite of call sites is
the expected tool."

---

## 2026-11-19 - Switch the scheduled jobs to pwsh rather than build a bridge

**Context:** Moving `nightly-policy.ps1` into C#. The Windmill job `antiphon-release-candidates` ran
`release-cut.ps1` under Windows PowerShell 5.1, and `release-cut` ran `publish-release.ps1` in the same process,
so publishing would no longer load once the policy code was compiled-only.

**What the agent recommended:** "Bridge in code": `publish-release.ps1` and `promote-release.ps1` re-run themselves
under pwsh when started from 5.1 and hand their `-PassThru` result back as Clixml. This followed the existing
release-selection bridge.

**Why the agent picked it:** It kept the deployed Windmill job definitions unchanged, avoided an outward-facing
redeploy, and copied a pattern that already existed in the codebase.

**What the owner preferred:** "Switch jobs to pwsh": change both Windmill job definitions in `scripts/windmill` from
`powershell` to `pwsh`.

**Principle:** A one-word configuration change is simpler than a bridge with result marshalling. "It touches
deployment" is a reason to confirm, not a reason to build machinery around it. An existing bridge is not a
template to copy; it is a sign of the same problem.

**Candidate guidance:** "Prefer changing configuration (the shell a job starts, a flag, a path) over adding a
compatibility layer to keep old configuration working. If the change is outward-facing, ask, but recommend the
simple change."

---

## 2026-11-19 - The release authority's source digest in C#, not new PowerShell

**Context:** The release authority pins digests of the scripts it runs. With the policy code compiled, it also
needed a digest of the core's sources in place of `nightly-policy.ps1`.

**What the agent did:** Wrote a new PowerShell function (`Get-ReleaseAuthoritySourceTreeDigest`) in
`release-authority.ps1`, modelled on the source hashing `nightly-core.ps1` does for its build cache.

**Why the agent picked it:** The caller was PowerShell, the existing source hashing was PowerShell, and a small
function next to its caller looked natural.

**What the owner preferred:** "Move both to c#" (the authority's digest and the build-cache hashing).

**Principle:** New logic goes into C# even when its caller is still PowerShell. Don't add PowerShell while the
direction is to remove it.

**Candidate guidance:** "Write new logic in the compiled core, even for a PowerShell caller. Adding a PowerShell
function is the wrong direction unless it is a bootstrap step that must run before the core exists."

---

## 2026-11-19 - Port the libraries, don't patch how they load

**Context:** After the policy port, several PowerShell libraries (`nightly-coverage`, `test-selection`,
`release-gate`, `release-authority`) called the compiled policy code and had to load the core first.

**What the agent did:** Added `. nightly-core.ps1; $null = Test-NightlyCoreAvailable` to each library and to about
30 loaders, then removed the ones that turned out not to be needed.

**Why the agent picked it:** It was the smallest change that made each library self-sufficient and kept every
caller working.

**What the owner preferred:** "We should just move those to c#".

**Principle:** When a PowerShell library needs compiled code, that library is next to port. Patching its loading
keeps PowerShell alive and adds churn that will be thrown away.

**Candidate guidance:** "If a PowerShell library starts depending on ported code, port the library rather than
adjusting its loading."

---

## 2026-11-19 - No test launches a .ps1; entry points are called directly

**Context:** Porting the qualification timing code; its tests were PowerShell scripts (`test-*.ps1`) run by C#
tests through `ScriptHarness`, which starts pwsh child processes. The agent was rewriting those PowerShell test
scripts to use the new C# seams.

**What the agent did:** Kept the existing test shape: C# test classes launching `test-*.ps1` in pwsh, with the
PowerShell harness edited to drive the new compiled code.

**Why the agent picked it:** It followed the established test infrastructure and changed as little test
plumbing as possible.

**What the owner preferred:** "No test should be launching ps1." Then: "Or at most 1 test should call the ps1
scripts to make sure parameters are ok ... But where are they invoked from? Because at that point they should just
be invoked directly." Given the choice, the owner chose to delete the entry `.ps1` files entirely: every caller
(Windmill, `launch-rc`, script-to-script hops, skills) calls one compiled CLI directly.

**Principle:** Test compiled code in-process. Production callers invoke the compiled entry point directly; a
script that only forwards to it should not exist.

**Candidate guidance:** "Tests call the code under test in-process: no pwsh children, no `ScriptHarness`, no
`test-*.ps1`. When a slice is ported, move its script test cases into C# tests and delete them from the script.
Entry points are one compiled CLI; callers start it directly; entry `.ps1` files are deleted, not kept as shims."

---

## 2026-11-20 - Standard bin/ and obj/, not an artifacts path

**Context:** The test project started referencing the core project directly. The on-demand core build in
`nightly-core.ps1` used `--artifacts-path` with a shared work folder under `%TEMP%`, so a test build's `obj/` (with
generated `.cs` files) beside the sources would have been compiled into the core.

**What the agent did:** Added an explicit `bin/**;obj/**` exclusion to the core's `.csproj`, then proposed moving
it into `Directory.Build.props` repo-wide. When asked why an artifacts path was used at all, it proposed dropping
`--artifacts-path` but keeping a custom output folder (`-o out-<hash>`).

**Why the agent picked it:** The artifacts path was the agent's own earlier design for "always warm rebuilding":
one warm intermediate folder shared across all checkouts and source versions, kept out of the source tree. When
that layout caused the stray-`obj/` problem, the agent patched the symptom rather than questioning the layout.

**What the owner preferred:** "Shouldn't these always be excluded? By default in a csproj. Why do we still build to
an artifacts path? The shared folder should just be standard bin and obj."

**Principle:** Use toolchain defaults. A custom layout that needs compensating patches is the problem; remove the
layout.

**Candidate guidance:** "Build projects the standard way (`bin/` and `obj/` beside the project). Don't introduce
artifacts paths, shared intermediate folders or custom output layouts. If a default seems to need overriding,
first ask what non-default choice created the need."

---

## 2026-11-20 - Don't optimise for fresh clones

**Context:** The cost of building the core in each checkout's own `bin/` and `obj/`: the first build in a fresh
clone or worktree is cold (about 10 to 20 s).

**What the agent did:** Raised the per-checkout cold build as a trade-off against the simpler design.

**Why the agent picked it:** The shared work folder had made even a new clone warm, so losing that looked like a
regression worth flagging.

**What the owner preferred:** "Fresh clones should be rare." (The nightly runner reuses one persistent checkout
and clones only when it is missing.)

**Principle:** Optimise the common path. A cost that only appears in a rare case does not justify extra machinery.

**Candidate guidance:** "Don't add machinery to speed up rare cases (fresh clones, cold machines, first runs).
Mention the cost if it is real, but recommend the simpler design."

---

## 2026-11-20 - Nothing registered to update: leave Windmill alone

**Context:** The owner asked to "update windmill jobs and push". The nightly-tests and release-candidates
definitions in `scripts/windmill/` had switched from `powershell` to `pwsh`. The live workspace had none of the
three release-gate jobs registered (nightly tests, readiness, release candidates).

**What the agent recommended:** Register the nightly-tests and readiness jobs with their schedules disabled,
through the repository's registration rules, leaving release candidates unregistered.

**Why the agent picked it:** It read "update the jobs" as "make the live jobs match the repository", and
registering-disabled looked like the safe way to get there: nothing would run until a schedule was enabled.

**What the owner preferred:** "Leave Windmill alone."

**Principle:** An instruction to update existing state does not extend to creating it. When the target is
missing, the finding is the answer; creating new live state is a separate decision the owner makes unprompted.

**Candidate guidance:** "If asked to update something that does not exist (a deployed job, a registration, a
remote resource), say so and stop. Do not recommend creating it; list it as an option only if asked."

---

## 2026-11-20 - Move the 5.1-reachable credit checks too; run the entry scripts on pwsh

**Context:** Porting `release-gate.ps1` to C#. The credit verdict (D-2), the candidate-ref check (D-3), the
full-sha check, the candidate root and state paths and UTC conversion are called by `nightly-run-impl.ps1` and
`release-cut.ps1`. The core loader's notes (`nightly-core.ps1`, `nightly-common.ps1`) name those two scripts as
Windows PowerShell 5.1 hosts.

**What the agent did:** Moved the tag, allocation and remote-ref readers to C#, and reported that cluster as "kept
in PowerShell on purpose" because 5.1 cannot load the core.

**Why the agent picked it:** The 2026-11-13 rule keeps a PowerShell path for what a 5.1 process still runs, and
the loader comment listed `nightly-run.ps1` and `release-cut.ps1` as such processes.

**What the owner preferred:** "Let's move those intocpowershell as wl", read as: move them into C# as well, and run
`nightly-run.ps1` and `release-cut.ps1` under pwsh. Every real launcher already starts them with pwsh: both
Windmill jobs since the 2026-11-19 switch, `scripts/qualification/launch-rc.ps1` and the documented commands.

**Principle:** A carve-out kept for a legacy host is a bridge. When the launchers have already moved, the
carve-out is stale. Check what actually launches a script before preserving a path for a host it no longer
runs on.

**Candidate guidance:** "Before keeping code in PowerShell for a Windows PowerShell 5.1 host, check every launcher.
If they all use pwsh, port the code and make the entry script load and require the core."

---

## 2026-11-20 - Ported code is plain C# tested in C#, not C# called from test scripts

**What the agent did:** It ported `rc-forced-full.ps1`, the release manifest and publication gate, and
`rc-ledger.ps1` to C# written against PowerShell's object types (`PSObject`, `LanguagePrimitives`). It kept their
tests as `test-*.ps1` scripts launched by `ScriptHarness`, and edited those scripts to unwrap the "Exception
calling..." text that C# exceptions carry inside pwsh. It also left `rc-ledger-stamp-duration.ps1` as a ps1 entry
script, and began rewriting `test-rc-boundary.ps1` the same way.

**Why the agent picked it:** The test scripts already held the cases and the PowerShell-to-C# differential checks,
so redirecting their calls looked like the shortest path to a green run.

**What the owner preferred:** "Why is PowerShell still a reference? Shouldn't these be C# by now?" This repeats the
2026-11-19 rule (no test launches a ps1; ported slices move their cases into in-process C# tests and delete the
script cases) and the 2026-11-20 choice of plain C# types.

**Principle:** A port is not done while PowerShell is still its caller or its test. Moving the logic but keeping
pwsh as the harness preserves the layer the port exists to remove.

**Candidate guidance:** "When a slice is ported, write it in plain C# types, move its test cases into C# tests that
call it in-process, make its entry script a CLI subcommand, and delete the ps1 files in the same change."

---

## 2026-11-21 - Readers trust one canonical key spelling; a misspelled key is the writer's bug

**What the agent did:** It recommended enforcing review advisories A-1 and A-3 in the compiled rc shadow sample:
rejecting result rows with a case variant of a known key (`"outcome":"passed"` beside `"Outcome":"failed"`) or
a near-miss key (a BOM-prefixed or trailing-space `provenanceFailure`), and editing those rows of the recorded
golden corpus to the strict outcome.

**Why the agent picked it:** The advisories called these fail-open holes, and the 2026-11-20 operator direction
said strict types should remove that class of hole.

**What the owner preferred:** "We should not be worrying about having a key with some random character that is a
different key outright. So it's the fault of the writer. Same with lowercase and uppercase. We should agree on
one, and if something writes to the other one, that's not our problem, that is the writer's problem."

**Principle:** Each record has one agreed key spelling. A reader matches that spelling exactly and does not police
other spellings: a key with different case or an extra character is a different key, and producing it is a bug in
the writer. Defensive code for malformed writers adds cost without making the reader more correct.

**Candidate guidance:** "Do not add case-variant, BOM or near-miss key detection to readers of our own records.
Read the one canonical key exactly; fix the writer if it writes anything else."

---

## 2026-11-22 - Beyond the nightly: every .ps1, functions and top level, one C# library

**Context:** W2-nightly was nearly done (S27 verified). The agent's plan ended there: S28 (typed core APIs), then
the owner-gated live-lane slices.

**What the agent did:** It treated the W2-nightly plan's slice list as the scope, and saw the remaining W2-rc
PowerShell as the libraries' last callers rather than as work to do.

**What the owner preferred:** "get rid of more .ps1, what is left, make a note, then carry on removing 1 by 1,
migrating to c#. Function calls, as well as top level, so hopefully we will just call the csharplib once, and maybe
even in future as part of sessionrunner / remote host etc."

**Principle:** The goal is the whole repository's PowerShell, not one pipeline. That covers both the entry scripts
and the library functions behind them. A command should be callable in-process (behind a host seam) so that
SessionRunner or a remote host can run it without starting a process.

**Candidate guidance:** "Keep an inventory of what PowerShell is left (docs/superpowers/plans/
2026-11-22-remaining-ps1-to-csharp.md) and work through it one script at a time, leaves first. Write each command
as a class with typed options and a Run(options, host) entry. No Console, Environment.Exit or ambient environment
variables inside the command."

---

## 2026-11-24 - Receipt validator budget: a longer limit, not a startup warm-up

**Context:** Unit 20 made `scripts/validate-checkpoint-receipt.ps1` a launcher of the checkpoint tool's validate verb.
The server's `CheckpointReceipts:ValidatorScript` setting names that script. Its first call after the tool's sources
change builds the CLI and the tool: 19 s cold and 2.4 s warm on the laptop. That build has to fit inside the
validator's 30 s budget. A kill at 30 s would end the build every time.

**What the agent recommended:** A background warm-up at server start: one launcher call with a long budget. Receipt
checks would keep 30 s and normally meet a built tool.

**Why the agent picked it:** It left the land path's 30 s bound untouched and took the build cost off the request
path.

**What the owner preferred:** "Longer limit for the launcher". The `.ps1` form gets minutes (5), and a built DLL keeps
30 s.

**Principle (the agent's reading):** Change the one number at the point of failure rather than add a moving part.
One slow call after a tool change is acceptable. A new process at server start is one more thing to own.

**Candidate guidance:** "When a launcher's first call may build, size the caller's timeout for that build instead of
adding warm-up machinery."

---

## 2026-11-26 - One porting agent at a time

**Context:** The `.ps1`-to-C# units run as background agents in their own worktrees. The integrator checks and pushes
each one in `wip/next`. All of them share one machine-wide build and test lock on the laptop.

**What the agent did:** It ran two unit agents at once: unit 51 in `antiphon-wt-a` and unit 54 in `antiphon-wt-d`.
Unit 53's integration check was running at the same time.

**Why the agent picked it:** The two units touched separate files. Running them side by side looked like more
throughput, with the lock keeping their builds apart.

**What the owner preferred:** "Just keep 1 running in parallel". Only one unit agent runs beside the integrator. The
next unit starts once the running one has finished and been integrated.

**Principle (the agent's reading):** On one laptop, the lock serialises the builds and tests anyway. A second agent
mostly waits, and it also adds memory pressure and wall-clock time to the check that gates the push.

**Candidate guidance:** "Run one background unit agent at a time; queue the next unit behind the integration of the
current one."

---

## 2026-11-26 - One-off scripts stay PowerShell: no port, no deletion

**Context:** Slice D of the `.ps1`-to-C# plan reached the CARD-1407 Postgres cutover. The scripts were
`scripts/cutover-postgres-server2.ps1` (1265 lines), its driver `scripts/test-cutover-postgres-server2.ps1`
(2314 lines) and the CARD-1408 post-cutover monitor. The cutover ran on 2026-11-18. The desktop database it would
roll back to was torn down on 2026-11-24 (`docs/investigations/2026-11-24-desktop-postgres-teardown.md`).

**What the agent recommended:** First, port the cutover to a behaviourally identical `cutover-postgres-server2`
command. That meant every phase, hold and rollback step, with every driver case moved to C# tests. After the owner
said "Postgres is running in docker in server2 already FWIW", the agent switched to deleting the three scripts with a
dated restore note.

**Why the agent picked it:** Every earlier unit either ported a script or deleted one that nothing started. A
finished migration fitted neither, and the plan's goal was fewer `.ps1` files.

**What the owner preferred:** "And one off scripts are fine to keep in ps1". One-off tools stay as PowerShell, neither
ported nor deleted. The tests that started them go, so no test launches a `.ps1`. The launchers they start by path
stay with them.

**Principle (the agent's reading):** The port is for code that keeps running: recurring jobs, libraries and the CLI.
A one-off is reference material. Porting it buys nothing, and deleting it loses the reference.

**Candidate guidance:** "Before scoping a port, read the card's latest status. Classify finished one-offs (migrations,
cutovers, card host proofs) as kept PowerShell and spend the port on what still runs."

---

## 2026-11-26 - Normal operations first

**Context:** After unit 54 the remaining work was ordered by the plan's groups. W8's deploy paths came next, then the
W10 server2 harnesses, then the W1 libraries they load. The order followed the plan's slices, not how often a script runs.

**What the agent did:** It kept working through W8 in slice order (snapshot, server2 deploy, cutover). Next it planned
to triage the W10 card host proofs.

**Why the agent picked it:** The owner had opened W8 slice by slice. The plan's "What is left" table listed W8, then
W10, then W1, as the groups still holding PowerShell.

**What the owner preferred:** "We should be looking at scripts which are run during normal operations
(debug,code,work,interact,review,test,merge,land,cleanup,etc)". The next work is whatever still routes normal
operations through PowerShell:
- the agent build and test instructions, which run `build-slot.ps1` and `run-checkpoint.ps1` through pwsh;
- the land path's receipt validator;
- the AppHost, SessionRunner and watchdog Scheduled Tasks.
Deploy tooling and one-offs come after these.

**Principle (the agent's reading):** Rank the remaining PowerShell by how often normal work runs it, not by the
plan's grouping. A thin launcher still costs a pwsh start on every call. The callers that run it constantly should
call the C# directly.

**Candidate guidance:** "Order the port by run frequency in normal operations; move the callers (bundle, skills,
server settings, Scheduled Tasks) onto the CLI before porting rarely run tooling."

---

## 2026-11-26 - S21: re-key the live lane to the C# sources; receipts per Claude version

**Context:** W2's slice S21 (`docs/superpowers/plans/2026-11-21-w2-nightly-port-slices.md`) ports the live lane's
outcome and run to C#. That moves the protected-input pin into C# and deletes the lane's PowerShell. The lane's
fingerprint covers its `contractFiles` (`tests/live-lane-inputs.json`), which name those `.ps1` files. Re-keying them
to the C# sources moves the fingerprint and resets the paid live-lane receipts.

**What the agent recommended:** Keep deferring S21. The live lane is opt-in and paid, not part of normal operations,
and the reset would buy nothing day to day.

**Why the agent picked it:** The owner had just ordered the work by normal operations first. A receipt reset means a
paid run before the lane has a valid receipt again.

**What the owner preferred:** "I am fine with moving digests to be based on new files etc, go for it? There should
also be a way to say digest vs what versions of Claude it was tested against so we can verify multiple version of
Claude". S21 goes ahead and its contract files point at the C# sources. When the receipt and status code moves to C#
(S22), the Claude CLI version becomes its own axis next to the code digest. Each receipt records the version it ran
against, the status shows which versions passed for a digest, and a policy can require more than one version.

The owner then added: "the source files for this digest should all be in an isolated project dedicated to running
real Claude". The live-lane C# lives in its own self-contained project with no reference to the frequently changing
nightly or CLI code. The lane's contract files are that project and its build inputs, so the digest moves only when
the live-lane code does.

**Principle (the agent's reading):** Moving a digest onto new sources is cheap when the owner accepts the reset. What
a receipt proves should separate "this code" from "this Claude", so one code digest can carry evidence for several
Claude versions.

**Candidate guidance:** "Key evidence by every independent axis it depends on (code digest, tool version), not one
opaque fingerprint, so the evidence can be checked per axis."

---

## 2026-11-27 - Stop the PowerShell port after the current unit

**Context:** Units 63-67 had landed and unit 68 (the last live W10 server2 harness files) was running. The plan's
remaining `.ps1` files were thin launchers kept for outside registrations, owner-kept one-offs and finished card
fixtures. The agent was planning more units after 68 (the `test-client.ps1` launcher, then the launchers that wait
on owner events).

**What the agent did:** It kept queuing one porting unit after another, each scoped from the plan's "What is left"
table, and was preparing the next brief while integrating the previous unit.

**Why the agent picked it:** The standing goal said to carry on removing `.ps1` files one by one, and every unit so
far had found more to move.

**What the owner preferred:** "Continue, after current set maybe let's stop with powershell". Finish and land unit 68,
then stop: no new porting units. What is left stays PowerShell, as recorded in the plan.

**Principle (the agent's reading):** A migration has a point of diminishing returns. Once the live paths call the C#
and what remains is launchers for outside registrations and kept one-offs, further units cost more than they buy.

**Candidate guidance:** "When the remaining items of a migration are only kept launchers, one-offs or work gated on
owner events, report the end state and ask whether to stop instead of scoping another unit."

## 2026-11-28 - Stop testing old migrations one by one

**Context:** After the slow-chunk work, the owner asked why 47 test call sites build a database by running every
migration from an empty one. They are data-migration tests: each seeds rows in an older schema and runs one
migration over them.

**What the agent did:** It recommended keeping every such test and making it cheaper: build each historical starting
point once per process as a Postgres template and clone it, and bake the common one into the test image. It offered
moving tests for frozen migrations to a separate lane, or retiring them, only as an owner decision.

**What the owner preferred:** "Let's put migration tests into their own lane ... own process ... or own project. And
we don't need to test old migrations ... only test the last 5 migrations or so, and the last week's worth ...
verify once that it's a no-op ... and then once from a clean database ... But we don't need to run each individual
separate migration and verify them."

**Principle (the agent's reading):** A migration that every database has already applied never runs again, so a
per-migration data test for it re-proves history at a cost on every run. The useful checks are the recent
migrations that may still run somewhere, a clean install from empty, and that re-running is a no-op.

**Candidate guidance:** "When a test re-verifies something that can no longer change in any real environment (an
applied, frozen migration), propose retiring it behind a whole-history check rather than making it cheaper."

---
## 2026-11-28 - A recorded baseline is trusted

**Context:** The plan to collapse the server's migrations into one baseline adds a startup check on the migration
history: all of the old migrations or none.

**What the agent did:** Its startup table refused a database that had the baseline recorded but was missing some old
migration rows, reading that as an edited history.

**What the owner preferred:** "Baseline recorded, but some old migrations missing. I think that should be okay to
start. If we record the baseline, that means we were happy, and we should move on as if baseline onwards."

**Principle (the agent's reading):** The baseline row is the checkpoint. The legacy chain is checked once, when the
baseline is recorded; after that only the baseline and later migrations matter, and re-checking history that has
already been accepted adds a failure mode without protecting anything.

**Candidate guidance:** "Once a one-time check has passed and left a durable marker, trust the marker; do not
re-validate the inputs it summarised on every start."

---
## 2026-11-29 - Line endings: go with libgit2

**Context:** In-process git reads (libgit2) answer a working-tree status only where libgit2 and the git child
would read the same config, key by key (`GitStatusConfigAgreement`).

**What the agent did:** It counted `core.autocrlf` as a disagreement whenever the runner's isolated git child
(system config dropped) and libgit2 (which reads Git for Windows' system `core.autocrlf=true`) differed. On
Windows every status fell back to the git child, and the agent reported this as an open note rather than
choosing.

**Why the agent picked it:** Strict agreement is the safe default; a different line-ending setting can in
principle change a status verdict, so the check refused rather than guess which side was right.

**What the owner preferred:** "We should be picking the autocrlf or happy to just go with whatever libgit2 does."

**Principle (the agent's reading):** The child drops the system file for isolation, not to change line endings,
and the slots were checked out under the system setting libgit2 reads. Where the child sets no value of its own,
libgit2's view is the right one; only a value the child sets itself has to agree.

**Candidate guidance:** "When a safety check disagrees only because one side left a setting unset, pick the
value that matches how the data was produced instead of refusing; do not leave the choice as an open note."

---
## 2026-12-01 - Semantic versions with a date-only MINOR; one-time conversions end at a major

**Context:** Releases were tagged `vYYYY.MM.DD.N[-rc.K]` (CalVer: the date in three parts plus a daily
sequence). The server still carries one-time data conversions such as `AgentTuiSecretMigrator`, which runs on
every start because it needs the app's DataProtection keys and so cannot be an EF migration.

**What the agent did:** It kept the date-shaped tag and treated in-process conversions as permanent startup code,
with no rule for when one may be deleted.

**Why the agent picked it:** The tag format and its allocator were settled (CARD-1339), and a conversion that is
a no-op on an already-converted database looked harmless to keep.

**What the owner preferred:** Releases move to semantic versioning `MAJOR.MINOR.PATCH` where only one part is a
date: MINOR is the UTC cut date as `yyyyMMdd`, PATCH is an incrementing counter (today's daily N), and MAJOR is
bumped only occasionally, on demand, for breaking changes. Upgrading to a new major requires running the last
release of the previous major first; one-time data conversions are dropped at majors.

**Principle (the agent's reading):** A version should say which upgrade path it needs. A major is the point
where history is cut: the previous major's last release applies every conversion it still carries, its release
notes name that minimum, and the new major deletes the conversions instead of carrying them forever.

**Candidate guidance:** "A one-time data conversion that cannot be a migration is scheduled for removal at the
next major (docs/release-gates.md, Major versions and upgrades); do not keep it indefinitely and do not delete it
before that major."

---
## 2026-12-01 - PATCH from 0; the major lives in a file read at the candidate SHA

**Context:** The first semantic-version change kept the old daily sequence's start at 1 and held the major in a
C# constant (`ReleaseGateTags.CurrentMajor`), and asked the owner whether either should change.

**What the agent did:** It numbered PATCH from 1 so the allocator stayed unchanged, and put MAJOR in code so a bump
was a reviewed code change.

**Why the agent picked it:** Both kept the diff small and reused the settled CARD-1339 allocation rules.

**What the owner preferred:** PATCH starts at 0 ("0 (or missing)"; SemVer needs three parts, so `.0`), and the major
moves into a checked-in file, `version.json`, read by the release cut at the candidate SHA and failing closed when
missing or malformed.

**Principle (the agent's reading):** Follow the convention of the format being adopted (SemVer counts from 0), and
keep release data that an operator bumps out of compiled code, read from the commit being released so the tag
describes that commit.

**Candidate guidance:** "When adopting a standard format, follow its conventions even where the old scheme differed;
put operator-bumped release data in a checked-in file read at the released commit, with no default."

---
## 2026-12-01 - The app-wide key ring gets generic names; the old keys stay as a merging alias

**Context:** The ASP.NET DataProtection key ring that encrypts the global API keys and the agent TUI profile
secrets was still named for the TUI (`AgentTuiDataProtectionSetup`, `AgentTuiKeyRingStatus`,
`AgentTui:KeyRingPath`, `AgentTui:KeyProtection:*`), because TUI profile secrets used it first.

**What the agent did or recommended:** Nothing had been proposed; the names had been left as they were. The repo's
standing rule ("one canonical key spelling", 2026-11-21) is that readers match configuration keys exactly, with no
fallback spellings.

**Why the agent picked it:** Renaming configuration keys breaks deployed machines whose env files the repo does not
own, and the exact-key rule argued against reading two spellings.

**What the owner preferred:** "Rename the key ring to generic names, with backwards support of the old keys merging
into the new." The settings moved to `DataProtection:KeyRingPath` and `DataProtection:KeyProtection:*`, the types to
`DataProtectionKeyRing*`. The old keys are a documented, deprecated alias read in one place
(`DataProtectionSettingsBinder`): the new key wins, an old key alone is used with a startup warning, and different
values in both refuse the key ring instead of guessing. The alias is listed in docs/release-gates.md, "Removed in
the next major". The DataProtection application name (`Antiphon.AgentTui`) did not change, because it is part of
every ciphertext's purpose.

**Principle (the agent's reading):** Names follow what a thing is now, not who used it first. An operator-requested
rename may keep the old key as an explicit, logged, time-limited alias with a fail-closed conflict rule; that is not
the near-miss key matching the canonical-key rule forbids, which stays in force for everything else.

**Candidate guidance:** "When a shared component outgrows its first user's name, rename it. For a renamed
configuration key, read the old key only as a deprecated alias in one place: new wins, old-only warns, conflicting
values fail closed, removal scheduled for the next major."

---
## 2026-12-01 - CARD-1729: skip Phase 8, go to Phase 9

**Context:** CARD-1729 had finished phases 5 to 7 (Integrations, Runners and Tui, Git). The plan's next step was Phase 8:
carve server/Application into its own project.

**What the agent did:** It was lined up to take the phases in order, so Phase 8 came next.

**What the owner preferred:** Skip Phase 8. Application stays in the server project, to be revisited with Phase 10. Go
straight to Phase 9: repository and unit-of-work ports in Core, implemented by Persistence, so Application services and
their tests stop needing EF and Postgres.

**Principle (the agent's reading):** Order the phases by what they buy. Moving Application into its own project only
changes where code compiles; taking the database out of Application removes Postgres from thousands of tests. The
project move is cheaper and safer once the database edge is gone.

**Candidate guidance:** "When a plan's phases are independent, do the one with the measurable payoff first and leave
pure restructuring until it is either needed or cheaper."

---

## 2026-12-03 - Push master a couple of times a day; then a quick first-cut pass over GitHub issues

**Context:** CARD-1729 Phase 9 was running as one Codex batch at a time. Each verified batch was pushed straight to
master, roughly once an hour.

**What the agent did:** It pushed every verified batch on its own, then sent the next brief.

**What the owner preferred:** Push only a couple of times a day. Verified work stacks on a local branch between
pushes. After Phase 9 batch 17, pause Phase 9 and work through the `status:backlog` GitHub issues from the lowest
number up (someone else is going from the top down). Mark each issue `status:in-progress` before picking it up, and
`status:review` only once its commit is pushed to origin/master. Aim for working functionality quickly, without full review or wide
test runs. Use one worktree, one issue after another. Push everything together after 3-4 issues, when the backlog is
empty, or after 6-8 hours, and keep rebasing in between. EF migrations are fine for issues if each one has a test
proving it works; the migrations can be re-squashed later.

**Principle (the agent's reading):** Every push to master makes other agents rebase and rebuild, so batch pushes.
Getting a first cut of many features working is worth more right now than polishing one.

**Candidate guidance:** "Batch master pushes; claim shared work visibly before starting it; first cut fast, review
later."

---

## 2026-12-06 - Land shared branches quickly; the rc run finds the failures

**Context:** The agent was landing `card-1729-p9` (88 commits from another agent's Phase 9 batches) on master. Its first
full impact check took over an hour and found real failures, which it fixed. By then master and the branch had both
moved, so it rebased and started a second impact check of the changed parts.

**What the agent did:** It ran the wide impact selection before every landing attempt and planned to push only once
every failure was explained.

**What the owner preferred:** "Make it land quicker, and then let main rc run find issues." Land with fetch, rebase,
build and push; the main rc run on master reports what broke.

**Principle (the agent's reading):** A pre-land check that takes longer than the branch stays still never ends, and it
duplicates what the rc run already does on master. The rc run is the safety net, so landing should be cheap and
frequent.

**Candidate guidance:** "Land shared branches fast (rebase, build, push) and fix what the rc run reports; don't hold a
landing for a full pre-land run."

The same day the owner also moved code changes from Codex (local session runner) back to Opus subagents in the
operator's own session ("Make the code changes in local opus rather than in codex").

---

## 2026-12-08 - Layer re-merge: self-learning by default; justify in the PR and commit instead of gating on size

**Context:** GitHub #68 follow-up. The agent re-merge of a layer bundle whose upstream moved had a gate: no conflict,
confidence at least `Review:Layers:MergeMinConfidence`, at most `Review:Layers:MergeMaxDiffLines` changed lines (default
40) and no guarded part touched; anything else waited for a person.

**What the agent did:** It defaulted the diff-size limit to 40 lines, one instance-wide value, so a confident, guard-clean
but larger merge waited for a person.

**Why the agent picked it:** A size cap felt like a cheap safety net for an unattended merge of review configuration: a
small diff is easy to trust, a big one "should" get a look.

**What the owner preferred:** "I want the system to be self learning by default, without human intervention, just want
the PR / commit reasoning to have enough info in it to justify in future. Default it to unlimited, but keep as setting,
again overridable per layer."

**What changed:** `MergeMaxDiffLines` defaults to 0 (no limit) and stays a setting. `MergeMaxDiffLines` and
`MergeMinConfidence` are overridable per layer (a bundle entry's settings or its `layer.yaml` `merge:`; the narrowest
layer that sets one wins, validated at startup and when `layer.yaml` is read). The re-merge draft, pull request body,
pull request commits, the merge commit in the bundle repo and the audit row carry the full justification: upstream range
and commit messages, per-item drift state and rationale, chain, model and prompt version, confidence and bar, changed
lines and limit (and which layer set them), guards checked and touched, eval evidence, and the rule or person that
approved it.

**Principle (the agent's reading):** For self-maintaining configuration, prefer recording why over stopping to ask. A
change that passes the real guards (no conflict, confidence, guards untouched) should go through, and its commit should
carry enough reasoning that a later reader can judge it without the system. Size alone is not a reason to involve a person.

**Candidate guidance:** "Agent-made changes default to autonomous when the substantive gates pass; put the full
justification in the PR and commit. Keep extra brakes (size limits and the like) as settings that are off by default and
overridable per layer."

---

## 2026-12-08 - Learn loop: self-learning by default (scheduled pass, A/B and auto-merge on), justified in the PR and commit

**Context:** GitHub #204 follow-up. The learn loop (#190 signals, #191 proposals, #192 A/B gate, #204 safe enablement) shipped
with everything off: `Review:Learn:IntervalMinutes` 0, `Eval:Enabled` false, `Eval:BeforePullRequest` false and, as #204's "safe
enablement", `Eval:AutoMerge` false "as an explicit opt-in", so a passing A/B still waited for a person.

**What the agent did:** It made every step of the loop opt-in and documented a "Minimum safe setup" whose third step was "No merge
without a person: leave `AutoMerge` at `false`".

**Why the agent picked it:** Review configuration changed by a model without a person felt like the riskiest step, so it defaulted
the brake on and asked operators to opt out of it; the A/B and its guards were treated as evidence for a person rather than as the
decision itself.

**What the owner preferred:** "I want the system to be self learning by default, without human intervention, just want the PR /
commit reasoning to have enough info in it to justify in future." Asked whether the learn-loop defaults should change too, the owner
chose: fully on by default (scheduled pass on, A/B on, auto-merge when the A/B shows no regression); guarded and `requiresHuman`
checks still go to a person; full reasoning in the PRs; everything still switchable per instance, layer and repo. This reverses
#204's "AutoMerge off by default" on purpose.

**What changed:** Defaults: `IntervalMinutes` 60, `Eval:Enabled`, `Eval:BeforePullRequest` and `Eval:AutoMerge` true. The guards stay
(locked and `requiresHuman` checks, regressions, low classifier confidence, the per-proposal and per-day cost caps). Every switch is
overridable per layer (`Review:Layers:Org` / `Teams:<team>`: `LearnEval`, `LearnAutoMerge`, `LearnBeforePullRequest`,
`LearnOpenPullRequests`) and per repo (`Review:Learn:RepoTargets`: `EvalEnabled`, `AutoMerge`, `BeforePullRequest`,
`OpenPullRequests`). A missing prerequisite (no `Review:Layers`, no eval suites or golden suite, no code host that opens pull
requests) skips the scheduled pass with one log line instead of failing. The learn pull request body and the merge commit start
with a summary line and carry the source threads with the quoted replies, the classifier's answers, the kind and rationale, the
layer and scope, the patch, the A/B table, the cost, and the rule that auto-merged it (`learn-ab-pass`) or why a person was needed.
getting-started's "Minimum safe setup" became "Defaults and how to turn it off".

**Principle (the agent's reading):** The same as the #68 re-merge steer the same day: a self-maintaining loop should act on its own
evidence when its real guards pass, and record why, rather than stop for a person by default. Brakes are settings, not defaults.

**Candidate guidance:** "When a feature can change its own configuration from evidence (A/B, guards, confidence), ship it on by
default with the substantive guards on, every switch overridable per instance, layer and repo, a missing prerequisite as a logged
skip rather than a failure, and the full justification in the PR body and merge commit."

---

## 2026-12-08 - Reviewer cache affinity defaults to `pack`

**Context:** GitHub #162 follow-up. `Review:Reviewers:CacheAffinity` shipped with `off` as the default, on the reasoning that the
key only helps once a gateway is set up to route on it.

**What the owner preferred:** "Yeah change default to pack, if it causes issues will change in future."

**What changed:** The default is `pack`: every reviewer call sends `x-session-affinity: pack-<first 16 hex of the SHA-256 of the
shared prefix>` (a request header on the `api` transport, an `ANTHROPIC_CUSTOM_HEADERS` line for the `claude-code` CLI profile). A
blank value also means `pack`. A gateway that ignores the header is unaffected; `off` sends nothing. The setting's doc comment, the
validator message and getting-started were updated, and the tests now prove the default sends the pack hash on both transports.

**Principle (the agent's reading):** A header that is harmless when ignored and useful when routed on should be on by default.

---
## 2026-12-09/10 - Who writes the code, and when the tests run

**Steers, in order:**
1. "For all work use grok, including checking, fixing and others." The agent had been coding issues itself; all implementation,
   checking and fixing moved to Grok through the standalone runner, with the agent orchestrating, reviewing and landing.
2. "Can we do all the code using grok first? And then run batches of tests... warm building just what changed, commit and move
   on." The agent had been building and testing each Phase 9 class before the next. Now each class is ported with an incremental
   server build only and committed; the test project is built and the tests run in batches once the code is done.
3. "After current task, can we pick up GitHub issues locally, and GitHub issues take priority", then "or not even subagent, just
   directly in our context." Issues now come before Phase 9 and the agent codes them itself in its own session; Grok keeps the
   Phase 9 port.

**Principle (the agent's reading):** Keep the slow, mechanical port moving in the background with as few full builds as possible,
and handle the owner's live requests directly, where the owner can watch them.

### 2026-12-12 - Grok narrowed to test work

After Grok had ported most of the Phase 9 services, the owner said: "work on GitHub issues locally using opus, and only use grok
for test improvements/speed improvements in tests etc." Issues stay with the agent in its own session. Grok no longer gets
production-code ports; its work is test improvements, such as faster or less flaky tests and test-host fixes. The dispatcher port
turn that was already in flight was allowed to finish, because the owner had asked for that turn to complete.

**Principle (the agent's reading):** Production code goes through the agent the owner is watching; the background agent works where
a mistake costs a test run, not a release.

### 2026-12-14 - Restart work the memory reaper killed

While landing Phase 9, Claude Code's low-memory reaper killed the background build of the test projects. Following the standing rule
(do not restart a reaped command unless asked), the agent stopped and asked. The owner set the session goal "keep restarting until
you finish". For this landing, the agent restarts builds and test runs the reaper kills. It also keeps the session active (foreground
commands under the 10-minute cap) where it can, so the reaper does not take an idle session's background shell.

**Principle (the agent's reading):** When a task has been authorized end to end, an environmental interruption is something to
recover from, not a decision point to hand back.

---
## 2026-12-14 - Untested herdr: refuse, warn or override; and watch upstream daily

**Context:** GitHub #250. The agent shipped a protocol range with a yes/no flag, `AllowUntestedProtocol`, defaulting to false. The
real contract run had found that herdr 0.9.5 hides nested pane processes on Windows, and the agent's reasoning was that an untested
protocol should stay opt-in, with a single warning once it was allowed.

**What the owner preferred:** "Allow overriding the check or trying anyway and logging warnings. Also add an issue where we should
be checking daily for changes to herdr to see if any breaks in api etc."

**What changed:**
- The flag became `SessionRunner:Herdr:UntestedProtocol` with three values: `Refuse` (the default), `Warn` and `Allow`.
  - `Warn` tries the protocol and logs a warning on every connect. It also warns once per pane when `pane.process_info` lists one
    process or fewer.
  - `Allow` overrides the check and logs one information line per herdr version.
- The refusal names both modes. The too-old refusal says to lower `MinProtocol` to try an older herdr.
- GitHub #255 asks for a daily upstream check: releases, API-surface commits, a sandboxed contract run and a report.

**Principle (the agent's reading):** A safety check on an outside dependency should offer a way past it. The operator chooses
between "try it and tell me" and "I've checked it", and the agent's job is to make the risk visible, not to make the only choice
"no". Knowing about upstream changes early is worth automating.

### 2026-12-14 - The herdr watch is maintainer tooling, not a product job

For GitHub #255, the agent recommended a built-in Hangfire recurring job on the server, backed by Postgres storage. The owner
pointed out: "this only needs to run on our instance of antiphon not anyone else... Only we (owners of antiphon) need to be checking
this." A server job ships to every installation. The check moves to the repo's own tooling (a `scripts\antiphon.exe` command),
scheduled by a daily Windmill job on the desktop worker next to the nightly jobs. It is a separate job, so an upstream change is
reported rather than turning the nightly red. #255 was updated to say so.

**Principle (the agent's reading):** Before placing a scheduled task, ask who needs it. Work that only the project's maintainers need
(watching upstream, release gates, nightly runs) belongs in repo tooling and the maintainers' scheduler, not in the product.

### 2026-12-14 - Dogfood: maintainer jobs become Command schedules on our own instance

The agent recommended Windmill for the #255 job. Its reasons: the check is a fixed sequence of steps, it should cost nothing when
herdr hasn't changed, and the nightly already runs from Windmill. The alternative it set out was a new schedule kind that runs a
command declared in the repo. The owner chose: "Command running, so that we dogfood our own."

What changed:
- GitHub #257 adds `ScheduleKind.Command`:
  - commands are declared in `.antiphon/commands.yaml`, as argv with no shell, never sent through the API;
  - they run on the server, or on a runner through a typed `RunRepoCommand { repo, sha, name }` operation that the runner opts into;
  - the result is a fire row, plus a Needs me item when something changed or failed.
- #256 now creates the herdr check as a Command schedule on our instance, not as a Windmill job.

**Principle (the agent's reading):** The product's own scheduler should be good enough for its maintainers. The capability is generic
product code, while our jobs are data on our instance only. Reaching for an outside scheduler is a sign of a missing feature.

---
## 2026-12-14 - Support herdr 20-22; a true/false flag for newer; every setting live from the database

**Context:** GitHub #250 had just been reworked to a three-way `UntestedProtocol` (Refuse by default, Warn, Allow), with only
protocol 20 tested. The agent's position was that protocol 22 (herdr 0.9.x) should stay untested until a census replaced
`pane.process_info` and a real contract run passed.

**What the owner preferred:** "So can we support api 20-22? And newer ones as warnings with a flag allowing unverified herdr
integration which can be set to true/false. All our settings should have a way to override live via database storage, unless it
requires restart."

**What changed:**
- GitHub #263: protocols 20 to 22 are verified (`HerdrProtocols.OldestVerified`..`NewestVerified`).
  - A newer protocol follows `SessionRunner:Herdr:AllowUnverifiedProtocol` (true by default: tried with warnings; false: refused),
    read live from the options monitor. The three-way setting is gone.
  - The client's `pane.process_info` read adds the pane shell's other children from its own Windows process census. Reading
    herdr's source showed 0.8.2 lists one process per pane on Windows as well, so the census covers every protocol, not only 22.
- GitHub #264 asks for a database layer that overrides any setting live, with a catalog marking restart-only ones.

**Principle (the agent's reading):** When the owner asks to support a version, make it supported and fix the gap that made it
risky, rather than holding it back behind a gate. Operational settings belong where an operator can change them without a deploy
or a restart.

---
### 2026-12-15 - Unlabelled issues go to the backlog without asking

During the GitHub issue sprint, the agent found #259 open with no status label (an eval bug: a GitHub case pinned to an older head
of a merged PR packs the PR's current diff). The sprint only picks up `status:backlog` issues, so the agent asked whether to label
it. The owner: "Yes add backlog to it, this should not be a question." An open issue with no status label now gets
`status:backlog` when the sprint finds it, and joins the lowest-number-first queue. The agent first left out #256, an operator
step (creating a schedule through the instance's API, which the agent does not call); the owner had it put in the backlog as
well. The rule has no exceptions; how to do such an issue is decided when the queue reaches it.

**Principle (the agent's reading):** Triage that follows from the sprint's own rules is the agent's job; ask only when the answer
would change the plan, not to confirm a default.

---
### 2026-12-16 - Fix master's failing tests when the sprint meets them

While landing GitHub #290, the impacted tests failed in classes the change never touched: the C1729 layering allowlist, and 34
pty tests that set `PtyDeliveryProfile`'s private `_ceilings` field by reflection after CARD-2495 removed it. The agent recorded
them as master's failures ("not ours") and carried on. The owner: "fix master errors as we see them." A red test on master that
the sprint's runs reveal is now fixed in its own commit in the same batch, not just reported.

**Principle (the agent's reading):** A failure is the team's whatever commit caused it; whoever sees it first fixes it, so the
next change is judged against a green baseline.

---
### 2026-12-17 - Card-owned issues are sprint work too

The sprint's backlog had run down to issues the pipeline had already turned into cards (#307, #312-#324: deck prompts, the
deck context, review fixes). Earlier the agent had recommended skipping them ("Skip deck, do #320+") because a card's own run
might build the same thing, and the owner had agreed. Then the owner first said "continue with what's already there without
cards" and next asked "can we start working on issues that are cards but still open?". The agent now builds card-owned issues
as well, lowest first. It still leaves alone a card whose branch is being committed to right now (CARD-2560, CARD-2568,
CARD-2571, CARD-2574), since two writers on one change only make conflicts. The agent does not touch the board (the instance's
API is off-limits), so the owner pulls each card the sprint takes out of the pipeline queue.

**Principle (the agent's reading):** A card is a plan, not a claim. An open issue nobody is working on is backlog, whoever
queued it; the only real conflict is a branch someone is writing to at the same time.

### 2026-12-17 - Card-owned issues: the latest first

The agent had taken card-owned issues lowest first (#313, #314, #315, then #316). The owner asked "Can we mark the card as in
progress? Let's start with last issues". The agent cannot mark a card: the board lives in the instance's API, which the agent
may not call, so the owner moves each card. The order is now the highest open issue first: #324 is still being written by its
card (CARD-2574), so #323, the generic on-disk store, comes next, then #322 and #321. The deck issues left (#316 to #319) wait
until then; #316's draft is kept.

**Principle (the agent's reading):** The newest issues carry the owner's current concern (here the slow code-host calls and the
lagging event consumer measured that day), so they go before older polish.

### 2026-12-21 - rc checkpoints: warm builds, tracked files only

An orchestrator report put the rc cut at about 2.5 h on server2: strict mode ran 14+ separate clean builds, and in one
Windows cut run the overhead around MSBuild (graph, output custody, the strict ledger that hashed every tracked, untracked
and ignored file three times per build, cache sealing) cost more than MSBuild itself. The agent had explained the four
causes (a fresh `bin-<id>/` per build, an obj cache keyed per commit, the per-project procedure with fresh outputs for
recovery, and the ledger). The owner decided: "Defo check tracked files only, I think we should delete bin an sink folders
once if we want clean build, but at this point I trust warm builds in dotnet, the cost is not worth it, even if we have 1
issue a year. I've not seen a warm build issue. And we defo should drop any hashing of non tracked files", then "Code it
yourself". Strict mode now makes the head-mode tracked-file reads with the strict label; builds write each project's
standard `bin/` and `obj/`; the confinement ledger, the intermediate cache, the output custody seal and run-owned output
cleanup are gone, and with them the Linux `UseAppHost=false` and `RefAssembliesFolderName` defaults the shared throwaway
output needed.

**Principle (the agent's reading):** Pay for a guarantee only when it has caught something. A clean build guards against an
incremental-build fault nobody has seen; deleting `bin/` and `obj/` by hand covers the rare case at no standing cost.

### 2026-12-23 - rc client install: keep node_modules, reuse npm caches

Measuring the rc prerequisites, the agent found that the client suite's lint gate linted the whole client a second time
(about 114 s on the laptop), because `npm ci` had just emptied the ESLint cache under `node_modules/.tmp`. It recommended
the small fix, pointing the prerequisite lint at the same cache, and named keeping `node_modules` across cuts (no
reinstall, `tsc -b` and the lint warm) as a bigger, separate decision. The owner decided: "Don't make npm ci wipe node
modules. And let's reuse caches where possible even in npm space". The sync now keeps `client/node_modules`. The client
install reuses it when a verified install of the same `package.json`, lock and node version left its stamp, and otherwise
runs `npm install --no-save` in place, checked against the lock. The prerequisite lint shares `lint-client`'s cache.

**Principle (the agent's reading):** A reinstall from nothing is a clean build by another name. Keep the installed tree as
`bin/` and `obj/` are kept, and check it against the lock instead of rebuilding it.

### 2026-12-25 - Checkout reads: one read-through cache, warmed at startup, keeping the text

After the git grep pre-check landed, the owner asked whether the repository invariants usually share a test host (they
do: one host per project row) and for "one shared reader that reads the files in parallel and caches", warmed "on test
startup once in a test project that reads lots of files". The agent proposed a startup warm-up that only opened each
file, so Windows Defender scanned it once for every process, and kept no text: the tracked files are 260 MB on disk,
about 500 MB as .NET strings, and a warm second read is cheap. The owner decided: "We should end up keeping the text",
then "And caching it, and serving from cache later. Do we have a read through cache similar to IO abstractions?" There
was none (the only System.IO.Abstractions decorator was the write-behind one). New `src/Antiphon.IO.ReadThrough` is a
read-through `IFileSystem` decorator beside `Antiphon.IO.WriteBehind`: whole-file text reads are kept and served while
the file's length and write time are unchanged (git's racy-clean rule for recent writes), and many files are read at
once on threads of their own. `ReadThroughFileSystem.Shared` is the one instance per process: Antiphon.Nightly's
readers and the test hosts' `CheckoutText` read through it, and a `[Before(Assembly)]` hook warms it in the background
with the checkout's sources when the run selects a repository invariant.

**Principle (the agent's reading):** Read once per process and keep what was read; correctness comes from checking the
file's stamp on every read, not from refusing to keep.

### 2026-12-26 - Whole-repository source checks: analyzers in the build, then caching for the rest

The owner asked what the invariant row spends its CPU on. Roslyn parsing of the tests/ and server/ trees led, then
checks such as GitRepositoryProbeBoundaryTests that compile the server again inside the test run. The agent first
proposed caching: trees keyed by content hash, then results recorded with the files each check read. The owner asked
instead whether those checks could be analyzers, "so that if we happen to build/parse code, we check all the checks at
that time and only look at code that has changed". The agent sorted the checks by fit: the git probe boundary,
EfLambdaClock, C1729 layering, TestLaneCategoryGuard and C2082 fit; half of C1210 fits; the derived impact index does
not. The owner decided: "let's move it into analysers and see how much compilation slows down with and without the
analyser. And then do all the analysers that make sense. Then we will have less surface area to cover for caching for the
remaining non analyser friendly tests." New `src/Antiphon.Analyzers` runs as errors in the projects that compile
server/ sources. Its first rule, ANT1001 (the git probe boundary), replaced the test's whole-server compile. Measured
on the laptop: 0.7 s of compiler CPU in the server build, with no change to Csc wall time (14.7 s).

**Principle (the agent's reading):** Check source rules where the compiler already holds the bound code, and cache
only what cannot be checked there.

### 2026-12-26 - ContractSnapshotTests is not a never-run class

Before the #390-#395 push the agent left E2E `ContractSnapshotTests` out of the impacted run, filing it with the live
CLI canaries because the class is tagged `[Category("OptIn")]`. The owner asked why it was on the never-run list. It
is self-contained (the app in process, a Testcontainers PostgreSQL, API JSON compared with
`client/src/test/fixtures/contract`), CARD-2016 selects it for migration, DTO and endpoint changes, and it passed 8/8
on the pushed commit. The only classes not to run are the live canaries (Claude/Codex PTY, Headed, Live*), the named
host-mutating classes and those that reach real services.

**Principle (the agent's reading):** A category tag is not a reason to skip a test; skip only what cannot run here
safely, and run the rest when the selector picks it.

### 2026-12-28 - TUnit 1.95 now, and the readers accept only 1.95

The agent traced the slow Antiphon.Tests compile to TUnit 1.44's TUnit0023 analyzer (fixed upstream in 1.67/1.71).
It proposed upgrading to TUnit 1.95.10 after HP's test-project split, because the upgrade touches every test csproj.
The orchestrator then asked for diagnostic, discovery and history readers that accept both 1.44.0/2.2.2 and the new pair,
so master's tools could still read rc/2026-12-28 evidence.

**What the owner preferred:** "go ahead with tunit upgrade now, and push to master as soon as confident, we'll deal with
merge conflicts as they arise". Through the orchestrator: moving to the latest matters more than reading old evidence;
the readers accept only TUnit 1.95.10 / MTP 2.5.3 and refuse anything else, naming the version found and the one expected.
Older evidence is read with the release tools of its own checkout, or by hand.

**What changed:** The upgrade started at once; the push waits only for HP's announced push pause. There is no dual-version
support: `NightlyDiagnosticLog.VersionDrift` names both pairs in every refusal. The c487 and c1375 golden captures were
captured again on 1.95, not edited.

**Principle (the agent's reading):** Stay on the latest toolchain, and refuse old formats with a clear message instead of
carrying two formats.

---
## Where the agent's recommendation matched (for contrast)

These were offered as multiple-choice questions and the owner chose the agent's recommendation. They show the
direction the owner already holds:

- **2026-11-19, policy port:** "All to C#, pin core". The release authority pins the core's sources instead of
  keeping a PowerShell subset alive for Windows PowerShell 5.1.
- **2026-11-19, entry scripts:** "Delete them". One compiled CLI; no `.ps1` shims.
- **2026-11-20, core data model:** "Plain C# types first". The core moves off PowerShell's object types
  (`PSObject`) to plain C# records and System.Text.Json, rather than shipping the PowerShell SDK inside the test
  project and the CLI.

In each case, the recommended option was the one that removed a layer rather than kept one.
