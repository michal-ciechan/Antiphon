# CARD-2269 and CARD-2126 S1 Debug evidence census

Round 2 source base is `2326fd305711d209346a978340252a194a843e41`. The original landing owner is
`b6896b86-06cb-449b-95be-b90fbe21f1f6`. This substitute slice exposes a read-only census to the
operator. The production root is the exact Linux `/work/debug-evidence`. Use the standing Custom
housekeeping procedure on the owning host for any separately authorized removal.
[Operator procedure](../../docker-stack.md#managed-debug-evidence-card-2269)

## Decisions

- **Census entry point.** The operator-authenticated POST adds `debugEvidence=true` to the existing
  preview endpoint. It sends only DryRun to a runner advertising `debugEvidenceCensusV1`, with no
  execution authority. Each response carries a full page and appends one bounded summary to an
  immutable preview run. Existing tick, cursor and execution entry points serve the other families.
  There is no migration.
- **Runner confinement.** A request containing the Debug selector returns before the temp sweep turn
  and disposition code. Execute or an execution-authority field is refused at that boundary.
  The census validates the exact no-follow root, short leaf, full producer marker, owner UID, mount,
  existing lease and protected repository boundaries. It reads registered worktree paths and the
  local workspace slot ledger. Known open quarantines, live slots, registered paths and unknown
  custody are held. The managed writer and reader continue to use producer registrations.
- **Age and hold evidence.** The larger of the common and Debug minimum age applies to both the
  owner's completion and the latest write of the leaf, descendant directories, regular files and
  marker. The census uses a process-holder snapshot and fresh machine-authenticated owner lookup.
  The first decisive refusal is reported for each entry. Preserve entries without a proven owner,
  eligible terminal task and completion, available report, settled slot, cleared sync and land
  debt, or known card and dependency state. The complete producer-to-recipient tracker is outside S1.
- **Delivery.** Associated Delegation and Check rows hold until Sent with a Delivered or
  LateConfirmed verdict. Pending, Sent-without-verdict, other verdicts and canceled rows are
  unconfirmed. A durable notification waiting to materialize, queue or receive confirmation
  holds, including RetryPending, DestinationUnavailable and LegacyUnverified. An explicit
  NotRequired notification has no delivery obligation. Session-targeted completion also needs
  matching settlement and recipient evidence, including its submitted prompt, independently
  of whether the destination is running.
- **Completeness.** The runner streams the entire root name census into a bounded ordinal page.
  The opaque continuation is bound to root identity and metadata, the policy and the last completed
  entry. Refused rows consume the same row limit. An incomplete response with a continuation can
  advance. The operator completes the entire chain before using it. A response with incomplete
  true and no continuation requires a new pass after addressing the reason.

## Verification design

| ID | Acceptance | Checkpoint |
|---|---|---|
| V-1 | An old managed entry appears with full owner, root, bytes and time. A populated preview preserves all test evidence and the pending journal record. | CP-6 |
| V-2 | A valid task credential fails the operator gate. The operator gets the report in both auth modes. Under GitHub sign-in an anonymous or wrong-runner request receives 401 and the configured runner reaches its owner probe. | CP-5A, CP-12 |
| V-3 | A refused name comes first in the over-bound fixture. Continuation advances over all refused and eligible entries without duplicates. Roots changed between pages require restart. | CP-4, CP-6 |
| R-1 | Execute with simulated usable authority records zero unlink, journal write or reconcile effects. Preview and scheduled execution remain isolated. An invalid or legacy runner result gives an incomplete report. | CP-4, CP-6, CP-7 |
| R-2 | Recent descendant directory and leaf writes keep evidence. Native scope, marker, mount, holder and registered worktree refusals preserve it. | CP-4, CP-6 |
| R-3 | A released slot with unknown custody, a real open quarantine record and the missing ledger case are held. Root .git and a registered nested worktree fail safely. | CP-4, CP-5, CP-6, CP-7 |
| R-4 | Sent without a verdict, durable notification before enqueue, live/colliding owners, card decision, and open cross-runner dependence hold. A confirmed delivery is a positive control. | CP-5, CP-7 |
| R-5 | Excess rows or bytes produce an explicit incomplete state. A candidate too large for its own page requires operator attention. The server writes only one summary per call, even while the regular retention turn is occupied. | CP-4, CP-6, CP-7 |
| R-6 | Existing temp sweep behavior, Linux exclusions, policy, fixture ownership, layering and model checks stay within the named selections. | CP-6 through CP-11 |

Manual Code acceptance inspects the actual production adapter, middleware selection, no-write runner
call path and runbook stops. Deployed server and Linux runner proof follows activation under the
runbook, with the census still read-only. Use the current runner catalogue and defaults APIs. Pin
the native Linux row by OS if dispatching; leave the runner name unspecified.

### Deferred: S2

Plan an independent execution slice using all eight findings from Review `019ea076`. Cover
(1) open/quarantined or unpublished slots and Git worktree custody, (2) confirmed caller delivery,
(3) leaf and descendant directory age, (4) partial-unlink accounting and recoverable custody,
(5) durable batch identity, idempotence and receipt provenance, (6) preview credential and
read-only operation, (7) runner machine authentication and (8) complete bounded progression.
Define producer-to-consumer custody lifecycle, actor authorization, durable deletion budget,
partial-unlink safety, and verified receipt recovery before proposing execution. S1 authorizes
no automatic removal.

## Historical round-one evidence

The prior reviewed source is [2326fd30](https://github.com/michal-ciechan/Antiphon/blob/2326fd305711d209346a978340252a194a843e41/docs/superpowers/plans/2026-12-06-card-2269-guarded-debug-evidence-retention-plan.md).
Its original CP-1 and CP-4 were red (1/1 each, 62.29 s and 803.76 s) against the original feature
baseline. Review `019ea076` validated its CP-2 and CP-3 at 1/1 each in 1m20s and 11m51s with zero
slot wait. The Review stopped the destructive slice on eight blockers. Historical receipts and
costs remain with that revision and Review. Round-two CP-4 is a new row in this table.

### Round-two baseline witnesses

Run records for the pre-fix commits stay in the task evidence root. CP-5A ran after correcting
the fixture callback origin and adding a valid task token.

| CP | After | Build | Group | Filter | Covers | Observed | Executed | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-4 | census-red | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r2-red/` | red | `/*/Antiphon.SessionRunner.Tests/C2126EvidenceRetentionTests/Debug_evidence_census_guards` | V-3, R-1, R-2, R-3 | 4 feature failures on old code | 4 | 3 | true |
| CP-5 | census-red | `tests/Antiphon.Tests -> bin-c2269-r2-red/` | red | `/*/Antiphon.Tests.Application/C1677TempSweepServerTests/Debug_census_*` | R-3, R-4 | 3 feature failures and 2 fixture startup errors | 5 | 15 | true |
| CP-5A | census-auth-red | `tests/Antiphon.Tests -> bin-c2269-r2-auth-red/` | red | `/*/Antiphon.Tests.Application/C1677TempSweepServerTests/Debug_census_http_uses_machine_and_operator_credentials` | V-2 | 2 feature failures | 2 | 15 | true |

### Checkpoints

Run these single-row checkpoints on committed HEAD via `scripts/antiphon checkpoints row` using
`--expected-source-sha` and new evidence directories. The plan launcher on the assigned host
currently receives HTTP 422 for current assignment. Use one isolated build per project per
selection group. Rerun only a red row, with an exact failing selection when possible. Retain the
checked TRX identities and clean SHA-bound receipts. Unit assembly rosters belong to rc/nightly.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-6 | census-green | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r2-green/` | green | `/*/*/(C2126EvidenceRetentionTests*)\|(C1677TempSweepDispatchTests*)\|(C1677TempFamilyRegistryTests*)\|(C1677TempSweepTests*)\|(C1677TempSweepNativeTests*)/*` | V-1, V-3, R-1, R-2, R-3, R-5, R-6 | 0 failed, every named class where Linux admits it | 25 | 5 | true |
| CP-7 | census-green | `tests/Antiphon.Tests -> bin-c2269-r2-server-green/` | green | `/*/*/(C1677TempSweepServerTests*)\|(RunnerWorktreeRetentionServiceUnitTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ReleaseGatePlatformTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-2, R-1, R-3, R-4, R-5, R-6 | 0 failed, every named class/method | 75 | 15 | true |
| CP-8 | census-green | `tests/Antiphon.Tests.Invariants -> bin-c2269-r2-invariants-green/` | green | `/*/*/(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | R-6 | 0 failed, both named classes | 2 | 3 | true |
| CP-9 | census-green | `tests/Antiphon.Server.Persistence.Tests -> bin-c2269-r2-model-green/` | green | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-6 | 0 failed, both named classes | 2 | 9 | true |
| CP-10 | census-green | `tests/Antiphon.E2E -> bin-c2269-r2-contract-green/` | green | `/*/*/(ContractSnapshotTests*)/*` | R-6 | 0 failed, contract snapshot class | 1 | 10 | true |
| CP-11 | census-proof | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r2-census-proof/` | census-proof | `/*/*/(C2126EvidenceRetentionTests*)\|(C1677TempSweepDispatchTests*)/*` | V-1, V-3, R-1, R-2, R-3, R-5 | isolated census and OS proof | 46 | 5 | true |
| CP-12 | shared-auth-fixture | `tests/Antiphon.Tests -> bin-c2269-r2-server-proof/` | census-proof | `/*/Antiphon.Tests.Application/C1677TempSweepServerTests/*` | V-2, R-1, R-3, R-4, R-5 | direct server proof after sharing one real HTTP host | 28 | 15 | true |

The two retained CP-6 production holder tests reproduced the same `holder_scan_unknown` failures
on pinned base `2326fd305711d209346a978340252a194a843e41`. The full CP-6 row remains red.
CP-11 binds the census and the adapter's two OS arms to a separate receipt.

CP-7 ran 165 cases with 162 passing. Its two parallel authentication cases timed out during
the full guard batch. CP-12 shares one real HTTP host for both auth settings and runs that
witness outside the parallel batch at the existing 45-second deadline. CP-7 also reported a
legacy native-policy digest mismatch. See the checkpoint evidence for its baseline comparison.

Ordinary estimated execution including the focused repairs is 62 minutes across isolated
projects, led by the cold server graph.
The rows bound the work to named classes and methods. No full assembly exceptions apply. CP-4 was
49 seconds elapsed with one second of test-host work. CP-5 was about ten minutes elapsed, including
22 seconds in the host and shared Postgres setup. Slot admission is accounted separately.

The [SourceLanding candidate](../mutations/2026-12-07-card-2269-debug-retention-candidate.md)
binds the pending control variants to exact methods. Code and Review run no deliberate mutations.
