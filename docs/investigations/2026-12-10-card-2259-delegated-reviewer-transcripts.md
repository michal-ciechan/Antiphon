# CARD-2259 · delegated reviewer native transcripts are already on master

Compared the card and GitHub #126, read-only, with `origin/master` `8682a5129e4af9c3f72847bf07b6458f398c0d34` (fetched; that commit is the ancestor of both commits below). CARD-2259 is InProgress (`686f6ed2-5e6c-4204-b211-1fe3f734e000`, external #126). No code was built, tested, or edited. No GitHub comment, label, or close.

## Verdict

Both acceptance points are met. The card can close Done.

The draft names in the issue body (`index.json`, and `GET /api/review-runs/{id}/executions/{executionId}/transcript?format=native|otlp`) were not added as those strings. The behaviour they name is the #111 snapshot plus the #147 per-execution trace. On 2026-12-03 the issue author wrote that `16b34b8d4f469eda2211856b9fa5a150bf469890` covers this issue and that they dropped a competing #126 commit. The one gap they named that day, a per-execution OTLP view, landed on 2026-12-05 in `a834ffce5226d27efaee3efe9e81956d6d158230`.

## Acceptance

### 1. Snapshot delegated reviewer sessions' native JSONL (partial and final) under the #110 store — met

Commit `16b34b8d4f469eda2211856b9fa5a150bf469890` (`feat(review): retain native task transcript ranges and show their timeline (#111)`, 2026-12-03), contained in `8682a512`.

- The sweep selects only delegated reviewer tasks: an agent task joined to a review node on `ReviewerNodeId`, `ReviewerRunId`, and `ReviewerAttempt` (`server/Infrastructure/Data/ReviewTaskTranscriptWorkStore.cs:11-18`).
- It is off when the artifact store is disabled or `Review:Artifacts:ExcludePullRequestText` is set (`server/Application/Review/ReviewTaskTranscriptService.cs:21`). Otherwise every few seconds it reads each task's runner transcript ranges and saves them (`ReviewTaskTranscriptService.cs:49-69`).
- The bytes are the runner's recorded native file, not the server's normalised transcript rows. `NativeTranscriptRanges.Read` opens the sidecar's `TranscriptPath` for that task range and returns at most 64 KiB (`src/Antiphon.SessionRunner/NativeTranscriptRanges.cs:8`, `:17-55`). The tailer records Claude, Codex, and Grok paths the same way (`src/Antiphon.SessionRunner/SessionRunnerRuntime.cs:878-883`, `TranscriptSidecar` range bind).
- Partial versus final: a header whose status is already `final` is left alone. A range is final when the runner page says so or the task is Succeeded, Failed, or Canceled. An unchanged offset is not rewritten while the range is still partial (`server/Application/Review/ReviewNativeTranscriptCapture.cs:32-40`, `:57`). `SaveNativeAsync` writes status `final` or `partial` (`server/Application/Review/ReviewCliTranscript.cs:169-170`, `:172-204`).
- The unit that encodes this contract, not re-run here: `ReviewCliTranscriptTests.Native_range_updates_from_partial_to_final_and_preserves_another_resume` (`tests/Antiphon.Tests/Review/ReviewCliTranscriptTests.cs:60-79`). A second partial at the same offset does not rewrite; sealing the task stores `final`; a later resume is a separate `transcript-range-*` part and stays partial. The stored line redacts `token`.
- Store: the #110 file store. Directory `{yyyy}/{MM}/{dd}/{repo}/{pr}/{runId}/{iteration}/{node}-{item}-{execution}` (`server/Application/Core/ReviewArtifactFormat.cs:14-29`). File `{attempt}-transcript-range-{id}.txt.gz` (`ReviewArtifactFormat.cs:40-41`, `server/Application/Interfaces/IReviewArtifactStore.cs:28-32`). Gzip, truncated to the store max (`ReviewArtifactFormat.cs:73-82`). Default max is 1 MiB, clamped to 1 KiB–16 MiB (`server/Application/Settings/ReviewArtifactSettings.cs:13`, `:30`). The capture also keeps a bounded opening and tail inside that budget (`ReviewNativeTranscriptCapture.cs:44-54`, `ReviewCliTranscript.cs:20-21`, `:60-81`).

`index.json` with schema `antiphon.review-artifacts.v1` is only in the 2026-12-03 draft (`docs/investigations/2026-12-03-agent-trace-viewer.md:253-260`). No review server file writes that name or schema. The index that shipped is `GET /api/review-runs/{id}/executions/{executionId}/transcripts`, which lists each retained part with attempt, task id, status, captured time, native conversation id, and truncated (`server/Application/Review/ReviewExecutionArtifactReadService.cs:126-142`). A new partial also enqueues `review.node.transcript_partial` (`ReviewTaskTranscriptWorkStore.cs:37-45`).

