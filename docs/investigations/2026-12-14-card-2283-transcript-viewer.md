# CARD-2283 agent transcript viewer

Date: 2026-12-14. Checkout: `feat/card-task-3c3d3df9` at `832af806d737a266bf30aaed0ca60f6b331cc48c` before this document. Board reads are live.

## Outcome

Confirmed: the viewer CARD-2283 asks for is already in this checkout, landed as GitHub #147 (the card's own `external` id). The card is still Backlog. The board search `transcript viewer` returned no other open viewer card. There is no remaining embed to design.

The open card is a board lag, not a missing renderer. Live Codex and Grok sessions still show fewer tool spans than a review artifact of the same format, because the session trace reads stored `TranscriptEntry` rows and those normalizers drop ordinary tool results. That is a normalizer limit, not a missing viewer.

## Board overlap

`scripts/antiphon card search 'transcript viewer' --board Antiphon --all` returned 7 cards on board `8988ca03-7414-47ad-b0b6-51556c701703`.

| Card | Column | Relation |
|---|---|---|
| CARD-2283 | Backlog | This card. External #147. Id `f734bf20-2837-407e-b540-2b5efa407584`. |
| CARD-2232 | Done | The 2026-12-03 investigation (`docs/investigations/2026-12-03-agent-trace-viewer.md`) that chose a built-in viewer and OTLP. |
| CARD-2356 | Done | Full-screen transcript page (`/reviews/:runId/executions/:executionId/transcript`). |
| CARD-2320 | Done | Run Trace tab cost and cache-token display. |
| CARD-2328 | Done | Stored model-call records linked from spans. |
| CARD-2330 | Done | Rejected decision-call status text. |
| CARD-2385 | Done | PR explainer deck. The search hit the word; it is not a transcript viewer. |

## What the client has today

One Mantine port of AgentPrism draws every trace. It is not the upstream UI.

| Surface | What it draws | Where |
|---|---|---|
| Session panel | Live chat stays the default. A "Trace view" toggle loads `GET /api/sessions/{id}/transcript/trace`. Off when the panel is given static entries. | `client/src/features/agents/SessionTranscriptPanel.tsx` lines 181–185 and 365–387; `SessionTranscriptTrace.tsx` lines 7–33 |
| Node panel | After "Show raw input and output", the Transcript tab is the span tree. Raw JSON lines are the other tab. | `client/src/features/review/run/workflow/ExecutionRawArtifacts.tsx` lines 72–103; `ExecutionTranscriptTrace.tsx` lines 6–29 |
| Full-screen page | Same execution trace, shareable URL, content state in the query. | `client/src/App.tsx` route `reviews/:runId/executions/:executionId/transcript`; `ExecutionTranscriptPage.tsx` |
| Run Trace tab | Opens on the span tree (`format=otlp`). Waterfall is the other view. "Include sessions" sends `sessions=true`. Content off until "Show content". | `client/src/features/review/run/trace/TraceTab.tsx` lines 27–78 |

The port lives in `client/src/features/trace-viewer/` (`TraceViewer.tsx`, `TraceTreeView.tsx`, `TraceDetailsView.tsx`, `traceModel.ts`). `client/package.json` lines 22–23 depend on `@evilmartians/agent-prism-data` and `@evilmartians/agent-prism-types` at `1.0.0` only. A search of `client/` found no Tailwind. The MIT notice is `client/src/features/trace-viewer/LICENSE`.

The port adds two things the card called out as upstream limits: a virtualised tree (`TraceTreeView.tsx` lines 253–277; `TraceViewer.test.tsx` lines 8–18 asserts a 2,000-span trace renders under 100 rows) and a Diff tab (`TraceDetailsView.tsx` lines 9 and 159).

## Transcript data and APIs

One-shot is not an `AgentKind`. It is a review CLI attempt whose stream is a retained artifact. Codex and Grok are both agent kinds (live sessions) and artifact formats (review captures). `AgentKind` is `Raw`, `ClaudeCode`, `Codex`, `OpenCode`, `Grok` (`server/Domain/Enums/AgentKind.cs` lines 3–9). OpenCode and Raw use the same session-row mapper; their normalizers were not read separately.

### Stored session rows (every kind)

The runner tails a native file and publishes normalized rows. The server stores them as `TranscriptEntry` (`server/Domain/Entities/TranscriptEntry.cs` lines 10–78): sequence, kind, uuid, parent uuid, timestamp, role, text, tool name, tool input, tool use id, tool error, stop reason, API call id, input/output/cache tokens, API-error fields, model.

Kinds (`src/Antiphon.SessionRunner.Contracts/SessionRunnerContracts.cs` lines 474–506): `UserPrompt`, `QueuedUserPrompt`, `QueueEnqueue`, `QueueDequeue`, `QueueRemove`, `AssistantText`, `Thinking`, `ToolCall`, `ToolResult`, `TurnTitle`, `TurnEnd`, plus compact and restart markers further down the same type.

