# CARD-2755 carrier recovery after Review 88affe86

V-1 requires a published Merge matching the current owner tip, preserved on the fetched target. Every reviewed commit outside that target must have a matching patch there. The all-picked case follows the Outcome through a busy session to a correlated UserPrompt. V-2 names the request, owner, reason and missing commits in aged status.

R-1 keeps partial, unrelated, edited, merged and unreadable histories pending. R-2 covers a replacement or new attempt, census, monitoring, no lease or Git without a candidate, and the five-minute probe interval with immediate eligibility for a new carrier. R-3 keeps exactly 24 hours quiet. R-4 adds the Final policy, model and impact selections. R-5 runs the repository invariant selector separately. No mutation inventory was supplied.

Cases seed isolated database clones, use the existing queue and in-process Git answers, and advance the sweep clock directly. The changed cases launch no CLI children. Reuse each project build across the Final rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Server.LandDelivery.Tests` | sweep | `/*/*/(AgentTaskLandSweepTests*)\|(AgentTaskLandEnqueueTests*)\|(AgentTaskLandMonitoringTests*)\|(AgentTaskLandQueuedReceiptTests*)/*` | V-1, R-1, R-2 | All listed, including 21 carrier cases | 82 | 5 |
| CP-2 | S2 | `tests/Antiphon.Tests` | status | `/*/*/OperatorStatusTests/*` | V-2, R-3 | All listed | 14 | 5 |
| CP-3 | S2 | CP-2 | helper | `/*/*/(LandConflictResolverSpawnTests*)\|(LandReplacementApprovalTests*)/*` | R-4 | All listed | 13 | 4 |
| CP-4 | S2 | CP-2 | containment | `/*/*/AgentTaskReplyIntegrationTests/C2448*` | R-4 | All four helper cases | 4 | 4 |
| CP-5 | S2 | CP-1 | persistence | `/*/*/AgentTaskLandingPersistenceTests/*` | R-4 | All listed | 3 | 3 |
