# CARD-2594 · Start Git for Windows directly in the server and session runner

**Open work at `9e4996ee8e2c7fc22e9681c70e0bc5f1ddb09541`.** Reuse the checkpoint resolver for the seven actual launches in the five files named by the Antiphon card. Measure the benefit on the Windows desktop. Preserve plain `git` on Linux and whenever the Windows choice is uncertain.

## Ground truth

| Assumption | What landed on master | Consequence |
|---|---|---|
| Recent gate work might cover this. | The last 40 commits include CARD-2597 (`5cdbc1be7c`, `944e5ab940`, GitHub approval and history) and CARD-2604 (`a91cae3ec3`, reviewer usage deltas). Neither changed Git process creation. | No review engine work. The launcher change is still needed. |
| The resolver lives in the checkpoint tool or HostCleanup. | `06561544d3` optimized hardened checkpoint reads. Today `tools/Antiphon.Checkpoints.GitOperations/CheckpointGitExecutable.cs` owns `Current` and `Resolve`. A tracked C# search for `CheckpointGitExecutable` finds three production callers, its tests and a fidelity test comment. `CheckpointFixtureProcess` has a different, test-only PATH shortcut. | Reuse the production search. Keep the checkpoint runner's late `launchAs` callback, including driver lookup, intact. |
| There are six launch sites. | In `server/Infrastructure/Git/`, `LandingGit.cs` starts a normal child at 327 and a stdin child at 1314, including batched ref deletion. `GitService.cs` has two starts at 347/411 and `WorktreeManager.cs` one at 1348. In `src/Antiphon.SessionRunner/`, `RunnerWorkspaceService.cs` at 1128 serves both ordinary and inspection calls. `RunnerRepositoryMaintenance.cs` at 232 starts explicit GC separately. All default to `git`. | Include both landing paths. The two additional server constructions at 263 and 1436 are eligibility probes, never starts. |
| Every Git request incurs launcher cost. | Landing, worktree and runner paths can already answer in process. `InProcessGitReads.ChildReadsSameRepository` requires `probe.FileName == "git"`. The runner reuses the same start info after a declined read or write. | Resolving in the initializer can force extra children. Resolve only on the spawn path. |
| Roughly 0.6 s is available to save per call. | CARD-2591 observed 330 s for 547 Windows calls under load. In `06561544d3`, 40 checkpoint-style reads took 2.9 s via the launcher and 2.1 s direct, about 20 ms saved per call in that sample. | Neither figure predicts the current land delta. Measure actual elapsed times. A logical Git call and its OS process tree have different counts. |

## Decisions

**D-1 · Move the resolver once.** Move the implementation into internal `Antiphon.GitInProcess.GitExecutable` in `src/Antiphon.GitInProcess/GitExecutable.cs`. The checkpoint adapter, `Antiphon.Server.Git` (which compiles the linked server Git files) and `Antiphon.SessionRunner` already reference this library and have friend access. Keep `Current()` and the pure `Resolve(path, beforePath, exists)`. Grant the existing checkpoint contract test assembly internal access. Delete the old type after updating all callers in the same commit. Removing the shared helper would leave all three consumers responsible for matching Windows executable search and ambiguity rules. Copying the code, linking multiple implementations, putting filesystem lookup in the GitApi contracts or depending on the checkpoint tool would complicate ownership. No new project, package, service or configuration.

**D-2 · Change only the program at child selection.** Add one small `GitExecutable.ApplyTo(ProcessStartInfo start)` for runtime callers. Only consider the exact default `git` on Windows. Preserve explicit paths, substitutions from `ConfigureProcess` and non-Windows starts verbatim. Assign only `FileName`. Never alter the command, quoting, working directory, streams, environment, in-process tests, trace labels, budgets, gates, journal or ownership callbacks. Calling this from either auto-maintenance helper would reach probes and unrelated callers and miss inspection and GC.

