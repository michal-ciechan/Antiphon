# CARD-2889 Claude paste receipts

Use one recorded-text parser for the Claude 2.1.354 envelope. Preserve the original
sent body and all queue, file and digest ownership checks. An exact refinement
receipt, including an already stored one, ends the attempt. A shorter receipt
and a changed or enlarged one both park without a second copy and explain why.

- V-1 replays the six REFINEMENT lines from session 82a36da9-8e8c-4e78-b6de-ff1255297824.
  Enqueue and remove stay inert. Check the real CLI shape against the busy fake.
- V-2 checks Claude candidate adoption against the input log.
- V-3 covers immediate confirmation, parked recovery, Send now, the following
  row, conflicting bodies, tag boundaries and other providers.
- V-4 checks carried pointers, expiry, file contents and digest mismatches.
- R-1 runs the affected queue, transcript and receipt classes across their owning projects.
- R-2 runs matched impact rows and repository guards. Native Windows witnesses remain due there.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Server.SessionQueue.Tests | stored | `/*/*/SessionMessageQueueDeliveryVerificationTests/C2889_*` | V-3 | Parked and wrong verdict | 11 | 4 |
| CP-2 | Red | tests/Antiphon.Tests.Tui | replay | `/*/*/(TranscriptNormalizerTests*)\|(Card1277PtyHostFixtureTests*)/C2889_*` | V-1 | Wrapped and fake shape | 8 | 3 |
| CP-3 | Red | tests/Antiphon.SessionRunner.Tests | probe | `/*/*/CandidateProbeRetentionTests/C2889_*` | V-2 | Missing C4 | 3 | 2 |
| CP-4 | Red | tests/Antiphon.Server.LandDelivery.Tests | pointer | `/*/*/AgentTaskLandReceiptPointerTests/C2880_A_note_typed_as_a_pointer_is_confirmed_by_its_own_receipt_only*` | V-4 | Existing containment control | 33 | 4 |
