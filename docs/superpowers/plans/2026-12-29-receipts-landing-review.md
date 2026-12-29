# Capability guidance, checkpoint receipts, landing and review

Base `967d19379de7a567ee3e9057ae058241c7cb51f7`. The [investigation](../../investigations/2026-12-28-old-cards-h.md) records the five original failures. This repair is limited to the selected cases.

- V-1 covers CARD-2247. Both instructions name the two explicit Worker or stage options. R-1 checks bundle size and capability admission.
- V-2 covers CARD-2621. Replace two raw skips with the Linux gate. The repository guard reports raw sites and enforces the reduced ceiling. R-2 executes both contracts on Linux and verifies other-host, same-host, unmarked and unknown-host decisions against retained TRX. Windows should skip the two Linux methods with the marker and execute the rest.
- V-3 covers CARD-2734. Build one explicit target, preferring a root entry point, then a nested solution or single project. R-3 requires an actionable refusal before a build for missing or competing targets.
- V-4 covers CARD-2318. A billed response with no choices leaves a paid schema failure. R-4 requires normal fallback and the sum of both charges.
- V-5 covers CARD-2317. Hold the PR gate across a claimed A callback and B then A admissions. R-5 joins the old callback and requires the later A to stay pending and start at its own deadline.
- R-6 covers the policy, mechanical, layering, platform and explicit impact guards. Inspect the manifest selections against fresh TRX. Check the range, OS witnesses, evidence diff and merge tree. No migration or changed OS-selected production behavior.

## Performance budget

One native build per project per group, analyzers on for Final. Red uses only the new assertions. The main policy batch shares its build with capability tests. The census reads compiled limiter metadata and builds its project graph, with 10 minutes provisionally allocated to that row. No assembly-wide selection. New fixtures use a few empty paths, two in-memory HTTP responses and one existing shared PostgreSQL and web host fixture with a fake clock. No added children, sleeps or external provider calls. Budgets below are provisional pending rc samples under CARD-1404. Retain queue, build and execution timings in the checkpoint receipts and per-case times in TRX. Unknown phases stay unmeasured.

SourceLanding controls remain pending. PC-1 removes Grok from one instruction at a time. PC-2 restores either raw skip separately. PC-3 omits the nested solution argument or admits ambiguity. PC-4 drops the failed charge. PC-5 accepts a stale callback or releases its successor. Each uses the corresponding red method.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.Tests.Invariants | skip-red | `/*/*/PlatformSkipGuardTests/Raw_os_skips_must_not_grow` | V-2 | Identify the two surplus skips | 1 | 3 | |
| CP-2 | Red | tests/Antiphon.Server.LandProtocol.Tests | target-red | `/*/*/LandBuildTargetTests/*` | V-3, R-3 | No explicit target or refusal | 7 | 3 | |
| CP-3 | Red | tests/Antiphon.Server.ReviewWeb.Tests | charge-red | `/*/*/CompletionModelTests/Billed_chat_without_choices_counts_toward_the_chain_even_after_fallback` | V-4 | Lost first charge | 1 | 3 | |
| CP-4 | Red | CP-3 | admission-red | `/*/*/ReviewPollingApiTests/Claimed_callback_cannot_spend_or_clear_a_later_admission_of_the_same_head` | V-5 | Old callback consumes new hold | 1 | 4 | |
| CP-5 | Red | tests/Antiphon.Tests | capability-red | `/*/*/DelegationCapabilityContractTests/docs_contain_capability_ux_sentence` | V-1 | Missing worker option | 1 | 5 | |
| CP-6 | Final | tests/Antiphon.Server.ReviewWeb.Tests | review | `/*/*/(CompletionModelTests*)\|(ReviewPollingApiTests*)\|(ReviewBotRoundLimitGateHoldTests*)/*` | V-4, R-4, V-5, R-5 | Charges, admission lifetime and bot gate | 3 | 9 | |
| CP-7 | Final | tests/Antiphon.Server.LandProtocol.Tests | target | `/*/*/LandBuildTargetTests/*` | V-3, R-3 | Four selections and three refusals | 7 | 3 | |
| CP-8 | Final | tests/Antiphon.Tests.Invariants | skips | `/*/*/(PlatformSkipGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-2, R-6 | Raw skip census and fixture cleanup | 2 | 4 | |
| CP-9 | Final | tests/Antiphon.Tests.Checkpoints.Contracts | contracts | `/*/*/(CheckpointSourceStateTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2, R-2 | Execute both Linux cases and sibling contracts | 2 | 5 | |
| CP-10 | Final | tests/Antiphon.Tests.Checkpoints | receipt | `/*/*/C2446RetainedPackTrxTests/*` | R-2 | Retained proof, host and reason checks | 10 | 3 | |
| CP-11 | Final | tests/Antiphon.Server.InstructionBundles.Tests | bundle | `/*/*/InstructionBundleTests/*` | R-1 | Composition and size | 1 | 3 | |
| CP-12 | Final | tests/Antiphon.Tests | policy | `/*/*/(DelegationCapabilityContractTests*)\|(DelegationCapabilityTests*)\|(ExpectedPlatformSkipRosterInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | V-1, R-1, R-2, R-6 | Capability, roster, policy and layering | 13 | 8 | |
| CP-13 | Final | tests/Antiphon.SessionRunner.Tests | runner | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | R-6 | Temp families and process limiter | 2 | 4 | |
| CP-14 | Final | tests/Antiphon.Agents.Pty.Tests | pty | `/*/*/ProcessSpawnLimitTests/*` | R-6 | Pty process limiter | 1 | 3 | true |
| CP-15 | Final | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-6 | Checkpoint lane membership | 1 | 10 | |
| CP-16 | Windows | tests/Antiphon.Tests.Checkpoints.Contracts | windows | `/*/*/(CheckpointSourceStateTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | R-2 | Native other-host skip reasons in a mixed receipt | 2 | 5 | |
| CP-17 | VariantsRed | tests/Antiphon.Server.ReviewWeb.Tests | shapes-red | `/*/*/CompletionModelTests/Billed_chat_without_choices_counts_toward_the_chain_even_after_fallback` | V-4 | Empty choices and the card's bare array | 2 | 3 | |
| CP-18 | VariantsRed | CP-17 | capped-red | `/*/*/ReviewPollingApiTests/Claimed_callback_cannot_spend_or_clear_a_later_admission_of_the_same_head` | V-5 | Different deadlines and a shared maximum deadline | 2 | 4 | |
| CP-19 | Final | tests/Antiphon.Server.Persistence.Tests | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-6 | Review store projection impact | 2 | 4 | |
| CP-20 | Final | CP-12 | worktrees | `/*/*/DelegationWorktreeTests/*` | R-3 | Real build failure retains worktree and supplied artifacts | 1 | 7 | |
