# CARD-2568 PR deck context (GitHub #312)

S1 adds regression tests to the two deck classes and runs CP-1 and CP-2 before the fix.
S2 updates the shared deck inputs and per-PR prompt version, gives those two builds fresh
output paths and runs the complete table. The Final profile names the guard batches.
The three matching impact globs cover layering, lane classification and fixture cleanup.
The scope excludes the broader derived roster, including unrelated methods in the partial
ReviewEndToEndApiTests class. There is no platform branch, migration or live provider call.

## Performance budget

CARD-2569 recorded 124 s for the review build, 542 s for the service build and 1.1 s and
3.6 s for those test bodies. Allow provisionally 6 and 9 minutes respectively and 5 minutes
for Final guards, separate from slot admission. These are single samples. Collect the two
CARD-2568 checkpoint reports and TRX durations to refine them. Leave timeouts unchanged.
Use the shared PostgreSQL template and one isolated clone per service case. Host and model
are scripted in process. Each new test starts zero CLI processes. Record build, wait and
test times in the checkpoint directory. Treat unmeasured external phases as unknown.

## Verification design

- V-1 exercises reviewer and release outline, first-write and regeneration requests. Check
  the capped PR description, selected checks, host run conclusions or pending status and
  the original test rows, including a manual claim and a test summarised out of the diff.
- V-2 covers the 12,000-character shared context limit under pressure and unavailable
  inputs. Retain the ranked short diff, the existing coverage metadata in storage and the
  coverage-free model story.
- V-3 checks for cache misses on pre-change per-PR prompt versions even with a layer override.
- V-4 captures outline, write and regenerate calls from the service with selected checks
  across rounds, the latest selected description per ID and the last usable categorisation.
- R-1 checks earlier open findings alongside a verified current survivor before and after
  publish. Exclude fixed, dismissed and disproved findings, duplicates and answered checks.
- R-2 runs the named Final guards and the matching impact rows. Check every TRX against its
  roster, run evidence-diff and check merge-tree. No manual UI acceptance is required.
- Mutation owns PC-1 (omit a source in outline, write or regenerate), PC-2 (bypass the
  context cap), PC-3 (reuse the old prompt hash), PC-4 (use only the latest selection),
  PC-5 (drop carried findings or revive resolved findings). All variants remain pending.

## Round 1 repairs after Review 8ef9b928

Run CP-2 once for the four test commits together, then the complete table on the fixes
with fresh output paths. These filters also cover CARD-2569. The same shared fixtures,
provisional budget and unchanged timeouts apply. Review measured 138 s, 515 s and 39 s
for the three builds and 3.1 s for the service cases. Inspect both new reports and TRX.

- D1 covers a failed or degraded partial verdict and a missing, unfinished, skipped or
  mismatched verification. Only the confirmed survivor contributes to seeds, risk and count.
- D2 checks earlier collate and verifier folds against the publication identity and round.
- D3 closes the last finding before first write or regeneration. Check the request, the
  completed Questions slide, the cached read, the count, risk and version history.
- D4 changes the selection and categorisation node IDs. Check the new outline and
  reopening the earlier iteration, excluding later decisions and unrelated producers.

## Round 2 repair after Review f44b1405

D2 binds folds to the stored key and the surviving candidate in the publication's iteration.
A failed attempt folded currency into rounding. The same-round retry on the unchanged head
published rounding alone. The deck must still ask about currency.

CP-2 before the fix ran 20 cases. Only the retry lost the currency question. The service
build took 520 s and tests took 9.2 s. Run the Final table with fresh output paths.
CP-6 isolates the retry on the same build as CP-2, which also covers the executor's
FailedContinued status. Keep the provisional budget and timeouts unchanged.

## Subtractive repair after Review 6a5254d1

D2 supersedes historical fold recovery. Only the current publication can attest to
a published finding's extra checks. Without that evidence, keep the primary finding
and ask about secondary checks. A current verified candidate carries its own folds.
Exercise Publish with explicit inputs and two disagreeing verifiers in both directions.
Keep the unchanged-head retry and check carried findings from both fold sources.

Master now requires current decisions and a pinned graph to reopen an earlier deck.
The history tests use a simple route that selects checks without recategorising.
Run CP-2 before the repair and the complete Final table on fresh outputs afterwards.
CP-6 covers both verifier outcomes and the retry on the service build. Review measured
173 s, 314 s and 58 s for the builds. Keep the provisional estimates and timeouts.

## Second publication after Review bb8b4cab

