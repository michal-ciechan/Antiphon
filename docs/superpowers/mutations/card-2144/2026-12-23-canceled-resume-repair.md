# CARD-2144 canceled resume repair controls

Unbound candidate for caller-commissioned SourceLanding Mutation. Keep all 43
variant-a recipes in the [plan](../../plans/2026-12-23-card-2144-canceled-resume-workspace-release-plan.md#positive-controls).
The following additions each have one variant, a, and require binding after Code.
Run each method in isolation and inspect both arguments. The companion must stay
green unless both arguments are specified. Capture baseline, discriminating red,
exact restoration and restored green separately. All remain pending.

| PC | Change | Filter | Expected failure |
|---|---|---|---|
| PC-44 | In `ReleaseOneAsync` omit the pre-send refusal while retaining the audit guard. | `/*/*/AgentSessionLaunchFailureTests/C2144_RepairReleaseDuringPreflight` | False gets 200 instead of 409 from the operator route. |
| PC-45 | In `AuditAsync` drop the remote Starting exclusion while retaining EF tracking. | `/*/*/AgentSessionLaunchFailureTests/C2144_RepairReleaseDuringPreflight` | True sees Stopped at `preflight-audit`. |
| PC-46 | Remove the final tracking override from `RunnerSlotStore.FindSessionAsync`. | `/*/*/AgentSessionLaunchFailureTests/C2144_RepairReleaseDuringPreflight` | True sees Running at `ordinary-running-audit`. |
| PC-47 | Charge the held exception through the normal scheduler in `AgentSessionLaunchQueue.LaunchAsync`. | `/*/*/AgentSessionLaunchFailureTests/C2144_RepairDispatchAfterExpiry` | True loses the third candidate. False finds a retry schedule at `held-retries`. |