- Use the parent process search already in `Current()`. A hit or unknown directory before PATH, uncertain entry before the first hit, a first hit outside `cmd`, or zero or multiple matching inner programs leaves `git` to Windows. Retain the existing `mingw64`, `ucrt64` and `clangarm64` list. On an ordinary path/environment lookup error keep the original name. Scope any exception handling to resolution. Never catch a start failure to replay a possibly mutating command.
- Runtime Git can invoke hooks and helpers. [Git for Windows supports direct launch](https://gitforwindows.org/git-wrapper.html#avoiding-the-git-wrapper). Its [startup code](https://github.com/git-for-windows/git/blob/main/compat/mingw.c#L3821-L3867) can skip setting up helper paths when `MSYSTEM` is already populated. If the configured child's `MSYSTEM` is nonempty, retain the launcher for that ambiguous case. Keep the hardened checkpoint behavior unchanged. Avoid duplicating the wrapper's environment logic or modifying host PATH.
- Choose once per actual launch. The parent current directory and PATH can differ between calls. A process-wide cache would change which installation wins. No subprocess lookup, second existence check or command retry.

**D-3 · Bound the change to the card's callers.** The second landing path belongs to the same operation and starts through the same seam. The rest of the 13-start inventory in `ServerGitProcessTests`, configurable workspace/card-file commands, agent tools, scripts, checkpoint diagnostics and fixture-specific resolvers stay as they are. Expanding to them would change additional execution contracts without evidence from this card. Activation scope is server and session runner at the usual rc rollout. A master land alone needs no restart.

## Slices

One behavior change, one red commit and one green commit. Push each before its checkpoints. Keep the move and caller migration together so every intermediate tree compiles.

### S1-red · Witness the selected child and capture the baseline

Use `tests/Antiphon.Tests/Infrastructure/ServerGitProcessTests.cs` for the following methods. For red, use the existing `Antiphon.Checkpoints.CheckpointGitExecutable.Current()` as the reference for an eligible Windows launch. Report bare, direct or explicit, without paths. For desktop evidence use a normal Windows process with the first Git in `cmd`, one matching inner executable, empty or unset `MSYSTEM` and in-process Git enabled. Never change process-wide PATH in a test. A fallback-only run cannot demonstrate the change.

| Witness | Decisive observation |
|---|---|
| `C2594_landing_selects_the_configured_child` | Override `LandingGit.StartProcess` to capture the start and stop there. Drive a non-mutating, unhandled read and expose the protected stdin path with a read such as `cat-file --batch`. Both currently offer bare `git` on an eligible host. Expect the inner path in both. Check a substituted executable and the populated `MSYSTEM` case independently. Retain identity, optional locks, maintenance and stdin shape. |
| `C2594_runner_selects_only_after_in_process_declines` | Use `RunnerWorkspaceService.IInProcessGitStarter` to observe bare `git` at eligibility and decline. Capture normal and inspection starts. Force `RunnerRepositoryMaintenance.RunAsync` over a private empty `.git` directory with its injected starter. Expect one selected image per call, today bare on eligible Windows, and preserve the different config policies. Return null in the starters and check the existing failure outcomes and single attempt. |
| `C2594_service_and_worktree_resolve_the_launched_info` | These three launches call `Process.Start` directly. Use the existing Roslyn start-site audit's method, variable and ordering logic for just these three. Require the selection on the same info before its start and outside the probe. All three lack it today. Keep the maintenance audit intact. Avoid new product injection points or command-string assertions. |

Include one helper check in the landing method before asserting image choice on eligible Windows. Run a fixture-owned, command-local shell alias through the real `LandingGitFixture.Git.RunAsync` with isolated home and config. Have it find `sh` and print a fixed marker. Check success and marker on both trees. This exercises the launcher environment that hardened checkpoint reads never need.

In `tests/Antiphon.Tests/Application/AgentTaskLandRefusedRetryTests.cs`, extend only `C688_RealLandProfile` to report mean profiled milliseconds per call alongside its existing `C688_PROFILE` and histogram. Use `entry.State` for the numbers. Keep all existing completion, publication, cleanup and count assertions. This is a passing measurement control on red. Its isolated local origin and controlled verifier make the land repeatable without publishing to any real target.

### S1-green · Share the search and select the executable

1. Perform D-1. In `src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj` add only the friend `Antiphon.Tests.Checkpoints.Contracts`. In `tools/Antiphon.Checkpoints.GitOperations/` point `CheckpointGitAdapter.cs`, `ConfinementGitReads.cs` and `SourceGitReads.cs` at the moved method group. Retarget the red test reference and `tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointGitExecutableTests.cs`. Update the stale name in the adjacent `CheckpointGitFidelityTests.cs` comment. Search tracked C# again for the retired name. Keep the five existing resolver cases and add the missing ARM64 layout to the existing success matrix.
2. In `LandingGit.ExecuteProcessAsync` and `RunGitInputBytesAsync`, apply D-2 after configuration, identity and maintenance setup, before journal creation. Keep the final destructive refusal and lock suppression in place. In `GitService.RunGitAsync`, `TryRunGitAsync` and `WorktreeManager.RunGitAsync`, select on the configured child after the maintenance call and before any journal or start.
3. In `RunnerWorkspaceService.RunGitCoreAsync`, select after the successful in-process return branch and before deducting elapsed time from the remaining budget. Both inspection modes pass this point. Keep the existing ordinary-only maintenance logic. In `RunnerRepositoryMaintenance.GcAsync`, select after config scrubbing and before `_start`. Do not disable the explicit GC.

## Desktop measurement and test selection

TestDesign owns the checkpoint table. The runner defaults (revision 2) and catalogue showed eligible Windows and Linux lanes. Use native Windows for the two desktop observations, with the same host, Git version, installation, environment, in-process setting, build properties and comparable load. Use Linux for the unchanged behavior. Specify only the required OS and avoid a fleet address.

- **Windows red and green** — `tests/Antiphon.Tests`, `/*/*/ServerGitProcessTests/C2594_*` (three methods) and `/*/*/AgentTaskLandRefusedRetryTests/C688_RealLandProfile` (one method). Share one verified build per SHA. Capture the baseline even when the defect witnesses fail by running the profile first. Compare the exact same selection after the fix. A build fault, zero starts, an unexpected skip or an unresolved desktop layout cannot serve as red.
- **Green compatibility** — run the three new methods on Linux with literal `git` at the captured starts. Run `/*/*/CheckpointGitExecutableTests/*` (five) in `tests/Antiphon.Tests.Checkpoints.Contracts` on Windows for the synthetic layouts and on Linux for the OS guard. Confirm actual TRX membership. No other `C2594_` method or `C688_RealLandProfile` suffix exists at the inspected tip.
- **Report** both committed SHAs, run IDs, OS/load, selected image kind, successful land outcomes, `Processes`, histogram, `GitSeconds` and `WallSeconds`. For each side compute `1000 × GitSeconds / Processes` for positive counts. Subtract green from red for mean ms per spawned call, summed Git seconds and wall seconds saved per land. The paired wall delta measures this scratch land. The mean includes command work and resolution. Do not multiply the historical startup estimate by the number of Git requests. If the mix differs or load masks the change, report the raw observations and uncertainty. Never make elapsed speed a test verdict.

### Existing tests affected

The [CARD-1782 table](../../../tests/impacted-classes.json) lookup on the proposed production paths includes `server-git-start-sites`, `gitinprocess-tests`, `checkpoint-git-contracts` and the repository lease rows. Preserve `ServerGitProcessTests`, `CheckpointGitExecutableTests`, `CheckpointGitFidelityTests`, `RepositoryMutationLeaseTests`, `RepositoryLeaseWindowsBoundaryTests`, `RunnerInProcessGitTests`, `C1441RunnerGitMaintenanceTests` and `C1817RunnerRepositoryMaintenanceTests`. The lease tests deliberately substitute a missing binary or PowerShell. The wider impact roster stays with rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). Git operations span the shared GitInProcess library over GitApi, the linked server Git layer over Core, the session runner and the checkpoint Git adapter over Driver and HostCleanup. The two existing test projects cover these consumers. Downstream server, tool and runner suites remain with rc. A new project would duplicate build and fixture work.

**Measured proxies.** Unique retained checkpoint reports from `20261216-000100-f644` through `20261218-065349-4668`, Debian 12, 24 cores, analyzers off, nearest rank. Count successful builds and green 1–10 result rows with positive execution times. Separate slot waits. No comparable current desktop pair or method p95 was available.

