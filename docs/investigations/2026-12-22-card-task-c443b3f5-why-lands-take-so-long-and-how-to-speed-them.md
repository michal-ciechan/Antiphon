# Why lands take so long and how to speed them

**Confirmed through 22:53 UTC on 22 December 2026, with follow-up through 23:14:49.** A single reader waits for each land through cleanup. Verification consumed 365m20s of the 570m46s spent on 45 publications. Of 539m44s of cumulative queue delay, 485m24s (89.9%) coincided with another admitted land. Eight requests waited over 20 minutes, the longest 67m57s. Waiting minutes overlap across callers and cannot be added to service time.

## Not done, noted

Ranked by evidence and near-term usefulness for the next rc. These are comparisons, with no change to policy, configuration or execution. Estimates overlap.

1. **Batch independent ready test repairs under existing Merge policy.** Three disjoint test diffs (`1a97d94a`, `b3ab9160`, `bb1d09e6`) were all waiting by 18:50:39, before the first admission at 18:55:51. They spent 25m11s verifying. One build at the slowest observed cost would save 15m01s gross, before integration costs. Waiting to fill a batch, conflicts and a moving master can erase that saving. One Merge can cover several branches, with final-tree checks and existing publication authority (`docs/orchestration-loop.md:716,790-801`). Separate land requests do not coalesce.
2. **Keep the existing docs skip effective.** Eight Markdown-only builds versus eight median skips give a 65m52s opportunity today. The graph is current again at the sampled tip. Apply the existing batch-owned refresh rule (`docs/orchestration-loop.md:722`), with no new setting or authorization for a bare update. An inherited mismatch warrants a warning.
3. **Coordinate master publications with live lands.** Four superseded verifications consumed 29m26s by 22:53. Two were builds costing 28m57s. A third discarded build raised that to 36m47s during follow-up. Coordination can delay the other publisher. Changing `Delegation:LandTargetRaceRetries` changes recovery, and skipping proof on a different tree would need a policy decision and code in `AgentTaskLandingProtocol.cs`.
4. **Evaluate the existing ref-only desktop setting for new eligible runner tasks.** The median cleanup was 2m18s per landing, an upper estimate of typical removable time. Operator decision on `Delegation:RefOnlyDesktop:Enabled`, `RunnerIds` and `Roles`. Reviewed-source recovery and adoption are unsupported in this mode.
5. **Treat narrower test-only builds or a server2 verifier as separate operator decisions.** The median test-change verification was 9m31s, an upper bound on typical savings from omission. No remote speedup is measured. At a hypothetical 25% time reduction, an 11m08s build would save 2m47s before transfer. Both require code, with linked-project coverage or Windows parity at risk (`LandVerificationPolicy.cs`, `AgentTaskLandService.cs`, `LandingVerifier.cs`). The current fast-test rule retains the land build (`docs/orchestration-loop.md:783`).
6. **Low priority for yield or queue changes.** All voluntary yields together covered at most 17m51s of otherwise unoccupied time. Changing `Delegation:LandYieldToDispatchMaxSeconds` is an operator trade-off against dispatch and settlement latency. A queue cap in `AgentTaskLandQueue.cs` has no demonstrated capacity saving and can shift the wait to callers.

## Three largest measured costs after admission

| Cost | Elapsed | What the clock covers |
|---|---:|---|
| Verification | 365m20s | 33 builds took 363m09s. The 16 skip decisions took 2m11s. Of the builds, 26 took at least 8 minutes. Median 11m08s, range 1m01s to 18m27s. |
| After remote confirmation | 117m28s | 114m55s of recorded cleanup plus canonical checkout work, sibling inspection and settlement. |
| Remaining pre-confirmation time | 87m58s | Admission work, Git preparation, rebase, checks, push and remote observation outside Verify. This is a residual, not a network measurement. |

Three non-overlapping opportunities within those totals are 133m21s of verification on 13 test-only changes, 114m55s of cleanup, and 66m48s verifying eight Markdown-only changes. These are time spent. Some of that work is required even in a batch.

## Requested sample

Times are UTC and durations are minutes and seconds. The first five rows were terminal at 22:53 UTC. The two later observations are separate from the daily totals.

