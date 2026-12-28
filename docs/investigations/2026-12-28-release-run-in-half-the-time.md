# A release run in about half the time (CARD-2840)

Investigated at `9c3ebd7bf71e700840c9e7f73d145a8d6d1f837d` on 2026-12-28. No code changed.

**From about 10 hours to about 5, estimated.**
**By running the groups that do not depend on Windows on server2 at the same time as the desktop run, plus fewer and larger groups. Two light groups at once on the desktop come last.**
**The main risk is not a missed Windows fault. It is server2: it needs three of its four build slots for about as long as the desktop runs, and under load some groups there are green only on a second try.**

**Review of slice 2: five hours is only reached if the landing, worktree and process tests also leave Windows. With the safer rule about 7 to 9 hours remain. See the next section.**

Status: root cause confirmed. The wall time is the sum of the group times, because the runner refuses a second group. Minutes marked (e) are estimates, the others are measured or come from the named run.

## Result of slice 2, checked in Review (2026-12-28)

Reviewed at `2d8d025aae8c766334a8878525349d207e785465`. The savings estimates in section 5 are older than this section. Where they differ, use this section.

**Neither number is right.** The text scan's 58 to 72% is about right for "the test's own code has no Windows signal" (52% of the Antiphon.Tests cases). It is too high for what can safely leave. The command's 10.84% is too low, because it counts harmless words in shared helpers as a need for Windows. Its 0.65 minutes is the time of 18 of the 1,647 cases. The other 1,629 have no usable time and count as zero.

### Why the command keeps a class on Windows

Release cases from the source count. "Touches the system" means that the class has a process or git limiter, starts a process, uses a real git fixture, or opens, moves or deletes files. That was read from the text and is approximate.

| Reason | Antiphon.Tests classes | Cases | Of these, touches the system | All suites, cases |
|---|---:|---:|---:|---:|
| Only a shared helper has the signal | 513 | 5,824 | 3,832 | 14,078 |
| Own code: OS branch, Windows program, file sharing, gate | 163 | 4,060 | 3,690 | 6,419 |
| Own code: only a path literal, the name `PtyHost`, or the word `WindowsOnly` in a string | 122 | 2,026 | 1,267 | 4,218 |
| No signal, only the Linux proof is missing | 218 | 1,647 | 304 | 7,128 |
| Mixed with Linux-only cases | 31 | 978 | 831 | 1,806 |
| Only an impact edge | 40 | 381 | 137 | 1,196 |
| Policy row, marker or base class | 7 | 79 | 37 | 165 |
| Whole suite by rule | 0 | 0 | 0 | 5,443 |
| Linux only | 19 | 192 | 192 | 871 |

1,080 of the 1,426 helper-only classes are there because they use the test database. The database fixture reaches three files with a "signal": an error text in `ProductionRunnerGuard` that names `C:\src\Antiphon`, and two uses of `FileShare` in the database cache. By this rule no database test can ever leave Windows. `BridgeQueueHarness` counts because it stores a `cmd.exe` path as configuration.

### Two samples, judged by reading

30 classes, drawn with a fixed seed from the 3,475 that the command keeps on Windows (all suites):

| Judgement | Classes |
|---|---|
| Needs Windows (3) | LandRecoveryCheckoutTests, StandingRunnerCwdTests, ModernPtyDa1Tests |
| A Windows fault could hide, since it uses real git, worktrees or processes (8) | TaskWorktreeRetirementTests, PostLandMutationDeliveryTests, RepairSourceDispatchTests, AgentTaskScopeOverlapCreateTests, LandingGitBatchingTests, LandGraphEvaluationTests, RcShadowDirtyDifferentialTests, OrchestratorInvestigationHookSuiteTests |
| No need (19) | 13 only through a helper, 2 only without proof, 2 path literals as data, 1 impact edge, 1 suite rule |

15 more Antiphon.Tests classes with a signal in their own code: 5 need Windows (locked files, junctions, ACLs, OS-specific roots), 5 possibly, 5 do not.

Rule (b) below would free 19 of these 45 classes. None of the 19 was judged to need Windows. With 19 classes, up to about 15% wrong ones could still go unseen.

### What could leave the desktop

