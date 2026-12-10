# CARD-2233 session JSONL transcripts are already on master

Date: 2026-12-10. Compared read-only with `origin/master` `45525060d8c1f906388394f474447665e7ee33d4`. The dispatch pin `06d0378ad0e666143dc58b9ee6f07f88174c3f8b` is an ancestor. The six commits after that pin are CARD-2126 phone-home host stats. None of them change the transcript files cited below.

Card: CARD-2233, InProgress, external GitHub #111 (still open, labels `enhancement` and `status:review`). The card and the issue share one body. There is no separate acceptance checklist. The six proposal points are the acceptance points. Scope is a review run and its nodes: one-shot `claude -p` reviewers and decisions, delegated reviewer sessions, and long-running Claude, Codex, and Grok sessions attached to those nodes. A fleet agent task that is not a review node has no run or node to attach to.

Verdict: every point is met. The card can close Done.

## Acceptance

| Point | Verdict | Evidence |
|---|---|---|
| 1. One-shot CLI stream, tee, session id, native file | met | `56e215e5c2fdc1c733433a7f9e875927875f7f54`, `d09b475e46d8b1ab37cb1e8d2179fa71772d9bb5` |
| 2. Long-running partial and final snapshots | met | `7ee1685a5884c36a446dc05401ff964f395f392f`, `16b34b8d4f469eda2211856b9fa5a150bf469890` |
| 3. Attach under the run path, node panel, Kafka | met | `2aff078416a2d0608a7dad9d0ca007e6a21c8029`, `16b34b8d4f469eda2211856b9fa5a150bf469890` |
| 4. Redaction, cap, retention, permission | met | `02eac2a6f8a792adc473adec916e7c1f92dc45db` |
| 5. Correlation across resume | met | `7ee1685a5884c36a446dc05401ff964f395f392f`, `16b34b8d4f469eda2211856b9fa5a150bf469890` |
| 6. Viewer from #112 | met | `3e764313d7f555a01f0b1b0d20a3c6feaf3528ea` and the AgentPrism trace viewer |

`docs/investigations/2026-12-03-agent-trace-viewer.md` said one-shot JSONL was not captured. That note is older than these lands.

### 1. One-shot CLI calls — met

Claude uses `stream-json` and `--verbose` when a capture sink is set, and `json` otherwise (`server/Infrastructure/Review/ClaudeCliProcess.cs:199-206`). Codex one-shot is `codex exec --json` (`server/Infrastructure/Review/CliProfileAdapters.cs:130`).

A reviewer tees each stdout line into a transcript artifact (`server/Application/Review/CliReviewAgentRunner.cs:574-604`). The first event is stored as `partial` immediately, and a two-second timer stores later partials (`server/Application/Review/ReviewCliTranscript.cs:46-53` and `:130-141`). The same capture covers decision and completion calls (`server/Application/Review/Decisions/ReviewModelCallArtifacts.cs:99-100` and `:203-214`).

The snapshot header records `session_id` or `thread_id` (`server/Application/Review/ReviewCliTranscript.cs:46-48` and `:174-186`). After the process exits, the collector reads only the native file that startup event named: Claude `{CLAUDE_CONFIG_DIR}/projects/**/{sessionId}.jsonl` or a Codex `rollout-*-{id}.jsonl` (`server/Infrastructure/Review/ReviewOneShotNativeTranscript.cs:15-49` and `:75-94`). `ReviewCliTranscriptTests.One_shot_collector_reads_only_the_announced_native_file` pins that (`tests/Antiphon.Tests/Review/ReviewCliTranscriptTests.cs:83-98`).

Claude still passes `--no-session-persistence` (`server/Infrastructure/Review/ClaudeCliProcess.cs:206`). The stream artifact does not depend on that file. Collection runs when the file exists. Headless Grok has no documented JSON result flag. Its profile sets `CliReadOnlyEnforcement.None`, `CanRun` is false for that enforcement, and `RequireReadOnly` throws before launch (`server/Application/Interfaces/ReviewCliProfiles.cs:49`, `:74-75`, and `:102-108`; `server/Infrastructure/Review/CliProfileAdapters.cs:199-205`). Long-running Grok is point 2.

Finish writes `completed`, `capped`, `timed_out`, `cancelled`, or `failed`, including when the call throws (`server/Application/Review/CliReviewAgentRunner.cs:615-624`, `server/Application/Review/Decisions/ReviewModelCallArtifacts.cs:118-144`).

### 2. Long-running sessions — met

The runner records each native conversation on the task, attempt, and launch generation. A warm handoff closes the previous byte range. A resumed process gets its own generation even when it keeps writing the same file (`docs/session-runtime-invariants.md:3-25`). Grok's file is `GROK_HOME/sessions/<cwd>/<session-id>/updates.jsonl` (`src/Antiphon.SessionRunner.Contracts/SessionRunnerContracts.cs:229-234`, `src/Antiphon.SessionRunner/GrokTranscriptTailer.cs:8-16`).

`ReviewTaskTranscriptService` sweeps bound review tasks every three seconds and copies each open range (`server/Application/Review/ReviewTaskTranscriptService.cs:22-26` and `:58-69`). The snapshot header carries `status`, `capturedAt`, and `byteOffset` (`server/Application/Review/ReviewCliTranscript.cs:174-185`). An unchanged offset is not rewritten (`server/Application/Review/ReviewNativeTranscriptCapture.cs:32-40`).