| Request / owner | Requested | Admitted | Queue | Prep ≈ | Verify | Push and checks ≈ | Confirm to Landed | Total |
|---|---|---|---:|---:|---:|---:|---:|---:|
| 11384a51 / 897e0720 | 19:25:59 | 19:41:54 | 15:55 | 0:15 | 15:12 | 1:01 | 2:15 | 34:38 |
| 623221dd / 69004553 | 21:25:58 | 21:25:59 | <1s | 1:47 | 17:13 + 12:05 | 2:22 | 1:52 | 35:20 |
| 0e8d3efd / 94425f45 | 21:26:19 | 22:02:36 | 36:17 | 0:13 | 10:30 | 1:04 | 2:11 | 50:16 |
| c6cbd768 / 5233828e | 21:42:48 | 22:17:11 | 34:23 | 0:15 | 14:48 | 1:09 | 3:18 | 53:53 |
| 0e8bfa2e / 67730e3a | 22:36:01 | 22:38:27 | 2:25 | 0:54 | 9:28 | 1:21 | 2:41 | 16:50 |
| 1665ba44 / 9e4e47b3 | 22:38:11 | 22:53:32 | 15:21 | 0:29 | 7:50 + 8:09 | 2:20 | 1:55 | 36:04 |
| 4bd8679a / 12984c89 | 22:39:12 | 23:14:32 | 35:20 | 0:17 | — | — | — | 35:36 to conflict |

The parent session `550246fe-e229-4023-8a90-ed688520929a` preserved CLI phase starts in ToolResult rows 42794, 43065, 43106, 43112, 43165, 43227, 43293, 43348 and 43367. Build starts were 19:42:09, 21:27:28, 21:46:24, 22:02:50, 22:17:27, 22:39:21 and 22:53:48. Prep includes the 18s after the 21:46:06 warning on `623221dd` and 12s after the 23:02:57 warning on `1665ba44`. The push and checks interval runs from estimated verification end to confirmation or retry. Actual push starts were only sampled for some operations. For example, the first push of `623221dd` started at 21:44:45 and the retry warning followed 81s later. For `0e8bfa2e`, 22:48:51.925 to 22:50:10.355 was 78.43s. An unsampled push cannot be separated from the checks around it.

Use the terminal event for completion. The CLI labels `lastEvaluatedAt` as completed (`scripts/lib/Antiphon.Nightly/DelegateCli.cs:716-724`). The monitor updates that clock while pending (`AgentTaskLandMonitorService.cs:19-29`). It preceded Landed by 0.08–5.48s in the 45-row sample. That explains the slight difference from CLI totals for the same requests. The phase called confirm starts when remote publication is already known (`server/Application/Dtos/LandRequestStatusDto.cs:72-88`).

### Follow-up for the final two requests

At 22:53:06 a dispatch by `705a2307` held the mutation lease. The server admitted `1665ba44` 25s later at 22:53:32. The endpoints do not establish continuous lease occupancy. The first verification began at 22:53:48.875 and took 470s (Verify `dec21130`). Push began at 23:01:40.477. The 23:02:57 Warning records master moving from `bfd54da4` to `ac873b6c` after verification of `903b5956`. The second verification began at 23:03:09.197 and took 489s (Verify `18599e5c`). Push started at 23:11:21.240. The remote confirmed `cedea4b1` at 23:12:19.740, followed by 114s of cleanup (`38885c72`) and Landed at 23:14:15.220. This adds a fifth race and a third discarded build beyond the cutoff, bringing the observed superseded **build** cost to 36m47s.

Of 246 incoming paths, 237 were under client but four were C# scripts and one was a C# test. The queued repair changes `Antiphon.Tests`. The new master test is in `Antiphon.Tests.Scripts`. Both reference the changed Nightly and Scripts projects (`tests/Antiphon.Tests/Antiphon.Tests.csproj:94-98` and `tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj:30,40` at `ac873b6c`). Seventeen desktop host samples from 23:03:46 through 23:11:01 all showed zero in-flight desktop delegates, one occupied slot of two and zero slot waiters. Compiler activity reached 4.93 cores in the 23:10:36 sample. Substantial verification time persisted without another desktop delegate or the Impact run.