D2 covers competing verifiers that keep different primary findings. Run CP-7 alone
before the fix, then all rows with fresh outputs. Check the auto request before the
executor saves Publish, then the published finding and cached story. Only the named
rounding survivor answers rounding and its folded tax check. Currency stays open.
Without a binding before Publish, keep all three checks open and show no verified
finding. Use the existing shared database template and in-process model and host.
Review measured 153 s, 566 s and 41 s for builds. Keep the existing provisional
budgets and timeouts. CP-7 shares CP-2's build and repeats two service cases.

## Persisted verification and cache repair after Review e4156f38

Run CP-2 first on the D1 witnesses, then on the D1 fix and D2 witnesses together.
Run the closed Final table on the D2 fix with fresh outputs. Preserve the previous
assertions and give synthetic confirmed findings explicit publication evidence.
The service build took 585 s and 420 s in the two red runs, with 6.8 s and 8.8 s
in test bodies. Keep the existing provisional estimates and timeouts.

- D1 follows partial verification through Publish, a new scope, rebuild and slide
  regeneration. Check flags by finding key, the deterministic survivor, the
  unanswered currency check, risk, count and the fail-safe legacy read.
- D2 rechecks a pinned failed review at its original head after caching a deck
  and a summary card. Check automatic and lazy generation, the comment preview,
  the current ID and cache hit after recreating the service provider, and history.

## Read-time compatibility after Review dee42fde

Run CP-2 on the three witness commits together, then the closed table with fresh
build outputs. D1 checks an unstamped story, slide history and offline download.
D2a exercises Fixed, WillFix and Fixed again across both Questions writes.
D2b checks both members' listings after same-head Publish and a new cache hit.
The four cases reuse the shared template and scripted services, with no new
processes. Review measured builds of 125, 405 and 40 seconds and a 10.3 second
service test body. Keep the provisional budgets and timeouts unchanged.

CP-2 ran 28 green and four red before repair. On the first Final run, 31 passed
and the linked case stopped at PR reference parsing before the assertions.
The standalone replay's 32 passes received no credit because output custody
failed. Isolate the linked case from concurrent setup and run the same closed
table serially on fresh outputs. Keep the input, timeouts and assertions.

## Publication on master after Review db157fc2

Run CP-2 on the witness commits together and the closed table serially on the
repairs, with fresh outputs. Keep the existing budgets, shared database template,
scripted services and timeouts. Review measured builds of 242, 360 and 28 seconds
and a service test body of 9.9 seconds. The new cases start zero CLI processes.

- B1 checks an unchanged summary after a push. Legacy and incompatible stories
  require fresh generation. A compatible story still needs current code risk.
- B2 replaces the linked owner or another member at the same head, then rechecks
  in a new iteration. Check both listings, history, download and replacement reuse.
- The integration checks cover the selected question mode, labels, hidden chip
  and verified single-finding presentation introduced on master.

CP-2 ran 32 green and seven red before repair. Three earlier-head risks and the
obsolete linked owner failed. The non-owner replacement passed. The other failures
were the hidden chip, a verified single-finding read and the pre-#316 expectation
for a check label. Require the exact label `check` from master. Build time was
378 seconds and the service test body took 12.8 seconds.

The first Final run passed 154 of 155 executions. Master #318 groups standalone
arguments into one counted test row. CP-1 expected the earlier label and its long
argument no longer filled the budget. Retain that input, require its counted row
and supply a long test title to verify truncation. The other six rows failed
receipt validation with `report_failed` on the mixed report. Run all seven with
fresh outputs, unchanged selections and timeouts.

## Republication repair after Review 6ef08fa2

Run CP-2 and CP-8 serially on the witness commits together. CP-8 isolates the
reported pending-history assertion. Check byte-identical storage before and
after the recheck, then check the public warning and suppressed claims.
Use fresh output paths for Final. The service row retains the shared database
template and in-process model. Review measured 357 seconds for its build and
15.3 seconds for its tests. CP-8 uses the existing isolated API fixture and
shares the build. Collect both runs for this card at the same provisional
budgets and unchanged timeouts.

- D1 retains the revision 2 inferred high risk in history only after rewriting Questions.
- D2 checks provider identity, casing, host, legacy names, evaluation and pinned runs.
- D3 checks changed and matching effective decisions before Publish on the same head.
- D4 checks the posted preview and generated summary when categorisation was skipped.
- D5 controls completion order for two slide calls, including competing writes and
  changed evidence. Check the stored story, pending slides, versions and accounting.