| Project | Build n, median / p95 | Test row n, median / p95 | Build / test admission p95 | Build p95 source and one-minute load |
|---|---|---|---|---|
| Antiphon.Tests | 296, 528 / 747 s | 209, 88 / 137 s | 180 / 210 s | `20261217-162857-5b2b`, `960eeae484bc43ba16b2430844c986d5bc519bca`, 21.02 |
| Antiphon.Tests.Checkpoints.Contracts | 16, 66 / 166 s | 6, 12 / 15 s | 360 / 450 s | `20261217-163444-9b80`, `b30940bb298c7b469790e5619162006f347d38ec`, 30.31 |

- **Expected work.** One build per project, OS and SHA. Budget 9 min for the main build, 90 s per narrow host run including discovery, 1–2 min per contracts build and 20 s for that host. Allow another 1–3 min for the desktop land. Expect 13–15 min per Windows main batch, 11 min for Linux main, 2–3 min per contracts batch. Execute separate checkpoint groups. The whole red/green exercise is roughly 41–47 min of work across those independent runs, excluding admission. No single selection needs a 30-minute run.
- **Small cases.** Allow 1 s each for private setup, body and disposal. The captures, source audit and resolver matrix start zero processes on either OS. The Windows helper check adds one Git call and its shell (~4 processes with launcher, ~2 direct, allow 3 s). Use the fixture's empty directory without repository initialization, a linked 6 s cancellation bound and the existing assembly-local `ProcessSpawnLimit`. No sleeps or product clock race.
- **Land phases.** Reuse `LandingSafetyHarness`, its process-wide Git template, shared test database preparation and one isolated schema. Allow 30 s for readiness/template and schema clone, 5 s for seed and 10 s for teardown. No AppHost, web host, live runner, broker or HTTP. Keep the git-only limiter. Allow about 10–15 setup Git calls on a cold template, fewer on reuse, up to the existing 260 profiled calls plus ancillary reads, zero added CLI calls for timing. Windows launcher cost can reach about 0.6 s per logical call including descendants (roughly three processes for a simple call), or 156 s for 260. Count actual children separately. A direct call still runs Git and any required helpers. Do not assume a threefold speedup.
- **Limits.** Aim at twice comparable p95. Linux build/test targets are 25/5 min for main and 6 min/32 s for contracts, with independent build/test admission targets 6/7 and 12/15 min respectively. For Windows use provisional build targets as above, 5 min for the small main row and 9 min for the profile including setup and driver overhead. Keep product deadlines unchanged. TestDesign should refine coupled tool budgets, slot and hard-wall bounds from matching receipts. Windows, small samples and new methods are provisional under CARD-2594 and [CARD-1563](../../timeout-audit.md). Reassess with up to 20 comparable ordinary successful observations per platform in 14 days. No repeat runs solely to fill the sample.
- **Evidence.** Retain ignored `.antiphon/checkpoints/<run-id>/` reports, timings and TRX. Bind actual methods, category, build, SHA, platform, host/load and group. Record admission, build, discovery, preparation, readiness, migration/template, clone, body, disposal and external filesystem, database and process waits separately where available. Keep unknowns explicit and separate nested totals from wall. Escalate any selection, row, batch or run expected or observed over 30 min to Debug with identity, selection and timings.

## Known issues

An outside writer changing the installation or replacing a file between selection and start is unsupported. A later independent invocation can resolve again. A transient lookup failure may cost one launcher call. Neither case warrants a recheck or automatic replay. The scratch land uses local remotes, a controlled verifier and disabled hooks. It cannot measure network latency or qualify arbitrary third-party helper installations.

## Verification design

### Inspection

| Bodies and fixtures read at `7867a6918afe36fca6cf89ef48ea493197e1d4fc` | Boundary and evidence |
|---|---|
| `C688_RealLandProfile`, `RecordingLogger`, `LandingSafetyHarness` initialization, request, run, operation, verifier and disposal, `LandingGitFixture`, `LandingFixtureGitInProcess`, `GitTreeTemplate`, shared store warmup, `LandingGitProfile.Record` and the land service's final log | V-1 measures scoped Git work and the scratch land. The fixture trace also includes in-process calls. Neither count identifies OS descendants. |
| `ServerGitProcessTests` including the C1432/C1776 scanner cases, `LaunchTarget`, `PrecedesOnSamePath`, capture overrides in the lease tests, both landing starts, identity, lock and maintenance helpers, both GitService starts and WorktreeManager's probe and start | V-2, V-4 and R-1–R-4. Two intercepted starts, three direct starts inspected in source. |
| `InProcessGitReads.ChildReadsSameRepository`, `TryAnswer` and `TryAnswerSilently`, runner core and inspection delegates, GC discovery and start, counting starter in `RunnerInProcessGitTests`, C1441 and C1817 configuration cases | V-3, R-1, R-3 and R-5. One shared launch for two modes, one separate explicit GC. |
| All five `CheckpointGitExecutableTests` bodies and synthetic file set, `Current`, `Resolve`, the three adapter callbacks, `CheckpointProcessRunner.RunBytes`, hardening and driver lookup, `CheckpointGitFidelityTests.Real` and its twin fixture | V-5, R-6 and R-7. Only the comment changes in the fidelity test. Its real-repository differential stays with rc. |

### Delivery inventory

Zero new or changed asynchronous deliveries. Callers await local process results. Selection creates no queue, durable message, recipient, retry worker or recovery transition. The landing harness calls the service with a private origin, controlled verifier and mock event bus. Its publication and cleanup are evidence for the local Git operation only. No notification or session input claim, hence no queue fault matrix, transcript substitute or delivery PC.

### Proves it works now

Each method below contributes one result. Keep examples inside the method. For the two capture methods, record immutable snapshots at each boundary, including the name **before** a runner decline mutates the same object. Collect all sites before comparing images. Compare full names in memory and report only site, match and image kind. Never expose PATH, arguments, environment contents or stderr.