`git merge-tree --trivial-merge 48fcd5ec 2e756715 74676fe3` reproduced a conflict at `tests/Antiphon.Tests/Scripts/Nightly/FailedFirstArmCases.cs:535-539`. Both tips move the minute counter inside the suite loop. Their versions of this file differ only in the comment above it. The remaining changes on the two branches differ. The server confirmed this conflict for `4bd8679a` at 23:14:48.769 (Rebase `b98373cb`, Found, 4s). Of its 35m20s in queue, 34m22s overlapped prior lands. Its 1,283s yield warning at 23:14:29 included all 20m43s of `1665ba44` service. Dispatch `d9064ccc` held the lease at 23:14:29.990 and admission followed at 23:14:32.199. Total time is to NeedsResolution, with no build, push or confirmation.

## Serial execution and holds

Code references use the serving version from `GET /api/version`, `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`, unless a different revision is named. Service filenames are under `server/Application/Services/`, Git filenames under `server/Infrastructure/Git/`.

* The hosted reader awaits one request at a time (`server/Infrastructure/Orchestration/AgentTaskLandHostedService.cs:27-35,76-79`). The ready list orders by original request and ID, with a held candidate already attempted in the sweep eligible again on a later sweep (`AgentTaskLandQueue.cs:48-65,121-134`). Queued rows hold neither lock.
* A voluntary yield precedes both locks. Then `land-execution.lock` protects the one landing worktree and its build outputs. The separate `landing.lock` protects repository changes (`AgentTaskLandService.cs:574-600`, `LandExecutionLease.cs:8-19`, `RepositoryMutationLease.cs:45-75`). Verification releases the latter, retains the former, then polls to reacquire it every 250ms before revalidation (`AgentTaskLandService.cs:772-810`, `PreparedLandingVerification.cs:49-54`). Only compatible preflights such as independent worktree creation or pinned start-ref fetch pass the live window (`RepositoryVerificationWindows.cs:70-102`). At 19:57:09 while `11384a51` ran, its LandAged event names dispatch `72e9f037` holding the mutation lease.
* Other users include dispatch cuts but not launches of prepared mirrors (`AgentTaskDispatcher.cs:5652-5670`), provisioning and settlement (`DelegationWorktreeService.cs:387,825`), start-ref fetch (`StartRefAvailability.cs:188-197`), gated commits (`GatedCommitService.cs:55-64`), retirement (`TaskWorktreeRetirementService.cs:398`, `DesktopLegacyReleasePolicyService.cs:897`), verification cleanup and published-branch deletion (`VerificationCleanupService.cs:124`, `PublishedBranchDeletionService.cs:95`). The refresh CLI commits locally with Git (`scripts/lib/Antiphon.Nightly/LandGraphLandRefresh.cs:350`). A later push from another checkout can advance the remote independently.
* Settlement and desktop debt recovery take the mutation lease. A debt retry is single-attempt and bypasses waiter registration (`SettlementSyncRecoveryService.cs:56`, `RemoteWorkspaceService.cs:597-615,1025-1036,1144-1154`). Land can consume the pushed source with debt outstanding. `67730e3a` landed with debt `c78392e6` Held for `settlement_sync_episode_changed`. The hold on `1665ba44` at 22:38:11 named **another** task's settlement, `12984c89`. Its own debt `dbb66c65` was Ready at 22:37:39. No sampled land hold named `runner_sync_lease_busy`. A real independent hold occurred at 02:00:55 on `16dd1ede` for Blocked writer `d433fc68` until admission at 02:02:30. Writer and index-lock checks precede admission (`AgentTaskLandService.cs:652-664`).

### How much dispatch costs

Across all 50 requests through 22:53, the task timelines show 28 voluntary yield episodes on 26 requests. Of those, 21 named dispatch alone, two named both dispatch and settlement and five named settlement alone. Another 16 busy episodes on 10 requests sampled a dispatch already holding the lease. Six busy episodes named settlement, one was untagged and one was the writer above. No running land was evicted.

Measure each Held event to the next Held reason or admission, clipping open intervals at 22:53. Union simultaneous intervals and subtract all admitted lands. The 23 yields involving dispatch on 21 requests leave **14m20s** (median 72s per episode after subtracting land overlap, before union). Including dispatch-busy observations leaves **19m01s**. Across all purposes the voluntary-yield union is **17m51s**. These are upper bounds on time attributable during observed holds. They include polling and transitions, and do not measure exact lock occupancy or time to reacquire during verification.

