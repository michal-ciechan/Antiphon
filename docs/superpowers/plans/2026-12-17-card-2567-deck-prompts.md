# CARD-2567 PR deck prompts (GitHub #313)

Master already sends layer text through `ReviewDeckPrompts.ForCall` (51a16abca1).
Keep the existing call sections. At resolution, retain ordinary sections such as
`slide-guidance` as shared text and account for the split in the prompt version.
The request markers, response shapes and style-only path stay intact.

S1 runs CP-1 before the resolver fix. S2 runs the full table on fresh outputs.
The only feature class is ReviewDeckPromptTests. Final also covers the two
matching impact globs and the named verification profile guards in one filter
per project. No native branch, migration, live provider or UI step is involved.

At 8bd4acd11d23867274c3cc8a03b832adb7c22d60 CP-1 passed 10 of 13. Both
`slide-guidance` cases lost their text and the two call assignments shared one
version. The plain file and fallback cases passed. Slot admission took 120 s,
the build 184 s and tests 0.41 s. S2 uses a fresh CP-1 output.

## Performance budget

The adjacent CARD-2568 plan observed builds of 173, 58 and 314 seconds for
Review, Invariants and Antiphon.Tests. Budget 6, 2 and 10 minutes provisionally
including test execution, separate from slot admission. No measured p95 is
available. Retain the checkpoint defaults and collect both runs' timings and TRX
under `.antiphon/checkpoints/`. The new Unit cases use in-memory bundles, request
builders and fixed answers. They start no processes, servers or databases.
Uninstrumented phases remain unknown.

## Verification design

- V-1 checks shared slide guidance from a repo and style from a team in the outline,
  pending summary write and regeneration. Check the source in the stamp and requests.
- V-2 moves unchanged text from the outline to the summary. The whole-deck text
  stays equal while the calls and stamped cache version change.
- R-1 compares all three requests with the built-in and style-only forms.
- R-2 checks fixture cleanup, layering and Final guards, source receipts,
  evidence-diff and merge-tree.
- Pending for SourceLanding Mutation are PC-1 (drop shared guidance from outline,
  first write or regeneration), PC-2 (ignore section routing in the version) and
  PC-3 (change the built-in or style-only fallback).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | `tests/Antiphon.Server.Review.Tests -> bin-c2567-prompts/` | prompts | `/*/*/ReviewDeckPromptTests/*` | V-1, V-2, R-1 | all listed, 0 failed | 13 | 6 |
| CP-2 | all | `tests/Antiphon.Tests.Invariants -> bin-c2567-fixture/` | fixture | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | all listed, 0 failed | 1 | 2 |
| CP-3 | all | `tests/Antiphon.Tests -> bin-c2567-final/` | guards | `/*/*/(C1729LayeringGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | R-2 | all listed, 0 failed | 86 | 10 |
