# Where Code, Review and Merge time goes, and what would make the loop dramatically faster

Date 2026-11-30. Task 2a5e0b25 (Investigate, desktop). Read-only apart from four builds through `build-slot` in a scratch worktree that has since been removed. Source tree: master `14f6931eb`.

## Answer

The biggest losses are in **process**, not in compile speed:

1. **Reviews almost never pass.** 47 of the last 50 Reviews returned `finding=found` (blockers) and none returned clean. 26 of the 50 were round 3 or later, and 10 were past the three-round cap. Reviews used 104 seat-hours.
2. **Reviews re-verify far beyond "short".** Review b44abdd6 ("short and diff only") found its blocker after 8 minutes. It then spent 155 minutes on rosters: 79, 23 and 362 cases, client checks, and replays of the repair base and the pre-fix code.
3. **Codex `cyber_policy` turn kills.** There were 619 kills from 2026-11-28 to 2026-11-30, all on Codex: 469 on 16 Reviews, 145 on 12 Customs, 4 on Code/Debug. Each kill waits about a minute for the resume and then reloads context. Review 8310081d took 203 kills in 354 minutes.
4. **Builds are mostly cold.** Every checkpoint row gets a fresh output. A Code task's evidence shows a median of 6 builds, 36 build-minutes and 15 slot-wait minutes. Per test row, the build costs roughly 25 times the test itself.
5. **The test project is a monolith.** `Antiphon.Tests` has 840k lines and 18,012 tests in a 49-project closure. Its own compile is 217 s after a one-line test edit on the desktop, of which analyzers are 41 s.

## 1. Time breakdown: last 50 completed tasks per role (project d4ea7ae9)

Source: `GET /api/agent-tasks?projectId=…&status=Succeeded,Failed,Blocked,Canceled` and `GET /api/agent-tasks/{id}` events (250 tasks). Seat time runs from `Dispatched to agent` to the first Completed, Failed, Canceled or Blocked event. Queue classes come from the `Held` event details.

| Role (dates) | Seat min med / p90 | Seat h total | Queue min med / p90 | Main queue class (min, summed) | Blocked-idle min (events) | Cancel / fail seat h | Cost $ med |
|---|---|---|---|---|---|---|---|
| Code (11-23..27) | 78 / 228 | 98.6 | 1 / 9 | runner 113, remotePrep 113 | 78 (6) | 3.1 / 21.7 | 27 |
| Review (11-28..30) | 113 / 215 | 104.3 | 13 / 75 | **host budget 1,139** | 2 (1) | 3.8 / 6.6 | 30 |
| Debug (11-26..30) | 42 / 108 | 68.6 | 1 / 35 | runner 89, remotePrep 78 | **1,250 (6)** | 1.7 / 27.6 | 13 |
| Merge (11-25..30) | 30 / 94 | 50.5 | 2 / 76 | **host budget 948** | **749 (26)** | 9.1 / 1.2 | 7 |
| Custom (11-29..30) | 117 / 249 | 112.9 | 1 / 31 | host budget 416 | 27 (11) | **33.2** / 8.3 | 26 |

`cyber_policy` kills come from the server log grep `deferred: session … ("Unknown": cyber_policy/null)` in `C:\src\Antiphon\server\logs\antiphon-2026112{6..9}.log` and `antiphon-20261130.log`. The daily counts are 2, 3, 285, 200 and 129. The ladder is in `ApiErrorRecoveryService.cs:376`. Its cap is `UnknownAttemptCap=3` per recovery (`SupervisionSettings.cs:223`), and no task-level limit appears: one task was killed 203 times.

**Inside a seat** (checkpoint receipts): 968 runs, 1,481 rows and 201 granted builds, copied from server2 `/work/{code,review,merge,debug}-evidence/**/report.json` since 2026-11-24.