For `c6cbd768`, Held began at 22:01:36.309 for dispatches `66352484, 9e4e47b3, 12984c89`. The warning at 22:16:48.454 said 912s. In that interval `0e8d3efd` ran for 13m58s, leaving only 74s. The next Held named dispatch `aef68419` for 23s until admission. In all, 32m29s of the 34m23s queue overlapped prior lands. The 90s default is checked on re-evaluation. It does not interrupt the running request (`AgentTaskLandService.cs:1731-1819`, `server/Application/Settings/DelegationSettings.cs:716,827,839`, default sweep 5s).

## Why verification takes minutes

The verifier runs on the desktop in a persistent detached land worktree. The canonical checkout advances only after confirmation (`LandWorkspace.cs:12-32,83-95`, `AgentTaskLandingProtocol.cs:48-51,468-475`). The local broker grants a slot. The child is `dotnet build --artifacts-path <owned> --configuration Debug` with the slot's CPU cap when positive, implicit restore and no project selection (`AgentTaskLandService.cs:2002-2022,2034-2065`, `server/Infrastructure/Agents/SessionRunner/SessionRunnerBuildSlotGate.cs:10-17,69-73`). None of the 50 LandRequested events includes a filter (`AgentTaskLandService.cs:366-369,1702-1710`), so the optional test loop was not selected.

At `ade88cbf`, root `Antiphon.sln:6-24,176,256,303-1923` has 136 C# projects and 136 Debug Any CPU build entries. There are 69 under tests, 50 under src, eight tools, six scripts and one each for Server, AppHost and samples. This includes SessionRunner, Antiphon.Tests, Scripts and Hosting tests, even for a one-file diff. `40b4b17d` had 135. Selection is known, actual compiler invocations per project are unknown. Verify includes policy reads, artifact preparation, build-slot wait, restore, compile, lease reacquisition and further checks. No Verify row carried a memory-floor note. Ordinary slot delay is unmeasured (`AgentTaskLandingProtocol.cs:348-388`, `AgentTaskLandService.cs:1649-1659,2164-2168`).

### Reuse and the effect of an old source

`Landing:ReuseVerificationArtifacts` defaults true. Separate from the cleaned worktree, the Git common directory holds an owned generation by SDK, OS, architecture, Debug and target lane. A ready generation is reusable. A crash or unusable root can force a fresh one (`server/Application/Settings/LandingSettings.cs:8-18`, `LandVerificationArtifacts.cs:22-93`, `LandingVerifier.cs:30-47,75-89`). Ordinary builds use constant revision metadata and disable SourceLink (`Directory.Build.props:20-32`). The prior desktop study found 64/64 warm builds in November (`docs/investigations/2026-11-20-land-phase-measurement.md:7-10`). Today's status DTOs have no warm/cold field.

The land worktree first resets to the input branch and then rebases onto the target (`AgentTaskLandingProtocol.cs:273-279,632-656,813-814`). This can rewrite inputs twice even where the final diff is tiny. For previous landed tree P, input S and final tree F, intersect the names from `git diff --no-renames --name-only P S` and `S F`, then remove all names in `P F`.

| Request | P → S → F | Net changed paths | Restored paths | Of which .cs / .csproj | Verify |
|---|---|---:|---:|---:|---:|
| 0e8d3efd | 3dac0fd9 → 0cd67c1e → 298165ac | 1 | 75 | 35 / 6 | 10:30 |
| c6cbd768 | 298165ac → fffa29e2 → ade88cbf | 2 | 335 | 196 / 14 | 14:48 |
| 0e8bfa2e | ade88cbf → 1b22c945 → bfd54da4 | 2 | 337 | 197 / 14 | 9:28 |

For example, `git ls-tree` on the middle row gives `d8a9b7bd → ce63af76 → d8a9b7bd` for `AgentTaskLandService.cs`. The latter two inputs started from rc `48fcd5ec`. The SDK's `Roslyn/Microsoft.CSharp.Core.targets:35-37` (runner SDK 10.0.405) lists project files and compile items as inputs. Rewriting them can invalidate incremental compilation despite warm outputs. A comparison among the eight single-Markdown-file builds supports this mechanism. The six with 10–14 restored C# paths took 492–830s. The two with zero or one took 102s and 122s. This establishes file churn and association, not a compiler-time breakdown.

