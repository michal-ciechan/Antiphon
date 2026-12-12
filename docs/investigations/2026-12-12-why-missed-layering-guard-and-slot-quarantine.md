# Why missed: layering allowlist edge and slot `refs` quarantine

This was a design choice that the written layer prose allows and the strict ratchet forbids, and the 2026-11-30 "land quicker" rule then kept the ratchet out of Code, Review and land. The plan told Code to add an optional `HostStatsCache?` parameter on `PhoneHomeRunnerDirectory` (`docs/superpowers/plans/2026-12-10-card-2126-phone-home-host-stats-plan.md` D-5). `docs/project-context.md` lines 109–110 say Infrastructure depends on Domain and Application. `tests/Antiphon.Tests/Layering/allowlist.txt` line 1 is `strict: true`, and `C1729LayeringGuardTests` (11 `[Test]` methods, category `RepositoryInvariant`) fails any unlisted edge. The plan never names `allowlist.txt` or `C1729`. Code (Grok High `7a4b5939`) implemented that parameter. Review (Grok High `630a1c24`, round 1, scope Full) read the diff, re-validated the two new classes, and did not mention layering. Land verified with a build and no test filter. The guard first ran in rc/2026-12-07.28 Full run `805ba028` and failed in about 10 ms of test time. The tests existed. The review ran. The selection excluded them on purpose.