| ID | Test and layer | Required observation |
|---|---|---|
| V-1 | `AgentTaskLandRefusedRetryTests.C688_RealLandProfile` · Windows integration | Use the existing divergent source and base. Require Complete, Landed, complete cleanup, one profile, existing phase, inventory and ref checks, and positive Processes. Print the mean from structured state using floating-point division. Keep the raw pair and calculate the three red-minus-green deltas in Desktop measurement. |
| V-2 | `ServerGitProcessTests.C2594_landing_selects_the_configured_child` · real landing configuration and helper | On eligible Windows first run one command-local shell alias in the empty fixture directory via the real fixture Git. Require successful shell lookup and just the fixed marker after trimming the line ending. Then compare the normal and stdin offers at StartProcess to the selected image. |
| V-3 | `ServerGitProcessTests.C2594_runner_selects_only_after_in_process_declines` · runner integration | Exercise ordinary, inspection and forced GC. Require the correct name, exactly one offer and the specified failure outcome for each intercepted attempt. |
| V-4 | `ServerGitProcessTests.C2594_service_and_worktree_resolve_the_launched_info` · Roslyn | Require the exact three file/method/receiver tuples in R-4, each with one properly ordered selection and start. Record missing or incorrect sites individually. |
| V-5 | `CheckpointGitExecutableTests.launcher_first_on_path_resolves_to_the_git_beside_it` · Unit | On Windows retain mingw64, trailing separator and ucrt64, add clangarm64, and require the exact sibling under the first installation when two complete layouts exist. On Linux exercise the production OS branch returning literal git. |

**Windows qualification.** Use the S1-red reference and its moved equivalent on green. Record the host's first launcher layout, unique sibling kind, no earlier hit, no repository redirects, empty or absent MSYSTEM and enabled in-process reads. In the test host require the reference to be an existing absolute inner git.exe in that installation for desktop credit. A fallback environment may exercise fallback in rc but earns no direct-launch credit here. On Linux independently expect literal `git`. Verify the helper on both Windows commits before failing any image comparison. Use a fixed alias body such as `!command -v sh >/dev/null && printf C2594_OK`, isolated fixture home, empty global config and disabled hooks. No repository initialization, additional helper process for setup, or parent environment edits.

### Guards the regression

| ID | Method | Decisive cases |
|---|---|---|
| R-1 | `ServerGitProcessTests.C2594_landing_selects_the_configured_child` | On a fresh default instance let a valid progress ref format check succeed in process with zero starts. Use a fixture task GUID in N format and a lowercase leaf under refs/antiphon/progress. Then use an unhandled nonmutating read such as version and a separate batch read through the protected byte-input path. Capture both. Bare on eligible Windows is the defect. |
| R-2 | `ServerGitProcessTests.C2594_landing_selects_the_configured_child` | In ConfigureProcess independently remove MSYSTEM and assert absence, set it empty, and set it nonempty. First two select direct on eligible Windows, last stays bare. With it absent preserve a substituted absolute path, uppercase GIT and git.exe exactly. Give a capture-only child an empty private directory as PATH. Parent choice must still win and the child PATH must survive. |
| R-3 | `ServerGitProcessTests.C2594_landing_selects_the_configured_child` | Configure a private valid user identity and conflicting inherited identity. Remove GIT_OPTIONAL_LOCKS in ConfigureProcess so suppression is observable. At both offers require the pinned global file, scrubbed override, both maintenance overrides, prompt and optional locks off, original cwd and vector, redirected outputs and stdin only on the byte path. Return null for git_start_failed. Separately throw a known IOException in the normal capture and require that same exception and one attempt. |
| R-4 | `ServerGitProcessTests.C2594_service_and_worktree_resolve_the_launched_info` | For GitService.RunGitAsync, GitService.TryRunGitAsync and WorktreeManager.RunGitAsync require selection on the constructed psi after its maintenance call, before any journal and Process.Start on the same path. Reject conditional, late, duplicate or different-target calls. Keep WorktreeManager.InProcessReadsEligible bare and unselected. Preserve the existing maintenance audit. |
| R-5 | `ServerGitProcessTests.C2594_runner_selects_only_after_in_process_declines` | Pass an instance method of IInProcessGitStarter directly. Allow the progress ref read once and require one answer and zero starts. For each decline record bare at MayAnswerInProcess, return false and expect one start of the same info. A null start yields UnsupportedTarget, 409 and the no-process diagnostic. Ordinary appends the two maintenance keys. Inspection retains its 16 isolated entries, null-device config, no replacements and no lazy fetch. Forced maintenance over one empty private .git with idle activity and no state file must offer explicit GC with configured prune, no inherited Git config and no prompt. Null yields one failed/git report. |
| R-6 | `CheckpointGitExecutableTests.any_doubt_keeps_git` | Keep every doubtful case bare. Include an inner file with no launcher and a later valid installation after a non-cmd hit. Isolate each uncertain entry in front of an otherwise resolvable launcher. |
| R-6 | `CheckpointGitExecutableTests.a_git_exe_windows_finds_before_path_keeps_git` | Each earlier directory hit and an unknown directory independently veto the otherwise valid launcher. |
| R-6 | `CheckpointGitExecutableTests.empty_path_entries_are_skipped` | Empty components surrounding a valid Windows entry still allow that sibling. |
| R-7 | `CheckpointGitExecutableTests.this_host_resolves_to_git_or_an_existing_git_exe` | Retain the production host property check. Require literal git off Windows explicitly here too. |
| R-7 | `ServerGitProcessTests.C2594_service_and_worktree_resolve_the_launched_info` | After the three site checks, inspect the shared selection reached by them. Require a fresh call to Current per eligible launch, with ordinary lookup failure retaining the original name and exception handling confined to lookup. Check structurally with the same parser. No process-global fault injection. |

For R-5 use the row's benign inherited config marker to prove preservation in ordinary mode and removal in inspection and GC. Confirm it is present on entry to the row. Outside these rows compare against the actual initial environment. Use an isolated clock for maintenance and force the pass. Check results outside callbacks where the service translates exceptions. Exercise ordinary and inspection with a nonempty read and the production budget accounting intact.