The red run at 3a9cea429c passed 40 of 58 service cases, including the same-input
control. D1, D2, D3, D4 and D5 failed 1, 8, 4, 1 and 4 cases respectively.
Storage was unchanged and CP-8 failed on the historical public JSON equality.
The build took 525 seconds, the service cases 20.2 seconds and the API host
reported 60.7 seconds. Run CP-2 and CP-4 through CP-8 serially on the service
build. Run CP-1, CP-3 and CP-9 separately from that group to bound wall time.
CP-9 covers the persistence-model-checks glob and the four direct deck-store
classes. Its estimate is provisional for this repair. Capture all four Final
builds and the TRX phase timings without changing any timeouts.

## Final repair after Review 251c2e73

Run CP-2 and CP-10 serially before repair. Count members in the prompt, persisted rows,
both listings and cache hit. Reject a duplicate-only request and an ambiguous
cross-repository reference without spending. Compare listed and opened per-PR deck
IDs after a casing change and after a change of identity. Exercise the evaluation
exclusion without a range pin. CP-10 covers all three same-head workflow switch
cases, including refusal without a graph pin and the original deck's slide routes.

Use fresh outputs for Final, grouping the service rows serially and running the
other builds separately. Review measured 580 seconds for the longest build and
18.4 seconds for CP-2. Use the existing shared template, scripted host and model.
CP-10 shares the service build. Its two minute estimate is provisional based on
CP-8's 61 seconds. Collect both reports and TRX timings with unchanged timeouts.

At a066bf7b5f CP-2 passed 58 of 63. Two duplicate-member cases, one reused
name and both cache identity checks failed. CP-10 passed the legacy case.
Open and regenerate both tried to read the stale deck's null current ID.
The build took 456 seconds, CP-2 and CP-10 test bodies 36.7 and 7.2 seconds.
Slot admission took 1,261 of 2,018 seconds. Keep Final on separate builds.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | `tests/Antiphon.Server.Review.Tests -> bin-c2568-4d8a-final-diff/` | context | `/*/*/ReviewDeckDiffTests/*` | V-1, V-2, V-3 | all listed, 0 failed | 24 | 6 |
| CP-2 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2568-4d8a-final-service-rw-cp-2/` | service | `/*/*/ReviewDeckSlideTests/*` | V-2, V-4, R-1, D1-D5 | all listed, 0 failed | 63 | 9 |
| CP-3 | all | `tests/Antiphon.Tests.Invariants -> bin-c2568-4d8a-final-fixture/` | fixture | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | all listed, 0 failed | 1 | 2 |
| CP-4 | all | tests/Antiphon.Tests -> bin-c2568-4d8a-final-service/ | layering | `/*/*/C1729LayeringGuardTests/*` | R-2 | all listed, 0 failed | 12 | 1 |
| CP-5 | all | tests/Antiphon.Tests -> bin-c2568-4d8a-final-service/ | final-guards | `/*/*/(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(TestLaneCategoryGuardTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | R-2 | all listed, 0 failed | 74 | 2 |
| CP-6 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2568-4d8a-final-service-rw-cp-6/` | recheck | `/*/*/ReviewDeckSlideTests/(Published_folds_come_from_the_declared_verifier_even_when_a_decoy_runs_later*)|(Same_round_recheck_leaves_checks_folded_only_in_the_failed_attempt_unanswered*)` | R-1, D2 | all listed, 0 failed | 3 | 1 |
| CP-7 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2568-4d8a-final-service-rw-cp-7/` | survivors | `/*/*/ReviewDeckSlideTests/Disagreeing_verifiers_only_supply_the_survivors_bound_by_publish` | R-1, D2 | all listed, 0 failed | 2 | 1 |
| CP-8 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2568-4d8a-final-service-rw-cp-8/` | history | `/*/*/ReviewEndToEndApiTests/C2561_Intake_refuses_without_spending_then_same_head_retry_uses_both_inputs_and_only_then_caches` | V-4, R-1 | all listed, 0 failed | 1 | 1 |
| CP-9 | all | `tests/Antiphon.Server.Persistence.Tests -> bin-c2568-4d8a-final-store/` | persistence | `/*/*/(AppDbContextModelTests*)\|(ReviewDeckIncrementalSchemaTests*)\|(ReviewDeckLazyGenerationSchemaTests*)\|(ReviewDeckMembersSchemaTests*)\|(ReviewDecksSchemaTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2, D2, D5 | all listed, 0 failed | 28 | 4 |
| CP-10 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2568-4d8a-final-service-rw-cp-10/` | decisions | `/*/*/ReviewEndToEndApiTests/C2561Round_Same_head_revision_switch_keeps_slide_inputs_bound_to_their_own_graph` | V-4, D3 | all listed, 0 failed | 3 | 2 |