A task in `Succeeded`, `Failed`, or `Canceled` is stored as `final` (`server/Application/Review/ReviewTaskTranscriptService.cs:63-65`). Child exit, a vanished process, and an adopted exited host seal the range in the sidecar (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:412-418`, `:1132-1135`, `:1208`, `:1273`, `:1325`, `:1972-1973`). On server stop, a five-second sweep saves the latest bytes of still-running tasks and does not mark them final (`server/Application/Review/ReviewTaskTranscriptService.cs:29-40`). The invariants doc states the same bound: a graceful shutdown takes a last snapshot, and a detached child that outlives the runner or the server stays partial (`docs/session-runtime-invariants.md:21-24`).

### 3. Attach — met

Artifacts go through the #110 store (file, Postgres, or S3: `FileReviewArtifactStore`, `PostgresReviewArtifactStore`, `S3ReviewArtifactStore`). The directory is `yyyy/MM/dd/<repo>/<pr>/<run>/<iteration>/<node>[-<item>]-<execution>` (`server/Application/Core/ReviewArtifactFormat.cs:14-29`).

The node panel's Raw parts list opens a running transcript and refreshes it every three seconds (`client/src/features/review/run/workflow/ExecutionRawArtifacts.tsx:64` and `:79-92`). The timeline button is "CLI stream" or "Native transcript", and the caption is attempt, `partial` or `final`, and the capture time (`client/src/features/review/run/workflow/ExecutionTranscriptTimeline.tsx:78-87`).

`review.node.completed` and `review.node.failed` gain a `transcripts` array of attempt and artifact URL (`server/Infrastructure/Data/ReviewOutboxDispatcher.cs:212-252`). A new native partial also enqueues `review.node.transcript_partial` with the same URL shape (`server/Infrastructure/Data/ReviewTaskTranscriptWorkStore.cs:36-45`).

### 4. Safety — met

Events are redacted by secret-like key name and by `DiagnosticsRedactor` (`server/Application/Review/ReviewCliTranscript.cs:234-243`). A truncated snapshot keeps an opening, a tail, and tool summaries inside one third of the event budget, and records `omittedToolSummaries` past that budget (`server/Application/Review/ReviewCliTranscript.cs:61-125`). `ReviewCliTranscriptTests.Truncated_snapshot_keeps_the_opening_latest_events_and_bounded_tool_summaries` requires the omission count, the head, the tail, and the absence of the fixture secrets (`tests/Antiphon.Tests/Review/ReviewCliTranscriptTests.cs:16-41`).

Retention defaults are 1 MiB per artifact and 30 days, clamped to 1 KiB–16 MiB and 1–3650 days (`server/Application/Settings/ReviewArtifactSettings.cs:14-15` and `:30-31`). The sweeper deletes older artifacts hourly when sweep is enabled (`server/Application/Review/ReviewArtifactSweeper.cs:13-20`). Reads skip files older than the cutoff (`server/Infrastructure/Review/FileReviewArtifactStore.cs:75`).

Viewing requires a signed-in session. A repository cookie is admitted only on routes marked `RepositoryReviewEndpoint`, which includes the transcript routes (`server/Api/Middleware/ReviewSignInGateMiddleware.cs:29-38`, `server/Api/Endpoints/ReviewRunEndpoints.cs:410-423` and `:677-678`). The read then uses the viewer's repository scope (`server/Application/Review/ReviewExecutionArtifactReadService.cs:472-475`). `Review:Artifacts:ExcludePullRequestText` returns no transcripts (`server/Application/Review/ReviewExecutionArtifactReadService.cs:130`).

### 5. Correlation — met

Each snapshot names `taskId`, `runnerSessionId`, `nativeConversationId`, and `sessionId` (`server/Application/Review/ReviewCliTranscript.cs:174-186`). The sweep joins the agent task to its review node and keeps `ItemKey` on the artifact location (`server/Infrastructure/Data/ReviewTaskTranscriptWorkStore.cs:11-18`). The path includes that item key (`server/Application/Core/ReviewArtifactFormat.cs:27-29`).

A native resume is a new range id and a new artifact. The first range can seal `final` while the resume stays `partial` (`tests/Antiphon.Tests/Review/ReviewCliTranscriptTests.cs:60-78`). Handoff closes the previous range at the current file length (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:1123-1129`).

### 6. Viewer — met

The node Transcript tab renders the retained JSONL as an OTel GenAI span tree through AgentPrism's `TraceViewer` (`client/src/features/review/run/workflow/ExecutionTranscriptTrace.tsx:1-28`, `client/src/features/trace-viewer/TraceViewer.tsx:1-10`). The route is `GET /api/review-runs/{id}/executions/{executionId}/trace` (`server/Api/Endpoints/ReviewRunEndpoints.cs:444-450`). The raw JSONL timeline in point 3 stays beside it. The trace viewer on this master tip last changed in `d36d50cd8ff4e47797195d6c85bb66e1694cc5b2`.

## Not done, noted

None. No remaining slice, so the named in-flight areas do not need an edit for this card. CARD-2126's phone-home host-stats commits are the only master movement after the pin. Transcript range reads stay `PhoneHomeOperation.TaskTranscriptRanges` (52) and `TaskTranscriptRange` (53) (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:165-166`) and are unchanged across that movement.

## Tests

Not run. This pass is a source comparison, as the brief required.