On S1-red, V-1 and the helper pass. V-2 must report **both** eligible landing offers bare, V-3 all **three** runner offers bare, and V-4 exactly **three** missing selections. The V-4 site assertion comes before reading the future helper file. Keep the same assertions on green. Check the diff for unchanged refusal, ownership, budget deduction and journal boundaries and the three late checkpoint method groups including the driver path. A tracked C# search for the retired type as a whole word must find no references. Do not match the retained test class by prefix.

### Guard inventory

The inventory covers the executable choice, the seven sites and the safety properties of the configured child. It includes structural checks where a real failure cannot safely be forced. The existing land protocol and its profile ceilings are unchanged controls.

| Guard | Plan and evidence | Invariant | Control |
|---|---|---|---|
| G-1 | D-1 / V-5 | Recognize the unique sibling in each supported layout. | PC-1 |
| G-2 | D-1 / R-6 | Respect every earlier search hit. | PC-2 |
| G-3 | D-1 / R-6 | An unknown earlier folder vetoes resolution. | PC-3 |
| G-4 | D-1 / R-6 | Missing PATH defers to Windows. | PC-4 |
| G-5 | D-1 / R-6 | A relative component cannot be bypassed. | PC-5 |
| G-6 | D-1 / R-6 | Quoted components remain uncertain. | PC-6 |
| G-7 | D-1 / R-6 | Padded components remain uncertain. | PC-7 |
| G-8 | D-1 / R-6 | Stop at the first non-cmd Git. | PC-8 |
| G-9 | D-1 / R-6 | Require an actual launcher hit. | PC-9 |
| G-10 | D-1 / R-6 | Require a real inner file. | PC-10 |
| G-11 | D-1 / R-6 | Reject ambiguous installations. | PC-11 |
| G-12 | D-1 / R-7 | Current stays bare off Windows. | PC-12 |
| G-13 | D-2 / R-2 | Preserve all nondefault program names. | PC-13 |
| G-14 | D-2 / R-2 | Nonempty child MSYSTEM requires the launcher. | PC-14 |
| G-15 | D-2 / R-7 | Resolve anew at each eligible selection. | PC-15 |
| G-16 | D-2 / R-7 | Ordinary lookup errors preserve the default. | PC-16 |
| G-17 | D-2 / R-1 | Landing eligibility sees bare git. | PC-17 |
| G-18 | S1-green.2 / V-2 | Select on the normal landing path. | PC-18 |
| G-19 | S1-green.2 / V-2 | Select on the stdin path too. | PC-19 |
| G-20 | D-2 / R-3 | The pinned identity survives selection. | PC-20 |
| G-21 | D-2 / R-3 | Landing keeps maintenance disabled. | PC-21 |
| G-22 | D-2 / R-3 | Optional locks stay off. | PC-22 |
| G-23 | D-2 / R-3 | A start failure cannot replay the command. | PC-23 |
| G-24 | D-2 / R-5 | A runner read can still finish in process. | PC-24 |
| G-25 | S1-green.3 / V-3 | Select after an ordinary decline. | PC-25 |
| G-26 | S1-green.3 / V-3 | Select after an inspection decline. | PC-26 |
| G-27 | S1-green.3 / V-3 | Select on explicit maintenance. | PC-27 |
| G-28 | D-2 / R-5 | Ordinary runner children retain existing config and append maintenance. | PC-28 |
| G-29 | D-2 / R-5 | Inspection retains its isolated config exactly once. | PC-29 |
| G-30 | D-2 / R-5 | Explicit GC cannot inherit injected config. | PC-30 |
| G-31 | S1-green.2 / R-4 | GitService throwing path selects on the launched info. | PC-31 |
| G-32 | S1-green.2 / R-4 | GitService status path selects on the launched info. | PC-32 |
| G-33 | S1-green.2 / R-4 | Worktree selection precedes journaling. | PC-33 |
| G-34 | D-2 / R-4 | Worktree probing stays separate from selection. | PC-34 |
| G-35 | D-2 / V-3 | Runtime leaves Linux program names alone. | PC-35 |
| G-36 | D-2 / R-2 | Choose by parent search without rewriting the child environment. | PC-36 |
| G-37 | D-2 / R-3 | Preserve command and stream configuration. | PC-37 |
| G-38 | D-1 / R-6 | Empty PATH entries do not hide a valid installation. | PC-38 |
| G-39 | D-1 / V-5 | Choose the sibling of the first eligible installation. | PC-39 |
| G-40 | D-2 / R-2 | An empty MSYSTEM is eligible. | PC-40 |

### Positive controls

**Pending, binding required after Code.** All 40 recipes are `higher-tier-required` (`binding-missing`). No mutation passes for TestDesign, Code or Review. Review judges the design and ordinary evidence. Only a separately commissioned post-land Mutation runs all controls under the [mechanical PC contract](../../mechanical-pc-contract.md). Bind every row to the actual landed bytes, unique compiling edit, exact assertion site, prerequisites, source and output hashes, restore record and phase commands. The first word of each recipe identifies its sole variant.

Use native Windows with the qualified installation except PC-12 and PC-35 on Linux. Use the contracts project for CheckpointGitExecutableTests and the main project for ServerGitProcessTests. Copy the witness row environment for the latter. Each exact method runs once per phase. Keep the other inputs green, including the real helper when selected. For an unexpected attempted start on a success path, retain the exception as data and assert the observed name and start count first. Keep the planted failure within the capture seam. No actual replay of a write.

Use isolated, forced builds and fresh TRX for baseline, mutant and restored source. Require respectively exit 0/1/0, one execution, passed 1/0/1, failed 0/1/0, no skips. Only the listed divergence counts. Build, fixture or host faults, missing prerequisites, unbound selectors and unrelated failures earn no red. Restore even on failure and verify the preimage. Keep the snapshot unpublished and evidence external.

