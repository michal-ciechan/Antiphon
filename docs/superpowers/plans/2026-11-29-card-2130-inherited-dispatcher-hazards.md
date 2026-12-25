# CARD-2130 inherited dispatcher hazards

Source comparison uses pre-repair f6eb9fc71b26026bd7008df0c95cae7b1a5e0137 and reviewed d9f63c2e5549476ceeae8d8fa672674014b88a35. The line numbers below refer to those revisions.

## Bound active brief handoff and keep its recovery record

- The pre-repair dispatcher awaited brief enqueue and delivery inline with the tick token (AgentTaskDispatcher.cs lines 6628–6631). The current pass uses the host token for the same handoff (lines 5939–5942 and 6740–6747).
- PhoneHomeLiveConnection.cs lines 419–446 in both versions waits for the send gate and frame write before arming the reply timer.
- A wedged gate or write can hold admission for every later task. Give the launch handoff a 60-second deadline independent of the pass deadline.
- Keep the committed claim and any persisted brief so queue or interrupted-launch recovery can resume after the deadline. Preserve the existing transcript confirmation requirement.
- Witness a never-completing send, a later dispatch after the deadline and durable recovery of the original brief.

## Fence delivery-watchdog arm 1 against a newer task revision

- Pre-repair AgentTaskDispatcher.cs lines 2759–2774 calls the tracked failure writer and checks current ownership only after the write. The reviewed dispatcher does the same at lines 2853–2868.
- Arm 1 can overwrite a newer revision after reading delivery evidence. The later reload only protects cleanup.
- Condition the failure on the status, revision and session attempt observed by arm 1. Only the winning write commits the Failed event and caller outbox.
- Reuse the existing notification identity for the immediate enqueue and recovery.
- Race a newer same-status revision at the failure write and assert its task, session and caller queue are intact.

## Persist the caller obligation when a committed claim fails before launch

- Pre-repair AgentTaskDispatcher.cs lines 6581–6589 could throw after claim commit and before enqueue. The generic catch at lines 1200–1209 called the failure wrapper, whose outbox condition at lines 8452–8454 excluded tasks with a dispatch timestamp.
- The reviewed dispatcher still composes the spec after commit (lines 6695–6703). The new conditional writer fences status and revision but inherits the timestamp exclusion (AgentTaskDispatcher.Admission.cs lines 167–201).
- Give the committed, unaccepted launch failure a Failed-event outbox in the same transaction and use its key when delivering the caller note.
- Clear the legacy check schedule when the outbox takes ownership.
- Interrupt after the Failed commit and before caller enqueue, recreate services, and confirm exactly one complete caller UserPrompt through the durable queue.

## Retry transient PostgreSQL resource exhaustion during admission

- The pre-repair capacity retry only admitted 40P01, 40001 and 55P03 (AgentTaskDispatcher.cs lines 8734–8750 and 8817–8825). Other PostgreSQL faults in the same launch path fell through to terminal failure.
- The reviewed dispatcher adds a durable retry budget but still treats class 53 as terminal (AgentTaskDispatcher.AdmissionFaults.cs lines 22–30 and 56–63).
- Admit 53300 and 53400 into the existing three-attempt budget. Keep 53100, permanent data and constraint errors, and unknown states on the terminal path.
- Establish a retry policy for 53200 from observed recovery characteristics before including it.
- Use a code-specific witness that checks the first receipt, backoff, later attempt and final disposition.
