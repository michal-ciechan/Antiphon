# CARD-2639 desktop disk alarm mutation candidate

Unbound. All ten controls await caller-commissioned SourceLanding Mutation.
Use the [repair plan](../plans/2026-12-20-card-2639-desktop-disk-floor-plan.md) and
`tests/Antiphon.Tests/Application/C2639DesktopDiskFloorTests.cs`. Each variant needs
its own red assertion, restoration and green result at the same exact method filter.
The recipient is isolated. A broker, fixture or build fault does not count.

| PC | Mutation | Filter | Must fail |
|---|---|---|---|
| PC-1 | In `ReadVolumes`, return `[]` for `RunnerPlatformWire.DesktopId`. | `/*/*/C2639DesktopDiskFloorTests/Desktop_drive_root_reads_both_C_paths_as_one_volume` | V-1 |
| PC-2 | Match a drive root by `StartsWith(letter)`, dropping the `:\` check. | `/*/*/C2639DesktopDiskFloorTests/Drive_root_match_is_letter_exact` | the `C:x` case |
| PC-3 | Drop the workspace guard from `DesktopDiskHoldFor`. | `/*/*/C2639DesktopDiskFloorTests/Desktop_shared_task_is_not_held` | V-5 |
| PC-4 | Remove the runner ID guard from `DesktopDiskHoldFor`. | `/*/*/C2639DesktopDiskFloorTests/Server2_task_ignores_the_desktop_floor` | V-6 |
| PC-5 | In `ReadVolumes` return each matching disk through `ReadingFor` instead of `MinBy`. | `/*/*/C2639DesktopDiskFloorTests/Desktop_alert_publishes_once_per_volume` | V-7 |
| PC-6 | For a drive-root hold, select the minimum over fresh `cache.LatestDisks(runnerId)` paths on the drive. | `/*/*/C2639DesktopDiskFloorTests/Desktop_worktree_task_holds_below_floor_and_releases_on_recovery` | V-4 missing one or both paths |
| PC-7 | Set `unreadable` only when a snapshot exists. | `/*/*/C2639DesktopDiskFloorTests/Failed_first_poll_warns_once_until_the_desktop_drive_is_readable` | V-8 |
| PC-8 | Apply the Critical percentage threshold to drive roots. | `/*/*/C2639DesktopDiskFloorTests/Drive_root_uses_absolute_floors_not_percent` | V-3 healthy observation |
| PC-9 | In `WorkspaceDiskAlertStore.CaptureAsync` clear `PendingAlertId` on a zero-threshold reading. | `/*/*/C2639DesktopDiskFloorTests/Desktop_critical_alert_reaches_the_recipient_after_routing_recovers` | V-10 pending ID |
| PC-10 | In `AlertDigestFlusher` append `-wrong` to `sink.ExternalId` when building the reply. | `/*/*/C2639DesktopDiskFloorTests/Desktop_critical_alert_reaches_the_recipient_after_routing_recovers` | V-10 rejected destination or actual received conversation |
