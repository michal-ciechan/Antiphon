# CARD-2744 interrupted quarantine removal

## Verification design

A missing path proves nothing about custody. Manual Pushed and Removed need the original worktree. Linux automatic maintenance records its existing ownership, holder, clean index, publication, evidence and nested repository checks with the removal intent. Only successful descriptor-relative worktree deletion earns a separate receipt. An intent without that receipt stays open, including legacy intents and a crash before the receipt write.

CARD-2803 narrows the legacy-intent hold: a proof with no `worktreeRemoved` field (missing is not false) is accepted only on operator Pushed, only when the folder is absent, and only with the inventory, pointer, HEAD, reflog and branch checks against a fresh fetch unchanged. Explicit false stays refused on both routes, and the automatic route stays held for a missing field and for false.

Recovery requires the original parent and directory identities. Git can rewrite logs/HEAD and change the timestamps of logs and the registration root while taking transient locks. Check the surviving history against fresh origin refs. The owner stamp, index, pointers and every other file keep their identities and write stamps. Journal registration deletion before its first unlink so a crash can leave a subset. Only close after removing the registration. Outside writers during an admitted deletion are unsupported.

- V-1 covers the Git rewrite, transient lock, restart at each boundary, partial removal, retained sibling and branch reuse.
- V-2 exercises manual refusal through the pool and the real phone-home route.
- R-1 keeps a replacement, legacy intent, changed stamp, staged data, nested repository and unpublished tip or reflog open.
- R-2 covers the slot budgets and regenerated test impact index. Run the additional Final impact and guard selections separately. Isolate the three Review timeout methods.
- Mutation candidates are PC-1 (omit the completion gate), PC-2 (ignore directory identity), PC-3 (ignore the index or owner stamp), PC-4 (omit branch tip, branch log or registration log), PC-5 (close without registration deletion) and PC-6 (restore missing-directory manual release). Use the matching C2744 or C2126 method independently.

## Performance budget

Use the shared scratch Git template, private copies, in-process file setup, the assembly process limiter and fake slot clock. Real Git exercises linked registrations, history and locks. Reuse the route host within its existing case. The Linux red run e76d84219d measured 24.7 seconds for 19 runner results, 44.8 seconds for the route and 66.2 seconds for the index including startup. Retain existing timeouts including the 60-second Git floor. Estimates are provisional through the next five qualification samples under CARD-1722 and CARD-1404. Keep slot wait, build, test, teardown and TRX under the checkpoint run. Unknown phases remain unattributed. Separate the remaining impact groups given Review 8c66fbb5's 39-minute combined run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | green | `tests/Antiphon.SessionRunner.Tests -> bin-c2744-runner/` | custody | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C2541QuarantineAutoReleaseTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed | 158 | 4 | true |
| CP-2 | green | CP-1 | runner-invariants | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 95 | 1 | true |
| CP-3 | green | `tests/Antiphon.Tests -> bin-c2744-server/` | route | `/*/*/C1960QuarantineReleaseRouteTests/*` | V-2 | all listed, 0 failed | 1 | 5 | true |
| CP-4 | green | CP-3 | review-timeouts | `/*/*/(C2440WorkspacePoolVisibilityTests*)\|(C2682PendingSlotReleaseTests*)/(Attention_tracks_each_current_breach*)\|(DrainRedirect*)` | R-2 | 3 passed | 3 | 2 | true |
| CP-5 | green | CP-3 | server-invariants | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 362 | 4 | true |