### 2. Serve the transcript redacted, capped, and read-scoped, including OTLP — met

The literal route `GET /api/review-runs/{id}/executions/{executionId}/transcript?format=native|otlp` is not registered. It appears only in the same draft (`docs/investigations/2026-12-03-agent-trace-viewer.md:364`). Calling that path is not the shipped API. The two formats are two routes:

Native JSONL, from the same #111 commit:

- `GET /api/review-runs/{id}/executions/{executionId}/transcripts` and `.../transcripts/{part}` (`server/Api/Endpoints/ReviewRunEndpoints.cs:410-423`). Documented at `docs/features/012-review-engine/api.md:655-665`.
- Redacted when stored: secret-named keys become `***` and string values go through `DiagnosticsRedactor` (`ReviewCliTranscript.cs:234-242`). The native-range test asserts the fixture token is absent.
- Capped on read: 50 events or 64 KiB per page; a line over 16 KiB is replaced with an `antiphon_large_event` pointer to the raw artifact (`ReviewExecutionArtifactReadService.cs:155-167`). The stored snapshot is already inside the artifact max.
- Read-scoped: the handler is `AllowRepositoryReview` (`ReviewRunEndpoints.cs:415`, `:423`, `:677-678`). The execution is loaded with `reads.ScopeFor(viewer)` and a miss is a masked 404 (`ReviewExecutionArtifactReadService.cs:472-475`). `Cache-Control: no-store`. While pull-request text is excluded, the list is empty (`ReviewExecutionArtifactReadService.cs:65`, `:130`). An optional `taskId` keeps only that task's ranges (`:138`, `:152`).

OTLP for one execution, which the 2026-12-03 issue comment said was not built yet:

- Commit `a834ffce5226d27efaee3efe9e81956d6d158230` (`feat(review): execution, session and run transcript trace routes with opt-in content`, 2026-12-05, refs #147), contained in `8682a512`.
- `GET /api/review-runs/{id}/executions/{executionId}/trace` (`ReviewRunEndpoints.cs:444-451`). `format=otlp` is the default; `format=jsonl` is the other value (`ReviewExecutionTraceService.cs:192`, `:214-216`). `part` may be `transcript`, `transcript-native`, or `transcript-range-{id}`.
- The trace reads the retained attempts, including every `transcript-range-*` part (`ReviewExecutionArtifactReadService.cs:186-210`). The run is loaded through the viewer's scope before any artifact read; a denied or missing id is the same masked 404 (`ReviewExecutionTraceService.cs:198-201`). `Cache-Control: no-store`.
- Content is off unless `content=true`. With it on, values are redacted and then cut to 16,384 characters, the trace keeps at most 2,000,000 characters of content and 5,000 spans (`server/Application/Review/TranscriptTrace/TranscriptTraceModel.cs:9-30`, `:83-88`).
- The browser path `/reviews/{id}/executions/{executionId}/transcript` is a page (GitHub #199), not this API. It draws the execution trace route (`docs/features/012-review-engine/api.md:679-685`).

The run-level `GET /api/review-runs/{id}/trace?sessions=true` (GitHub #127) still includes delegated reviewers' session rows. It is a second view, not a substitute required by this card, because the per-execution trace now exists.

## In-flight overlap

No remaining slice, so none of the named in-flight files need an edit for this card: `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs` (`RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`), `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`.

Live Antiphon-board tasks in Dispatched, Working, Blocked, or Queued at the read: CARD-2400 Code (recovery handoff cap; a second Code row reruns that checkpoint), CARD-2187 Code (user-set identities), CARD-2188 TestDesign (trusted proxy name), and the compare investigations CARD-2259, CARD-2279, and CARD-2280. None of those is a Code or Review task on CARD-2259. #111 did add the runner read to `PhoneHomeRunnerClient` inside `16b34b8`; that change is already on master.

## Not done, noted

None. Do not add `index.json` or the singular `transcript?format=` route on top of the shipped list and trace routes.

## Uncertainties

- No live review run was captured or fetched. The mechanism is the source at `8682a512` and the committed unit above.
- A client that calls the draft URL, or looks for a file named `index.json`, will not find them. The card text still quotes the draft. Closing Done should say the shipped routes are the acceptance, so the draft names are not reopened as a second implementation.
- GitHub #126 is still open and labeled `status:review`. This investigation did not change it.
