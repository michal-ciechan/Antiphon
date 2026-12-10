# CARD-2234 · Review artifact retention is already on master

2026-12-10 · Investigate · Confirmed by source reconstruction at `origin/master` `45525060d8c1f906388394f474447665e7ee33d4`. No runtime reproduction. The card can close Done.

CARD-2234 (board id `56e14574-577a-422d-9ba4-5cd6ddf071ed`, InProgress, external GitHub #110) asks the review engine to keep the raw input and output of every reviewer, decision and completion call, on a pluggable store, and to link those parts from the run. The public issue body matches the card. `gh` is not installed here; the body was read from the public issue page. The unauthenticated timeline API was rate-limited, so later issue events were not re-read. Every commit whose message cites `#110` is an ancestor of `45525060d8`.

The permanent one-shot refusal quoted on the card ("A one-shot CLI reviewer keeps no raw input or output") is gone from the server. Capture is opt-in: the file store writes only when `Review:Artifacts:Path` is set.

## Acceptance

| Point | Verdict | Evidence |
| --- | --- | --- |
| 1. Pluggable store: file share, S3, database | met | File, S3 and Postgres are selected by `Review:Artifacts:Store` in `server/Composition/AntiphonComposition.cs:1547-1565`. File capture is `Review:Artifacts:Path` (`server/Infrastructure/Review/FileReviewArtifactStore.cs:13-17`). S3 uses the same dated key under `Review:Artifacts:S3:Prefix` (`src/Antiphon.Review.Artifacts.S3/S3ReviewArtifactStore.cs:14-24`). Postgres keeps gzip parts and caps each at the smaller of `MaxBytes` and 256 KiB (`src/Antiphon.Review.Artifacts.Postgres/PostgresReviewArtifactStore.cs:22-35`). |
| 1a. Dated path `{yyyy}/{MM}/{dd}/{repo}/{pr}/{run}/{iteration}/{node}-{item}` | met | `ReviewArtifactFormat.DirectoryKey` writes `yyyy/MM/dd/{repo}/{pr}/{run}/{iteration}/{node}{item}-{execution}` when the run start is known, with labels slugged and capped at 48 characters. A missing PR number is `local`. A location with no run start still reads the legacy `yyyy/MM/dd/{run}/{iteration}/{execution}` path (`server/Application/Core/ReviewArtifactFormat.cs:14-29`). The card's path was an example; the execution id suffix is the stable node identity across retries (`5d71498f8e`). |
| 2. Exact prompt, system prompt, raw response, parsed result, parse error | met | One-shot reviewers write the brief, span map, stdout/stderr or transcript pointer, parsed answer and error (`server/Application/Review/CliReviewAgentRunner.cs:572-657`). Decision and completion calls write the submitted input, HTTP body or CLI streams, parsed result and error (`server/Application/Review/Decisions/ReviewModelCallArtifacts.cs:145-181`). Each call also stores `call-{id}-request` and `call-{id}-response`. The CLI request keeps the init event, `system_prompt` when the CLI emits it, and any appended system prefix. The code records that the CLI does not print its own system prompt (`server/Application/Review/Decisions/ReviewModelCallRecords.cs:188-235`). Delegated reviewers write the rendered brief, pack and answer (`server/Application/Review/DelegationReviewAgentRunner.cs:98-101,179`). |
| 2a. Agent transcript with tool calls, truncated | met | One-shot JSONL snapshots keep a bounded head and tail and mark truncation (`server/Application/Review/ReviewCliTranscript.cs:70-126,174-204`). Delegated sessions copy runner transcript ranges into `transcript-range-{id}`, truncated to the store budget (`server/Application/Review/ReviewTaskTranscriptService.cs:51-69`, `server/Application/Review/ReviewNativeTranscriptCapture.cs:24-57`). Read and Grep paths are parsed from those retained lines (`server/Application/Review/ReviewTranscriptReads.cs:14-70`). Glob calls stay inside the raw lines; they are not a separate index. |
| 2b. Metadata: model, provider, transport, tokens, cost, duration, exit code, CLI version | met | The one-shot output part records provider, transport, model, CLI name and version, duration, exit code, tokens and reported cost (`server/Application/Review/CliReviewAgentRunner.cs:625-631`). The call record stores provider, transport, model, resolved model, usage split, cost, duration and CLI version (`server/Application/Review/Decisions/ReviewModelCallRecords.cs:174-181`). Decision and completion metadata adds HTTP status and exit code (`server/Application/Review/Decisions/ReviewModelCallArtifacts.cs:147-153`). |
| 3. Retention days, per-artifact gzip cap, redaction, exclude PR text | met | `RetentionDays` defaults to 30 and `MaxBytes` to 1 MiB (`server/Application/Settings/ReviewArtifactSettings.cs:9-14`). Parts are gzip, truncated before compression (`server/Application/Core/ReviewArtifactFormat.cs:40-41,73-82`). Prompts are redacted before write (`server/Application/Review/ReviewPromptArtifacts.cs:33-45,65-70`). `Review:Artifacts:ExcludePullRequestText` replaces `pr-title`, `pr-description` and `pr-comment` spans, plus unclassified context, with an exclusion marker (`server/Application/Review/ReviewPromptArtifacts.cs:15-16,49-54`). Pack construction tags title and description (`server/Application/Review/Execution/ReviewSelectionSteps.cs:847,885`). No pack span is produced with source `pr-comment`; conversation comments are not a packed source, so there is no separate comment body left in the prompt. |
| 4. Links instead of the permanent "not retained" refusal; listing route; run ZIP | met | `GET /api/review-runs/{id}/nodes/{executionId}/artifacts` and `.../artifacts/{part}` are aliases of the `/executions/` routes (`server/Api/Endpoints/ReviewRunEndpoints.cs:377-392`). `GET /api/review-runs/{id}/artifacts.zip` returns the run ZIP (`server/Api/Endpoints/ReviewRunEndpoints.cs:370-375`); the header button is Download artifacts (`client/src/features/review/run/RunHeader.tsx:283`). When stored parts exist, the panel lists them and opens each with Open (`client/src/features/review/run/workflow/ExecutionRawArtifacts.tsx:48-50,95`). The server returns stored parts before any empty-state reason (`server/Application/Review/ReviewExecutionArtifactReadService.cs:75-107`). The old one-shot sentence is not in that reason. An execution with no stored parts still shows "not retained" plus "No one-shot CLI artifacts are available for this execution." (`ReviewExecutionArtifactReadService.cs:478-485`, `ExecutionRawArtifacts.tsx:19-24`). That is the empty state when capture is off or the write did not happen. The shipped link text is "Show raw input and output" / "Open", not the proposal's "View input" / "View output". |
| 5. Eval suites read retained artifacts for replay comparison | met | A finished eval run saves a versioned state into the artifact store (`server/Application/Review/ReviewEvalArtifactReplay.cs:132-160`). `GET /api/review-evals/runs/{evalId}/artifacts` exports it and `POST /api/review-evals/replay` grades that bundle with no model call (`server/Application/Review/ReviewEvalService.cs:784-787`, `server/Api/Endpoints/ReviewRunEndpoints.cs:198`). Raw calls stay on each case run and are included in that run's ZIP (`docs/features/012-review-engine/getting-started.md:3812-3817`). Trace diff aligns cases by iteration, node and item (`server/Application/Review/ReviewEvalService.cs:798-828`). Replay does not re-execute or diff each request body; comparison of the raw calls is the retained parts plus the trace diff. That is the #110 replay slice `6c860df27cff2e5daf3ec9826aee6c76f1f777f8`. |
| 6. Artifact links on Kafka events | met | Agent, decision, completion and prompt node events carry `artifactsUrl` (`server/Infrastructure/Data/ReviewOutboxCapture.cs:252-253`). Completed and failed events gain `transcripts` urls when the store lists them (`server/Infrastructure/Data/ReviewOutboxDispatcher.cs:212-251`). Each retained model call is `review.model.call_captured` and its payload includes the node artifact urls (`server/Infrastructure/Data/ReviewOutboxDispatcher.cs:60-67`, `server/Application/Review/Decisions/ReviewModelCallArtifacts.cs:218-241`, `server/Application/Review/ReviewWorkflowExecutor.cs:336-364`). Partial delegated transcripts emit `review.node.transcript_partial` with a url (`server/Infrastructure/Data/ReviewTaskTranscriptWorkStore.cs:40-44`). |

## Commits on this tip

| SHA | What it landed |
| --- | --- |
| `deb1a993ce2c425efeffd60f0f323130fc9e356a` | One-shot reviewer artifacts |
| `e1e57a6e897a2b4ee7f479c624e85d826ef83aaa` | Run ZIP |
| `16be49cd55a47b72a54edc56ffc90d2de6c9fbdd` | Docs for the ZIP and the `/nodes/` alias |
| `47a9a9f919f0602fc9f7ac82ac285c25b89ef1a2` | Empty-state reasons aligned with capture |
| `27d06b7e389aab3ab7b320da071b55aa88acd653` | Decision and completion calls |
| `5d71498f8e9e27313b5a40a0fcf3324afe5f5b4f` | Stable links across retries |
| `7409164867e83cb71b30af60bd9aa4752c99c4c3` | S3 store |
| `75fed0a18ba3279fecb8df1f09690ee73a652107` | Postgres store |
| `2b127fd45c3a1eeec06986a98497b4555de537b0` | One-shot prompt provenance |
| `6c860df27cff2e5daf3ec9826aee6c76f1f777f8` | Eval replay from retained artifacts |

Later issues (#134 prune, #147 traces, #171 per-call records, #172 read paths) extend the same store. They are on this tip and are what the table cites where the behavior moved past the original #110 commits.

## Remaining uncertainties

- GitHub #110 is still open on the public page, labeled `status:review`. This investigation did not comment, label or close it.
- No live review run was executed, so this does not prove a particular production instance has `Review:Artifacts:Path` or `Store` set. With the file store and no path, `Enabled` is false and the panel stays on the empty state.
- The client fake still returns the old one-shot sentence (`client/src/features/review/fake/fakeReviewApi.ts:330-331`). The panel reads the server list, not that fake, when it talks to the API.

## Not done, noted

Two cache-section sentences still say #110 object storage is not built (`docs/features/012-review-engine/getting-started.md:4203`, `docs/features/012-review-engine/design.md:1293`), and `design.md:763` still groups per-call records with unbuilt summary data functions. The artifact section at `getting-started.md:3692-3819` matches the code. A doc correction only.

## In-flight overlap

No remaining slice. The named in-flight areas (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `SessionReconciliation*`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, `CliProfile*`, `ReviewIdentity*`, `ReviewService.cs` team resolution) do not block closing this card.

## Verdict

All six proposal points are met on `45525060d8c1f906388394f474447665e7ee33d4`. Close CARD-2234 Done. `next: none`.
