# CARD-2274 task checkpoint source proof

S1 changes the checkpoint tool and its CLI launchers. Default task rows bind to
HEAD using Git's tracked checks. Strict source inventory and optional detached
execution remain available to release tooling. Explicit cleanup uses the existing
current-process output ledger.

## Verification design

- V-1 exercises the default row in a real Git fixture with ignored and untracked
  inputs, counts source-inventory reads, verifies the receipt, and checks that
  hidden index flags and tracked edits prevent commit binding. The nested-root
  repair exercises a flagged sibling through the row entry point and checks the
  recorded worktree root.
- V-2 exercises the deprecated alias with a valid MSBuild `CallTarget` and checks
  the explicit strict modes through the existing inventory and detached cases.
- V-3 exercises output retention and explicit cleanup with pre-existing native
  and foreign outputs. It also checks receipt and cleanup custody contracts.
- V-4 checks that the rc prerequisite proof and repository guards still hold.
- V-5 qualifies a complete Merge case roster with explicit strict source
  evidence and checks that head mode, absent mode and a missing case are refused.
- R-1 runs the tool itself from the assigned worktree with committed HEAD as the
  expected commit, inspects the fresh TRX per class and retains the original
  receipt lines. It also runs the live-lane catalog and digest checks,
  evidence-diff against the full task base, and merge-tree against fetched master.

All selections are class-bounded. No assembly-wide or Unit-lane run is needed.
The Linux evidence covers the new portable Git and MSBuild paths. Existing
Windows-specific custody cases retain their native placement. The estimated
serial cost is 25 minutes across three project builds. No positive-control pack
was commissioned in this slice.

S2 updates standing checkpoint instructions and adds a guard to the existing
server-free agent context contract. The invariant is that task guidance uses
the assigned worktree with head-mode proof. Merge and release qualification
retain strict proof.

- V-6 runs the new guard against the pre-fix instruction tree, then runs its
  owning class and the touched documentation contracts on committed S2.
  The generated delegate bundle must fit the existing launch argument budget.
- V-7 runs the named checkpoint-selection, test-lane, fixture-cleanup and
  live-lane catalog contracts once on S2.
- V-8 runs the receipt classes selected by `checkpoint-tool` and the two
  classes selected by `nightly-live-lane`. S2 updates the checkpoint tool's
  help and the legacy scratch command's help in Antiphon.Nightly. The
  `test-fixture-cleanup` impact is covered by V-7.
- R-2 audits the standing instructions, help and task-end reporting path,
  checks the live-lane registry and Git evidence, and records fresh test counts
  and build provenance from S2.

S2 selects only the named classes. Its provisional estimate was 20 minutes
across the guard's red build and three final project builds. The first complete
S2 run took 26 minutes 31 seconds and caught an oversized bundle. Keep the
same row budgets for the repaired bundle. S2 adds no native production branch
or positive-control pack.

### S2 round 2 repair

- V-9 reproduces the two scanner gaps from Review 95346074 with in-memory
  inputs at the reviewed tip, then proves Markdown section and container
  context, usage-producer selection and the existing exact exceptions.
- R-3 verifies each named repair class and the full-base matched impact rows,
  checks the live-lane inputs and Git evidence, and records fresh TRX counts
  and provenance.

The repair guard keeps task guidance in the assigned worktree. Every selection
is class- or method-bounded. The provisional serial estimate is 22 minutes
across the pre-fix witness build and three final project builds. The witnesses
need no fixture process, and the tracked guidance test uses its existing Git
reader. The bundle-size assertion stays in the prior round's evidence because
this repair changes no embedded text. No OS-specific branch or positive-control
pack is added.

### S2 round 3 repair

- V-10 runs the two pre-fix witnesses for an introducer followed by a list or
  fence and for the runner provisioning excerpt copied into task guidance.
  The final guard checks both witnesses and runs the existing six-diagnostic
  case with LF and CRLF Markdown inputs.
- R-4 runs the six named guard classes and the classes from the full-base
  matched impact globs on the repair commit. It inspects fresh TRX and build
  provenance and checks the live-lane inputs and Git evidence.

