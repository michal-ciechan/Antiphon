# CARD-2401 — Desktop worktrees for finished tasks and land-verify generations

**Partly superseded. Keep open for Plan.** Automatic retirement works, but it reports no byte totals. Inventory misses stranded `.removing-*` directories, and the cache count limit allows stale builds to survive indefinitely.

On December 23, `GET /api/version` matched the initial master `ba296189a7474b67865caabbe439722dfc591226`. The relevant code was unchanged at `0732632d29d11c326b499a6d2e9d09c5e855e6b5`.

## Desktop retirement

Grouping [the December 10 census](2026-12-10-desktop-disk-census.md#3-cantiphonworktrees) lines 158–381 by Runner and Class gives **144 under 48 hours, 9 live, 0 old** among 153 server2 and server2-temp checkouts. All 13 old rows were desktop tasks. The [manual cleanup report](2026-12-10-desktop-cleanup-report.md) (lines 12–15, 66–67) records 11 removals, one held path and one unproven HEAD.

`scripts/lib/Antiphon.Nightly/DelegateCli.cs:647–665` prints `cleanup: NotStarted` when there is no landing. Desktop release has its own records. Task `a97e852a`, transcript `221ad2fb-932a-490b-98e5-2d7ec51beff2` entries 134, 136, captured run `2160e9cb-1a73-4489-a99e-3fc37dfbb9fc` on December 21 with execution enabled, **4 removed, 100 deferred**. Direct run GET returned 403 here.

CARD-0824 already covers desktop copies for remote tasks. CARD-2672 increased throughput limits on December 22 and explicitly excluded set-asides and land-verify ([plan](../superpowers/plans/2026-12-22-card-2672-desktop-legacy-release-plan.md), lines 11, 44). The job checks 48 hours since completion, live owners, dependents, slots and unpaid sync debt. It does not require a literal `Synchronized` status. It proves registration and publication in the task's repo. Guarded removal moves the verified Git registration and deletes the recorded sibling without following links. It deliberately avoids handing a reused path to `git worktree remove`.

- `server/Infrastructure/Data/DesktopLegacyReleaseStore.cs:25–31,58–61`, `server/Application/Core/SyncDebtRetentionPolicy.cs:9–15`
- `server/Application/Services/DesktopLegacyReleasePolicyService.cs:365–405,481–539,548–595,726–744`, `server/Infrastructure/Git/LandingGit.cs:898–939`, `server/Domain/Entities/WorktreeResidueRun.cs:4–63`

## Why the set-asides persist

All ten census names (1.66 GiB) match keys computed from `GET /api/agent-tasks/{id}` → `summary.worktreePath` using `server/Infrastructure/Git/WorktreeSetAside.cs:26–30,105–109`. **Six** date to October 4 (census lines 368–373, summary line 433 says seven). Each of those six has a `LandedWithResidue` event naming that sibling, `unregister_exit_0` and `worktree_removal_incomplete`.

I reconstructed the walk from `git ls-tree -rz --name-only <landing.sourceSha>`, adding the linked checkout's `.git` file and assuming uppercase ordinal order per directory, depth first. The rename adds 27 characters. Two tracked HTML report paths under `.antiphon/c1008-evidence-round4` grow from 244 and 239 to **271 and 266** characters. The first path over the 260-character limit occurs after 165 files. All six predicted remainders match.

| Task IDs | Tracked files per tree | Predicted and observed left |
|---|---:|---:|
| `5fcba512` | 6,941 | 6,777 |
| `d493e467`, `9888335c` | 6,974 | 6,810 |
| `ffc7e9ad` | 6,970 | 6,806 |
| `608ed47c`, `fa69124f` | 6,961 | 6,797 |

The October code recorded four fields and opened plain Windows paths (`0049877688f895bc4fb75e49cfe8911489b2a937`, `server/Infrastructure/Git/GuardedWorktreeRemoval.cs:143–145,158–185`, `WorktreeNoFollowDelete.cs:41–67`). CARD-1714 now refuses before moving. An unchanged October receipt lacks the identity and manifests now required for retry (`GuardedWorktreeRemoval.cs:106–122,167–171,928–938`, `WorktreePathLimit.cs:4–17`).

The inventory skips dot-prefixed siblings (`WorktreeManager.cs:384–407`). Desktop release can resume a started SYSTEM command, but records an absent original without an active release as settled. After five refusals it reports `retry_exhausted`. The separate publication retry requires execution, off by default (`DesktopLegacyReleasePolicyService.cs:187–208,296–310`, `WorktreeResidueSweepService.cs:284–335`, `server/appsettings.json:232–255`).

**Uncertain.** The native October error was not captured. For `19c11d61`, `4211133c`, `86091155`, `2d922043` (lines 358–361), no landing appears. Each count matches the tree at `progressEvidence.remoteSync.observedSha` plus one file. The longest renamed tracked path measures 250 characters. Desktop receipts, retirement attempts and a fresh inventory would establish the causes and today's footprint.

## Land verification

Entries 7, 22 and 35 of transcript `f4d25588-6168-41ea-8c16-dafb54aa2fa3` tie `426c6205…` to task `ae97c85e` (`verification_failed`, November 18) and replacement by `2967c738…`. The old verifier logged quarantine without changing the marker (`ae7bf7368231d819f555386350e1c30b185a589a`, `server/Infrastructure/Git/LandVerificationArtifacts.cs:50–66`). A kill is unproven.

Entries 99 and 102 of December 10 transcript `7096f9ca-66a1-49f7-8877-e35fe1488b0b` show one current ready generation (19,127 MB), one quarantined (19,134 MB) and the old building generation (3,631 MB). CARD-1994 protects every current pointer and keeps the two newest eligible set-asides per toolchain. **Neither of the two was eligible for pruning**, regardless of age (`server/Application/Services/LandVerificationArtifacts.cs:17–18,54–75,102–138`). CARD-0669 remains in Backlog for land refs and temporary outputs.

## Existing verification evidence

| Area | Source under `tests/Antiphon.Tests/` | Gap |
|---|---|---|
| Desktop | `Application/C0824DesktopLegacyReleasePolicyTests.cs:65–109,164–193,702–735` | Debt, age and mirror separation covered. No reclaimed bytes. |
| Residue | `Infrastructure/LandingRemovalPolicyControlTests.cs:965–993,1081–1093`, `Application/WorktreeResidueSweepTests.cs:29–49` | Retry and unsealed refusal covered. Detached sibling discovery missing. |
| Cache | `Application/LandWarmArtifactsTests.cs:647–690,696–724` | Covers count and lane protection. A retained building entry is expected. |

Read-only reconstruction. No tests, cleanup or deployment. A runtime change requires a server restart on the containing release, with no runner rollout (`server/Program.cs:358–363`, `server/Application/Services/LandingVerifier.cs:24–47`).

## Not done, noted

Keep guarded retirement, report removed bytes and stranded siblings without granting deletion authority, and limit stale unreferenced builds within the existing prune.