| Phase | Total min | Typical | Note |
|---|---|---|---|
| Build, granted, all projects | 1,134 | `Antiphon.Tests` med 507 s, p10 57 s, p90 784 s (n=105) | Median is about 500 s at every load band from 15 to 45+. It is about 44 s only below load 15, where builds were incremental. |
| Build-slot wait | 463 | `Antiphon.Tests` med 45 s, p90 421 s | |
| Test-host startup + teardown | 460 | rows of ≤20 tests: startup med 12 s | |
| Test execution | 1,289 | rows of ≤20 tests: med 9 s; tests per row med 2, p90 91 | The large totals come from rosters (68,364 tests executed). |
| Checkpoint finalization | 197 | about 19 s per Code run (`budget.finalizationSeconds`) | The 10–20 min claim does **not** appear in receipts. |
| Per evidence dir (task) | | Code: 6 builds, 36 build-min, 15 wait-min, 17 test-min (median of 17). Review: 3 builds, 12 build-min, 7 test-min (27). Merge: 1 build, 11 min (3). | |

Model thinking time and the agent-shell load gate are **not in receipts**. The gate is a brief instruction implemented as a sleep loop in the agent's shell. The only measurement is `docs/investigations/2026-11-17-merge-259-timing.md`: 85 of 159 minutes were spent waiting for load, 44 minutes on tests, 19 on the model and 3.5 on the build. In the b44abdd6 transcript (`GET /api/sessions/a4af5754…/transcript`), test rows waited twice for "load below 30".

## 2. Build and test structure (desktop, 4 cores / 8 threads, `build-slot` maxcpucount 4, waited 0 s each)

| Measurement (scratch worktree at `14f6931eb`, `tests/Antiphon.Tests`) | Wall | Compiled | Csc time |
|---|---|---|---|
| Restore (warm NuGet cache) | 11 s | — | — |
| **Cold build** (`--no-restore`) | **491 s** (8:10) | 50 projects | 647 s summed across projects |
| One-line edit in `server/Application/Services/AgentTaskReplyService.cs` | **115 s** | Antiphon.Server only (the reference assembly is unchanged, so dependents were skipped) | 90 s |
| One-line edit in a `tests/Antiphon.Tests/Application/*Tests.cs` file | **231 s** | Antiphon.Tests only | **217 s** |
| Same test edit with `-p:RunAnalyzers=false` (csc `/skipanalyzers+`; generators incl. TUnit still run) | **190 s** | Antiphon.Tests only | **176 s (−41 s, −19%)** |

- **Sizes** (`git ls-files *.cs`, line counts):

  | Project or area | Files | Lines |
  |---|---|---|
  | `tests/Antiphon.Tests` (`[Test]` methods 18,012; about 3,786 classes) | 2,477 | **840,686** |
  | `server/` (Application/Services 181k, Migrations 75k) | 1,565 | 362,484 |
  | other `tests/` | 608 | 149,925 |
  | `scripts/` | 395 | 142,866 |
  | `src/Antiphon.SessionRunner*` | 221 | 46,582 |
  | `tools/Antiphon.Checkpoints` | 91 | 17,119 |

  Inside `Antiphon.Tests`, Application is 488k lines, Scripts 153k, TestHelpers 55k, Infrastructure 38k and Checkpoints 33k.
- **Reference graph.** `Antiphon.Tests` has **37 direct ProjectReferences** and a closure of 49 projects: server, SessionRunner, Checkpoints, Nightly, Scripts, LandGraphAudit, DerivedImpactIndex, 10 probe/child/host executables and others. A change to `SessionRunner.Contracts` or `Messaging` reaches 23 projects; `Agents.Pty` reaches 20; `Server` reaches 12.
- **Warnings.** The build reports 2,699, from 980 unique source locations. The top rules are CS8604 (482), CS0436 (238), CA1416 (72), CS8602 (54), CS8603 (32), CS8625 (18), CS8600 (14), CS9124 (8), CS8620 (8) and MSB3277 (30). CS0436 comes from linked sources (`<Compile Include="..">`) compiled into several assemblies: 59 in `Antiphon.Tests`, 44 in LiveClaude.Tests and 43 in Tests.Support.Core. Examples are `RcPort` and `PwshPrivateCache`. 736 of the unique locations are in `Antiphon.Tests`.
- **Build settings.** `Directory.Build.props` holds `SourceRevisionId=unknown` and `EnableSourceLink=false`, which is good: commits do not invalidate builds. There are no `Deterministic`, `ProduceReferenceAssembly` or analyzer overrides, so SDK defaults apply, and reference assemblies are on, as the 115 s server measurement shows. On **Windows**, every wrapped build is forced to `UseSharedCompilation=false`, `DOTNET_gcServer=0`, `MSBUILDDISABLENODEREUSE=1` and no MSBuild server (`scripts/lib/BuildDriverEnvironment.cs:405-410`; the log shows "using command line tool by design"). This was not A/B-measured here.
- **Monolith cost is compile, not discovery.** A narrow row runs a median of 2 tests out of 18,012, with 12 s startup and 9 s execution. The build in front of it is 57–784 s.
- **Checkpoint rows stay cold by design.** `docs/testing-and-build.md` §"The checkpoint tool and land verification stay cold" (~line 1617) gives each row a fresh output, and `SourceRunGuard` refuses reuse. The same doc measures a new output name at 97% of a cold build. Its citation `investigations/2026-10-31-incremental-builds-and-worktree-reuse.md` does not exist on master.

