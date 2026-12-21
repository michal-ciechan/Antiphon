# CARD-2574 · Reduce GitHub reads during review thread sync

Base `d58803e5eeb364c5046cbbd5c73cc31651e95d77` has [call reporting](2026-12-17-card-2574-code-host-report.md), conditional GETs and per-PR comment listing (#321). The repository poll still discovers commands across PRs. Leave it and acknowledgement recovery alone.

## Slice and invariant

Cut redundant reads in the conversation part of `ReviewService.SyncThreadsAsync`. Only Antiphon's own findings can receive PR conversation replies. With none, omit the PR author read and both paged listings. Otherwise start comments at the earliest eligible finding. Keep replay for edits, late answers and failed passes. A last-success timestamp alone could lose replies. Preserve GraphQL, external thread import, posting identity, dispute settlement and the sync result.

Read the PR author after both listings succeed when a non-bot source lacks independent trust by association or the policy can settle an author's dispute (`accept` or `hold`). One live lookup covers the batch. A failed lookup leaves only association-based trust. Never infer authority from the stored subject or a previous pass. Keep the reply eligibility and trust rules with `ReviewConversationReplies`. No new cache, decision about 404 retention, change to approval or merge checks, database migration, OS-specific behavior or refresh budget.

## Verification design

- V-1 · `ReviewConversationReplySyncTests.C2574_no_own_findings*` counts real adapter sends across an empty and then external-only run. Check successful thread import and repeat sync without duplication.
- V-2 · `C2574_mixed_findings*` checks the per-PR path with an older external and two own findings. GitHub filters by update time strictly after `since`. Overlap one second at the oldest own finding, clamped at the minimum timestamp. Persist a same-second reply, exclude an older edited comment and the posting identity with either NONE or MEMBER association, and omit the author lookup.
- V-3 · `C2574_author_only_replies*` checks untrusted associations in each source separately, a different stored login, a later 403 with both previous and stored logins and a review listing failure. Inspect the persisted replies and exact send sequence.
- V-4 · `C2574_author_settlement*` checks the stored author and opener against the live author, a 403, a 503 and confirmed mixed-case and exact logins. A collaborator's dispute persists in every case. Check the persisted status and bot settlement for both author modes and the ordinary gate path.
  Round 2 repair (Review cec0ee7f) covers a collaborator comment before an author review (B2a) and a review one second after sync starts, alone or with multiple disputes (B2b). Retain every reply and exactly one author decision with no escalation, including after reload and replay.
  Review 040d8daf (B4) covers a late collaborator review with a mismatched live author or a denied lookup. Escalation must cover the latest dispute. After reload and replay, retain one dispute, one pending escalation reply, the same event IDs and one gate for the finding.
- V-5 · `C2574_author_settlement_respects_an_intervening_member_deferral` covers B3 (Review 83ea69d5). Apply replies in timestamp order across both listings. A collaborator disputes F4, a member defers to TICKET-12 and the verified author disputes it by design. Check both author modes and both placements of the deferral (comment or submitted review). Persist all three events, Defer/FixLater, Deferred status, no author marker or gate, and identical event IDs on replay.
- R-1 · Retain the class's posting-login, author, thread and listing failure cases. Inspect eligibility against binding, reply times, cancellation, thread effects, dispute settlement and scope of all remaining repository reads.
- R-2 · Run mandated Final policy, mechanical, platform and changed-glob guards. Inspect the final diff and fresh TRX, OS inventory, evidence-diff and merge tree.

## Performance budget

Use the existing shared Integration fixture, isolated PR numbers and the real adapter on in-process HTTP responses. No external GitHub, child launches in the new cases, sleeps or timeout changes. Expect seconds per case plus shared test server and database startup. Provisional build estimates use the previous slice's 503 s build and earlier 784 s p90. Allow 14 minutes for each server row including fixture time, 3 for batched guards sharing that build and 2 for the separate cleanup guard. Expected runs under 15 minutes for each pre-fix run and 20 minutes for green before queueing. Keep the runner's finite execution and admission limits. No measured p95. Collect both runs for CARD-2574 under `.antiphon/checkpoints/` with membership, slot, phase and test timings. Unmeasured nested phases remain unknown.

## Pending for SourceLanding Mutation

- PC-1 (V-1) restore unconditional conversation reads, skip thread import, or skip subsequent external-only sync.
- PC-2 (V-2) include external findings in the lower bound, use the latest finding, omit the overlap, ignore creation time, use the repo listing, always read the author, drop either listing, or ingest the posting identity.
- PC-3 (V-3) omit the review or comment author check, use the stored author, reuse previous trust on denial, drop independently trusted replies on denial, fetch the author before a failed listing, or ingest a partial batch.
- PC-4 (V-4) skip the policy lookup on trusted batches, let association alone settle, substitute the stored author or opener on mismatch or failure, drop the dispute on failure, or omit confirmed accept or hold.
  Also let the first collaborator suppress the author, settle each author reply separately, or let the hold predate the last dispute in the batch.
  For B4, let ordinary escalation predate a late dispute on author mismatch or denial.
- PC-5 (V-5) apply the later author decision to the first dispute, process comments before earlier reviews, or let an author dispute reopen a Deferred finding.

### Checkpoints

Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2574-reply-reads.md --after S1 --expected-source-sha <committed SHA>` before implementation. S2 isolates V-3 with the 403 scripted on the second PR read of the same sync. Use S3 at the implementation SHA.

The S1 run at `1b045f6093868d8f6d7f1c5e569424f1975d6f39` confirmed the two excess-read assertions. Its V-3 denial could hit the first PR read and gets no credit. CP-5 replaces that method's red proof. CP-2 reruns the entire class.

Round 1 repair (Review e0768c56) runs CP-6 then CP-7 for B1 and CP-8 for B2 before its fix. Rerun CP-2 through CP-4 at the repair tip, including the strengthened V-2 and V-3 negatives. CP-2 originally covered five tests and now includes five V-4 cases.

For round 2 repair, run CP-9 after both test commits (S7), then CP-2 through CP-4 and CP-10 (S3) after the fix. CP-2 adds four cases to the previous ten. CP-10 covers the four review classes selected by `impacted-classes` for the shared reply effects and dispute code. Budget six additional minutes provisionally for the smaller review project build and in-process checks.

New subject at `d63d4f6adf6ab0a217c0a1af41d6680ddac06d54` after replaying the unlanded chain. Run CP-11 (S8) before the chronological repair and CP-2 through CP-4 and CP-10 (S3) after it. CP-2 includes the four CP-11 variants. Reuse the class fixture and in-process decision model within the same provisional server budget.

For B4 at `e2a3b6e72b625f83817d77850af9d6c11e72f8ae`, run CP-12 (S9) before the fix and CP-2 through CP-4 and CP-10 (S3) after it. CP-2 adds two variants to the previous 18 with the same shared fixture and no additional process starts.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-replies-red3/` | red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/*` | V-1, V-2, V-3, R-1 | 2 passed, 3 excess read failures | 5 | 14 | false |
| CP-5 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-replies-auth/` | author-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_author_only_replies_require_a_live_read_after_both_listings_and_fail_closed` | V-3 | 1 request sequence failure | 1 | 14 | false |
| CP-2 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-replies-green-rw-cp-2/` | green | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 20 passed | 20 | 14 | false |
| CP-3 | S3 | tests/Antiphon.Tests -> bin-c2574-replies-green/ | guards | `/*/*/(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-2 | 86 passed | 86 | 3 | false |
| CP-4 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c2574-replies-cleanup/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 passed | 1 | 2 | false |
| CP-6 | S4 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-bound-red/` | boundary-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_mixed_findings_list_from_the_oldest_own_finding_and_trusted_replies_need_no_author_read` | V-2 | 1 missing boundary reply failure | 1 | 14 | false |
| CP-7 | S5 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-bound-green/` | boundary-green | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_mixed_findings_list_from_the_oldest_own_finding_and_trusted_replies_need_no_author_read` | V-2 | 1 passed | 1 | 14 | false |
| CP-8 | S6 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-settle-red/` | settlement-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_author_settlement_requires_live_proof_even_for_collaborators` | V-4 | 5 stored identity failures | 5 | 14 | false |
| CP-9 | S7 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-batch-red/` | batch-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/(C2574_author_settlement_survives_an_earlier_collaborator_dispute*)|(C2574_author_settlement_holds_once_when_a_review_arrives_during_sync*)` | V-4 | 2 missed decisions and 2 duplicate settlements | 4 | 14 | false |
| CP-10 | S3 | `tests/Antiphon.Server.Review.Tests -> bin-c2574-batch-review/` | review | `/*/*/(ReviewConversationRepliesTests*)\|(ReviewDisputesTests*)\|(ReviewFixVerifierTests*)\|(ReviewReplyDeferralTests*)/*` | R-1, R-2 | 76 passed | 76 | 6 | false |
| CP-11 | S8 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-order-red/` | order-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_author_settlement_respects_an_intervening_member_deferral` | V-5 | 2 premature accepts and 2 contradictory holds | 4 | 14 | false |
| CP-12 | S9 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-escalation-red/` | escalation-red | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/C2574_author_settlement_escalates_once_when_a_late_collaborator_is_unverified` | V-4 | 2 duplicate pending replies on replay | 2 | 14 | false |