| Kind | Native file the tailer reads | What the normalizer keeps for the live trace |
|---|---|---|
| Claude Code | Session JSONL | Prompts, thinking, tool calls and results, usage per `ApiCallId`, compaction. Sidechain nesting is a property of the native JSONL adapter below, not of these rows. |
| Codex | Rollout JSONL | User, agent text, reasoning, turn brackets, token counts. `CommandExecution`, web search, `FileChange` and `McpToolCall` are dropped on purpose (`src/Antiphon.SessionRunner.Codex/CodexTranscriptNormalizer.cs` lines 276–282). |
| Grok | `updates.jsonl` | Prompts, message segments, thinking, every `tool_call`. A `tool_call_update` becomes a `ToolResult` only for a question tool (`src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs` lines 240–259). |

The session trace does not re-read those files. `SessionTranscriptTraceService` (`server/Application/Services/SessionTranscriptTraceService.cs` lines 10–42) loads the first 20,000 stored rows and calls `ReviewTraceMapper.MapAgentSession`. That mapper emits `chat {model}` per `ApiCallId` and `execute_tool {tool}` per stored `ToolCall` (`server/Application/Review/ReviewTraceSessions.cs` lines 11–22). A Codex live trace therefore has chat spans and no tool spans. A Grok live trace has tool spans whose ordinary results are `unrecorded`.

Routes:

- Runner: `GET /sessions/{id}/transcript` (`src/Antiphon.SessionRunner/SessionReadLaunchRoutes.cs` line 22).
- Server rows: `GET /api/sessions/{id}/transcript` (`server/Api/Endpoints/SessionEndpoints.cs` lines 60–67). Client DTO: `TranscriptEntryDto` (`server/Application/Dtos/SessionTranscriptDto.cs` lines 9–35).
- Server trace: `GET /api/sessions/{id}/transcript/trace?format=otlp|jsonl&content=true` (same file, lines 69–80). Same callers as the row route. A signed-in user who is not on a repository-review endpoint and lacks the all-repos claim gets a masked not-found (`server/Api/Middleware/ReviewSignInGateMiddleware.cs` lines 37–39). The card's "403" is not what this gate throws.

### Review artifacts (one-shot, and native Codex and Grok)

`GET /api/review-runs/{id}/executions/{executionId}/trace` (`server/Api/Endpoints/ReviewRunEndpoints.cs` lines 472–479) maps retained attempt bytes, not `TranscriptEntry` rows. `TranscriptTraceAdapters` detects the format and dispatches (`server/Application/Review/TranscriptTrace/TranscriptTraceAdapters.cs`). Formats stamped on the attempt span: `claude-session`, `claude-stream-json`, `codex-rollout`, `codex-exec-json`, `grok-updates`, `unknown` (`docs/features/012-review-engine/api.md` lines 689–749).

| Format | Mapped |
|---|---|
| Claude session JSONL plus `subagents/` | Prompts, calls, thinking, tools, Task sidechain nested under the Task span, `structuredPatch` diff, compaction. |
| `claude -p` stream-json | Same shape; times spread across the `result` event's `duration_ms`; `total_cost_usd` and `modelUsage` on the attempt. |
| Codex rollout and `codex exec --json` | Calls, reasoning, function/command tools with exit codes, prompts, turn ends, compaction. |
| Grok `updates.jsonl` | Prompts, response segments, thinking, tool calls closed by `completed` or `failed`, turn usage, compaction. |

`TranscriptTraceAdapterTests` (`tests/Antiphon.Tests/Review/TranscriptTraceAdapterTests.cs` lines 8–98) carries a synthetic fixture for each of those five and asserts sidechain nesting, compaction and the failed tool. Those tests were not executed in this session.

The run trace `GET /api/review-runs/{id}/trace?sessions=true` (`ReviewRunEndpoints.cs` lines 461–470) adds delegated reviewers' session rows and one-shot reviewers' retained attempts under the run tree. Content stays off unless `content=true`. Both review routes carry `AllowRepositoryReview` (lines 470 and 479). The published contract for an out-of-scope id is a masked 404, not 403 (`docs/features/012-review-engine/api.md` lines 842–846).

Span names shared by every adapter: `invoke_agent`, `chat {model}`, `execute_tool {tool}` (`server/Application/Review/TranscriptTrace/TranscriptTraceSpans.cs` lines 39–42). Content keys the viewer reads are OpenInference `input.value` and `output.value`.

## AgentPrism, checked against the repository

Checked on 2026-12-14. No claim below is taken from the card text alone.

