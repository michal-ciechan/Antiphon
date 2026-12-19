# CARD-2546 linear integration onto master (task 06c2999f, re-cut by task 08b48ac5)

## Re-cut onto current master (task 08b48ac5, Review 380320d8 D-1)

The 06c2999f carrier (tip `6295db964968bdc9e373861083887dfe6c5b12ae`, base `966132a84`) was replayed
with `git cherry-pick -x`, all 20 commits in order with no merge commit, onto `origin/master` at
`edb64a8746f87bf4c96eadbc4d7a01f70ef9cc9c`. Since 966132a84, master has gained CARD-2441 (be37c31ae0,
`ReviewEvidenceUnbound = 69`) and CARD-2616 S1 to S3. Every pick applied without a stop. After the 20
picks the tree equals `git merge-tree --write-tree origin/master 6295db964` (tree `da2d3e9e6c`)
byte for byte. CARD-2616 S2's settled-holder warning in `RunnerWorkspaceSlotPool` auto-merged and is
still on the custody/linger path.

That union carries a silent duplicate: `ReviewEvidenceUnbound = 69` and `WorkspaceSlotTransitionStuck = 69`.
The enum is append-only and master published 69 first, so CARD-2546 takes the next free value, **70**.
The renumber touches the enum, the C2546 observation test pin and the kind text in the CARD-2546 plan.
The client and the wire use the kind name, and no migration or persisted value stores the number.
`AttentionKindWireTests.Every_attention_kind_has_a_distinct_wire_value` (on master since 77982163b6) is the
general distinct-value guard. A new pin, `Workspace_slot_transition_stuck_takes_next_free_value_70_and_json_name`,
holds 68/69/70. Both tests were shown red at d917113095 before the renumber
(`duplicate-attention-kind-value: ReviewEvidenceUnbound, WorkspaceSlotTransitionStuck`).

The sections below record the original 06c2999f integration onto 966132a84. Where they say kind 69,
read 70.

## Original integration onto 966132a84

Source: task 96d08c87 tip `4a59500e7b366b6a22a9817eeb55fb38e3cbafef` (landing owner
adb99b46-28f5-486f-99be-9aa664668a2f). Merge-base with master `741088d6f7abb93be98787440510adb18d621d4d`.
Target base: `origin/master` at `966132a84ff34184204341f190113b7a6034764e`.

The branch replays all 18 CARD-2546 commits with `git cherry-pick -x`, in order, with no merge
commit. Only two picks stopped:

- `77d20f7a71` (client test): `attentionVisuals.test.ts`.
- `2e08bbc6f2` (overdue-transition surfacing): eight files listed below.

The other 16 applied cleanly, including `RunnerWorkspaceSlotPool.cs`, `PhoneHomeRunnerDirectory.cs`,
`AttentionService*.cs`, `ISessionRunnerDirectory.cs` and `PhoneHomeContracts.cs`, all of which both
sides touched.

## Tree equivalence

Reference union: `git merge-tree --write-tree origin/master 4a59500e7b` (tree
`52b7b6a15b7501f1a57d4a3a5a9ce8574d2e9008`) reports the same nine conflicted files. In every other
path the integration tree is byte-identical to that union (`git diff 52b7b6a15b HEAD` lists only
the nine files below plus this note, the CARD-2546 plan and the CARD-2546 observation test).