| PC | Guard | Compiling defect and discriminating case | Exact detecting filter | Assertion, expected → mutant |
|---|---|---|---|---|
| PC-1 | G-1 | arm · Drop clangarm64 from InnerFolders. Only its sibling exists in this case. | `/*/*/CheckpointGitExecutableTests/launcher_first_on_path_resolves_to_the_git_beside_it` | ARM64 sibling → bare |
| PC-2 | G-2 | early · Ignore existing files in beforePath. Put Git beside the parent image and a valid launcher on PATH. | `/*/*/CheckpointGitExecutableTests/a_git_exe_windows_finds_before_path_keeps_git` | first earlier hit, bare → mingw64 |
| PC-3 | G-3 | unknown · Skip an empty earlier folder. Supply just that unknown and the valid pair. | `/*/*/CheckpointGitExecutableTests/a_git_exe_windows_finds_before_path_keeps_git` | unknown folder, bare → mingw64 |
| PC-4 | G-4 | absent · Return git.exe instead of git for null PATH. No pre-PATH hit. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | no PATH, git → git.exe |
| PC-5 | G-5 | relative · Continue past a nonqualified entry. Follow it with the valid pair. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | relative ahead, bare → mingw64 |
| PC-6 | G-6 | quotes · Strip enclosing quotes before checking entries. The quoted entry names the launcher. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | quoted, bare → mingw64 |
| PC-7 | G-7 | padding · Trim components before validation. The padded entry names the launcher. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | padded, bare → mingw64 |
| PC-8 | G-8 | other · Continue on a non-cmd hit. A valid cmd installation follows it. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | other Git first, bare → mingw64 |
| PC-9 | G-9 | missing · Treat an absent cmd launcher as present. Leave only its sibling in the fake file set. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | no launcher, bare → mingw64 |
| PC-10 | G-10 | zero · Return the constructed mingw64 path on zero hits. Supply the launcher alone. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | no sibling, bare → nonexistent mingw64 |
| PC-11 | G-11 | many · Accept a positive count and take the first. Supply mingw64 and ucrt64 together. | `/*/*/CheckpointGitExecutableTests/any_doubt_keeps_git` | two siblings, bare → mingw64 |
| PC-12 | G-12 | linux · Return git.exe in Current’s non-Windows arm. Use the native Linux method. | `/*/*/CheckpointGitExecutableTests/this_host_resolves_to_git_or_an_existing_git_exe` | host literal, git → git.exe |
| PC-13 | G-13 | substitution · Remove the exact-name gate. Set an absolute substitute with MSYSTEM absent. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | explicit path → inner |
| PC-14 | G-14 | msystem · Ignore the child value. Set it only on the default child while the parent is clear. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | populated child, bare → inner |
| PC-15 | G-15 | cache · Use Current as a static lazy field's initializer and read the cached Value in ApplyTo. Keep all sites present. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | per-call lookup count 1 → 0 |
| PC-16 | G-16 | lookup · Replace the ordinary lookup catch body with a rethrow. Keep selection and starts in place. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | lookup fallback retained true → false |
| PC-17 | G-17 | probe · Apply selection to the fresh eligibility probe before ChildReadsSameRepository. Use the valid progress ref with a clear environment. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | format read start count 0 → 1 |
| PC-18 | G-18 | normal · Omit ApplyTo only in ExecuteProcessAsync. The real alias can still use the launcher. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | normal image, inner → bare |
| PC-19 | G-19 | input · Omit ApplyTo only in RunGitInputBytesAsync. Expose the nonmutating batch read. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | stdin image, inner → bare |
| PC-20 | G-20 | identity · Remove GIT_CONFIG_GLOBAL on the stdin child after selection. Configure a valid private identity. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | stdin global identity present true → false |
| PC-21 | G-21 | maintenance · Remove the stdin maintenance append. Identity scrubbing leaves no inherited entries. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | stdin maintenance pair count 2 → 0 |
| PC-22 | G-22 | locks · Drop final suppression in the stdin path. Clear this variable in ConfigureProcess. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | stdin optional locks, 0 → absent |
| PC-23 | G-23 | replay · Retry StartProcess once on IOException in ExecuteProcessAsync. The capture throws the same sentinel each time without creating a child. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | exception case attempts 1 → 2 |
| PC-24 | G-24 | early · Move selection before InProcessAnswerAsync. Record the name in the allowing observer before any start. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | eligible name, bare → inner |
| PC-25 | G-25 | ordinary · Guard ApplyTo with inspection. Decline via the instance observer. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | ordinary image, inner → bare |
| PC-26 | G-26 | inspection · Guard ApplyTo with negated inspection. Decline the isolated read. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | inspection image, inner → bare |
| PC-27 | G-27 | gc · Delete only the GcAsync selection. Force the pass with idle activity. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | GC image, inner → bare |
| PC-28 | G-28 | append · Omit the ordinary append. Seed one inherited entry and decline. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | ordinary config count 3 → 1 |
| PC-29 | G-29 | isolation · Append the ordinary overrides to inspection too. Use the isolated decline. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | inspection config count 16 → 18 |
| PC-30 | G-30 | scrub · Omit the GIT_CONFIG_ scrub in GcAsync. Inherit the row marker and force the pass. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | GC injected count absent → present |
| PC-31 | G-31 | throwing · Remove only RunGitAsync selection in GitService. Keep the maintenance guard. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | missing sites, none → GitService.RunGitAsync |
| PC-32 | G-32 | status · Move TryRunGitAsync selection below Process.Start. Keep the same receiver. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | late sites, none → GitService.TryRunGitAsync |
| PC-33 | G-33 | journal · Move selection just below journal creation in WorktreeManager. It still precedes Process.Start. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | wrong order, none → WorktreeManager.RunGitAsync |
| PC-34 | G-34 | worktree · Also apply selection to probe in InProcessReadsEligible. Leave the real start protected. | `/*/*/ServerGitProcessTests/C2594_service_and_worktree_resolve_the_launched_info` | probe selections 0 → 1 |
| PC-35 | G-35 | linux-runtime · In the non-Windows runtime branch set the default to git.exe. Keep Current unchanged and decline the ordinary read. | `/*/*/ServerGitProcessTests/C2594_runner_selects_only_after_in_process_declines` | ordinary Linux name, git → git.exe |
| PC-36 | G-36 | search · Use the configured child PATH as Resolve input in ApplyTo. The captured child sees an empty directory while the parent is eligible. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | private PATH case, inner → bare |
| PC-37 | G-37 | streams · Turn off stdin redirection after selection in the byte path. Intercept before process creation. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | byte input redirected true → false |
| PC-38 | G-38 | empty · Return git at the first empty component. Keep the valid pair after it. | `/*/*/CheckpointGitExecutableTests/empty_path_entries_are_skipped` | empty components, mingw64 → bare |
| PC-39 | G-39 | order · Traverse PATH in reverse. Supply two complete cmd installations with distinct roots. | `/*/*/CheckpointGitExecutableTests/launcher_first_on_path_resolves_to_the_git_beside_it` | two installations, first sibling → second sibling |
| PC-40 | G-40 | empty-value · Reject any present child key. Set an empty value on the captured child and assert the key exists. | `/*/*/ServerGitProcessTests/C2594_landing_selects_the_configured_child` | empty value, inner → bare |

