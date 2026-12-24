# CARD-0513: land outcome receipt "loops" instead of confirming

Date: 2026-12-24. Investigate task 3a44485a, code at master `b1b0d2d947`. Evidence comes from
`GET /api/agent-tasks/{604d1c73,1e81672c}` (`events[]` and `landRequest.notifications[]`) and from
`GET /api/sessions/b474fa57-5d88-4dd3-9e24-6d764e7478d0/transcript?since=0`, the destination
orchestrator session. No production code was changed, nothing was restarted and nothing was written.

## Verdict

**Already satisfied. Close as superseded by CARD-0747, together with CARD-0641, CARD-1157 and CARD-1769.
The trigger was the CARD-0511 outage.**

- **No loop.** Each LandAged notice is a one-shot threshold. A pending request gets at most one Warning
  and one Error (`AgentTaskLandMonitorService.cs:41-44`, guarded by `WarningAt`/`ErrorAt`). An Outcome
  note gets at most one Warning and one Error receipt notice (`:65-68`). After that, the store stops
  listing it (`AgentTaskLandMonitorStore.cs:25-27`, `ErrorAt == null`). Every notice the card lists is
  one of those threshold notices.
- **The receipts never confirmed because the destination could not take input.** It was not a fault in
  the receipt handshake. Orchestrator `b474fa57` was in a restart loop from about 15:04 to 15:55Z
  (CARD-0511: runner/server `sessionGenerationV1` desync). After that it sat in one tool call from
  16:03 to 16:31 with WhenIdle rows queued behind it. It was relaunched at 16:31 and then stopped. Notes
  typed outside those windows confirmed in about 10 s.
- **The open notes now have an end state.** Every note in both cases is `LegacyUnverified`,
  `receipt_expired_aged`. That is the CARD-0747 expiry (`Supervision:DeliveryVerification:LandNoteReceiptExpiryDays`,
  default 7, `SupervisionSettings.cs:391`; on master via `11eaf3c51`).

## Reconstruction

The card's "land &lt;id&gt;" values are notification ids. All notes go to destination `b474fa57`.

### Case 1: task 604d1c73, request b3aec27a

| Note | Kind | Created (Z) | Final state | What it is |
|---|---|---|---|---|
| d083cddf | Held | 15:01:39 | Confirmed 15:01:53 | Typed before the outage (transcript seq 451) |
| 90b541f6 | Aged | 15:06:42 | LegacyUnverified | Request Warning: Held, `repository_or_source_writer`, holder `a1011c9f` |
| 263885c5 | Aged | 15:16:40 | LegacyUnverified | Request Error: same request, same hold |
| abe717a8 | Outcome | 15:25:46 | LegacyUnverified | LandedWithResidue, remote `8ccdb1c9` |
| f1641bef | Aged | 15:30:50 | LegacyUnverified | Receipt Warning for abe717: `DestinationUnavailable`, `destination_failed` |
| 673324ed | Aged | 15:40:48 | **Confirmed 16:01:59** | Receipt Error for abe717, typed at transcript seq 472 after recovery |

Later, the same request's CleanupRetry produced Outcome `c349a6d2` (17:52) and its own Warning/Error
pair, `destination_stopped`.

### Case 2: task 1e81672c, request 18ab6f03

| Note | Kind | Created (Z) | Final state | What it is |
|---|---|---|---|---|
| f7351155 | Outcome | 16:06:04 | LegacyUnverified | LandedWithResidue, remote `70b5a188`, queue row `6f7fdecd` |
| 5c37e714 | Aged | 16:11:06 | LegacyUnverified | Receipt Warning, `AwaitingReceipt` |
| ca321fdb | Aged | 16:21:09 | LegacyUnverified | Receipt Error, `AwaitingReceipt` |

None of these appears as a prompt in the transcript. From seq 490 (16:03:08 ToolCall) to seq 494
(16:31:53 SessionRestartBoundary) the session was inside one turn; only the operator's own queued
"What's in flight?" was dequeued (seq 492). The transcript ends at seq 499 (16:32:13). The 17:35+
notes record `destination_stopped`.

Every note in both cases sat in an outage or busy window, so its receipt never confirmed and it got
exactly one Warning and one Error. That is the design.

### Incidental points in the card

- **"Holder 404 on /api/agents"**: `a1011c9f` is a **task** id (`HoldingTaskId`). The note text is
  "repository/source writer a1011c9f (Dispatched)" (`AgentTaskLandService.cs:653`). That task
  reported done at 15:59:34 (transcript seq 454). The holder was real. The lookup used the wrong route.
- **"Spurious Held at an intermediate re-fire"**: the Held notices were generated at 15:06 and 15:16,
  before the land ran (15:25). They are snapshots taken while the request really was Held. They are
  not re-fires after success.

## What on master covers each shape

| Shape | Covered by |
|---|---|
| A note with no reachable caller stays open forever | CARD-0747 expiry: hourly cleanup plus the operator sweep settle `receipt_expired_aged` (`AgentTaskLandNotificationService.cs:89`) |
| Held snapshots typed after the request is terminal | CARD-0747 `held_superseded_by_terminal_outcome` (`AgentTaskLandNotificationService.cs:254-262`) |
| Rows carried to a fresh standing session do not confirm | CARD-1157 (the receipt scan follows the carried row); CARD-0747 investigation, shape 1 |
| AwaitingReceipt rescans every 5 s | CARD-1769 (`593ba300b7`) |
| LandAged before the outcome, holder unknown for queued requests | CARD-0641 |
| The outage itself | CARD-0511 (in Review) |

The CARD-0747 investigation (`docs/investigations/2026-11-11-card-0747-receipt-replay.md`) names
CARD-0513 as the same defect.

## Remaining uncertainties

- Queue rows `9600674d`/`edc11467` (90b541/263885) and `913eeeb2` (abe717) exist, but none was typed
  into the transcript. Whether they were withheld, canceled or Pending was not read: there is no queue-row
  read route from the runner mirror, and the desktop DB was not queried. Their final note state is the
  same either way.
- That abe717 was enqueued after 673324ed is inferred from the lease gate in CARD-0641 (Outcome notes
  wait for the repository lease; land 1e81672c held it from 16:00:27 to 16:06:04). It was not observed
  directly.

## Fix, verification and rollout

No fix is needed, so no verification rows and no server restart or runner rollout. Existing coverage of
the bound: `AgentTaskLandMonitoringTests.C467_V15_AgedPayloadPreservesLandingEvidence` (exactly two Aged
notes per outcome).

## Not done, noted

- Optional wording only: the Held text could say "task a1011c9f" so nobody queries `/api/agents`.