| File | Difference from the straight union | Why |
|---|---|---|
| `client/src/api/attention.ts` | Both kind literals: `WorkspaceSlotPoolDegraded`, then `WorkspaceSlotTransitionStuck` | Both sides appended one kind at the same position. Master's kind comes first. |
| `client/src/features/attention/attentionVisuals.ts` | Both visual entries, master first | Same append collision. `Record<AttentionKind, …>` needs both keys. |
| `client/src/features/attention/attentionVisuals.test.ts` | Both `C2440` and `C2546` cases | The two new cases sat in the same position. The `visualOf` import exists once. |
| `server/Application/Dtos/AttentionDtos.cs` | `WorkspaceSlotPoolDegraded = 68` (master), `WorkspaceSlotTransitionStuck = 69` | **This changes a value.** Both sides took 68. The enum is append-only and master published 68 first, so CARD-2546 takes 69. |
| `tests/Antiphon.Tests/Application/C2546WorkspaceSlotObservationTests.cs` | `((int)row.Kind).ShouldBe(69)` instead of 68 | Follows from the renumbering. `C2440WorkspacePoolVisibilityTests` still pins 68. |
| `docs/superpowers/plans/2026-12-18-card-2546-plan.md` | Kind number text in D-section and R-6 | Same renumbering. No other plan edits. |
| `docs/ops-http.md` | Master's `workspaceSlotPool` paragraphs, then the CARD-2546 `workspaceSlotTransitions` bullets | The two describe independent observations under the same heading. |
| `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs` | Both volatile fields, and both heartbeat assignments (`_workspaceSlotPool`, `_workspaceSlotTransitions`) | Independent heartbeat fields. Both sides read only from the current connection: master gates the pool sample with `IsCurrent(live)`, and CARD-2546 gates transitions through `CurrentTransitions` with `IsCurrent(live)` plus lease and socket checks. |
| `src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs` | The heartbeat sets `WorkspaceSlotPool` (master) and `WorkspaceSlotTransitions` (CARD-2546) | Independent fields. |
| `src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs` | The pool is built with master's `ledger: _slotLedger`, then CARD-2546 sets `pool.RunnerId` | The pool shares one ledger, so CARD-2546's `SeedTransitions` and journaled writes go through the instance whose `Write` refreshes master's `LastCommittedSummary`. A second ledger instance would leave the pool count stale after CARD-2546 transitions. |
| `src/Antiphon.SessionRunner/RunnerWorkspaceSlotLedger.cs` | `internal LoadIfPresent()` with the CARD-2546 comment | Both sides renamed `LoadDirect` to `LoadIfPresent`. Master kept it private; CARD-2546 needs it internal for `SeedTransitions`. The body is identical on both sides. |

No intents collided, so no fail-closed choice was needed. The CARD-2546 recovery semantics are
unchanged from `4a59500e7`: preserved stuck history, release bound to the successful preparation,
durable creation intent, stale-generation refusal and custody retention. The CARD-2440 epoch gating
and visibility are unchanged from master.

Known shared-ledger note (master behaviour, not changed here): `RunnerWorkspaceSlotPool.Dispose`
disposes the ledger that the dispatcher now shares.

## Verification

Land-quicker scope: the CARD-2546 classes and the CARD-2440(c) classes that cover the resolved files. The re-cut adds
CARD-2441's attention class, the AttentionKind wire/distinct guard and CARD-2616's settled-holder class, whose file
(`RunnerWorkspaceSlotPool.cs`) auto-merged. Every CARD-2546, CARD-2440, CARD-2441 and CARD-2616 PC remains pending for
SourceLanding Mutation.

### Checkpoints

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-19-card-2546-linear-integration.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)"
```

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | I1 | tests/Antiphon.SessionRunner.Tests -> bin-c2546i-runner/ | runner | `/*/Antiphon.SessionRunner.Tests/(C2546WorkspaceSlotRecoveryTests*)\|(C2616SettledSlotHolderTests*)/*` | CARD-2546 runner recovery, shared ledger and dispatcher pool construction; CARD-2616 settled-holder warnings in the auto-merged pool | 12 passed, 0 failed or skipped | 12 | 6 | true |
| CP-2 | I1 | tests/Antiphon.Tests -> bin-c2546i-server/ | server | `/*/Antiphon.Tests.Application/(C2546WorkspaceSlotObservationTests*)\|(C2440WorkspacePoolVisibilityTests*)\|(C2441UnboundReviewAttentionTests*)/*` | CARD-2546 observation (kind 70), CARD-2440 pool visibility (kind 68) and CARD-2441 unbound Review attention (kind 69), shared heartbeat, directory and attention feed | 13 passed, 0 failed or skipped | 13 | 30 | true |
| CP-3 | I1 | n/a | client | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/attention src/features/attention/attentionVisuals.test.ts` | Both kinds in the client union, the visuals and the test | gates clean, all passed | n/a | 3 | true |
| CP-4 | I1 | tests/Antiphon.Server.Core.Tests -> bin-c2546i-core/ | core | `/*/Antiphon.Tests.Application/AttentionKindWireTests/*` | Every AttentionKind value distinct; WorkspaceSlotTransitionStuck = 70 after 68 and 69 | 7 passed, 0 failed or skipped | 7 | 4 | true |