- **Licence.** `https://raw.githubusercontent.com/evilmartians/agent-prism/main/LICENSE` is the MIT licence, copyright 2025 Evil Martians, Yuri Mikhin, Ivan Eltsov, Gleb Stroganov, Kirill Yakovenko. The same text is `client/src/features/trace-viewer/LICENSE`. The npm readme for `@evilmartians/agent-prism-data` says MIT. The registry document for `@evilmartians/agent-prism-types@1.0.0` has no `license` field; the GitHub file is the licence.
- **What you install.** The README on `main` (`https://github.com/evilmartians/agent-prism`) still says **Alpha Release**, prerequisites React 19+, **Tailwind CSS 3**, TypeScript. The UI is copy-in (`npx degit evilmartians/agent-prism/packages/ui/src/components`). The only npm packages are `@evilmartians/agent-prism-data` and `@evilmartians/agent-prism-types`. There is no Mantine package and no published UI package.
- **Versions and size.** Registry `dist-tags.latest` for `agent-prism-data` is `1.0.0`, published 2026-10-08. Unpacked size 135,475 bytes, 123 files. `@evilmartians/agent-prism-types@1.0.0` unpacked size 33,980 bytes, 23 files. Together about 169 KB unpacked, not a minified client chunk. This session did not run a production client build, so the gzipped delta is unmeasured. The client already pins both at `1.0.0`.
- **Mantine.** Upstream UI is Tailwind 3 (README prerequisites; the closed PoC milestone also names Tailwind). The client has no Tailwind. The existing port is the fit the card asked for. Taking the upstream components as-is would add Tailwind 3, Radix, `react-resizable-panels` and `react-json-pretty` beside Mantine.
- **Limits that are still upstream's.** The README's component list has no diff view and no virtualised tree. GitHub issue #15 ("TreeView performance optimization") is still open on the repository issues list. The Antiphon port already virtualises and already has a Diff tab, so those card limits are handled here, not by waiting on upstream.
- **Recommendation.** It still holds, and it is already the implementation. Keep the data and types packages. Do not replace the Mantine port with the Tailwind copy-in.

## Acceptance against this checkout

| Card criterion | On this checkout |
|---|---|
| One-shot Transcript tab is a span tree, not raw JSON | Yes, once "Show raw input and output" is opened. The tree is the default tab; raw lines are the other tab. |
| Claude Task sidechain nested; compaction visible | Yes for retained session JSONL (`TranscriptTraceAdapterTests` lines 101–118). The live session toggle uses stored rows and does not run that adapter. |
| Failed tool flagged and rolled up | Yes in the viewer test (`TraceViewer.test.tsx` lines 21–36) and the Claude fixture. |
| Run Trace tab: run, iteration, node, reviewer, call; "Include sessions" | Yes (`TraceTab.tsx` lines 27–78). |
| Codex and Grok through the same view | Yes for retained rollout, exec JSON and Grok updates. Live session traces show only the rows in the table above. |
| Content off by default; redacted and capped when on | Yes. Out-of-scope review access is a masked 404, not the card's 403. |
| 2,000-span trace virtualised | Yes (`TraceViewer.test.tsx` lines 8–18). |
| No Tailwind | Yes. |
| MIT notice kept | Yes. |
| Adapter fixtures for Claude sidechain, stream-json, Codex rollout, Grok | Yes, plus a Codex exec fixture (`TranscriptTraceAdapterTests`). Not re-run here. |

The card's "Later" two-tree eval comparison is a separate route, already present as an aligned node table (`GET /api/review-evals/runs/{evalId}/trace-diff`, GitHub #130), not a second tree inside `TraceViewer`.

## Smallest first slice

None. Do not port AgentPrism again and do not add a second viewer.

Closing CARD-2283 is the board action. The label "Show raw input and output" hides a tree that is already the Transcript tab; renaming that button is copy, not a viewer slice.

## Size

Already present, counted with `wc -l` on this checkout: the nine trace-viewer files named above are 2,061 lines, before `traceAxis.ts`, `traceCost.ts`, `traceFixtures.ts` and `traceFormat.ts`. Those nine plus the transcript adapters, `ReviewTranscriptTrace.cs`, `SessionTranscriptTraceService.cs` and `TranscriptTraceAdapterTests.cs` are 6,582 lines. New viewer work is zero files.

## Not done, noted

If a live Codex or Grok session must show the same tool spans as its review-artifact adapter, change the normalizer or point the session trace at the native file; `CodexTranscriptNormalizer` drops those events on purpose so the working rule does not need a mid-turn signal.

## Uncertainties

- Adapter and viewer tests were read, not executed.
- Upstream virtualisation was judged from the README component list and from issue #15 still appearing open. The TreeView source was not opened.
- The gzipped cost of `@evilmartians/agent-prism-data` inside the client bundle was not measured.
- OpenCode and Raw normalizers were not read. The session trace stamps `antiphon.agent.kind` and otherwise maps whatever rows exist.