Rule (a) is the command as built. Rule (b) is the one Review would defend. Rule (b+) also moves the classes that touch the system, and is an upper limit.

Changes from (a) to (b), with the reason for each:

1. **Ignore signals in shared helpers.** They describe the helper. A class that really works on the system is caught by point 4.
2. **Ignore impact edges.** An edge says that a file is used, not that its Windows branch runs.
3. **Path literals, `SessionBackends.PtyHost` and the word `WindowsOnly` in a string are data.** `PtyHost` is also the Linux backend.
4. **Tighter than (a): a class that touches the system stays.** Past Windows faults were junctions, slashes, locked files and batch files.
5. Suite rules, markers, policy rows and OS branches in the test's own code stay as they are. A green Linux run is still required.

Minutes are for the desktop. The run's measured suite time is split once by price and once by number of cases, because only 372 of the 1,113 Antiphon.Tests classes have a price and those prices sum to three times the real time.

| Suite (minutes in the run) | (a) cases | (a) min | (b) cases | (b) min | (b+) cases | (b+) min |
|---|---:|---:|---:|---:|---:|---:|
| Antiphon.Tests (304) | 1,647 | 8 to 34 | 4,338 | 30 to 89 | 9,878 | 174 to 202 |
| E2E (130) | 38 | 9 to 20 | 58 | 18 to 31 | 114 | 37 to 61 |
| ServerStack (69) | 18 | 0 to 2 | 215 | 2 to 20 | 332 | 2 to 31 |
| SessionRunner (22) | 0 | 0 | 0 | 0 | 0 | 0 |
| Rest (75) | 5,425 | 5 to 18 | 11,923 | 20 to 40 | 16,296 | 55 to 56 |
| **Sum (600)** | **7,128** | **22 to 74** | **16,534** | **70 to 180** | **26,620** | **269 to 349** |

The command itself confirms 0 cases today, since it was given no Linux run folder. Of the 16,534 cases in (b), 6,902 are Integration, the kind that ran on Linux on 2026-12-28. The others are not covered by that run. That run left the browser tests out.

**How sure:** the case counts are good to a few percent. The minutes are good to a factor of three for (a) and (b). The lower end is more likely, because the classes that stay are the slow ones.

### What this makes of "ten hours to about five"

| Rule | Desktop time left | With slice 1 (30 to 50 min, partly the same minutes) |
|---|---:|---:|
| (a) | 8.8 to 9.6 h | 8 to 9 h |
| (b) | 7 to 8.8 h | 6.2 to 8.3 h |
| (b+) | 4.2 to 5.5 h | 3.3 to 5 h |

**Five hours needs (b+).** That means moving the landing, worktree and process tests too. A Windows fault could hide there, so it needs a decision and a regular Windows sample.

**ServerStack is not a good first slice.** Two classes, `RemoteScriptContractTests` and `RollingVolumeRecycleScriptTests`, hold about 64 of its 69 minutes by price. Both also check Windows paths or an OS branch. They have to be split first. One E2E class, `AgentTaskLandDeliveryE2ETests`, holds about 54 of the 130 E2E minutes and stays on Windows by policy.

### Faults in the command

1. Helper signals are taken over whatever the helper does with them. This is the main reason for the low number.
2. Classes without a time count as 0 minutes. The text shows how many classes were timed, but not that this is 18 of 1,647 cases.
3. 437 Linux-only cases sit in mixed classes and are counted under Windows. The true Linux-only number is 1,308, not 871.
4. The enum name `PtyHost` and the word `WindowsOnly` in a string count as Windows signals.
5. Real git, process and file work is not a signal. 83 candidate classes (629 cases) do such work and would be marked "either" after one green Linux run.

**Recommendation: do not land the command.** It is 729 lines with tests, no other code uses it, and its answer is now here. If a run is split later, the placement belongs beside `LinuxTestsList`, which already reads the compiled tests.

## 1. Where the ten hours go

| Suite (run 8d38f36d, from the card) | Groups | Minutes | Average per group |
|---|---:|---:|---:|
| Antiphon.Tests | 170 | 304 | 107 s |
| E2E | 81 | 130 | 96 s |
| ServerStack | 15 | 69 | 276 s |
| SessionRunner | 23 | 22 | 57 s |
| Rest | 121 | 75 | 37 s |
| **Sum** | **410** | **600** | **88 s** |