Owner: [why-missed write-up](../orchestration-loop.md#why-missed-write-up-card-1781). Operator question 2026-12-12.

## Introducing commit/card

introducing commit/card: `277440a2c5bc256206d3a5296a63ba35238370c1` (CARD-2126), committer 2026-12-10 15:21:36 +0000, parent `8e5f53b28778bf45258b66817cdf1f9d0b2b2f05`. Landed inside publication of `45525060d8c1f906388394f474447665e7ee33d4`, `remoteConfirmedAt` 2026-12-10T15:31:55.355794Z, operation `18114c06-5006-4799-9168-bae6611556ca`, request `87017f65-95ba-4c17-bb0f-636b42b53fd1`.

The branch commit that introduced the same edge is `1965ef82c5cc806249dc744540ea0b3efbfc9d55` on `feat/card-task-7a4b5939`. Field and constructor: `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:44` and `:61–63`. Uses: `:472`, `:1140`.

## A. The layering regression

### 1. Origin

CARD-2126 (`35cf5692-eb99-4c55-9d93-d16e88f28d91`) is still column Review (updated 2026-12-10T15:21:22Z, 18 revisions). Two High Grok pipelines ran on 2026-12-10. Neither was Investigate of this edge. The morning Investigate `1fcc0995` (Grok, 10:04–10:16Z) was the disk-fill investigation.

Families slice, which the plan told not to edit `PhoneHomeRunnerDirectory` when the four sample tests already passed: Plan `c9a1d680` Grok, TestDesign `611eb818` Grok, Code `39a37186` Grok, Review `08939552` Grok. Stage outcome `a35c9bc9-f6a2-44f1-bcef-bb893aed9083` is Review Clean, scope Full, `reviewedSourceClean` true, SHA `ab6dc778a0b8`, recorded 2026-12-10T12:48:27Z. That slice is not the edge.

Phone-home slice, which is the edge:

| Stage | Task | Kind / tier | When (UTC) | Tip |
| --- | --- | --- | --- | --- |
| Plan | `1d867627-145d-4656-9569-d50f713dfe2c` | Grok High | 13:13–13:36 | `c3fcbf387b1cef44f6f2e88180045e5b4b063104` |
| TestDesign | `3db0f0a3-2560-4863-ac6f-93f5aa8a8c80` | Grok High | 13:39–13:56 | `a6ffbd4c5992159cba3a9db992af479359d02f81` |
| Code | `7a4b5939-9b33-41df-86c8-55989feefe11` | Grok High | 14:32–15:09 | `716ab67919b0b374f744d6cfe57312ffc936da42` |
| Review | `630a1c24-7c44-4351-b871-2fce1e04a694` | Grok High | 15:11–15:21 | same SHA, evidence `1c5daeb0-470d-499a-af8f-ce2cbdd601b0` |
| Land | server, request `87017f65` | — | 15:21:23–15:31:55 | verified `45525060d8` |

No Mutation (the Code report leaves PC-1..PC-5 pending). No Merge role. Debug of the rc failure is later: `c79059af` Claude Code High (10:44–10:47Z on 2026-12-12), then repair `d62c99cd` Claude Code High.

D-5 of the plan says the new `HostStatsCache?` parameter is last on `PhoneHomeRunnerDirectory`, and `AntiphonComposition` passes `GetRequiredService<HostStatsCache>()`. TestDesign restated that design and mapped five witnesses onto the heartbeat behaviour. A search of the plan file finds no `allowlist`, `C1729`, or architecture-principles citation. The edge is what the plan ordered, not a shortcut past the plan.

The prose and the ratchet disagree. `docs/project-context.md` lines 86–110: "HARD ENFORCEMENT", Infrastructure "Depends on Domain + Application", and `C1729LayeringGuardTests` inventories references against `layers.txt` and `allowlist.txt`. Rule 3 on line 134 only restates that Domain has zero infrastructure dependencies. `allowlist.txt:1` is `strict: true`. The same file already allowlists `PhoneHomeRunnerDirectory.cs -> RemoteSpillCourier` at line 68. A new concrete Application type was therefore a design the prose accepts and the committed allowlist rejects until a row is added.

### 2. Review

Review `630a1c24` is round 1, scope Full, outcome Clean, `reviewedSourceClean` true, range `34d86324e4345900de17241e4622af3855c9f75f..716ab67919b0b374f744d6cfe57312ffc936da42`. Stage outcome recorded 2026-12-10T15:21:04Z, detail `commits=0`. The report's evidence block is:

```
subjectTaskId: 7a4b5939-9b33-41df-86c8-55989feefe11
reviewedSourceSha: 716ab67919b0b374f744d6cfe57312ffc936da42
reviewedSourceClean: true
ordinaryScopeCompleted: Full
reviewRound: 1
reviewedRange: 34d86324e4345900de17241e4622af3855c9f75f..716ab67919b0b374f744d6cfe57312ffc936da42
```

What it ran: receipt `20261210-145913-a832`, CP-1 `/*/*/C2126PhoneHomeHostStatsTests/*` 3/3, CP-2 `/*/*/C2126HeartbeatHostStatsTests/*` 2/2, `checkpoints validate` exit 0, merge-tree clean against `06d0378ad0`, evidence-diff 6 commits and 0 violations. The report says "Tests were not rebuilt or rerun." It discusses `HostStatsCache.Record` as behaviour. It does not mention `allowlist.txt`, `C1729`, layering, or an Infrastructure to Application edge. The Code report states "The historical guard union was not run" and that impacted-classes hubs "stay on nightly/rc".

That follows the standing rule, not a skipped checklist line. `docs/orchestration-loop.md` lines 686–690, operator 2026-11-30: "Land quicker, test less". Code, Debug and Custom "run only the new or changed test classes that directly cover the change" and "Do not run guard batches". Review "reads the diff and runs at most the new direct class". Merge "compiles the final tree once" and runs a test class only for a hand-resolved conflict. "rc runs do the wider testing". The same paragraph says this supersedes older per-task and Merge test selections. `docs/testing-and-build.md` line 381 repeats "with no guard batches" and then, on lines 392–396, still describes the historical layering rows and "A repository invariant reads tracked files and runs on every Merge." The agents followed line 381 and rule 8. No review-engine check file in this tree names `C1729` or the layering allowlist.

Land request `87017f65` completed with `verificationFailureStep` null. The task's `verification.selection` is null. `LandVerificationPolicy.DecideAsync` (`server/Application/Services/LandVerificationPolicy.cs:15`) returns `selected-tests` only when the filter is non-empty; an empty filter on a code diff returns `diff-requires-build` (line 24). The recorded Verify detail is the hardcoded "build OK; selected verification passed" (`AgentTaskLandService.cs:854`). The publication is Landed. This is the structural reason the invariant first ran in the rc: rule 8 removed it from Code, Review and the land build, and left it to the qualification prefix.

### 3. Tests

`C1729LayeringGuardTests.Repository_graph_satisfies_the_committed_allowlist` is `tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs:102–116`. Under `strict: true` it asserts `result.Unlisted` is empty (line 111). The class has 11 `[Test]` methods and `[Category("RepositoryInvariant")]` at lines 11–12. Debug `c79059af` reproduced the failure on the rc pin: chunk `antiphon/invariant-invariant-all-group-1` ran 266 tests, 265 passed, 1 failed, summary `VIOLATIONS 1 LISTED 54 STALE 0 AMBIGUOUS 16`, and "the test fails deterministically in 10 ms." At that diagnosis, `origin/master` was `ae271c40b1` and `git diff bfa8137ee..origin/master` was empty for the three files. A later fetch for this note shows `origin/master` is `155f24359b8cbca396b43e79d44f871ee5796cfb`, which adds the allowlist row and leaves the constructor in place.

Debug `d62c99cd` later counted the current `Antiphon.Tests` category `/*/*/*/*[Category=RepositoryInvariant]` as 351 total (348 passed, 0 failed, 3 skipped) after the allowlist row, and explained the rc chunk's 266 as policy narrowing or an older pin. C1729 itself was 11/11 on that repaired tree (receipt `CP-1-20261212-105134-9e57`). The category receipt was marked invalid for the three designed skips (`reason=skip_host_ineligible`).

Nothing before the rc ran this class on the new edge. Code ran only `C2126PhoneHomeHostStatsTests` and `C2126HeartbeatHostStatsTests`. Review validated those receipts. Land built. The derived-impact cap for `PhoneHomeRunnerDirectory.cs` (`tests/derived-impact-index.json` near the `reason: cap` entry) owes two classes and does not list `C1729LayeringGuardTests`, so the ordinary impacted-classes roster would not have emitted it either. `docs/testing-and-build.md:394` reserves `--repository-invariants` for the Merge selector, which rule 8 no longer runs.

Nightly: `docs/nightly-watchdog.md` line 19 treats 01:00 London as the start-overdue hour. In December that is 01:00Z, so one scheduled window (2026-12-11T01:00Z) sits between the land and the failure. `git log origin/master --since='2026-12-10 15:31' --until='2026-12-12 01:30' --grep=nightly` is empty. Of 61 board cards updated after 2026-12-10T15:00Z, none have nightly, invariant, C1729 or layering in the title. This runner has no Windmill job receipt. Whether that nightly pulled master and ran the prefix is unverified. If it ran on a tree that contained `277440a2c`, the same assertion would have failed.

Build cost of reaching the 10 ms assertion, from receipts already on file:

| Receipt | What | Duration |
| --- | --- | --- |
| Plan `docs/superpowers/plans/2026-12-03-card-0000-rc-invariant-incremental-build-plan.md:72` | Linux cold `Antiphon.Tests` at `b5b7d5e6` | 298 s |
| Same plan, D-1 | Windows cold `Antiphon.Tests`, restore already done | 491 s |
| Same plan, sample `a10509e6` | Windows qualification .NET build | 495 s |
| Code `7a4b5939` CP-1, run `20261210-145913-a832` | Linux `tests/Antiphon.Tests` build on server2-temp | 349.5 s (tests 0.26 s) |
| Run `805ba028` via Debug `c79059af` | Windows rc prep: start 01:07Z, client receipt 01:08:02Z, `dotnet build` 0 errors at 01:19Z | about 12 min wall, then the chunk |

### 4. Detection latency

| When (UTC) | Event |
| --- | --- |
| 2026-12-09 17:00:40 | rc/2026-12-07.27 tip `3a7c7940793e`. Does not contain `277440a2c`. |
| 2026-12-10 03:25–04:12 | Census still calls `checkout-9d694af1` the live rc27 run (`docs/investigations/2026-12-10-desktop-disk-census.md`). That cut cannot fail this edge. |
| 2026-12-10 15:21:36 | `277440a2c` committer time. |
| 2026-12-10 15:31:55 | Land confirmed on `master` at `45525060d8`. |
| 2026-12-11 01:00Z | Scheduled nightly window. No result recorded in git or on the board. |
| 2026-12-12 00:41:44 | rc/2026-12-07.28 tip `bfa8137ee63f`. First rc ref that contains the edge. `rc/2026-12-08` (`f896e7e5`, 2026-11-30) does not. There is no ref between .27 and .28. |
| 2026-12-12 01:07Z | Run `805ba028` starts. |
| 2026-12-12 01:22Z | Invariant chunk fails. Prefix stop (`repository-invariant-failed`) means no product chunk ran. |

Latency from land confirm to the failure is about 33 hours 50 minutes. Eighty commits reached `origin/master` in that window (`git rev-list --count`). They were not each re-qualified; this was the next cut. rc27 was not a wasted run of this bug. It was cut the day before the commit. The wasted qualification is `805ba028` itself: prep plus a 266-test chunk, then a stop.

### 5. Systemic pattern

The same rule keeps producing rc-only invariant catches. Counted from notes and repair commits since 2026-11-12, not from every red chunk:

- 2026-11-30, rc run `7f01f9b0`, repair `af07cd4481d37d12c11e5bca86a313c05c3a9a40`. Nine `RepositoryInvariant` guards, including a layering row `ClaudeCliModels -> ClaudeCliCostBasis` for commit `3bfad8d1d`. Same shape as this miss: the edge landed, the allowlist row arrived in the rc repair.
- 2026-12-02, `docs/investigations/2026-12-02-why-missed-rc-herdr-boundary-map.md`. Slice `7106184af8` edited `layers.txt`. `RcBoundaryChunkIdTests` failed on restart run `c9402bd1`. The slice's catalog check was green. `impacted-classes` on `layers.txt` returned no class.
- 2026-12-03, `docs/investigations/2026-12-03-why-missed-three-invariants-red-after-slice-lands.md`. Run `42b64602` stopped the first invariant chunk at 262 passed and 3 failed. The note names the November 30 compile-only Merge rule and says direct slice tests left the checkpoint audit to rc. The same morning, `docs/investigations/2026-12-03-why-missed-lane-category-red-after-pump-guard.md` is the lane-category sibling.
- 2026-12-12, this `C1729` failure.

That is four recorded repository-invariant escapes under the direct-class rule, two of them layering allowlist or layer-map misses. It repeats. CARD-1729's own allowlist edits on 2026-11-29 and 2026-12-01 shipped the row in the same commit as the edge. Those are the ratchet working, not misses. Debug `6a759bfa` is not an object in this clone. The FIFO roster commit on master is `faa3f3c86d` (2026-12-11, "roster the Windows skip for the replaced FIFO lock witness"), a roster repair, not this allowlist cause.

`docs/investigations/2026-12-03-why-missed-three-invariants-red-after-slice-lands.md` already asked for a post-land run of `Antiphon.Tests.Invariants` before the next cut. This edge lives in `Antiphon.Tests`, so that Invariants-project run would not have compiled `C1729LayeringGuardTests`.

### 6. Candidate changes

Not implemented. Ranked for the operator. The cheapest change that would have caught this one is the first row: the plan already wrote the edge.

| Change | Who | Wall cost | Catches this edge? |
| --- | --- | --- | --- |
| Plan/TestDesign sentence: a new Infrastructure type reference to an Application type is an `allowlist.txt` row or a port in the same change | Plan author | Minutes. No build | Yes. D-5 names `HostStatsCache?` on `PhoneHomeRunnerDirectory`. A shortcut the plan does not name would still slip. |
| Add `/*/*/C1729LayeringGuardTests/*` to the Code selection whenever the diff touches `server/**/*.cs`, on the `Antiphon.Tests` build the direct class already pays for. Review re-validates that receipt | Code, then Review | About 10 ms of test time after the build. Linux build already measured 349.5 s for this slice. Windows cold test-project build 491 s when the project is not already built | Yes, including a shortcut the plan omitted. |
| Same class in the land verifier when the diff is not docs-only | Land | Seconds if the test assembly exists; otherwise the test-project build above. The land of `7a4b5939` already spent ~10 min on a build | Yes. |
| Pre-cut sweep of `/*/*/*/*[Category=RepositoryInvariant]` on `Antiphon.Tests` (351) before cutting rc | Whoever cuts rc | This run's prep was ~12 min before a failing chunk. The December 3 note's Invariants-project sweep does not compile this class | Yes. Catches the whole category, not only layering. |
| Review checklist sentence with no test | Reviewer | Minutes | Not reliable here. Rule 8 told the reviewer to stop at the new class, and the Clean report never mentions layering. |
| Pre-commit hook of `C1729` | Every committer | The test-project build on every commit | Yes, at the highest friction. |

Cheapest pre-land check for the CARD-1782 table: `server/Infrastructure/**/*.cs` -> `/*/*/C1729LayeringGuardTests/*`.

## Approving reviews

- `630a1c24-7c44-4351-b871-2fce1e04a694`, scope Full, round 1, selection `/*/*/C2126PhoneHomeHostStatsTests/*` and `/*/*/C2126HeartbeatHostStatsTests/*` (receipt `20261210-145913-a832`). Outcome Clean. Evidence `1c5daeb0-470d-499a-af8f-ce2cbdd601b0`.

## Outside the selection

why the failing test was outside that selection (lane/category/path): rc repository-invariant prefix, category `RepositoryInvariant`, path `tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs`. Rule 8 places that lane on nightly and rc. The direct classes were `C2126PhoneHomeHostStatsTests` and `C2126HeartbeatHostStatsTests`.

## Exemption

same cause as an already written note: none. The 2026-11-30 allowlist repair and the 2026-12-02 / 2026-12-03 invariant notes are the same rule and a different failing assertion.

## B. Slot quarantine stall (ten lines)

1. Origin: `RequireNoLinuxGitMetadata` treats a child named `refs` as a repository (`src/Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs:231–236`, introduced `b1de9977d821e896ce011f57b99123a8e73d9e60`, 2026-11-30 07:43, "Prove the empty refs directory in a linked-worktree registration", on top of `4b70ce64aa` and `60bfaf3a77`). That is design: borrowed git object dirs have no `.git` marker, so the name `refs` is the signal.
2. Review of that guard was not re-opened here. The false positive is ordinary build output (`node_modules/ajv/lib/refs`, `Debug/net9.0/refs`), which the name check cannot tell from a git dir.
3. Tests: `C0824WorkspaceSlotResetTests` expects `protected_repository` for a `refs` child. `C2368CheckpointSlotLayoutTests` stops checkpoint output from emitting that name. Nothing asserts that `ajv/lib/refs` is left alone.
4. Latency: the guard is on master from 2026-11-30. Debug `42ab2ab8` (Claude Code High, 2026-12-12 10:49–10:53Z) found 9 open quarantines against limit 4; seven opened 00:59–02:09Z, so the pool had been stalled about 10 h when diagnosed. The running server2-temp image was `45a97f99` (rc/2026-12-07.23, 2026-12-06), which has the guard and does not contain the CARD-2368 fix `1a266bacd8`.
5. Pattern: the same diagnosis counts 25 `protected_repository` ledger rows, 18 already released. It repeats on every Code task that builds the client or the server.
6. CARD-2368, CARD-2370 and CARD-1961 are column Review and their product commits are already on master: 2368 through `1a266bacd8` / Merge `d3005598` (Codex High, settled 2026-12-09, only a Rebase stage row), 2370 as `f9b8bf16a884` (land confirmed 2026-12-10T06:31:45Z after Review `d14560bf` round 2 Clean; round 1 `83aae4d6` was Found; reviewed tip `263cc971` is the pre-rebase SHA), 1961 as `72d98d936d` (2026-11-17, Review `ca5bf90c` Clean the same day). The column did not move to Done. Those lands do not exempt a child named `refs`. CARD-2420 (`4a5231ae-f810-45ac-8734-425bc742944f`, In Progress, Debug `0d2d51be` dispatched 2026-12-12T11:52Z) is the ajv card, filed after the diagnosis. No board search hit for "ajv" existed when `42ab2ab8` reported.

## Not done, noted

The allowlist row is `155f24359b8cbca396b43e79d44f871ee5796cfb` (`test(CARD-1729): allow PhoneHomeRunnerDirectory -> HostStatsCache until a port exists`, committer 2026-12-12 10:51:11 +0000). When the land API was read, request `f2304184-171b-4d66-b4c3-e9fc95d7e7e6` was Running in phase build and that SHA was not on `origin/master`. `git fetch origin master` for this note then found `origin/master` at exactly that SHA, so the row is on master and the dependency remains. The port follow-up is CARD-2419, Backlog.
