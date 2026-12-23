# CARD-2422 · Run the layering guard before land when a diff touches Infrastructure (rc 28 miss)

**Confirmed. Keep open.** On master `22c1ad272d6db1d6b5fe60526bcad653eaa6bc64`, the impact lookup selects the guard for Infrastructure C# changes. Land can publish without running it. The only card revision was the Investigate dispatch on December 23. The proposed exception to standing rule 8 still needs operator approval.

## What reached rc

The [CARD-2126 plan](../superpowers/plans/2026-12-10-card-2126-phone-home-host-stats-plan.md) specified the constructor dependency at line 46. At `277440a2c5bc256206d3a5296a63ba35238370c1`, `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:44,61` named `HostStatsCache`. Although `docs/project-context.md:112` permits Infrastructure to depend on Application, the path map put this caller in Runners, which could reference only Core. See that commit's `tests/Antiphon.Tests/Layering/layers.txt:12,25,27` and strict `allowlist.txt:1,67–68`. Neither listed exception covered the cache.

Stored reports via `scripts/antiphon delegate status <id>` reconstruct the miss.

| Record | Observation |
| --- | --- |
| Code `7a4b5939`, Review `630a1c24` | Receipt `20261210-145913-a832` covered both planned rows (lines 266–267), 3/3 phone-home and 2/2 heartbeat. Review validated those two rows as Full. |
| Land `87017f65-95ba-4c17-bb0f-636b42b53fd1` | Confirmed `45525060d8c1f906388394f474447665e7ee33d4` on December 10 at 15:31:55 UTC. |
| Debug `c79059af`, rc run `805ba028` | December 12 at 01:22 UTC, about 33 h 50 min later. The invariant chunk stopped at 265 passed, 1 failed. `Repository_graph_satisfies_the_committed_allowlist` reported exactly that edge at `tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs:111` on rc 28. |

Timing and land reconstruction are in `b052ac7b7ca367829189b215f928ffb13a2cbdd0`, `docs/investigations/2026-12-12-why-missed-layering-guard-and-slot-quarantine.md:50–62,80–89`. CARD-2419 removed this dependency via `IHostStatsRecorder` (`PhoneHomeRunnerDirectory.cs:44,61` today).

## What changed and what still runs

On December 14, `d0a44ff8b9cd218909391c02e8f4fa68838f05e1` added `tests/impacted-classes.json:549–563`. Its regression cases in `tests/Antiphon.Tests/Scripts/ImpactedClassesSelectorTests.LayeringGuard.cs:18–87` check selection. I replayed `scripts/antiphon impacted-classes <input> --json` at assigned base `97e819f2a5d09cecbd19de73d0b6b3e9ec033c4d`. The table and land path match the master pin.

| Input | Classes returned | C1729 in the Antiphon.Tests filter |
| --- | ---: | --- |
| `--range '277440a2c^..277440a2c'` | 66 | Yes |
| `--range '8e23cf9eca^..8e23cf9eca'` | 61 | Yes |
| `--path docs/testing-and-build.md` | 20 | No |
| `--path server/Migrations/C2422SyntheticMigration.cs` | 18 | No |

The selector was already an ancestor of CARD-2522 (`8e23cf9ecab9c19633cf7bf6d6df15dfeadb6e35`). That commit added a forbidden reference to `ReviewReviewerSessions` at `server/Infrastructure/Review/ClaudeCliProcess.cs:444` under its then-current `layers.txt:13,26–27`. A later run found it on master (`docs/agent-steering-log.md:1014–1019`, repair `a52f55e8130366e9cec40ed6601b91272f0784c4`).

* **Code and Review.** `AGENTS.md:72`, `docs/orchestration-loop.md:713–717` and `docs/testing-and-build.md:419,452` limit ordinary testing to direct classes. The Code bundle still names impacted rows (`server/Bundles/stage-code.md:5`) and Final briefs mention layering (`server/Application/Services/DelegationReportFormatter.cs:370–381`). Coverage varies. For CARD-1987, Code `479a6aa7` ran 12 layering cases in an extra batch. Review `7994e391` ran only the two commissioned Persistence rows. That direct build did not produce Antiphon.Tests.
* **Server land.** `scripts/lib/Antiphon.Nightly/DelegateCli.cs:825` sends the optional `--verify` filter. Under `server/Application/Services/`, `LandOperationFactory.cs:133` takes the request or task filter. `LandVerificationPolicy.cs:14–24` requires a build on a source diff. `AgentTaskLandingProtocol.cs:355–382` passes the filter through. With none, `AgentTaskLandService.cs:2043–2066` returns success after compilation. The generic Verify text at line 902 cannot establish which tests ran.
* **Merge and rc.** CARD-2190's `--merge` runs six cases across lane category, derived index and fixture cleanup only (`scripts/lib/Antiphon.Nightly/QualificationInvariantPreflight.cs:21–27,37–46`, `docs/orchestration-loop.md:790–804,916`). The full `--repository-invariants` lookup returned 11 portable rows including `CP-invariants-tests` with `[Category=RepositoryInvariant]`, which includes C1729 (class lines 12,109–122). The rc backstop remains.

## Existing verification evidence and limits

CARD-1729 added a thirteenth case on master (12 at the assigned base). Code `c5e2239b` reported 36.55 s driver wall time plus a shared 347.63 s build on Linux. The old 10 ms observation was for one failure. The stored Code receipt covers the pre-rebase SHA.

```text
CHECKPOINT CP-1 commit=6bc92ee326ac98e737a395979f67be7efd3d3d0a build=ok filter=/*/*/C1729LayeringGuardTests/* executed=13 passed=13 failed=0 skipped=0 trx=/work/worktrees/ws-12-d5/.antiphon/checkpoints/20261223-093530-7d13/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=6bc92ee326ac98e737a395979f67be7efd3d3d0a sourceState=clean buildSource=verified sourceMode=head
```

`tests/Antiphon.Tests/Application/AgentTaskLandVerifierTests.cs:86–90,123–129` covers explicit pass, failure and zero matches. The historical request's exact filter remains unverified because `server/Application/Dtos/LandingEvidenceDto.cs:6–19` omits it. No new land, build or test was run.

Neither `server/Bundles/stage-plan.md:5–14` nor `stage-test-design.md:1–29` requires a layer check for a proposed reference. `AGENTS.md` measures 23,998 bytes with CRLF, leaving 578 under the limit (`tests/Antiphon.Tests.Invariants/AgentContextContractTests.cs:18,94–106`). Documentation and existing caller filters require no restart or runner rollout. Compiled verifier or brief changes would need server activation on rc (`docs/orchestration-loop.md:712`).

## Not done, noted

With operator approval for a rule 8 exception, reuse the existing layering selection and `--verify '/*/*/C1729LayeringGuardTests/*'` for affected diffs and require evidence of execution before publication.
