# CARD-2507 — Show that ordinary build output remains removable

An external tag survives even if cleanup quarantines every slot. Require data-loss repairs to prove both preservation and ordinary cleanup. Two existing document checks suffice, so verification is folded into this plan.

## Ground truth

Checked Antiphon card history through revision 3, Investigate `1edf6473` (report commit `bdeee52006cfbe9a86417beadb5cc99793bd20ea`) and master `f36aab020026cd9e132b6eff87695fa89170b272`. The investigation attributes 12 quarantines, 157.4 GiB and two dispatch stalls to the old rule.

| Card premise | What master does |
|---|---|
| A lone `refs` or a project ending in `.Git` can quarantine a slot. | CARD-2505 replaced the name rule with [repository signatures and custody](../../../src/Antiphon.SessionRunner/WorkspaceSlotNestedRepositories.cs#L37). CARD-2506 renamed the project and [checks that suffix](../../../tests/Antiphon.Tests.Invariants/CheckpointToolProjectContractTests.cs#L132). |
| The repair landed after a fourth Review of earlier work. | CARD-2152 now [refuses round 4 on a bound card](../../../server/Application/Services/AgentTaskService.cs#L1462) absent an operator override. [After round 3](../../orchestration-loop.md#review-rounds) authors can still self-review a repair without stating availability cost. |
| Preservation alone can satisfy the brief. | [Brief writing](../../orchestration-loop.md#3-writing-a-brief) and the [Review checklist](../../testing-and-build.md#review-test-quality-checklist) still omit false positives on real output. |

## Decisions

**D-1. Update the linked guidance.** The orchestrator, Code and Review bundles have only 2, 3 and 14 UTF-16 units free respectively. Avoid duplicating policy there. Changing the dispatch gate would miss author self-review.

**D-2. Pair the loss case with one false-positive witness.** Whenever a data-loss repair brief or Review adds or widens a preservation heuristic, it must name both cases. Code (including Custom repairs) runs the candidate rule on all four inputs.

- The locked client `npm ci` tree, including Ajv's `lib/refs/` where present.
- A native `dotnet build` of a project using MVC.Testing, such as `tests/Antiphon.Tests`. Record the actual reference folder. [Non-Windows builds](../../../Directory.Build.props#L43) default to `compilation-references`.
- A genuine custom `OutputPath` tree under `bin-<label>/` from an [authorized isolated producer](../../testing-and-build.md#build-slots-card-0589). Checkpoint labels now identify native builds. Keep direct builds native.
- All current tracked `.csproj` stems and containing directory names, using the proposed matching semantics.

Use the actual decision read-only or on disposable copies. Report the SHA, provenance, counts examined and false matches per input. Protected data must survive and ordinary output must remain removable without quarantine. Empty inputs or synthetic names alone leave verification incomplete. Review and Merge use Code's evidence without replay.

## Slices

**S1 — one change, two commits.** Commit and push the failing checks first, run CP-1, then commit and push the guidance and repeat CP-1.

1. In [ReviewTestQualityChecklistWitnessTests.cs](../../../tests/Antiphon.Tests.Invariants/ReviewTestQualityChecklistWitnessTests.cs) extend `Checks` and `AssertReviewRounds` for V-1 and R-1. Reuse section boundaries, whitespace normalization and `RejectWithout`.
2. In `docs/testing-and-build.md` put the four-input requirement under the Review test-quality checklist. Keep its CARD-1809 heading and R1–R5 intact. Review checks Code's results against the named witness.
3. In `docs/orchestration-loop.md` link the checklist from §3's selection bullet. Under **Review rounds**, assign the naming duty to briefs and Reviews. Require the result and the availability cost of any fail-closed data-loss repair in the handoff before landing, including author self-review after round 3 or an authorized exception. Even with zero false matches, state what quarantine retains, slots or bytes tied up, when dispatch could stall and how capacity returns. Separate observed costs from estimates and unknowns.

## Known issues

Reviewers must judge the evidence. Today's names cannot predict future collisions. Outside writes to owned inputs can invalidate results and are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). No extra probes.

## Performance budget

CP-1 is one portable tooling batch (`RepositoryInvariant`, `Unit`). From Dec 14–21 retained reports, 218 verified Invariants builds on 24-core Debian 12 (load 2.92–64.74) had a first green row with 1–12 results, clean head, analyzers off, granted slots, no skips or reruns. Nearest-rank p95 was 81.5 s build, 30.4 s driver and 101.7 s combined (run `20261216-191206-bce5`, CP-4, `a27dba463cae489e312f565f0f8edc096d555db8`). Slot wait p95 was 315 s.

Budget 35 s typical build and 20 s driver including discovery, under 1 s per method and 2 s teardown. [Historical Windows class time](2026-11-26-card-2082-class-timing.md#L173) was 0.68 s. These are proxies. Refine under CARD-2507 with red, green and the next routine Windows observation. One build, host and assembly setup per SHA. Local file reads and in-memory checks only, zero child starts per test on either OS, no service, database, migration, clone, clock or new test timeout. Record SHA, platform, load, roster, phase times and unknowns with TRX and report under `.antiphon/checkpoints/<run-id>/`. Debug any selection above 30 minutes.

## Verification design

### Inspection

The class reads both documents, the Review bundle pointer and orchestrator skill. Follow the brief link and confirm the historical tag-only report would be insufficient to land, including after round 3. No async delivery changes.

### Proves it works now

V-1 `ReviewTestQualityChecklistWitnessTests.C1809_the_checklist_states_every_check_inside_the_section_the_review_bundle_opens` requires Code execution, each of the four input families and the no-quarantine outcome in the linked checklist.

### Guards the regression

R-1 `ReviewTestQualityChecklistWitnessTests.C1809_review_rounds_owner_applies_the_checklist_every_round` checks that briefs and Reviews name the witness and that the handoff requires availability cost even after round 3. Both methods must fail on the old guidance and reject required clauses deleted in memory.

### Guard inventory and positive controls

Zero executable safety guards change, so zero mutation PCs. This card changes guidance only. No incident replay, package install, runner tests or cleanup changes.

### Existing tests affected

Only the class above changes. Preserve `ReviewRoundsPolicyTests` pins. [CARD-1782](../../../tests/impacted-classes.json) matched only `test-fixture-cleanup`, left to rc under standing rule 8. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

### Cost

Four minutes per pass at roughly twice combined p95 rounded up, eight minutes red plus green, zero mutation minutes. Allow 11 minutes separately for admission. No downstream product builds.

### Checkpoints

**Any** lane, unpinned. One unique class with four non-parameterized tests. Run `scripts/antiphon checkpoints run --plan <this-plan> --expected-source-sha <full-HEAD> --row-timeout 4 --total-timeout 4 --hard-wall-timeout 15 --total-timeout-override-reason "CARD-2507 single row at twice measured project p95"`. Wait on exit 75. Inspect both assertion failures on red and all four results on green. A build error or empty run proves nothing.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2507-policy/` | portable-policy | `/*/Antiphon.Tests.Invariants/ReviewTestQualityChecklistWitnessTests/*` | V-1, R-1 | 4 passed, 0 failed or skipped | 4 | 4 |