### Eight documentation builds reconstructed

`LandVerificationPolicy.cs:11-48,56-86` admits ordinary `docs/**/*.md` and root README changes on master without selected tests or forced build. It requires a recognized graph. `Landing:ForceVerificationBuild` defaults false. The 14 skipped requests all show `docs-skip-target-manifest` on their final Verify row.

I replayed the file selection in `LandVerificationBuildGraph.cs:41-60,67-91` over `git ls-tree -r -z`, sorting selected records ordinally and hashing the NUL-terminated records. Controls matched the stored manifests at `f7201d37` (21BC3840/139), `d985d4d3` (5600CBA5/151), `4521c23c` (8DB6884C/151) and `ade88cbf` (13F96888/154).

* `5fb42ae9` changed `Antiphon.Tests.Checkpoints.Contracts.csproj` and `Antiphon.Tests.Scripts.csproj`. The actual graph became 8DB6884C/151. The target manifest stayed 5600CBA5/151.
* The eight **MD build** ranges below each change one Markdown file. All eight have the same mismatch against both the target and serving manifests. That forces the build under the observed policy. The 4,008 seconds include no selected tests.
* `4521c23c` restored the target match. The next docs land `3439b916` skipped in 8s. The median across all 16 skipped decisions was 7s. This is the basis of the estimate above.

### Load and concurrent activity

The server's `/api/hosts/{host}/stats/series?metric=cpu&window=30m` returned five-second observations. Raw load history queries for both hosts returned `binding-unknown`. The following intervals are inside the recorded builds. Means use returned points without interpolation.

| UTC start to end | Desktop, 8 cores | server2, 24 cores |
|---|---:|---:|
| 22:19:30–22:32:15 | 91.4% (152 points, 107 ≥90%) | 54.4% (152) |
| 22:39:22–22:48:49 | 87.1% (114 points, 64 ≥90%) | 33.1% (113) |
| 22:53:49–23:01:38 | 74.0% (94 points, 26 ≥90%) | 30.0% (94) |
| 23:03:10–23:11:18 | 73.3% (98 points, 30 ≥90%) | 24.8% (98) |

At 22:55:36 desktop `/api/hosts/stats` showed one of two slots occupied, zero waiters, 92.8% CPU and `csc` using 4.58 cores. Desktop Debug `aef68419` ran 22:16:48–22:54:17. Its session `3f3618dc-2d3e-49e5-b75d-bfb7a776487f` recorded slot grants in rows 32, 37, 40, 45, 47, 51, 54 and 59, including an 89s hold in row 45. Concurrent Reviews `3e25cf62` and `ce41ff3e` ran on server2. Parent transcript row 43125 records Windows Impact `23091e6c` on rc `48fcd5ec` from 09:16:33 to 21:47:07. It overlapped CARD-2531 and the first CARD-2667 build but ended before the late Debug lands. Host load does not isolate CPU by request.

### Master movement

At the daily cutoff, four of 45 landed requests had one automatic retry each. Two actually rebuilt, or 2/31 requests that built. The other two repeated the skip. All four Warning events say retry 1 of 2.

| Request | Warning UTC | Target movement | Superseded Verify | Final Verify |
|---|---|---|---:|---:|
| 16dd1ede | 02:15:39 | 8c4df9be → 08f2d4bf, client and documentation | 11:44 | 9:17 |
| 019d6681 | 11:02:05 | ef45249e → d985d4d3, Boot split and graph | 0:23 | 0:13 |
| adcbd34f | 19:38:36 | c43bf1c3 → 8db3a3d7, HeldEvents split and graph | 0:06 | 0:05 |
| 623221dd | 21:46:06 | 2a9b41b8 → 02470508, WorkspacePaths split and graph | 17:13 | 12:05 |

For CARD-2667, `685a67b4` reached push but only `3dac0fd9` was confirmed. The intervening 49 paths included the solution and six project files. Three of the four new tips were graph refresh commits atop larger changes. A retry requires a refused, unpublished operation. It occurs on changed pre-push observation or rejection with a moved target (`server/Application/Core/AgentTaskLandingState.cs:69-74`, `AgentTaskLandingProtocol.cs:391-425`, `AgentTaskLandService.cs:875-888,920-945`). The retry stays inside attempt 1.

### Cleanup