**Waiting between groups is nothing.** Run 419ed669 had 13.57 h of group time in 13.74 h. Run 28bbb58e had 1.4 min of gaps in 1,378 min. Both had `nativeActiveMax=1`.

**Fixed start per group: about 9 s on server2, about 60 min in total if Windows is the same (e).** Measured today on a warm build of Antiphon.Tests, slot wait excluded, load 26 to 38:

| Launch | Wall | Reading |
|---|---:|---|
| Filter that matches nothing (3 launches) | 11.2, 9.0, 7.9 s | Host start and discovery only |
| 31 cases (`AgentReportStoreTests`) | 12.7 s | First test starts 6.4 s after launch, last ends after 11.8 s |

The database is a small part now. `TestDbBakedImages.cs` starts a container from a baked image, documented as ready in well under a second. The older figure (44 s harness plus 27 s Postgres per launch, 2026-10-21) predates that and no longer applies. No current Windows figure exists. The desktop's phase files (`timing-8d38f36d`) hold it, but server2 cannot read them.

**Inside a group about one core works.** `AgentTaskCardBindingTests` (26 cases) used 44 CPU seconds in 41.5 s of wall time. The 2026-10-21 Windows profile says the same: parallelism 1.15 to 1.37, a third of the cases in the one-at-a-time `ProcessSpawnLimit` lane. The database container's CPU is not in my figure.

**The groups are much smaller than intended, because the price list is too high.** The packer aims at 900 s per group (`NightlyLaunchPrices.DefaultTargetSeconds`) and gets 88 s.

- `scripts/lib/nightly-class-costs.json` prices E2E at 1,128 min. It really takes 130. 34 of its 35 rows are cautious bounds, for example a flat 300 s per case, marked "not a measured duration".
- `AgentTaskLandDeliveryE2ETests` is priced at 31,800 s. Its measured wall is 3,229 s, on the same row. It becomes 36 groups.
- The 378 priced classes of Antiphon.Tests sum to 947 min, against 304 min for the whole suite.
- All E2E classes of one process share one app (`Fixtures/SharedApp.cs`), so every extra E2E group also pays for another app start.

Some small groups stay whatever the prices are: one group per namespace, at most 30 classes, and classes whose name begins another class's name run alone (`LaunchPlanner.cs`, `Pack`).

## 2. Which groups need Windows

### What a text scan finds

A rough scan of 3,834 test files with 27,702 methods. It over-counts, because a comment that names `cmd.exe` counts too.

