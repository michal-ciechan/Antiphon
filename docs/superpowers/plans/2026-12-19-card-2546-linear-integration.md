# CARD-2546 linear integration onto master (task 06c2999f)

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

Land-quicker scope: the CARD-2546 classes and the CARD-2440(c) classes that cover the resolved files.
Every CARD-2546 and CARD-2440 PC remains pending for SourceLanding Mutation.

### Checkpoints

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-19-card-2546-linear-integration.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)"
```

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | I1 | tests/Antiphon.SessionRunner.Tests -> bin-c2546i-runner/ | runner | `/*/Antiphon.SessionRunner.Tests/C2546WorkspaceSlotRecoveryTests/*` | CARD-2546 runner recovery, shared ledger and dispatcher pool construction | 10 passed, 0 failed or skipped | 10 | 5 | true |
| CP-2 | I1 | tests/Antiphon.Tests -> bin-c2546i-server/ | server | `/*/Antiphon.Tests.Application/(C2546WorkspaceSlotObservationTests*)\|(C2440WorkspacePoolVisibilityTests*)/*` | CARD-2546 observation (kind 69) and CARD-2440 pool visibility (kind 68), shared heartbeat and directory | 11 passed, 0 failed or skipped | 11 | 30 | true |
| CP-3 | I1 | n/a | client | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/attention src/features/attention/attentionVisuals.test.ts` | Both kinds in the client union, the visuals and the test | gates clean, all passed | n/a | 3 | true |
