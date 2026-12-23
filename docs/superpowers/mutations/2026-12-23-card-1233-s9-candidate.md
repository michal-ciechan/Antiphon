# CARD-1233 S9 unbound Mutation candidate

Code and landing owner `78a429ca-0b3f-413e-9f85-a0b60d0ccdb5` on
`feat/card-task-78a429ca`, base `2a799bef58352d3980296b25bbca85f85482a80f`.
[W9 verification](../plans/2026-12-23-card-1233-s9-receipt-cleanup.md).
Restart none.

The ordinary red at `608d8fbee5980d0a7ba6f13a122dd602252d0832`, CP-9 run
`20261223-001503-c285`, failed both arguments on the inherited EOF watchdog.
The launcher reached actual child termination in LiveRoot and normal parent
exit in ExitedStderr. Both had a living grandchild after the intermediate
process or root exited. The control checks exit 37, stdout and stderr.

## Pending controls

For the surviving F5 caller, bind the Linux method
`/*/Antiphon.Tests.Checkpoints/CheckpointReceiptSafetyTests/C1233_FailurePaths*`
in `tests/Antiphon.Tests.Checkpoints`. Confirm both argument identities.
Consider restoring the old receipt launch with untimed drains, retaining
only direct tree kill, dropping the exit/drain deadline, or changing the exit
or stream mapping. Check for watchdog, survivor, timeout-result or control
assertion failures respectively. The stamp caller F4 was deleted.

[Inherited PC inventory](2026-10-20-card-1233-s8-candidate.md#inherited-pending-pc-inventory)
and [original controls](../plans/2026-10-12-card-1199-detect-report-plan.md)
remain unbound. PC-1 through PC-11 and every variant await discovery,
method-scoped red, restoration and green on the caller's bound snapshot.
Reconcile retired methods including the old stamp class (PC-5/6) and
routing class before binding. Record missing controls explicitly. This
receipt case cannot establish PC-11 coverage for other callers or prove
sensitivity to split exit and drain deadlines. S15 detection and native
Windows R-2 remain separate.
