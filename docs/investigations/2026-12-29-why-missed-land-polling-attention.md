# Why the land polling test still expected a Warning

The Windows release check `task-cut29g-7b23b992d427` failed both
`C467_V32_StatusPollingCannotDischargeUnreceivedOutcome` cases at
`7b23b992d42791d411a4929743619b454eb394c3`. The busy case compared the
notification ID with the Warning. The attempted case expected its queued
headline. Both checks described the previous attention list.

## Introducing commit/card

[CARD-2833, slice 7](2026-12-28-attention-list.md#3-when-each-kind-may-end)
changed the list in `293164741b198e05a6e619dc5eb158ae9e7d6c8a`.
The rule for Land aged says it ends when “its land request is no longer pending”.
`AttentionStore.ListUnconfirmedLandNotesAsync` excludes those Aged notices
before grouping by task, except for a pending delivery with an attempt.
In V32 the request is complete and neither escalation has an attempt. The
Outcome still lacks a caller receipt, so it alone supplies the ID and headline.
The monitor still records a Warning and an Error in the database.

A Linux replay used an isolated PostgreSQL database and `AttentionService.GetAsync`
with a completed request, an Outcome aged 901 seconds and Aged notices aged
600 and zero seconds. The busy caller had a pending Outcome and an enqueued
Warning. The other caller had a Sent Outcome with one attempt and no queued
escalations. Each read returned one Error receipt with the Outcome ID.
The original V32 assertions failed on the same ID and headline as on Windows.
This replay covers the projection. The full queue and caller path requires Windows.

## Approving reviews

All three CARD-2833 part 2 reports recorded findings. The final reviewer
fixed the outstanding late-report finding and published the change.

- `7fe7edaf`, round 1, Full, ran [CP-1 through CP-10](2026-12-28-attention-settlement-verification.md#checkpoints)
  (614 cases, with a separate investigation of an intermittent phone-home failure).
- `5cf4b55c`, round 2, Full, ran CP-1 through CP-12 (629 cases), adding
  the scale probe and `CallerWakeTests`.
- `43241c4c`, round 3, Interim, published `afd3cf8714e027414a0cee67a34eb0dd0e182dda`
  after 222 cases across `AttentionServiceTests`, `AttentionSettlementTests`,
  `TranscriptWorkingStateQueryTests`, `BlockedSeatEscalationNotifierTests`,
  `AttentionLandReadTests`, `C2441UnboundReviewAttentionTests` and the small
  data case of `AttentionScaleProbeTests`.

## Outside the selection

`AttentionSettlementTests` already checked that an ended request loses its
Aged note and keeps the Outcome. The separate Windows OptIn class in
`tests/Antiphon.E2E/AgentTaskLandDeliveryE2ETests.cs` still asserted the
old display. Its fixture requires ConPTY and native FakeGrok. The
`e2e-land-delivery` impact rule covered the monitor and delivery worker,
but omitted the query that chooses which receipts reach the list.
`C488_ApprovalPollingCannotConfirm` runs V32 with the busy caller.

## Cheapest pre-land check

`server/Infrastructure/Data/AttentionStore.Feed.cs` and
`server/Application/Services/AttentionService.cs` → Windows
`/*/*/AgentTaskLandDeliveryE2ETests/C467_V32_StatusPollingCannotDischargeUnreceivedOutcome`
(two cases). Add the C488 wrapper for release proof.

## Exemption

None. The [earlier V32 failure](2026-11-09-why-missed-e2e-land-delivery.md)
concerned the notification scan clock. The current failure concerns which
receipts remain eligible for display.