## 3. Avoidable process time (from the numbers above)

| Source | Evidence | Avoidable per task |
|---|---|---|
| Review bounce rate (94% found, 0 clean) and rounds past the cap | 26/50 at round ≥3, 10 past 3; since 11-16, 404 Reviews over 97 cards; CARD-1514 alone had 56 Reviews and 150 Code/Debug tasks | each extra round ≈ 113 min Review + 78 min Code |
| Reviews running Final rosters, base replays and pre-fix replays | b44abdd6: blocker at minute 8, report at minute 163; `ceilingBudget` rolePolicy 240 min | ≈ 70–100 min per Review |
| Codex `cyber_policy` kill loop | 619 kills; affected tasks used 81 seat-hours; 8310081d had 203 kills in 354 min | ≈ 50 min per affected Review (mean); up to 3+ h |
| Cold build per checkpoint row | Code median 6 builds = 36 min plus 15 min wait; Review 3 = 12 min | ≈ 30 min per Code, ≈ 10 min per Review |
| Host budget queue (server2 6/6) | Review 1,139 min / 50 = 23 min mean; Merge 948 / 50 = 19 min | shrinks as seats get shorter |
| Blocked tasks holding seats (parking off) | Merge 26 Blocked events, 749 idle min; Debug 1,250 min (one 20 h) | ≈ 15–30 min per Merge |
| Canceled or duplicated work | Custom 14/50 canceled = 33 seat-hours; Merge 8/50 = 9 h | — |
| Agent-shell load gate (40/30) | merge-259: 85/159 min; not recorded in receipts | unmeasured now; was 53% of a Merge |

## 4. Restructuring options, with estimated effect from these measurements

| Option | Mechanism | Estimated saving |
|---|---|---|
| A. Reuse one build per commit across rows and across Code→Review (CARD-1629 step 2; warm `.antiphon/checkpoint-obj` in CARD-0824 slot worktrees) | a row at an already-built SHA skips the build; a warm slot turns 491 s into 115–231 s | Code −25–30 min, Review −8–10 min, Merge −5 min |
| B. Split `Antiphon.Tests` into area assemblies (Review/GitHub, dispatcher/admission, sessions/pty, checkpoints/tools, Scripts/guards/docs, Infrastructure) and drop non-area references (probes, Nightly, LandGraphAudit) from each | a test edit compiles about 1/5 of 840k lines (≈ 45–60 s instead of 217 s); a server body edit no longer touches tests | −2.5 min per incremental build; −3–5 min per cold build on server2 (less closure); impact selection chooses assemblies |
| C. `RunAnalyzers=false` for Code/Review rows; analyzers kept at Merge and rc | measured −41 s per `Antiphon.Tests` compile | −1–4 min per task (1–6 builds) |
| D. Remove linked-source duplication (CS0436) by moving `scripts/lib` shared files into one referenced library | 238 conflicts; the same files are compiled into 3+ assemblies | small (seconds); also removes warning noise |
| E. Windows: A/B the forced `UseSharedCompilation=false` (compiler server off) | each of 50 csc processes starts cold | unmeasured; desktop builds only |
| F. Derived-index assembly selection plus a smoke category | after B, a row builds only its assembly | follows B |

## 5. Ranked recommendations