### Out of scope

The three direct-start checks prove wiring and order in source. They do not observe a running service process. Lookup exceptions and caching are checked structurally because forcing parent search failures or changing the process cwd or PATH would affect other tests. The null starters stop before the OS. V-1 and the V-2 alias exercise real Windows children. No external network, real deployment, arbitrary hooks, new Git layouts, or expansion to the other D-3 callers. A second check for an outside writer on an owned path would add complexity for the unsupported race under Known issues.

### Existing tests affected

The CARD-1782 lookup including the four test files confirms the earlier impact list. Direct changes are confined to `ServerGitProcessTests`, `AgentTaskLandRefusedRetryTests`, `CheckpointGitExecutableTests` and a comment in `CheckpointGitFidelityTests`. Keep the lease and runner cases named above, `LandingGitBatchingTests`, `LandingGitProcessSavingTests`, `LandingSourceOptionalLockTests`, `GitServiceTests`, `GitInProcessAssemblyTests`, `ServerGitAssemblyTests`, `CheckpointToolProjectContractTests`, `CheckpointHeadSourceInProcessTests` and broader fixture, limiter and custody coverage with rc. This includes the Windows-only `RepositoryLeaseWindowsBoundaryTests`. No migration, public DTO or route, operation label, remote script function or statement budget changes.

### Checkpoints

