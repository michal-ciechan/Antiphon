# CARD-1548/1549/1550/1559 fixture repair

Original Code/landing owner: 3fa840bf-f753-4f7f-8570-ddc66866711b.
Task base: 877b9ce108e6e2bb4ba81840a99c4dd788302ca4 (origin/master at assignment).
Scope: test fixtures only. The commissioning brief overrides the generic Final Unit
lane with the four named affected integration classes. No whole-suite run.

## Verification design

V-1: C1121 purge/reseed invalidates the receipt proof while removing only owned
action dependents before transcript rows. Receipt count, epoch and sequence
assertions stay exact. Retention fixtures first discharge their owned action
custody; production retention/FKs remain unchanged.
V-2: C1121 live committed-row accounting keeps an exact three-pass command budget
and receipt SELECT counts [1,0,0]. Inspect the complete SQL roster and classify
additional authority reads before changing the budget.
V-3: The absent-store fixture resolves no SessionStateStore and still performs
all three receipt scans; disabled-store remains a distinct condition.
V-4: CardCorrection terminal/reopen behavior and cleanup keep owned cleanup
endpoint/target/obligation deletion before revisions. Already repaired at base by
b6615e643e570be7af25ec946153b52f03d3ee79; use inherited diagnosis for historical red.
R-1: Full watermark class preserves all cache invalidation/unknown evidence cases.
R-2: Full warmup and inbound recovery classes preserve retention, replay identity,
store reseeding and adjacent custody safety.
R-3: Full CardCorrection class retains all existing behavior assertions.
R-4: Ordered RC picks apply to 5a126f6fc5ae4e16d803b628716b8f0485a37174 in a
scratch detached worktree and Antiphon.Tests compiles through a host build slot.
No Windows-only code changes. Native Windows qualification remains owed to the
separately commissioned desktop lane; this task must not use that lane.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | baseline | `tests/Antiphon.Server.LandDelivery.Tests -> bin-c1548-landdelivery-cp-1/` | inherited-red | `/*/*/AgentTaskLandReceiptWatermarkTests/(C1121_AnyCommittedChangeReopensFullScan*)\|(C1121_UnchangedTranscriptSkipsOnlyReceiptSelect*)\|(C1121_UnknownEvidenceUsesExistingScan*)` | V-1,V-2,V-3 | Combined with CP-1-warmup and CP-1-channels, diagnostic: inherited red required | 25 | 5 | true |
| CP-1-warmup | baseline | `tests/Antiphon.Tests -> bin-3fa-red/` | inherited-red-warmup | `/*/*/SessionStateWarmupTests/Retention_*` | V-1,V-2,V-3 | diagnostic: inherited red required | 2 | 5 | true |
| CP-1-channels | baseline | `tests/Antiphon.Server.Channels.Tests -> bin-c1548-channels-cp-1/` | inherited-red-channels | `/*/*/ChannelInboundRecoveryTests/C768_BrokerReplayAfterPayloadPurgeKeepsNativeIdentity*` | V-1,V-2,V-3 | Run all selected channel cases. Apply the combined expectation in CP-1. | 2 | 5 | true |
| CP-2 | repair | `tests/Antiphon.Server.LandDelivery.Tests -> bin-c1548-landdelivery-cp-2/` | watermark | `/*/*/AgentTaskLandReceiptWatermarkTests/*` | V-1,V-2,V-3,R-1 | all listed, 0 failed | 36 | 5 | true |
| CP-3 | repair | `tests/Antiphon.Tests -> bin-3fa-final3/` | warmup | `/*/*/SessionStateWarmupTests/*` | V-1,R-2 | all listed, 0 failed | 16 | 2 | true |
| CP-4 | repair | `tests/Antiphon.Server.Channels.Tests -> bin-c1548-channels-cp-4/` | inbound-recovery | `/*/*/ChannelInboundRecoveryTests/*` | V-1,R-2 | all listed, 0 failed | 27 | 5 | true |
| CP-5 | repair | `tests/Antiphon.Server.Cards.Tests -> bin-cards-cp-5/` | card-correction | `/*/*/CardCorrectionIntegrationTests/*` | V-4,R-3 | all listed, 0 failed | 43 | 3 | true |

### Cost

One red-witness build/run, then one final shared build with four class rows.
Hard run deadlines: red 15m, final 20m; row cap 15m. Estimates include build
startup, not a claim of measured class cost. Record actual per-class durations.
The only additional builds are checkpoint-tool bootstrap and required RC compile;
both use the host build-slot gate. No repetitions after green.

## Mutation handoff

No new product behavior or deliberate mutants. No new PC IDs. All existing C1121
PCs remain pending for SourceLanding Mutation; ordinary green does not discharge
them. Mutation also owns missing-control discovery for these fixture repairs.

## Baseline correction

CP-1 completed with 36 watermark cases only: 32 passed, 4 inherited failures.
Its historical filter used unsupported full-path OR syntax; it did not select
warmup/inbound. Use retained diagnosis for those base witnesses (cost exception
in the brief). No baseline pass is claimed for those classes. Final rows select
one class each and inspect every fresh TRX identity. Evidence and exact RC picks:
`docs/investigations/2026-10-23-card-1548-1559-fixture-repair.md`.

First final attempt: CP-2 35/36 passed; master-only supported-Claude observation
was absent from its positive real-delivery fixture. CP-3 was waiting for a slot;
CP-4/CP-5 had not launched when the run was explicitly stopped before repair.
Repeat CP-2 and run CP-3..CP-5 together against the final pushed SHA, using fresh
bin-3fa-final3/ and a 20m total hard cap (row cap remains 15m). Preserve prior
red/incomplete outcomes; this is failure-driven qualification, not green repetition.

At e3e6298152c1ec8dc9da0f9ab23f3b281728c681 CP-2/CP-3/CP-5 passed in full;
CP-4 had 21 delivery failures (fresh TRX 41 cases). After the master-only positive
Claude composition repair, rerun ONLY CP-4 with fresh bin-3fa-final3/ and committed
expected source SHA. Hard total cap 8m; row cap remains 15m. No timeouts/assertions
inside any test change. Preserve the other three green rows at their actual SHA.