`AgentTaskLandingProtocol.cs:468-526` advances canonical and runs guarded removal under the lease for a checkout. A ref-only workspace instead records no desktop removal required. This gate applies only at new provisioning (`AgentTaskDispatcher.cs:6071-6086`, `RefOnlyDesktopGate.cs:14-35`, `server/Application/Settings/RefOnlyDesktopSettings.cs:7-13`). Default admission is off. `RefOnlyLandRecovery.cs:8-16` and `AgentTaskLandSourceResolver.cs:53-56` exclude recovery, including the adoption used by `623221dd`. The 12 server2 Debug owners in this sample spent 28m14s in cleanup. No controlled ref-only comparison was available.

## Daily evidence ledger

The cutoff is 22:53:00 UTC. This is task `c443b3f5` on project Antiphon, with no card assigned. I matched all 50 distinct queued request IDs in the parent session's CLI ToolResults starting at sequence 39579 through 43354 to the Antiphon project task timelines. The task list's `since` uses task completion. The transcript supplied two prior-day owners (`45200f60`, `9162d0ad`). Task `e3dbcf3b` had two requests. The 45 Landed events below reconcile with all 49 server Verify rows recorded by then. This scope excludes other callers' direct pushes and subsequent requests.

The other five were cancellations `0dbc3b13` and `26b98831` after NeedsResolution, refusal `76a9b498` at 11:19:37 for reviewed-source mismatch and two still waiting, `1665ba44` and `4bd8679a`. Resolution time after the Conflicted event is outside service. The separate follow-up above tracks those last two.

For reproduction use `GET /api/agent-tasks/{owner}` and `GET /api/stage-outcomes?since=2026-12-22T00:00:00Z&stage=Verify&latestOnly=false` and likewise Rebase and Cleanup. Join server rows by subject task, stage and event window. The request and outcome prefixes below identify the stored rows. Durations use full timestamps rounded to seconds. Stage seconds truncate. Queue runs from requestedAt to startedAt, service from startedAt to Landed.at. Other is service before remote confirmation less Verify. Tail is confirmation to Landed, including cleanup. Tests means only C# under tests plus optional documentation. Ranges give the reconstructed final base and verified commit for `git diff --name-only`. Times in the first clock column omit fractions.