| # | Change | Saving per task (min) | Effort | Risk | Do first |
|---|---|---|---|---|---|
| 1 | Review = diff read + red witness + one row; hard 60-min ceiling; blockers only (data loss, integrity, availability, secrets); no Final rosters or base replays | Review −70 to −100 | S | low (rc is the gate) | change the Review brief template and `ceilingBudget` rolePolicy 240 → 60 |
| 2 | Stop the `cyber_policy` loop: treat it as non-retryable after 2 kills per task, then fail over to Claude (operator prefers Opus) | affected Review −50 mean, −180 worst | S | low | classify `cyber_policy` as non-transient; add a task-level kill cap |
| 3 | Build once per commit and reuse warm obj in slot worktrees | Code −25–30, Review −8–10, Merge −5 | M | medium (provenance seals) | CARD-1629 step 2: reuse a sealed build at the same SHA |
| 4 | Cut review rounds: the author runs the reviewer's rubric before handing off; round 2+ diff-only and blocker-only; the operator decides after round 3 (already policy, but 10/50 exceeded it) | −1 round per slice ≈ −190 (Review + Code) | S | low | enforce the cap in dispatch (refuse round 4 without an operator token) |
| 5 | Split `Antiphon.Tests` by area plus `RunAnalyzers=false` in the inner loop | −3–5 per build; −1–4 analyzers | L / S | medium (fixtures shared through TestHelpers) | analyzers first (S); then a split plan starting with Scripts (153k) and Checkpoints (33k) |
| 6 | Park Blocked tasks or auto-answer runner-sync blocks; Merge Blocked under CARD-2086 frees its seat | Merge −15–30 | M | low | enable parking for Merge/Debug only |
| 7 | Drop the agent-shell load gate; rely on broker admission (`build-slot` caps CPU) | Merge up to −50% (merge-259) | S | medium (server2 I/O saturation) | remove it from briefs; record admission waits in receipts |

**Top five together** (1, 2, 3, 4, 5) cut a typical Code+Review+Merge cycle of about 78 + 113 + 30 min, plus 13 + 2 min queue, plus one extra round (about 190 min), from about 6.5 h to about 2.5–3 h. The estimate is Review −80, one round fewer −190×0.5, Code −30, Merge −5 and builds −5. Most of the gain is process (1, 2, 4), which needs no code restructuring.

### Draft cards

1. **Review short-mode contract: 60-min ceiling, blockers only, no Final rosters.** Review briefs and `ceilingBudget` rolePolicy (240 min today) let "short and diff only" Reviews run 2–3 h of rosters and base replays (b44abdd6: blocker at minute 8, report at minute 163). Cap it at 60 minutes, with one red witness and one narrow row.
2. **Codex `cyber_policy` kills loop forever: make it non-retryable and fail over.** 619 kills in 3 days (8310081d: 203 kills in 354 min). The `Unknown` cap of 3 is per recovery, not per task. After N kills per task, stop resuming and re-dispatch on Claude.
3. **Reuse a sealed checkpoint build at the same SHA across rows and stages (CARD-1629 step 2).** Code tasks build `Antiphon.Tests` a median of 6 times (36 min plus 15 min slot wait) at about 500 s each. Reuse the sealed output and keep warm obj in slot worktrees.
4. **Enforce the three-round Review cap at dispatch.** 10 of the last 50 Reviews were round 4–6. Refuse a round-4 Review without an operator decision, and require the author to self-review against the blocker rubric before handoff.
5. **Split `Antiphon.Tests` (840k lines, 37 direct references) by area, and skip analyzers in the inner loop.** A one-line test edit recompiles 217 s (176 s without analyzers). Start with Scripts and Checkpoints test assemblies, then let the derived index select assemblies.

## Uncertainties

- Model thinking time per task was not measured, apart from merge-259 (19 of 159 min).
- The agent-shell load-gate wait is not in the receipts for this window.
- What triggers `cyber_policy` (brief wording or diff content) was not established.
- Rows from runs with no build record (1,130 rows) carry no build time, so build totals are a lower bound.
- The Windows compiler-server setting was not A/B'd.
- Savings are estimates from medians, not trials.

Not done, noted: the fix ideas above are card drafts only. Nothing was implemented.