| Signal in the test file | Files | Methods |
|---|---:|---:|
| Strong: Windows gate, ConPTY, job object, Windows program, Win32 call | 372 | 4,243 |
| Weak: `IsWindows`, `C:\` literal, `FileShare`, pty names | 565 | 6,110 |
| None | 2,897 | 17,349 |

"None" is 72% of the priced cost of Antiphon.Tests (58% of its methods) and 76% of the cost of the smaller suites.

### The rule

A tool places each class from the compiled assembly and the source. **Whatever it cannot place stays on Windows.**

1. **Linux only:** a policy row with `"platform": "windows"` (excluded on Windows) or `[NativeLinuxOnly]`. This exists: `LinuxTestsMarkers.cs`, `LinuxTestsList.cs`.
2. **Windows, by suite:** SessionRunner, PtyHost, Agents.Pty, Desktop, Herdr, TUI, operator scripts. The desktop is a Windows runner and the way back, so its own code is tested there.
3. **Windows, by signal:** `[WindowsOnly]`, `[HasWindowsSpecifics]`, a policy row with `"platform": "linux"`, `NativeWindowsGate`, or any strong or weak signal above in the class, its base classes or its fixtures.
4. **Does not matter:** no signal at all, and the class was green on Linux in the last full run.

Two gaps to know. The scan must follow fixtures and helpers, which mine did not. It also cannot see product code with a Windows branch, so the same scan has to cover the product files that the impact index links to the class.

Three E2E classes, `AgentTaskLandDeliveryE2ETests` among them, stay on Windows. The policy says they need ConPTY and the native FakeGrok. The other E2E classes mostly run on Linux: task 9f3704a3 had 43 passed and 5 skipped after downloading Chromium. The runner image has the libraries but not the browser.

### What the reds of the last two weeks say

| Kind | Examples |
|---|---|
| **Red on Windows because of Windows** | Fake Grok batch arguments, CRLF in a raw string, junction with forward slashes (28cf38fb), slot reuse (f51ba09a), drive root `C:\` in the disk alarm, file sharing while reading `right.result` (group 114), ReceiptScan discovery in a staged host (12-23) |
| **Red in the Windows run through load or time limits** | Connection open stalls of 20 to 27 s (47ec4e41, d6852a20), a 10 s guard (6cc2d335), sampler start (12-18) |
| **Red in the Windows run, same on Linux** | The largest group: C599 ledger window, C2607 fixtures, landing and restart pins, workflow dialog text, 49cf9af9 (10 of 10 red on Linux) |
| **Red only on Linux** | Mount boundary in `GitWorkspaceService.InspectRepositoryAsync` (a product fault, probably present in production too), process start time tick, key ring, `HttpListener` port reuse, C1307 environment |

- Most Windows causes leave a text signal: batch file, junction, path literal, file sharing.
- **Two would have been missed by a scan of the test alone:** the staged ReceiptScan host and the CRLF raw string. Both are reasons to keep a small Windows sample of the moved classes.
- I found no database or service class without a signal that was red only on Windows for a reason of the operating system. That is a reading of the notes, not a proof. The desktop's result files are not reachable from here.
- Production runs on Linux, and the Linux runs found real product faults there that Windows cannot show.

## 3. What has to change so a green server2 group counts

| Today | Where | Why it was made |
|---|---|---|
| The run must be `platform == "windows"` | `RcImpactCredit.cs:195-197`, `:286` | CARD-2607, operator decision 2026-12-18: Impact alone may publish, so exactly one complete Windows run at the exact commit stands behind it |
| That run must hold every suite of the policy | `RcImpactCredit.cs:287-288` (`impact-suite-universe`) | No suite may drop out unseen |
| Linux evidence is a fixed list of 4 + 87 cases | `RcImpactCredit.cs:772-801`, `:864`, `:877` | CARD-2368: the slot reset tests cannot run on Windows, so an exact companion was demanded |
| Other places expect "windows" | `RcTagBacking.cs:181`, `RcLedgerImport.cs:64`, `RcSelectionReplay.cs:37`, `RcShadowSample.cs:135`, `ReleaseAuthority.cs:946`, `OperatorRcStatus.cs:172` | They followed the one Windows run |

What the change has to do:

1. **Place before the start.** The selection records a platform for each class. The digest of that placement is bound into the attempt, like the policy hash.
2. **Exact sum.** Windows groups plus Linux groups equal the selection. Every case is owed once, on one side. A missing or double case refuses credit.
3. **Linux pack from a plan instead of a fixed list.** The pack checks stay: exact commit, clean source, verified build, result file digests, exact case list. `CheckpointTool.ValidatePack` already does this for the 91 cases.
4. **`test-linux` has to write that evidence.** Today it writes TRX files and a `summary.json`, not a strict pack.
5. **Live ref stays.** Both halves name the same commit, and the ref is read again at credit (`remote-candidate-moved`).
6. **First try only.** `test-linux` reports a second-try green as `UNSTABLE` (exit 5). That must not count as green.
7. **Restart and carry must know the platform**, so that a green Linux group is carried as a Linux group.

The recommendation is to replace the fixed companion list with the planned one, not to keep both.

## 4. Two groups at once on the desktop

**Measured: 1.30 times the throughput.** One launch of `AgentTaskCardBindingTests` on four CPUs took 41.5 s. Two at the same time on the same four took 64.0 s instead of 83 s, all 78 cases green. This is one sample on a busy Linux host. The database containers were not held to the four CPUs, so the desktop gains the same or less.

| Shared thing | Two at once? |
|---|---|
| Database container | Safe. One container per process, cleanup only removes containers whose owner is gone (`TestDbContainerOwnership.cs`). Memory and connections double |
| Ports | Mostly safe, random ports. `AntiphonAppFixture.GetRandomAvailablePort` closes the port before the app opens it, so a small race exists |
| `client/dist` | Safe if built before. Runs set `ANTIPHON_E2E_PAGE_BUILD=never` |
| Temp folders | Mostly unique names. Some tests use fixed names such as `antiphon-quota-wt`, not all checked |
| Console and pty | **Not safe.** `PtyStressTests` counts every `conhost` on the machine and allows fewer than 5 more |
| Cleanup of leftovers | **Not safe for two runner groups.** `PtyHostLeakSweep` also kills test hosts started before its own process if they have no live child or are over 30 min old. They can belong to the other group |
| One-at-a-time lanes | `ProcessSpawnLimit` holds within one process only. Two groups mean two process-heavy tests at once |
| Time limits | **The real cost.** Several recent reds were 10 to 27 s waits under load |

The runner itself refuses it: `NightlyChunkRunner.cs:490` (`native overlap`), and `NightlyTests.cs:740` withdraws complete coverage when more than one was active. The rule came with CARD-0487 (`afae299d41`, 2026-09-11), whose commit gives no reason. `docs/release-gates.md:169` says native work "must never overlap". CARD-1514 kept it because a change needs "a new scheduler, per-process DB/resource admission" (`2026-10-29-card-1514-rc-full-speedups-plan.md:46`). The heartbeat, the active-group record and the ETA also assume one group.

## 5. Plan in slices

| Slice | Saves (e) | Risk |
|---|---:|---|
| **1. Real prices.** Refresh the E2E rows and the bound rows of `nightly-class-costs.json` from the result files of run 8d38f36d with the existing `refresh-nightly-class-costs`, then the duration roster. Data only, **below 200 lines** if limited to these rows. 81 E2E groups become about 15 to 20 | 30 to 50 min | Low. A hang costs a larger group. The 900 s target keeps all below 30 min |
| **2. Placement command, read only.** Prints for each class Windows, Linux or either, with the reason, and the minutes per side. Changes no run | 0 | None. Shows the real share before anyone relies on it |
| **3. Linux groups count, ServerStack first.** Section 3, with one suite. Its subject is the server2 scripts | 35 to 65 min | Medium. Touches the credit decision, needs a full Review |
| **4. The rest that does not matter.** Small server suites and the classes of Antiphon.Tests without a signal, plus a rotating Windows sample of about 5% | 215 to 260 min | Medium. Slots on server2, load reds, a Windows fault without a signal |
| **5. Two light groups at once on the desktop.** Only database groups; pty, E2E, process and timing groups stay alone | 25 to 40 min | High for the gain. Do it last, and only if 1 to 4 are not enough |

**Sum:** the savings overlap, since slice 1 also shrinks groups that move later. Desktop work left: about 270 to 310 min after slice 4, about 250 to 280 after slice 5.

**The Linux half is about as long.** Today's Integration run took 1,051 slot minutes, 638 of them for Antiphon.Tests. The Unit lane of that project took 163 more in October. Moving about 65 to 75% of this gives roughly 830 slot minutes (e): 4.6 h with three lanes, 3.5 h with four. ServerStack and the other Unit lanes come on top and are not measured. The 1,051 may include slot waits. If the full Linux run is made for each release anyway, this is the same run and not extra work.

### What I would not do

- **Move everything to server2.** It is slower per group there than on the desktop under today's load, and the way back would be untested.
- **A list by hand.** The Linux-only tests stood unseen for four weeks because nobody owned such a list (CARD-2810).
- **Count second-try greens, or raise time limits** to make the load reds go away.
- **More than two groups on four cores.**
- **Start with two groups at once.** It has the highest risk for the smallest gain.
- **Longest group first while the run is serial.** It moves reds around and saves nothing. It helps only with several lanes.
- **Keep the fixed companion list beside the new plan.**

## Decisions for the user

1. **May a release be credited by a Windows part plus a Linux part?** This replaces the 2026-12-18 rule that the Windows run covers everything. Recommendation: yes, with the exact sum and "unknown stays on Windows".
2. **May a release take three of the four server2 slots for about 4.5 hours?** Other tasks then share one slot. Recommendation: yes, started at night.
3. **What happens to a Linux group that is green only on its second try?** Recommendation: it does not count and runs once on Windows. In today's Linux-only run (f243d3f3) 13 of 918 tests were red or without a result at first and green alone, so this will happen.

Slices 1 and 2 need no decision.

## Not done, noted

- The leak sweep and the `conhost` count would have to be bound to the own process before any two pty groups run together.
- The runner image could carry Chromium, so that the browser classes run on Linux without a download.

## Remaining uncertainties

- The start time of a group on Windows is not measured. Slice 1 is sized on 15 to 30 s per E2E launch and 10 to 15 s for the others.
- The movable share comes from a rough scan. Slice 2 replaces it.
- ServerStack has no full Linux time.
- Whether today's restart can repeat a single group at the same commit (decision 3) was not checked.
- The suite minutes of run 8d38f36d are from the card. The run was still going.
- The desktop's load from other projects is not separated from the run's own load.

## Verification design for slice 2

- V-1 covers markers, platform policy and the conservative default, including partial
  platform exclusions and classes with no discovered Linux pass.
- V-2 covers class-local signals, partial types, test dependencies and impact-linked source.
  The staged ReceiptScan host and the CRLF expectation are negative scanner witnesses.
- V-3 compares text and JSON on the same checkout and checks class, case and timing totals,
  including visible gaps in compiled and timing inputs.
- R-1 runs the named policy and layering guards. R-2 runs the nightly live-lane classes
  selected by the changed scripts paths. R-3 checks evidence-diff and the merge tree.

PC-1 is pending for SourceLanding Mutation. Remove the Linux pass requirement.
PC-2 is pending for SourceLanding Mutation. Remove helper traversal and, separately,
the impact edge lookup.
PC-3 is pending for SourceLanding Mutation. Match an unrelated helper by simple name.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | tests/Antiphon.Tests.Scripts | release-test-placement | `/*/*/ReleaseTestPlacementTests/*` | V-1, V-2 | all listed, 0 failed | 15 | 6 |
| CP-2 | S2 | tests/Antiphon.Tests | placement-adjacent-guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1, R-2 | all listed, 0 failed | 78 | 14 |
| CP-3 | S2 | tests/Antiphon.Tests.Invariants | placement-fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | all listed, 0 failed | 1 | 3 |

### Read the placement report

`scripts/antiphon release-test-placement` prints one row per managed test class
and totals per policy suite. Add `--json` for the same rows and totals as JSON.
Source counts include inline argument rows and are a lower bound where a data
provider or project condition changes discovery. Command suites have no managed
class counts.

For expanded counts, point `--discovery` at a current release discovery folder
containing the `<suite>-profile.discovery.json` files. Point `--linux-run`
at the latest full green Linux nightly folder to compare its class discovery
and passing TRX with current discovery. That folder needs its original
`summary.json`, profile discovery and chunk TRX files. A same-HEAD Linux folder
can supply both inputs. Classes without this evidence retain their Windows
placement unless the source or policy declares them Linux-only. A mixed class
retains Windows placement and names its need for a split.

Known minutes come from matching class-count rows with measured or TRX timings
or an observed complete class wall time. The JSON also exposes packer prices
including provisional bounds. Neither sum is the wall time of a release.
A Windows signal describes the scanner's match in the class, a test dependency
or a product source linked by the impact index. Staged runtime asset selection
and checkout line endings are outside those lexical signals. The historical
reproductions exercise those gaps so an absent signal stays visible.

### R11 cost for slice 2

The new class uses small source strings and opens no files, child processes,
databases, browsers, or test hosts. It has no fixture hooks, polling, timers,
limiter or shared state. Test data is supplied directly. Parsing is in process
and shared within each scan. Each reported source is read once, and a reverse
index propagates helper signals without walking the graph once per class.
Namespace and project references bound that propagation to visible source types.

The manual report reads tracked paths, HEAD and tracked status in three Git calls. It neither
builds test projects nor launches tests. CP-1 selects the new scripts class.
The eleven named policy and nightly guards share CP-2's server test build.
There is no full-assembly selection. The invariant is that a class only becomes
portable when its evidence warrants it. Classes with incomplete source or
Linux evidence stay on Windows. The CP-1 red showed 0.32 seconds of test work
after a 3.37-second startup on Linux. There is no per-case Windows process
startup cost.
