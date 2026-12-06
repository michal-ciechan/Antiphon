# CARD-2119 sustained iowait mutation candidate

All controls are pending SourceLanding Mutation. Use the exact method filter
for each variant and capture red, restore and green on the commissioned SHA.
The assertions live in `tests/Antiphon.Tests/Application/HostIoWaitAttentionTests.cs`.

`HostIoWaitAttentionState`, `AttentionService` and `AttentionService.Alarms.cs`
are in `server/Application/Services/`. `HostLoadIngestService` is in
`server/Infrastructure/HostLoad/`.

| ID | Compiling defect | Exact tree filter | Expected assertion |
|---|---|---|---|
| PC-1 | `HostState.AdvanceRaise`: admit exactly 25%. | `/*/*/HostIoWaitAttentionTests/Single_spike_and_exact_threshold_do_not_raise` | Exact-threshold feed is empty. |
| PC-2 | `HostState.AdvanceStreak`: omit the elapsed floor for raise. | `/*/*/HostIoWaitAttentionTests/Single_spike_and_exact_threshold_do_not_raise` | Feed is empty after 61 four-second observations. |
| PC-3 | `HostState.AdvanceStreak`: omit the count floor for raise. | `/*/*/HostIoWaitAttentionTests/Single_spike_and_exact_threshold_do_not_raise` | Feed is empty after 31 observations over 300 seconds. |
| PC-4 | `HostLoadIngestService.IngestAsync`: bypass `TracksHost` for otherwise eligible hosts. | `/*/*/HostIoWaitAttentionTests/Two_physical_hosts_qualify_independently` | Feed is empty before either enabled host qualifies. |
| PC-5 | `IngestAsync`: when `Binding` returns null, stage an Attention-only candidate from the reported host key. In `PublishIoWait` treat it as authoritative without a current binding. Leave stored rows unchanged. | `/*/*/HostIoWaitAttentionTests/Two_physical_hosts_qualify_independently` | The unbound temp collector leaves the feed empty. |
| PC-6 | `IsCurrentIoWaitPrimary`: count only current bindings from the incoming epoch. | `/*/*/HostIoWaitAttentionTests/Two_physical_hosts_qualify_independently` | The cross-epoch ambiguous host leaves the feed empty. |
| PC-7 | `IngestAsync`: admit an otherwise eligible sample whose metric scope is unknown. | `/*/*/HostIoWaitAttentionTests/Two_physical_hosts_qualify_independently` | The non-host stream leaves the feed empty. |
| PC-8 | `ObserveCommitted`: give every accepted host the same `HostState`. | `/*/*/HostIoWaitAttentionTests/Two_physical_hosts_qualify_independently` | The staggered hosts qualify independently and have distinct anchors. |
| PC-9 | `IngestAsync`: move `PublishIoWait` before `CommitAsync`. | `/*/*/HostIoWaitAttentionTests/Failed_commit_and_replayed_samples_do_not_advance_the_window` | Feed is empty after the refused commit. |
| PC-10 | `IngestAsync`: route the matching committed replay duplicate to the Attention-only path without changing the receipt. In `HostState.Observe` credit a duplicate of the frontier point toward the high count while leaving the frontier intact. | `/*/*/HostIoWaitAttentionTests/Failed_commit_and_replayed_samples_do_not_advance_the_window` | Feed is empty with only 60 distinct observations spanning over 300 seconds. |
| PC-11 | `IsFresh`: admit stale observations. Keep the independent future guard. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | The stale backlog leaves the feed empty. |
| PC-12 | `HostState.Observe`: admit timestamps later than the handoff time. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | The future 61st reading leaves the feed empty. |
| PC-13 | `HostState.Observe`: remove the upper range bound and retain the finite and null checks. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | The 101% 61st reading leaves the feed empty. |
| PC-14 | `HostState.Observe`: omit the consecutive-sequence check. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | A missing sequence with ten seconds of spacing leaves the feed empty. |
| PC-15 | A: `HostState.Observe`, accept an 11-second gap. B: `HostState.Observe`, reject only strictly earlier timestamps. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | A: feed is empty after an 11-second gap. B: feed is empty after the 61st identity with a tied timestamp. |
| PC-16 | `HostState.Observe`: when only boot changes, treat streams as the same and bypass the sequence reset for that first point. Keep same-boot sequence gaps guarded. | `/*/*/HostIoWaitAttentionTests/Runner_restart_resets_streaks_and_retains_active_identity` | The feed is empty before the new boot completes a full window. |
| PC-17 | `ObserveCommitted`: remove the process-start cutoff and keep freshness. | `/*/*/HostIoWaitAttentionTests/Server_restart_requires_new_evidence_without_replaying_an_episode` | A fresh-at-ingest pre-start point cannot qualify the restarted server one sample early. |
| PC-18 | A: `AdvanceRecovery`, exclude 15%. B: `AdvanceStreak`, omit the recovery elapsed floor. C: `AdvanceStreak`, omit the recovery count floor. | `/*/*/HostIoWaitAttentionTests/Sustained_recovery_clears_and_next_episode_has_new_identity` | A: 13 readings at 15% clear. B: 13 low readings over 48 seconds keep the row. C: seven low readings over 60 seconds keep the row. |
| PC-19 | `AdvanceRecovery`: retain the incomplete streak when a reading is in the dead band. | `/*/*/HostIoWaitAttentionTests/Sustained_recovery_clears_and_next_episode_has_new_identity` | The row stays open after the dead band and the next 12 low readings. |
| PC-20 | `Snapshot`: filter out open episodes with an expired last valid reading. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | The open same-key item shows unknown at 31 seconds. |
| PC-21 | `HostState.ObserveUnknown`: preserve the incomplete streak while marking the reading unknown. | `/*/*/HostIoWaitAttentionTests/Missing_stale_and_invalid_samples_never_raise_or_clear` | The same key remains after the post-null 12-low prefix. |
| PC-22 | `HostState.Observe`: overwrite the open episode's `Anchor` with every further valid high observation. | `/*/*/HostIoWaitAttentionTests/Sustained_40_percent_raises_one_attention_item` | Six higher readings keep the key and since-time. |
| PC-23 | `HostIoWaitAttentionState._hosts`: retain the dictionary across provider recreation with a temporary weak table keyed by the fixture's reused `TimeProvider`. Keep the new instance's time cutoff. | `/*/*/HostIoWaitAttentionTests/Server_restart_requires_new_evidence_without_replaying_an_episode` | The replacement provider's feed is empty after replay. |
| PC-24 | A: `AttentionService.GetAsync`, omit `BuildHostIoWaitItems`. B: `BuildHostIoWaitItems`, substitute a different kind. C: `BuildHostIoWaitItems`, use Error. D: `BuildHostIoWaitItems`, drop since-time from the high headline. | `/*/*/HostIoWaitAttentionTests/Sustained_40_percent_raises_one_attention_item` | A/B: exactly one HostIoWaitSustained row and census count. C: Warning and Error floor. D: the high headline includes anchor time. |