Closed list, **CP-1 through CP-5 on native Windows**, then **CP-6 and CP-7 on Linux** at the same green SHA. Runner defaults revision 2 and the session-runner catalogue showed both platforms eligible and accepting work. Select by platform at dispatch. The importer does not select by OS. The win and linux suffixes identify runs of S1-green. Keep each profile first and reuse its sealed output only for the following row on that host and SHA. The two test hosts keep measurement and expected red separate. A combined class filter would include unrelated methods or lose that ordering.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2594-wr/` | win-profile-before | `/*/*/AgentTaskLandRefusedRetryTests/C688_RealLandProfile` | V-1 | 1 pass, baseline | 1 | 30 | n/a |
| CP-2 | S1-red | CP-1 | win-sites-before | `/*/*/ServerGitProcessTests/C2594_*` | V-2, V-3, V-4, R-1–R-5 | 3 executed, 3 named failures | 3 | 5 | `GIT_CONFIG_COUNT=1;GIT_CONFIG_KEY_0=c2594.marker;GIT_CONFIG_VALUE_0=seed` |
| CP-3 | S1-green-win | `tests/Antiphon.Tests -> bin-c2594-wg/` | win-profile-after | `/*/*/AgentTaskLandRefusedRetryTests/C688_RealLandProfile` | V-1 | 1 pass, comparison | 1 | 30 | n/a |
| CP-4 | S1-green-win | CP-3 | win-sites-after | `/*/*/ServerGitProcessTests/C2594_*` | V-2, V-3, V-4, R-1–R-5, R-7 | 3 pass | 3 | 5 | `GIT_CONFIG_COUNT=1;GIT_CONFIG_KEY_0=c2594.marker;GIT_CONFIG_VALUE_0=seed` |
| CP-5 | S1-green-win | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2594-wc/` | win-layouts | `/*/*/CheckpointGitExecutableTests/*` | V-5, R-6, R-7 | 5 pass, Windows matrix | 5 | 6 | n/a |
| CP-6 | S1-green-linux | `tests/Antiphon.Tests -> bin-c2594-lg/` | linux-sites | `/*/*/ServerGitProcessTests/C2594_*` | V-2, V-3, V-4, R-1–R-5, R-7 | 3 pass, bare defaults | 3 | 29 | `GIT_CONFIG_COUNT=1;GIT_CONFIG_KEY_0=c2594.marker;GIT_CONFIG_VALUE_0=seed` |
| CP-7 | S1-green-linux | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2594-lc/` | linux-host | `/*/*/CheckpointGitExecutableTests/*` | V-5, R-7 | 5 pass, Linux branch | 5 | 6 | n/a |

Use these selections one at a time from the assigned checkout. Set the plan variable in each shell. Commit and push S1-red before the first Windows run. Wait for that run to settle and inspect the baseline and named failures before changing source. Commit and push S1-green before the remaining runs. Use the same desktop for both measurements.

```powershell
$plan = 'docs/superpowers/plans/2026-12-18-card-2594-windows-git-plan.md'
# S1-red
scripts\antiphon.cmd checkpoints run --plan $plan --rows 'CP-1,CP-2' --serial --row-timeout 25m --hard-wall-timeout 100m --max-wait 570s --expected-source-sha "$(git rev-parse HEAD)"

# S1-green on Windows
scripts\antiphon.cmd checkpoints run --plan $plan --rows 'CP-3,CP-4' --serial --row-timeout 25m --hard-wall-timeout 100m --max-wait 570s --expected-source-sha "$(git rev-parse HEAD)"
scripts\antiphon.cmd checkpoints run --plan $plan --rows CP-5 --serial --row-timeout 6m --hard-wall-timeout 57m --max-wait 570s --expected-source-sha "$(git rev-parse HEAD)"
```

```sh
# S1-green on Linux
plan=docs/superpowers/plans/2026-12-18-card-2594-windows-git-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows CP-6 --serial --row-timeout 25m --hard-wall-timeout 81m --max-wait 570s --expected-source-sha "$(git rev-parse HEAD)"
scripts/antiphon checkpoints run --plan "$plan" --rows CP-7 --serial --row-timeout 6m --hard-wall-timeout 57m --max-wait 570s --expected-source-sha "$(git rev-parse HEAD)"
```

| Selection | SHA and platform | Row | Wall | Derived execution minutes | Expected run exit |
|---|---|---:|---:|---:|---|
| CP-1,CP-2 | pushed red, Windows | 25 | 100 | 80 | 1, only CP-2 red |
| CP-3,CP-4 | pushed green, Windows | 25 | 100 | 80 | 0 |
| CP-5 | green, Windows | 6 | 57 | 30 | 0 |
| CP-6 | green, Linux | 25 | 81 | 68 | 0 |
| CP-7 | green, Linux | 6 | 57 | 30 | 0 |

On exit 75 continue `scripts/antiphon checkpoints wait <run-id> --max-wait 570s` through settlement. A slot timeout (4) is unrun. Keep the unedited CHECKPOINT lines, run IDs, host/load, source and build evidence, profile output, per-row fresh TRX and phase timings under the ignored run roots. Require the exact methods above once each, zero skips, no other failures or extra matches. Min counts results only. Check that CP-2 and CP-4 report reuse. Retain CP-1 as a passing observation inside an expected failed run. Only the green runs qualify the fixed SHA. Any missing OS or fallback-only desktop evidence remains pending.

### Cost

**Estimates in minutes.** Ordinary V/R floor for Code is **111** (30 + 5 + 30 + 5 + 6 + 29 + 6), including five builds, setup and seven filtered runs. Expect about **41–47** minutes of work across the five selections before admission, per the performance budget. Keep authoring, tool bootstrap, waits and reruns separate. The paired Windows rows save two main builds versus building per filter, about **17.4 min** at the Linux median. Different commits, OSes or entry projects preclude the other sharing. No Unit shards or repeated trials.

**Basis.** Extended the performance budget sample to `20261218-180515-9a08`, using unique retained run IDs, Debian 12, 24 cores, analyzers off, successful positive-time builds and green 1–10 result rows with zero skips. Pair by build ID within each run, use nearest rank and exclude slot waits. Main builds n=314 have median/p95 523/743 s. Main rows n=215 have p95 137 s alone and 871 s paired (`20261217-035102-946d`, `3f970558094093001f9b7e3d8e9d5ddabeb1a4e1`, load 32.06). Twice these give about 5 and 29 min. Allow 30 provisionally for each Windows build plus profile. The separate 9 min profile target allows for slower real commands. Contracts paired p95 is 100 s from only six rows. Keep 6 min to cover twice the 166 s build p95 across 16 builds plus a short host. No exact selection or desktop p95. Use the CARD-2594/CARD-1563 collection window above.

Derive execution allowance as `max(30, 2 × selected sum + 10)` (232 min for the full table, never run together). The importer advises on CP-1, CP-3 and CP-6 because it triples estimates. The command replaces those defaults. The scheduler couples build and test timeouts. Use 25/6 min by project for the builds, retain 9/5 min and 32 s as separate test targets, and report overruns of those targets. Markdown import fixes admission at 45 min per acquisition. The independent wall bounds add only the targeted 6 min build and 7 min per test admission for main, 12 and 15 for contracts, to each derived total. Track the coupling and small samples under CARD-1531/CARD-1563. Escalate any actual or forecast selection, batch, row or run over 30 min to Debug with SHA, selection, run and timing evidence. A deadline is not a forecast.

**Pending PC floor for Mutation is 942 min.** Estimate per exact filter phase with forced build, setup and host at 11 min for each of the 26 main controls and 2 min for each of the 14 contracts controls, using the same execution targets. One baseline pass costs 314, mutant red 314 and restored green 314. Include file restoration in the last phase. Combined floors **1,053 min**. Budget binding, admission, discovery of additional controls and reporting separately. Keep each cycle method-scoped with separate phase runs. No PC time charged to Code.

**R10 and R11 process counts.** Counts are setup / test / disposal per invocation, excluding the common build and test driver. Disable optional C448 evidence for both comparisons. Record actual child and phase counts where available, and flag unknowns.

| Cases | Starts and cost | Sharing and bounds |
|---|---|---|
| V-2 and R-1–R-3 | 0 / one Windows Git plus shell / 0. About four OS processes via launcher or two direct, up to 3 s provisionally. Linux 0 / 0 / 0. | Empty owned fixture, small identity file and in-memory offers. The one real alias is necessary to prove helper discovery in the actual server child environment. Use the linked 6 s cancellation bound and existing strict ProcessSpawnLimit of 1. |
| V-3, V-4, R-4, R-5 and structural R-7 | 0 / 0 / 0 on both OSes. No launch penalty. | One empty private .git, forced time-independent decision, intercepted starts. Parse each source once, index sites per method, reuse snapshots. Keep the existing class limiter. |
| V-5, R-6 and host R-7, each method | 0 / 0 / 0 on both OSes. | Tiny case-local file sets, one ordered scan and three possible siblings per hit. Host property uses filesystem reads only. Independent cases can run together. Allow the small-case phase budgets above. |
| V-1 | About 10–15 Git calls cold including version and base push, about 2 on a template hit / up to 260 profiled plus ancillary reads / 0 disposal Git calls. At 0.6 s per launcher call allow 6–9 s cold and up to 156 s profiled. Roughly 30–45 and up to 780 OS processes respectively for simple launcher calls, plus any transport helpers. Direct generally needs one root per call. | Windows only. One shared Git template and PostgreSQL preparation per host, one database clone and minimal divergent change. Keep GitProcessSpawnLimit at its existing 2–4 default. The controlled verifier starts zero builds. Count container readiness and cleanup separately. The real local land is the subject of the comparison. |

No setup CLI script per capture, copied repository history, repeated resolution for an unchanged decision, sleeps, speed thresholds or new product deadlines. Keep real Git here to exercise the existing server fixtures without a second project or duplicated setup. Record waits, nested work and wall separately as specified above. The actual external call counts depend on libgit2 eligibility and helper use. No missing seam or budget blocks Code.
