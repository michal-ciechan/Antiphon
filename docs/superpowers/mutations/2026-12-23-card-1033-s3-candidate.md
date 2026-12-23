# CARD-1033 S3 unbound Mutation candidate

Code owner `43cff167-0092-47e8-b013-a39b4e9653f0`. All controls and variants in the
[verification design](../plans/2026-10-12-card-1033-test-design.md#positive-controls)
remain pending for separately commissioned SourceLanding Mutation. This includes
PC-1 through PC-204, including imported controls and controls belonging to later
slices. No mutant, restoration or restore-green has been attempted. Bind each
case to its exact assertion and run one method per mutation.

## Boundaries for Review

CARD-1032 at `42974ae069440f0aee9d7b446b1b11f0f1dbf105` supplies
`TaskWorktreeMirrorBinding`, `RunnerWorkspaceBindingStore`,
`ICompletedCardWorkspaceClient`, `CardWorktreeMirrorCleanupService`,
`RunnerWorkspaceUseGate`, `RunnerWorkspaceRemovalJournal`,
`RunnerCompletedCardWorkspaceRemoval` and `CompletedCardMirrorFixture`.
The coordinator uses the landed inspection, request digest, operation and
receipt protocol. Its new intent locks the card, endpoint and task before
workspace admission. Local intent locks the card and task before workspace
admission. The run transaction commits before either path or any executor I/O.
A replay retains its recorded operation. The caller owns the workspace and
outside filesystem writers remain unsupported.

The scheduler is an optional argument to the existing sweep. Only the fixture
composes it in this slice. Removing the admission service would require all
four dispatch paths to own the same lock, debit and candidate insertion.
The card scheduler keeps the two recipients separate from the legacy lanes.
No deployed default, registration, cohort or startup hook changes.

## Detecting methods

Use `/*/*/CardWorktreeCleanupRecoveryTests/ExactMethod` with the exact method
from each row below. Each variant requires its own red, restoration and green.

| Pending controls | ExactMethod | Mutation and decisive observation |
|---|---|---|
| PC-91, PC-117 | C1033_PreviewDoesNotMutate | Execute a disabled sweep or preview. Check debit, both intent counts, fences, queue, sender, sentinel bytes and refs. Keep the original PC-91 direct method too. |
| PC-92, PC-93, PC-112 through PC-116, PC-118, PC-119, PC-122, PC-123, PC-128 | C1033_DirectAndRecoveryGatesHold | Bypass the respective new or persisted local, runner or publication entry. Check exact refusal, request still pending, operation and fence identities, zero calls and retained bytes. The mirror checks cover missing completion and one millisecond below the floor. Retain original S1 selectors. |
| PC-94, PC-139 | C1017_ActionBudgetIsShared | Split the cap or ignore persisted evaluation time. Check the 25 keys in order, lane counts, deferred identity and the next visit against a competing now-due release. |
| PC-129, PC-130, PC-132, PC-133, PC-144 | C1033_AdmissionPrecedesIo | Delay debit, split the save, refund after child death or use the replacement path. Check separate observers, single first intent and replacement bytes. Also bind cooling and exclusion to the budget method. PC-131 stays on the original schema method. |
| PC-134 through PC-138 | C1033_ScopeAndDedupAreExact | Remove the respective project, board, landing, inventory or alias predicate. Compare exact task sets, local and mirror admission, stale-store hold and single publication request. |
| PC-140 through PC-143 | C1033_ClaimsDoNotHoldDbAcrossIo | Carry a transaction over Git, land enqueue or removal send, or bypass the local claim check. The second writer must commit while paused. Two real runs leave one issued operation. |
| PC-5, PC-2 and generation variants | C1033_DiscoveryRemainsOpen | Seal a completed inventory or infer a Done transition from status. Assert two completed attempts, no new admission after reopen and the missing revision reason. |

Additional S3 candidates use the next free IDs in this design.

| Guard and PC | ExactMethod | Candidate defect and red oracle |
|---|---|---|
| G-205 / PC-205 | C1033_UnknownOwnershipStaysHeld | Accept a stopped agent as proof of no process. The ownership reason, zero admissions and preserved bytes must fail. |
| G-206 / PC-206 | C1033_DirectAndRecoveryGatesHold | Omit the publication recipient's original run preview check. The pending hold and preview reason must fail. |
| G-207 / PC-207 | C1033_DirectAndRecoveryGatesHold | Bypass the publication cohort check separately for absent and equal cutoff. The corresponding held reason must fail. |
| G-208 / PC-208 | C1033_AdmissionPrecedesIo | Omit the locked same-key check. Two claims must yield one acceptance and one already_accepted outcome. A database exception alone cannot qualify as red. |
| G-209 / PC-209 | C1033_ScopeAndDedupAreExact | Charge an offline store as an eligible visit or merge two bindings for one task. The independent stale-store row must have no accepted time or command. |
| G-210 / PC-210 | C1033_DiscoveryRemainsOpen | Pick an older Done revision after a reopen without a new transition. The missing-revision reason or zero-debit assertion must fail. |
| G-211 / PC-211 | C1033_ScopeAndDedupAreExact | Allow a task whose project disagrees with its board. The unrelated task must be absent even on an unscoped run. |

Review must resolve any missing or noncompiling control and the exact variant bindings before Mutation credit.

## Review 4538e513 repairs

These are additional unbound candidates for the same class. Every variant still
needs its own method-scoped red, restoration and green. Ordinary red-first test
results do not discharge any of them.

| Guard and PC | ExactMethod | Candidate defect and red oracle |
|---|---|---|
| G-212 / PC-212 | C1033_RepairLegacyRecipient | Independently bypass current Execute, preview or original run execution. The exact pending hold, file and ref must survive. Refuse authorized resume separately and the same request must lack its terminal receipt. |
| G-213 / PC-213 | C1033_RepairPublicationAlias | Drop the landing cooldown or allow abandoned cleanup through a local alias. The zero debit and absent request must fail. Blocking explicit cleanup fails the final Complete assertion. |
| G-214 / PC-214 | C1033_RepairIssuedRetirement | Suppress an issued legacy release. The recorded retirement ID, finalization of the original intent and single attempt must agree. |
| G-215 / PC-215 | C1033_RepairRequestCommit | For legacy and CardDone separately omit the admission link, queued outcome or landing cursor at request commit. The independent observer after interruption must see all three. |
| G-216 / PC-216 | C1033_RepairRequestCommit | Ignore the earlier queued retry at the cap or charge abandonment. The persisted abandonment event, single historical request and zero new debit must agree. |
| G-217 / PC-217 | C1033_RepairTerminalRequest | Accept the terminal request again. Both competing releases must win the single visit and the terminal request must stay out of the queue. |
| G-218 / PC-218 | C1033_RepairMirrorLoser | Replay a lost claim after completion or a lost reply. A second call, changed receipt or retry date, or missing Deferred outcome fails. |
| G-219 / PC-219 | C1033_RepairRunBoundEntry | Allow direct local or mirror dispatch without admission. Exercise exhausted, disabled, finished, active and missing run variants. Check the refusal pair and zero inspection and removal. |
| G-220 / PC-220 | C1033_UnadmittedPublicationCannotStrandTask | Accept a sweep header alone. Expect admission_required, no pending request and subsequent valid admission. |
| G-144 / PC-144 | C1033_AdmissionPrecedesIo | Select a second owned branch on the same attempt, or omit the original visit's command association after restoration. Check zero replacement debit, preserved bytes and the durable intent on the original visit. |
| G-142 / PC-142 | C1033_ClaimsDoNotHoldDbAcrossIo | Move admission past first runner inspection. The independent writer must already see the charged visit and acquire the same locks at inspection and send. |

## Review abc5fc42 repairs

These unbound candidates and every listed variant remain pending for method-scoped
SourceLanding Mutation. Use CardWorktreeCleanupRecoveryTests unless the row names
another class.

| Guard and PC | ExactMethod | Candidate defect and red oracle |
|---|---|---|
| G-221 / PC-221 | C1033_HistoricalPending | Withhold a legacy queued publication or an interrupted publication or CardDone visit. Each original request must finish after enablement with one receipt and unchanged debit and timestamp. |
| G-222 / PC-222 | C1033_HistoricalPending | Independently bypass the disabled gate or accept the run without matching the candidate task. Check Held, retained tree, zero calls and no receipt at each denied restart. |
| G-223 / PC-223 | C1033_BusyPublicationAfterIntent | Count a second queued visit for one pending request, omit the real busy enqueue or break eligible reconciliation. Check one rejection, one receipt, Deferred and refusal below the cap. |
| G-224 / PC-224 | C1033_FastPartialPublication | Replace the originating queue outcome with the endpoint outcome. Check Queued alongside Partial, independent component facts and abandonment at one. |
| G-225 / PC-225 | Phase9WorktreeResidueSweepStoreTests.Cleanup_landings_filter_and_queued_retry_counts_group_by_operation | Count mutable candidate outcomes or explicit retries. Only two scheduled request IDs count. |
| G-226 / PC-226 | C1033_MirrorAfterIntent | Send after a competing replay completed or established retry backoff. Check one recipient entry, two settled visits and unchanged operation, digest, receipt and deadline. |
| G-227 / PC-227 | C1033_MirrorDuringSend | Release send ownership before outbound I/O or skip it on replay. Check Deferred during the send and one receipt after it. |
| G-228 / PC-228 | WorktreeResidueRecoveryTests.C459_RunIntentPrecedesEnqueue | Move enqueue before the request transaction commits or omit the queue hint. The independent observer must see the exact link and the real dequeue must match it. |