Task checkpoint guidance must require the assigned worktree and head-mode
receipts. The round 3 rows are bounded by two witness methods and twelve
classes. The serial estimate is 20 minutes across one witness build and three
final builds. The CRLF case is portable and changes no OS-specific runtime
branch. There are no positive-control variants.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests.Checkpoints -> bin-c2274-v2-tool/ | checkpoint | `/*/*/(CheckpointCleanSourceTests*)\|(CheckpointSourceStateTests*)\|(OutputCleanupTests*)\|(CheckpointLargeStampTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)\|(RowVerbTests*)\|(CheckpointShapeConflictTests*)\|(CheckpointTrackedBaselineTests*)/*` | V-1, V-2, V-3 | all listed, 0 failed | 9 | 12 | true |
| CP-2 | S1 | tests/Antiphon.Tests.Invariants -> bin-c2274-v2-inv/ | contracts | `/*/*/(CheckpointToolProjectContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-3, V-4 | all listed, 0 failed | 2 | 3 | true |
| CP-3 | S1 | tests/Antiphon.Tests -> bin-c2274-v2-server/ | guards | `/*/*/(HostCleanupCheckpointReceiptTests*)\|(NightlyPrerequisiteTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(ProcessSpawnLimitTests*)\|(TestLaneCategoryGuardTests*)\|(MergeHighRadiusSubsetTests*)/*` | V-3, V-4, V-5 | all listed, 0 failed | 8 | 10 | true |
| CP-4 | S2-red | tests/Antiphon.Tests.Invariants -> bin-c2274-s2-red/ | guidance red | `/*/*/AgentContextContractTests/task_checkpoint_guides_use_the_assigned_worktree` | V-6 | guard fails on pre-fix guidance | 1 | 3 | true |
| CP-5 | S2 | tests/Antiphon.Tests.Invariants -> bin-c2274-s2-bound-inv/ | guidance and fixture contracts | `/*/*/(AgentContextContractTests*)\|(StableBuildOutputDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-6, V-7 | all listed, 0 failed | 3 | 3 | true |
| CP-6 | S2 | tests/Antiphon.Tests -> bin-c2274-s2-bound-server/ | instruction, launcher and lane contracts | `/*/*/(CheckpointLauncherTests*)\|(CheckpointManifestDocumentationTests*)\|(HostCleanupCheckpointReceiptTests*)\|(InstructionBundleTests*)\|(InstructionFileStampInvariantTests*)\|(TaskPlatformGuidanceTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(TestLaneCategoryGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-6, V-7, V-8 | all listed, 0 failed | 12 | 9 | true |
| CP-7 | S2 | tests/Antiphon.Tests.Checkpoints -> bin-c2274-s2-bound-receipts/ | checkpoint receipt contracts | `/*/*/(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-8 | all listed, 0 failed | 2 | 5 | true |
| CP-8 | S2-R2-red | tests/Antiphon.Tests.Invariants -> bin-c2274-r2-red/ | Markdown witness | `/*/*/AgentContextContractTests/checkpoint_context_follows_markdown_sections_lists_and_fences` | V-9 | fails at the reviewed behavior | 1 | 3 | true |
| CP-9 | S2-R2-red | tests/Antiphon.Tests.Invariants -> bin-c2274-r2-red/ | usage producer witness | `/*/*/AgentContextContractTests/checkpoint_guidance_scans_the_cli_usage_producer` | V-9 | fails at the reviewed behavior | 1 | 1 | true |
| CP-10 | S2-R2-red | tests/Antiphon.Tests.Invariants -> bin-c2274-r2-red/ | exception witness | `/*/*/AgentContextContractTests/checkpoint_guidance_keeps_exact_release_and_deprecation_exceptions` | V-9 | passes at the reviewed behavior | 1 | 1 | true |
| CP-11 | S2-R2 | tests/Antiphon.Tests.Invariants -> bin-c2274-r2-inv/ | guidance and fixture contracts | `/*/*/(AgentContextContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-6, V-7, V-9, R-3 | all listed, 0 failed | 7 | 3 | true |
| CP-12 | S2-R2 | tests/Antiphon.Tests -> bin-c2274-r2-server/ | lane and checkpoint contracts | `/*/*/(PlanCheckpointClassSelectionGuardTests*)\|(TestLaneCategoryGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-7, V-8, R-3 | all listed, 0 failed | 7 | 9 | true |
| CP-13 | S2-R2 | tests/Antiphon.Tests.Checkpoints -> bin-c2274-r2-receipts/ | checkpoint receipt contracts | `/*/*/(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-8, R-3 | all listed, 0 failed | 2 | 5 | true |
| CP-14 | S2-R3-red | tests/Antiphon.Tests.Invariants -> bin-c2274-r3-red/ | prose introduction witness | `/*/*/AgentContextContractTests/checkpoint_context_carries_from_prose_into_the_introduced_block` | V-10 | fails at the reviewed behavior | 1 | 3 | true |
| CP-15 | S2-R3-red | tests/Antiphon.Tests.Invariants -> bin-c2274-r3-red/ | copied provisioning witness | `/*/*/AgentContextContractTests/checkpoint_guidance_reports_copied_runner_provisioning_command` | V-10 | fails at the reviewed behavior | 1 | 1 | true |
| CP-16 | S2-R3 | tests/Antiphon.Tests.Invariants -> bin-c2274-r3-inv/ | guidance, fixture and project membership contracts | `/*/*/(AgentContextContractTests*)\|(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | V-10, R-4 | all listed, 0 failed | 11 | 3 | true |
| CP-17 | S2-R3 | tests/Antiphon.Tests -> bin-c2274-r3-server/ | checkpoint selection, lane and receipt contracts | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-4 | all listed, 0 failed | 7 | 9 | true |
| CP-18 | S2-R3 | tests/Antiphon.Tests.Checkpoints -> bin-c2274-r3-receipts/ | checkpoint receipt contracts | `/*/*/(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | R-4 | all listed, 0 failed | 2 | 5 | true |