| Request | Owner | UTC | Git range | Diff | Queue | Service | Verify | Other | Tail | Cleanup | Verify row IDs |
|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---|
| 9ba59ec6 | 45200f60 | 00:15:38 | 48454a69..d00cf3f2 | skip | 2:07 | 2:53 | 0:03 | 0:55 | 1:55 | 1:54 | cfd0d7ad |
| 16dd1ede | 9162d0ad | 02:00:54 | 08f2d4bf..7c38b56d | other | 1:35 | 25:27 | 11:44 + 9:17 | 2:28 | 1:58 | 1:51 | a3f2f1dd, 9b81d5fe |
| 401f02bb | 68f2fbf1 | 05:38:20 | 52099818..4a364bbf | tests | 0:00 | 14:35 | 11:36 | 1:10 | 1:49 | 1:43 | b7b48936 |
| c5f7c91b | c9979324 | 05:46:42 | 4a364bbf..48fcd5ec | other | 6:32 | 3:43 | 1:01 | 0:49 | 1:53 | 1:47 | 6f9a45f9 |
| 318bdb5f | 6a974e77 | 09:06:42 | adca2e55..52ad9997 | tests | 0:08 | 23:59 | 18:27 | 2:25 | 3:06 | 3:03 | 8776d0ee |
| a1fd4db2 | d4b2a8dc | 10:10:57 | 65766957..fe40bc3a | other | 0:00 | 19:26 | 14:59 | 2:21 | 2:06 | 2:02 | 2f34b1a8 |
| f429d65d | 25b78154 | 10:26:34 | fe40bc3a..d7fd255e | skip | 5:14 | 4:37 | 0:13 | 1:35 | 2:49 | 2:47 | d4f05cc3 |
| f12d7f84 | 6ded54fe | 10:26:40 | d7fd255e..b0bd62cd | skip | 10:08 | 4:48 | 0:07 | 1:22 | 3:19 | 3:17 | 4814e4f3 |
| 48d570c3 | fd28d3c2 | 10:50:15 | b0bd62cd..ef45249e | skip | 0:01 | 5:26 | 0:08 | 2:09 | 3:10 | 3:08 | e2194aea |
| 019d6681 | 01cb21e9 | 10:50:22 | d985d4d3..41b35865 | skip | 8:17 | 7:13 | 0:23 + 0:13 | 4:29 | 2:08 | 2:07 | 5c78f010, 01353601 |
| b7b703a8 | 0e4832d3 | 10:50:30 | 41b35865..e0348013 | skip | 17:50 | 5:05 | 0:07 | 2:05 | 2:53 | 2:51 | fca52782 |
| c3e02eaa | e86523ba | 11:00:50 | e0348013..d515d6b5 | skip | 13:49 | 4:42 | 0:12 | 2:03 | 2:27 | 2:25 | 12a04f73 |
| 017de66d | 1e4a54d9 | 11:16:15 | d515d6b5..adcc84ac | skip | 4:29 | 3:58 | 0:06 | 1:52 | 2:00 | 1:59 | 78e31f55 |
| c46dad00 | 3406d2b6 | 11:16:24 | adcc84ac..91474b12 | skip | 8:32 | 4:23 | 0:07 | 2:03 | 2:13 | 2:11 | 5c7758a0 |
| 2e2a02e7 | eaf859db | 11:27:57 | 91474b12..f36aab02 | skip | 2:32 | 4:38 | 0:06 | 1:03 | 3:29 | 3:28 | 91e56105 |
| 04146ff1 | e3dbcf3b | 11:35:51 | f36aab02..70144dcf | other | 0:18 | 25:07 | 17:18 | 2:49 | 5:00 | 4:53 | d8898b03 |
| 240146b9 | 1692513e | 11:52:01 | 70144dcf..5fb42ae9 | other | 9:38 | 21:27 | 11:44 | 4:34 | 5:08 | 5:00 | b1e4d405 |
| 5b5e5765 | eb97b599 | 11:52:12 | 5fb42ae9..7941e9ad | MD build | 31:39 | 19:15 | 11:08 | 3:23 | 4:43 | 4:40 | e4112410 |
| b7937536 | 6660e0dc | 12:01:24 | 7941e9ad..f0c7952c | MD build | 45:24 | 22:22 | 13:50 | 3:50 | 4:43 | 4:37 | 90cb4e50 |
| a0f9923f | 831dbbc4 | 12:01:31 | f0c7952c..233e60ab | MD build | 67:57 | 13:22 | 9:13 | 1:38 | 2:31 | 2:26 | aeb1bd43 |
| 2dbfec59 | c813affe | 13:11:05 | 233e60ab..e3426205 | MD build | 12:48 | 5:37 | 2:02 | 1:09 | 2:26 | 2:25 | 04831c06 |
| aae7fefe | 776e156b | 13:45:54 | e3426205..1357edd1 | tests | 0:01 | 4:23 | 1:13 | 1:03 | 2:07 | 2:01 | cc137c4d |
| d6a557ab | a7720332 | 13:46:00 | 1357edd1..c8c08753 | MD build | 4:33 | 5:14 | 1:42 | 1:08 | 2:24 | 2:19 | d595fdd0 |
| c54a54ea | c9798cb4 | 14:50:12 | c8c08753..d9d5b062 | other | 0:00 | 20:50 | 16:52 | 1:25 | 2:33 | 2:27 | 8e3ba0e3 |
| 5df444da | fbe45311 | 15:01:41 | d9d5b062..0c4c4a78 | MD build | 10:26 | 16:27 | 12:21 | 2:03 | 2:04 | 2:02 | 2191b7f5 |
| d072edbc | 739aae68 | 15:11:01 | 0c4c4a78..23f68e6b | tests | 17:57 | 13:18 | 9:31 | 1:24 | 2:23 | 2:22 | 3ece5e2f |
| 38bc9667 | ed905083 | 15:17:25 | 23f68e6b..3360ff6b | tests | 25:43 | 12:27 | 7:36 | 2:28 | 2:23 | 2:17 | f86fba63 |
| 023468a3 | 54d2de55 | 15:38:22 | 3360ff6b..4c333564 | other | 17:36 | 21:15 | 17:15 | 1:25 | 2:35 | 2:28 | d4e2bad2 |
| fefe38ec | bb779da2 | 16:01:18 | 4c333564..6ad67bc2 | MD build | 17:09 | 11:54 | 8:12 | 1:24 | 2:17 | 2:15 | 67289235 |
| e30bcc6e | e5a0dd91 | 16:26:19 | 6ad67bc2..8efaaf84 | MD build | 4:19 | 12:51 | 8:20 | 2:03 | 2:29 | 2:27 | 712a9b5b |
| 3439b916 | 7d81340c | 17:22:00 | 6766c46c..527e31cb | skip | 0:01 | 3:25 | 0:08 | 1:13 | 2:04 | 2:02 | 63beb7de |
| fc62ce23 | 9b874edf | 17:35:56 | f9eae795..c3bf6aa5 | tests | 0:00 | 19:52 | 15:46 | 1:50 | 2:16 | 2:15 | 94ac03cb |
| dbea3af5 | df4cafca | 17:46:00 | c3bf6aa5..df868211 | tests | 10:04 | 13:06 | 9:15 | 1:25 | 2:26 | 2:23 | 2088e3ad |
| f0a17c2f | 20e58703 | 18:30:58 | 534630f0..040de996 | other | 0:01 | 23:44 | 18:20 | 3:00 | 2:24 | 2:18 | 08acd79e |
| 1a97d94a | 60fb4df1 | 18:42:17 | 040de996..2f2d65f4 | tests | 13:34 | 11:03 | 7:21 | 1:18 | 2:24 | 2:20 | 6565ec8f |
| b3ab9160 | 78849210 | 18:50:37 | 2f2d65f4..08c556c8 | tests | 16:35 | 11:19 | 7:40 | 1:24 | 2:15 | 2:11 | 2b79f44b |
| bb1d09e6 | ffc70cad | 18:50:38 | 08c556c8..9456bd25 | tests | 28:10 | 13:34 | 10:10 | 1:19 | 2:05 | 2:03 | b89a1021 |
| 474cac31 | daadac98 | 19:10:57 | 9456bd25..c43bf1c3 | skip | 21:42 | 3:37 | 0:01 | 1:34 | 2:02 | 2:01 | 63a0e0ca |
| adcbd34f | 85fec787 | 19:22:36 | 8db3a3d7..f8997002 | skip | 13:57 | 5:08 | 0:06 + 0:05 | 2:56 | 2:01 | 2:00 | 9b8d7449, 067642b4 |
| 11384a51 | 897e0720 | 19:25:59 | f8997002..40b4b17d | other | 15:55 | 18:43 | 15:12 | 1:16 | 2:15 | 2:10 | 642767ef |
| 309bfbe8 | 17677a07 | 20:05:58 | 40b4b17d..2a9b41b8 | skip | 0:00 | 3:20 | 0:06 | 1:02 | 2:13 | 2:12 | b5a7f583 |
| 623221dd | 69004553 | 21:25:58 | 02470508..3dac0fd9 | other | 0:00 | 35:20 | 17:13 + 12:05 | 4:09 | 1:52 | 1:46 | f85a514c, fc15bd99 |
| 0e8d3efd | 94425f45 | 21:26:19 | 3dac0fd9..298165ac | tests | 36:17 | 13:58 | 10:30 | 1:17 | 2:11 | 2:05 | cac11527 |
| c6cbd768 | 5233828e | 21:42:48 | 298165ac..ade88cbf | tests | 34:23 | 19:30 | 14:48 | 1:24 | 3:18 | 3:17 | 71dd3617 |
| 0e8bfa2e | 67730e3a | 22:36:01 | ade88cbf..bfd54da4 | tests | 2:25 | 14:25 | 9:28 | 2:15 | 2:41 | 2:40 | 2eec56c9 |

## Remaining uncertainty

The API establishes the serial wait, solution selection, skip behavior, repeated verification and cleanup cost. It does not apportion the verification span across artifacts, slot contention, compiler, disk and reacquisition. The server log is desktop-local (`docs/logs.md:11`). The missing evidence is the request-correlated `Land git profile`, `Landing verification decision`, `land_artifacts`, `BUILD SLOT` and window release/reacquisition lines in `antiphon-20261222.log`, plus a same-candidate MSBuild binary log for individual compilation decisions. Only a matched host comparison could quantify server2 savings. No application, configuration, board, build or test changes were made.
