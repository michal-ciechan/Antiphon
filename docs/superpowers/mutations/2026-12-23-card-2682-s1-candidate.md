# CARD-2682 S1 · Pending mirror release controls

Unbound candidate for [the S1 verification design](../plans/2026-12-23-card-2682-workspace-pool-bounds-and-release-plan.md#positive-controls).
Code and landing owner `beefc333-0121-489a-88ef-db502e80faa9`. Repair `67dcc23c-f70c-4b20-81a6-f89e47dd254d`.
Keep `Delegation:ReleaseWorkspaceSlotsWhileSyncPending` off until the B1 runner fix is live, then enable on a qualified cut and restart the server.

All 13 variants are pending, higher-tier-required (`binding-missing`). Bind after confirmed SourceLanding
under the [mechanical PC contract](../../mechanical-pc-contract.md). Each method runs once per phase with
zero skips. Require green, the single named assertion red, exact restoration and green. Bind the source
and assertion sites at the verified landing SHA. The ordinary red checkpoint exercised the old blanket
veto and path comparisons. It gives no Mutation credit.

For PC-1 through PC-8 use `tests/Antiphon.Tests` with `/*/*/C2682PendingSlotReleaseTests/<method>`.
Use Linux for the scratch transport in Receipt. PC-9 uses `tests/Antiphon.Server.Persistence.Tests`
with `/*/*/Phase9WorkspaceSlotReleaseStoreTests/Reads_owed_tasks_custody_and_the_warning_prefix_for_the_current_attempt`.

| Guard / variant | Production change to bind | Decisive observation |
|---|---|---|
| G-1 / PC-1.a | In WorkspaceSlotReleaseService.ReconcileAsync also skip PublishedPending. | PushedTip, first descendant send count 1 → 0 while the lease is busy. |
| G-1 / PC-1.b | Remove the `!_releaseWhilePending` veto in CustodyAsync. | PendingReleaseDefaultsOff, first pass releases 0 → 1 before Ready. |
| G-2 / PC-2.a | In CustodyAsync skip debts whose attempt differs from the task. | AllDebts, attempt 2 with an older Pending, sends 0 → 1. The older Held comparison still passes. |
| G-3 / PC-3.a | In SettlementSyncWorkspaceSnapshot.IsPublishedMirror admit observed Windows alongside Linux. | SeparateMirror, Windows sends 0 → 1. The test keeps Any, the slash path and distinct desktop. |
| G-3 / PC-3.b | Remove the outstanding stamp check in CanRelease. | SeparateMirror, stamped task with an otherwise qualifying live path, CanRelease false → true. |
| G-4 / PC-4.a | Remove the SessionHoldsSeatAsync veto from CustodyAsync. | Custody, sends for the running seat 0 → 1. Both operator checks still refuse Pending. |
| G-5 / PC-5.a | Add deferred to the outcomes accepted for stamping in ReconcileAsync. | Receipt, first deferred response, persisted path /work/worktrees/ws-02-d3 → null before replay. |
| G-6 / PC-6.a | In RemoteWorkspaceService.SyncSettledAsync also refuse Checkout when task and debt remote paths differ. | CheckoutReuse, live case still works, stamped case Ready → Held. |
| G-6 / PC-6.b | In MatchesPersisted reject a live path whenever a release stamp exists. | DrainRedirect, exact mirror after rebind, Ready → Held. |
| G-6 / PC-6.c | In MatchesPersisted remove live task versus debt path equality, keeping the blank-path veto. | DrainRedirectConflict, claims before Git 0 → 1. |
| G-7 / PC-7.a | Remove only the debt versus snapshot remote path comparison in MatchesPersisted. | RefOnlyReuse, snapshot suffix d4 against d3 on a released task, attempted claims 0 → 1. |
| G-8 / PC-8.a | In SettlementSyncRecoveryService.SaveAsync classify any task path change as drift even on release. | ReleaseDuringClaim, first Checkout release at synced, Ready → Held despite exact Git confirmation. |
| G-9 / PC-9.a | In WorkspaceSlotReleaseStore.ListOpenDebtsAsync filter to the current task attempt. | Phase9 store method, open attempts [1, 2] → [2]. Ready 3 remains excluded. |
