# CARD-2076 · Impact selector type-edge precision

**Keep open and return S5 to Plan.** At `origin/master` `092e9465c21ccc29834fc0c4c7c33e43f88ff493`, the compiler proof can change a replay prediction. Qualification cannot admit that proof or recover from its withdrawal. The existing Code checkpoint requires a valid admission before withdrawal.

## What landed

Antiphon `card get` and `card history` on 2026-12-23 show InProgress, no terminal verdict. Revision 1 allowed proven subtraction and required miss feedback. Revisions 3 and 5 record Plan and TestDesign success. Revision 19 ends at Merge dispatch. The [selector-v2 amendment](../superpowers/plans/2026-11-12-card-1820-selector-v2-trustworthy-for-skipping-plan.md#L64) retains all candidates on ambiguity or failed lookup.

The Code recommendation is at `172fae5ce73b842bd33bc2fd1b6f8a744b9bf753`, `docs/investigations/2026-12-22-card-1033-triage-inprogress-column-old-cards.md:42`. Neither file changed by `b5f87da2eb58b14467b301a965df2962b09ace17` contains 2076. Merge retry `90abb4c9` was canceled. The stored report for `6b588fd1` records S1–S4 only, default off, with CP-5 pending. `git merge-base --is-ancestor b5b349d968b5c5ae28a66c73201f1ab06a540aa5 origin/master` exited 0. The [handoff](../superpowers/reviews/2026-11-26-card-2076-code-handoff.md#L13) deferred S5. CARD-2069, 2078 and 2080 are Done.

## Reproduction and mechanism

```text
$ scripts/antiphon release-cut --what-if --skip-publish --selection-mode Incremental
usage: antiphon-scripts release-cut: --selection-mode expects one of Full, Shadow, ChangeAware, Impact, not 'Incremental'
exit 2
```

This refusal is intentional (`tests/Antiphon.Tests/Scripts/RcImpactSelectionTests.cs:22–34`). CARD-2607 gives explicit Impact its own uncapped replay and publication path (`docs/release-gates.md:110–124`, `scripts/lib/Antiphon.Nightly/RcImpactCredit.cs:148–150,313–327`). Incremental cannot earn that credit.

Reconstruction from `tests/Antiphon.Tests.Scripts/Scripts/RcProjectSelectionTests.cs:88–107,140–153` shows the difference. Change only South.Probe. The conservative selector runs both chunks. The proof removes the false LeftTests hit at both commits, reuses the left result and runs right. The production paths below are relative to `scripts/lib/Antiphon.Nightly/`.

| Path | Evidence on master |
|---|---|
| Replay | `RcSelectionReplay.cs:179–180,243–252,465–493,530–535` uses a distinct proof hash, returns 1 on a miss and writes case records with `enables=false`. A Git search across C# in scripts, server and src found one `RcTypeProofComparison.Read` and one `RcSelectionMiss.Record` call, both here. `RcSelectionMiss.cs:51–68` appends only open dispositions. |
| Bound Incremental cut | `RcIncrementalCut.cs:59,113–120` expects the ordinary selector hash, checks digest syntax and counts shadow IDs. CARD-2069's verifier is diagnostic (`ReleaseImpactAdmission.cs:11–12,55–68`). Dispatch reaches `Execute` after discovery (`NightlyDispatch.cs:353–383`), where every changed SHA adds `source-changed-unverified`, preventing any carry (`RcIncrementalCut.cs:245–261`). |
| Withdrawal | Initial refusal gives Full (`ReleaseCut.cs:376–384`). Withdrawal at tests re-admission gives exit 3 and zero launches (`RcIncrementalCut.cs:79–87`, `NightlyTests.cs:202–204`). Later resume compares the saved digest to the supplied binding, then consumes entries and seals the ledger without another approval read (`RcIncrementalCut.cs:222–233,288–300,334–342`). A failed run returns without scheduling a replacement (`ReleaseCut.cs:429–456`). |

## Verification and activation

The [test design](../superpowers/plans/2026-11-26-card-2076-proven-subtraction-test-design.md#L24) explicitly returns unavailable recovery to Plan. CP-5 (V-5/R-5, lines 99–108, 120, 130, 302) expects one `/*/*/ReleaseCutTests/WithdrawnTypeProofRequiresFullOnResume` in `tests/Antiphon.Tests`. Zero matching C# methods exist. Withdrawal before resume, first skip or closure requires one distinct same-SHA Full, three fresh case receipts, zero carries, no publication and linked repair evidence. The existing `Scripts/ReleaseCutTests.cs:207–229,624–626` covers same-attempt resume and zero cross-source carries. [PC-44–57](../superpowers/mutations/2026-11-26-card-2076-candidates.md#L52) depend on S5.

The [five-item template](why-missed-template.md#L8) lacks the miss and repair links. Two documentation checks from test design line 276 now live in `tests/Antiphon.Tests.Invariants/` (`WhyMissedWriteUpContractTests.cs:25`, `CheckpointRepeatDocumentationTests.cs:13`).

No suite or native qualification ran. Real Windows shadow results and savings remain unverified. No restart or runner rollout follows this note or a scripts-only change. The [planned prompt](../superpowers/plans/2026-11-26-card-2076-proven-subtraction-plan.md#L101) is embedded (`server/Antiphon.Server.csproj:58`). Once the rc includes the change, activation needs a server rebuild and restart, then the next agent launch (`docs/orchestration-loop.md:433–448`, `server/Bundles/README.md:134–138`).

## Not done, noted

Limit replanning to S5's qualification proof, withdrawal, recovery and miss feedback under the current Impact policy, leaving S1–S4 and publication rules intact.
