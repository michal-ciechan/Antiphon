# Agent trace viewer and trace export format (GitHub #112)

Date: 2026-12-03. Status: investigation and proof of concept. The export route is code that has not been built or tested yet in this phase.
Related: #110 (keep raw reviewer input and output), #111 (capture session JSONL), #106 (Kafka events), #109 (show what is running), #94 (eval replays).

## Recommendation

1. **Build the viewer into the Antiphon client.** Make OTLP with the OpenTelemetry GenAI conventions the canonical export, with OpenInference attributes beside them.
   - Antiphon already has most of a viewer: a live, SignalR-tailed transcript panel (`client/src/features/agents/SessionTranscriptPanel.tsx`) that renders prompts, thinking, and tool calls with inputs, outputs and timings.
   - It already has normalised transcript rows (`TranscriptEntry`) and a run graph with per-node tokens and cost.
   - Only the client can apply Antiphon's per-repository read scope, live run state (#109) and run links without a second identity system.
2. **Add Arize Phoenix as the optional external backend**, fed by an OTLP exporter that is off by default.
   - Use it for ad-hoc analysis, cross-run search and experiment comparison.
   - It is a single container on the Postgres Antiphon already runs, with free OIDC and RBAC.
   - Langfuse is the alternative when an MIT licence or its session view matters more than running ClickHouse, Redis and S3.
3. **Keep the native JSONL transcripts as artifacts with an index** (#110, #111). Only the CLIs' own files are lossless, and no server-grade trace tool imports Claude Code or Codex JSONL natively.

The reasoning is in [Recommendation reasoning](#recommendation-reasoning).

## What Antiphon has today

| Evidence | Where | Kept? |
|---|---|---|
| Run, subject, iterations | `ReviewRun`, `ReviewSubject`, `ReviewIteration` (`server/Domain/Entities/ReviewEngine.cs`) | Yes |
| Node executions | `ReviewNodeExecution`: `NodeId`, `Iteration`, `Sequence`, `Kind`, `Status`, `ItemKey`, `Outcome`, `Provider`, `Model`, `Transport`, `InputTokens`, `OutputTokens`, `CostUsd`, `CostBasis`, `CliName`, `CliVersion`, `CacheStatus`, `CacheKey`, `CacheSavedUsd`, `InputsHash`, `StartedAt`, `CompletedAt`, `Summary`, `Warnings`, `OutputJson` | Yes |
| Decision-chain calls (categorise, select, verify, thread verdicts) | `DecisionCall` (chain, entry, provider, transport, model, outcome, questions, tokens, cost, basis, latency) | **Only aggregated** into the execution through `NodeUsage.From` and the summary text. A per-call breakdown is not stored. Since GitHub #128, Decision and Completion executions also store the bounded call list (plus start time) as `decisionCalls` in `OutputJson`; thread verdicts outside a workflow node still keep none. |
| Prompt-node chain calls (GH-63) | `PromptOutput.Attempts`: `PromptAttempt` (provider, outcome, model, tokens, cost, basis, `LatencyMs`) in `OutputJson` | Yes, metadata only; never the prompt or the response |
| Delegated reviewer brief and answer | The `AgentTask` with id `ReviewPackTaskIdentity.ForAttempt(run, iteration, group, execution, attempt)`: `Goal` and `Result`/`ResultFilePath` (GH-61 S-RAW, `GET .../artifacts`) | Yes. Task deletion defaults to off (`TaskRetentionDays = 0`) until CARD-2896 protects tasks still in use. |
| Delegated reviewer session | `AgentTask.AgentSessionId` → `AgentSession` → `TranscriptEntry` rows: kind, role, text, thinking, `ToolName`, `ToolInput` (truncated), `ToolUseId`, `ToolIsError`, `ApiCallId`, input, output and cache tokens, `Model`, `StopReason`, API-error stubs; `GET /api/sessions/{id}/transcript` | Yes (normalised). The verbatim JSONL file stays on the runner host. |
| Context pack | `ReviewContextPack` | Yes |
| One-shot CLI reviewer (`claude -p`, codex) input and output | none | **No** ("A one-shot CLI reviewer keeps no raw input or output", #110) |
| Decision, completion and prompt request and response bodies | none | **No** (#110) |
| One-shot CLI event stream and native session file | none | **No** (#111) |
| Partial transcripts of killed or timed-out sessions | Normalised rows up to the last tail only | Partly (#111) |
| Per-call wall-clock start times inside a node | none: only `LatencyMs` per Prompt call | **No**. The export reconstructs offsets. |
| Which fan-out started a fan-out item | Not a column; inferred from `Sequence` within the iteration | Inferred |

## Candidates

The facts were checked on 2026-12-03 from the linked pages. **UNVERIFIED** marks what could not be confirmed.

### General point on live tail

Standard OTel SDKs export a span only when it ends.

- Any OTLP backend shows the finished children of a run that is still open.
- No backend shows a span that is still open, unless the producer emits partial spans or start markers.
- Live tailing of an agent session therefore needs the transcript stream, which Antiphon already has (SignalR plus `TranscriptEntry`), not OTLP.

### Langfuse

- **Licence:** MIT core.
  - Free: SSO/OIDC (generic OAuth, Okta, Entra, Keycloak, Authentik) and org-level RBAC.
  - Enterprise only: project-level RBAC, **data retention**, server-side masking, audit logs and SCIM.
  - Sources: https://langfuse.com/pricing-self-host , https://langfuse.com/self-hosting/security/authentication-and-sso
- **Self-host:** web and worker containers, plus Postgres, ClickHouse, Redis/Valkey and S3/MinIO. https://langfuse.com/self-hosting
- **Ingest:** OTLP/HTTP at `/api/public/otel/v1/traces`, protobuf **and JSON**, with Basic auth (public and secret key). No gRPC. https://langfuse.com/docs/opentelemetry/get-started
  - It maps `gen_ai.*`, OpenInference (`llm.token_count.*`, `input.value`), `session.id` and `langfuse.*`.
  - Whether it reads `gen_ai.usage.cost` as cost is **UNVERIFIED**; the export also sets `antiphon.cost_usd`.
- **Views:** sessions (redesigned 2026-10), nested tree, agent graph (beta), and dataset and experiment comparison.
- **Claude Code:** official Stop-hook integration and plugin (https://langfuse.com/integrations/developer-tools/claude-code). It does not import Claude Code or Codex JSONL files.
- **Maintenance:** very active (v4.x). **Acquired by ClickHouse (2026-01-16)**, with MIT kept for core features (https://langfuse.com/blog/joining-clickhouse).
- **Behind a gateway:** OIDC is native. Header-based reverse-proxy auth is **UNVERIFIED** (not documented).

### Arize Phoenix

- **Licence:** **Elastic License 2.0** (source-available, not OSI). Self-hosting has no feature gates; the enterprise product is the separate Arize AX. https://github.com/Arize-ai/phoenix
  - ELv2 forbids offering Phoenix as a managed service. Internal use is fine.
- **Self-host:** **one container**, on SQLite or Postgres 14+. https://arize.com/docs/phoenix/self-hosting/architecture
- **Ingest:**
  - OTLP/HTTP `/v1/traces` on port 6006 is **protobuf only**; JSON gets a 415. https://arize.com/docs/phoenix/sdk-api-reference/traces
  - gRPC on 4317 (**UNVERIFIED** this session).
  - Its native schema is OpenInference. Since 15.10.0 (2026-05-15) it converts `gen_ai.*` spans at ingest. https://arize.com/docs/phoenix/release-notes/05-2026/05-15-2026-otel-semconv-conversion
- **Auth:** generic OIDC (`PHOENIX_OAUTH2_<IDP>_*`) with role mapping, plus LDAP. https://arize.com/docs/phoenix/self-hosting/features/authentication
- **Views:** sessions (`session.id`), span tree, agent span kinds, datasets and experiments. It does not import Claude Code or Codex JSONL.
- **Maintenance:** about 12.5k stars and frequent releases.

### OpenInference

Arize's span attribute specification: `openinference.span.kind` (LLM, CHAIN, TOOL, AGENT, …), `llm.model_name`, `llm.provider`, `llm.token_count.prompt/completion/total`, `input.value`/`output.value`, `llm.input_messages.*` and `session.id`.

- Phoenix, Langfuse and Opik all read it.
- The licence (Apache-2.0) and the exact current attribute list are **UNVERIFIED**; the spec page returned 404 this session.

### Comet Opik

- **Licence:** Apache-2.0, but **self-hosted Opik has no user management or SSO**; that is a Comet enterprise feature. https://www.comet.com/docs/opik/self-host/overview
- **Self-host:** MySQL, Redis, ClickHouse, ZooKeeper, MinIO, backend and frontend. Heavy.
- **Ingest:** OTLP/HTTP at `/api/v1/private/otel/v1/traces`. It maps `gen_ai.*` (`gen_ai.conversation.id` becomes a thread) and OpenInference. JSON support is **UNVERIFIED**.
- **Views:** threads, tree and experiments. It has a Codex integration through Codex's own OTel export.

### Helicone

- **Licence:** Apache-2.0. Proxy-first: requests are logged by routing them through it.
- **Acquired by Mintlify (2026-03-03) and in maintenance mode** (https://helicone.ai/blog/joining-mintlify).
- **Self-host:** Supabase, ClickHouse and MinIO. OTLP ingest is **UNVERIFIED**.
- **Out.**

### Agenta

- **Licence:** MIT outside `ee/`, which is under a commercial licence (SSO and RBAC likely there, **UNVERIFIED**). https://agenta.ai/docs/misc/opensource
- Its focus is prompt management and evaluation. OTLP ingest is claimed; the endpoint is **UNVERIFIED** (docs page 404).
- Weak as a trace viewer.

### Lunary

The main repository (`github.com/lunary-ai/lunary`) returned **404 on 2026-12-03**, and `lunary-py` is archived. **Out** for self-hosting.

### Jaeger v2 and Grafana Tempo with GenAI conventions

- **Jaeger:** Apache-2.0, CNCF, one binary built on the OTel Collector.
  - Takes OTLP gRPC and HTTP, including JSON (the standard receiver; not re-checked this session).
  - The GenAI-aware UI is a preview or plan (https://cncf.io/blog/2026/05/26/how-jaeger-is-evolving-to-trace-ai-agents-with-opentelemetry/).
  - It has trace compare (diff), but no token, cost or session rendering, and no built-in auth (put it behind oauth2-proxy).
- **Tempo:** AGPL-3.0. Needs object storage plus Grafana.
  - It has no GenAI rendering: you query `gen_ai.*` with TraceQL (https://grafana.com/docs/tempo/next/introduction/tempo-and-ai/).
  - Grafana OSS supports generic OIDC and auth-proxy headers (**UNVERIFIED** this session).
- **Both:** excellent at generic span trees, poor at agent sessions.

### Claude Code and Codex JSONL viewers

| Tool | Licence | Notes |
|---|---|---|
| claude-code-log (https://github.com/daaain/claude-code-log) | MIT | HTML, Markdown and TUI. Sub-agent branches, tokens, `serve --watch` live mode. Claude only. |
| claude-code-transcripts (https://github.com/simonw/claude-code-transcripts) | Apache-2.0 | Static paginated HTML and gist publishing. Claude only. |
| claude-code-history-viewer (https://github.com/jhlee0409/claude-code-history-viewer) | MIT | Desktop app plus a self-hosted web UI (`--serve`, Docker). Covers many assistants **including Codex**. Live updates **UNVERIFIED**. |
| claude-code-viewer (`@kimuson/claude-code-viewer`) | **UNVERIFIED** | Live web UI over `~/.claude/projects`. Not Windows. |
| claude-trace (https://github.com/badlogic/lemmy/tree/main/apps/claude-trace) | **UNVERIFIED** | Captures raw API traffic to HTML. |
| codex-transcripts, loupe, codex-logs | **UNVERIFIED** | Small alpha tools for Codex rollouts. |

All of them read a local `~/.claude` or `~/.codex` tree. None has multi-user auth, a per-repository scope or an API for embedding, and none knows Antiphon's run, node and reviewer structure. They are useful as format references and for one-off exports, not as an embedded viewer.

### The CLIs' own telemetry

- **Claude Code:**
  - Metrics and log events are on with `CLAUDE_CODE_ENABLE_TELEMETRY=1`.
  - **Beta traces** need `CLAUDE_CODE_ENHANCED_TELEMETRY_BETA=1` and `OTEL_TRACES_EXPORTER=otlp`. Spans: `claude_code.interaction`, `claude_code.llm_request`, `claude_code.tool`, and so on. Bash children inherit `TRACEPARENT`.
  - Content is redacted unless `OTEL_LOG_USER_PROMPTS` or `OTEL_LOG_TOOL_DETAILS` is set (https://code.claude.com/docs/en/monitoring-usage).
  - The span names are not GenAI semconv; whether it also sets `gen_ai.*` attributes is **UNVERIFIED**.
- **Codex:** an `[otel]` section in `config.toml` sets separate log, trace and metric exporters. The exact syntax is **UNVERIFIED** against OpenAI's own reference.
- **Consequence:** an Antiphon-launched CLI could be given `TRACEPARENT` and an OTLP endpoint so its spans nest under the reviewer span. Done for reviewers in GitHub #129 (follow-up 6 below).

### Built into the Antiphon client

- **Rendering:** `SessionTranscriptPanel` already renders a session with prompts, assistant text, thinking, tool calls with input, result, error and duration, and turn ends.
- **Live:** it tails live over SignalR, with backlog paging.
- **Run graph:** the run page has the workflow graph, the node side panel, raw artifacts (pack, brief, answer) and paged summaries.
- **Missing:** a waterfall or timeline view of the run trace, linking a reviewer node to its task's session transcript, run-to-run diff, and search across runs. The waterfall and the reviewer-to-session link were added in GitHub #124 (follow-up 1 below), and the run-to-run diff for evals in GitHub #130.

## Scores

Scale: 3 = strong, 2 = adequate, 1 = weak, 0 = missing. "Self-host/ops" scores lightness.

| Criterion | Langfuse | Phoenix | Opik | Helicone | Agenta | Lunary | Jaeger/Tempo | JSONL viewers | Built-in |
|---|---|---|---|---|---|---|---|---|---|
| Agent sessions: messages, thinking, tools, sub-agents, compaction | 2 (via spans; no JSONL import) | 2 | 2 | 1 | 1 | 0 | 1 | 3 (Claude) | 3 (Claude today; Codex and Grok rows exist) |
| Live tail of a running session | 1 (finished spans only) | 1 | 1 | 1 | 1 | 0 | 1 | 2 (watch modes, local) | 3 (SignalR today) |
| Nested run → node → reviewer → call, with tokens, cost and latency | 3 | 3 | 3 | 1 | 2 | 0 | 2 (no cost UI) | 0 | 2 (graph and node panel; waterfall to build) |
| Search and filter | 3 | 3 | 3 | 2 | 2 | 0 | 2 (TraceQL / tags) | 1 | 1 |
| Diff two runs (#94) | 2 (experiments) | 2 (experiments) | 2 | 0 | 2 | 0 | 2 (Jaeger compare) | 0 | 1 (findings export and eval scoring exist) |
| Self-hosted, light ops | 1 (ClickHouse, Redis, S3) | 3 (one container plus Postgres) | 0 | 1 | 1 | 0 | 2 | 3 | 3 |
| OIDC behind the gateway, per-repo scope | 2 (OIDC; no repo scope) | 2 (OIDC; no repo scope) | 0 | 1 | 1 (ee) | 0 | 1 (proxy only) | 0 | 3 (existing ReviewReadScope) |
| Retention and PII redaction | 1 (both enterprise) | 2 (retention settings, **UNVERIFIED** detail) | 1 | 1 | 1 | 0 | 2 (storage TTL) | 0 | 2 (DiagnosticsRedactor; retention per #110) |
| Ingest: OTLP, JSONL, API | 3 (OTLP JSON and protobuf) | 2 (protobuf only over HTTP) | 2 | 1 | 1 | 0 | 3 | 1 (JSONL files only) | 3 (owns the data) |
| Licence and maintenance | 2 (MIT, ClickHouse-owned) | 2 (ELv2, active) | 2 | 0 | 1 | 0 | 3 / 2 (AGPL) | 1 | 3 |
| **Total (of 30)** | **20** | **22** | **16** | **9** | **13** | **0** | **19** | **11** | **27** |

## Recommendation reasoning

- **No external tool renders Claude Code or Codex sessions from their JSONL in a multi-user, access-scoped server.** The JSONL viewers are single-user and local. The platforms need spans that the CLIs either do not emit (one-shot calls today) or emit in a beta, non-semconv form.
  - Antiphon already normalises Claude transcripts and tails them live.
  - Building the remaining pieces in the client — a waterfall from the trace export, and a reviewer → session transcript link — is a smaller job than running and securing a second product.
- **Access:** Antiphon's read model is per repository (`ReviewReadScope`, `RepositoryReviewEndpoint`). Langfuse, Phoenix and Opik scope by project at best, so embedding any of them would show every repository's prompts to anyone allowed in. The client keeps one access model.
- **Live and #109:** "what is running now" is a run-state question. The transcript stream already answers it, and OTLP backends cannot show open spans.
- **The external backend is still worth having for analysis:**
  - search across thousands of runs, latency and cost percentiles, and experiment comparison for #94.
  - Phoenix wins on operational cost (one container, the Postgres Antiphon already has, free OIDC) and reads both `gen_ai.*` and OpenInference.
  - Its HTTP endpoint is protobuf-only, so feed it through an OTel Collector or a gRPC exporter.
  - Langfuse scores close and is MIT, but brings ClickHouse, Redis and S3, and its retention and masking are paid.
- **Canonical format:** OTLP with GenAI semconv (still Development status; moved to `open-telemetry/semantic-conventions-genai` in v1.42, https://opentelemetry.io/docs/specs/semconv/registry/attributes/gen-ai/), with OpenInference duplicates. This is the one format every candidate except the JSONL viewers ingests.
  - The native transcript JSONL stays the lossless record per session, linked from the span (#110, #111).

## Canonical data format

### Trace and span identity

- **Trace id:** the run id as 32 hex characters (`run.Id.ToString("N")`). One trace per run, across iterations and rounds.
  - A long-lived run therefore grows one trace over days. Backends that bucket traces by start time still accept it, because each span carries its own times.
- **Span id:** the first 8 bytes of `SHA-256("antiphon:review-trace:v1:{runId}:{key}")`, where key is `run`, `iteration:{n}`, `node:{executionId}` or `call:{executionId}:{index}`.
  - Re-exporting gives the same ids, so a backend replaces spans instead of duplicating them, and a future live exporter and the batch export agree.
- **Resource:** `service.name = antiphon-review`, `antiphon.trace.schema = antiphon.review-trace.v1`. **Scope:** `Antiphon.Review.TraceExport`.

### Span tree

```
review {repo}#{pr}                               root, INTERNAL, CHAIN; gate events
└─ iteration {n} ({trigger})                     INTERNAL, CHAIN
   ├─ intake | delta | publish ...               Code/Wait/Join/Gate executions: INTERNAL, CHAIN
   ├─ categorise | select                        Decision/Completion with a model: gen_ai.operation.name=chat, LLM
   ├─ {prompt node}                              Prompt: CHAIN
   │  └─ chat {model}  (one per chain call)      CLIENT, LLM; timing derived from LatencyMs
   └─ review                                     FanOut: CHAIN
      └─ invoke_agent {group}                    Agent: gen_ai.operation.name=invoke_agent, AGENT
         ├─ event antiphon.agent_task            per attempt: task id and /api/agent-tasks/{id}
         └─ (?sessions=true, GitHub #127) session transcript spans: chat {model}, execute_tool {tool}
iteration 0 audit executions (review-run-close, reconcile) hang off the root.
```

### Attributes per span

| Span | GenAI semconv | OpenInference | Antiphon |
|---|---|---|---|
| Root | `gen_ai.conversation.id` = run id | `session.id` = run id, `openinference.span.kind=CHAIN` | `antiphon.run.{id,status,stage,round,dry_run,open,cli_profile,model_cache}`, `antiphon.workflow.{name,revision_id,hash}`, `antiphon.subject.{host,repo,pr,base_sha,head_sha}`, `antiphon.cost_usd` (`ReviewRun.CostUsd`), `antiphon.usage.{input,output}_tokens` roll-ups |
| Iteration | | `CHAIN` | `antiphon.iteration`, `antiphon.round`, `antiphon.iteration.{trigger,base_sha,head_sha}` |
| Every execution | | | `antiphon.node.{id,execution_id,kind,status,sequence,item,outcome,inputs_hash}`, `antiphon.iteration`, `antiphon.summary` (first 1,024 characters, redacted), `antiphon.in_progress`, `antiphon.transport`, `antiphon.cli.{name,version}`, `antiphon.cache.{status,key,saved_usd}`, `antiphon.decision.{change_kind,categories,selected_checks}` |
| Agent execution | `gen_ai.operation.name=invoke_agent`, `gen_ai.agent.name` = group, `gen_ai.agent.id` = execution id | `AGENT` | usage below |
| Model call (Decision/Completion leaf, Prompt call, Agent) | `gen_ai.provider.name` (and the deprecated `gen_ai.system`), `gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.usage.cost` (non-standard), `error.type` | `LLM`, `llm.provider`, `llm.model_name`, `llm.token_count.{prompt,completion,total}` | `antiphon.provider.alias` (GitHub #131), `antiphon.cost_usd`, `antiphon.cost_basis` (`actual` or `api-equivalent`), `antiphon.call.{index,outcome,latency_ms}`, `antiphon.timing=derived` |

Rules:

- **Usage only on leaves.** Tokens and cost sit only on model-call spans. Backends (Langfuse in particular) sum usage up the tree, so roll-ups use `antiphon.*` names.
- **Provider names (GitHub #131).** `gen_ai.provider.name` (and `gen_ai.system`) carries the semconv well-known value where Antiphon knows the vendor, and the stored alias otherwise; `antiphon.provider.alias` always carries the alias. `ReviewTraceProviders` (`server/Application/Review/ReviewTraceProviders.cs`) decides, from what Antiphon knows rather than from the alias text:
  1. A configured decision or completion provider with that id (`Review:Decisions:Providers`, `Review:Completions:Providers`, today's configuration, since a run keeps only the alias): `claude-cli` dialect by its `CliProfile` (none or `claude-code` is `anthropic`, `codex` is `openai`), `delegation` by its `AgentKind` (none is Claude Code), `anthropic-messages` by its base URL host or else `anthropic`, and every other dialect (`openai-chat`, the Jev dialects, seats) by its base URL host only. When both sections configure the id and name different vendors, this step gives nothing.
  2. The names the engine writes itself: `claude-cli`, `codex-cli`, `grok-cli` (the CLI profiles' reviewer providers) and `delegate-claudecode`, `delegate-codex`, `delegate-grok` (delegated reviewers) map to `anthropic`, `openai`, `x_ai`. `delegate-opencode` and `delegate-raw` run any model and stay as the alias.
  3. An alias that already is a well-known value (any case) is that value.
  4. Anything else, a proxy (LiteLLM, OpenRouter, a private gateway) or a seat, stays the alias.

  Base URL hosts: `api.anthropic.com` `anthropic`, `api.openai.com` `openai`, `api.x.ai` `x_ai`, `generativelanguage.googleapis.com` `gcp.gemini`, `*aiplatform.googleapis.com` `gcp.vertex_ai`, `bedrock*.amazonaws.com` `aws.bedrock`, `*.openai.azure.com` `azure.ai.openai`, `*.services.ai.azure.com`, `*.models.ai.azure.com` and `*.inference.ai.azure.com` `azure.ai.inference`, and the Mistral, DeepSeek, Groq, Cohere and Perplexity API hosts. `llm.provider` carries OpenInference's own name for the same vendor (`x_ai` is `xai`, `mistral_ai` is `mistralai`, `gcp.*` is `google`, `aws.bedrock` is `aws`, `azure.*` is `azure`); an alias passes through.
- **Status.** Failed or FailedContinued executions are `ERROR` with the redacted first summary line. Succeeded is `OK`; everything else is `UNSET`. A Prompt call whose outcome is not `ok` is `ERROR` with `error.type` set to the outcome.
- **Open work.** An open run, or a Running, Waiting or Pending execution, ends at export time and carries `antiphon.in_progress` or `antiphon.run.open`.

### Events per message and tool call (for session spans, follow-up)

When a reviewer's or delegate's transcript is attached under its `invoke_agent` span, map `TranscriptEntry` rows (or the native JSONL) as follows:

- **One `chat {model}` CLIENT span per `ApiCallId`.**
  - Usage is counted once per API call, as `TranscriptEntry` requires. Map `InputTokens` and `OutputTokens`, with `CacheReadTokens` and `CacheCreationTokens` to `gen_ai.usage.cache_read.input_tokens` and `gen_ai.usage.cache_creation.input_tokens` (attribute names **UNVERIFIED** against the current genai repo).
  - `Model` maps to `gen_ai.response.model` and `StopReason` to `gen_ai.response.finish_reasons`.
  - An API-error stub is `ERROR` with `error.type = ApiErrorClass`.
- **One `execute_tool {ToolName}` INTERNAL span per tool call.**
  - It runs from the `ToolCall` row to the matching `ToolResult` (`ToolUseId`).
  - Attributes: `gen_ai.tool.name`, `gen_ai.tool.call.id` and `gen_ai.tool.call.arguments`, opt-in and redacted; and `gen_ai.tool.call.result`, opt-in, redacted and capped. `ToolIsError` makes it `ERROR`.
- **Message content.** The current conventions carry content as the opt-in attributes `gen_ai.input.messages` and `gen_ai.output.messages`; the older per-message events are deprecated (**UNVERIFIED** detail).
  - Antiphon should keep content **off by default** in OTLP, matching Claude Code's own default.
  - The content lives in the transcript artifact. The span carries `antiphon.transcript.{session_id,sequence_from,sequence_to}` so a viewer can open the exact range.
- **Other rows become span events:**
  - thinking: `antiphon.thinking`, length only by default;
  - compaction boundary: `antiphon.compaction` with trigger `auto` or `manual`;
  - turn end: `antiphon.turn_end` with the stop reason;
  - queued prompts and queue operations: `antiphon.queue.*`.
- **Sub-agents** (Task tool sidechains) nest as `invoke_agent {subagent}` under the `execute_tool Task` span.

### Native JSONL artifact and index

- **Per session or call**, store the CLI's own bytes, gzip-compressed and redacted:
  - `transcript.jsonl.gz` (Claude `{CLAUDE_CONFIG_DIR}/projects/**/{sessionId}.jsonl`, a Codex rollout, a Grok session file); or
  - `events.jsonl.gz` for a one-shot `--output-format stream-json` stream.
- **Per run, keep `index.json`**: `{ schema: "antiphon.review-artifacts.v1", runId, traceId, items: [{ iteration, executionId, spanId, itemKey, attempt, taskId?, sessionId?, kind: "transcript"|"events"|"request"|"response", format: "claude-jsonl"|"codex-rollout"|"grok-session"|"stream-json"|"http-json", partial, capturedAt, byteOffset?, sha256, bytes, path }] }`.
  - The `spanId` is the export's id for that execution, which joins the artifact to the trace.
  - The path layout follows #110: `{yyyy}/{MM}/{dd}/{repo}/{pr}/{runId}/{iteration}/{node}-{item}/`.
- **The trace export's JSONL** (`format=jsonl`) is the flattened span stream with a header line. It is a convenience for `jq`, diffing and the eval scorer, not a replacement for the native transcripts.

## Proof of concept: `GET /api/review-runs/{id}/trace?format=otlp|jsonl`

### Code

| File | Status | Contents |
|---|---|---|
| `server/Application/Review/ReviewTraceExport.cs` | New | `ReviewTraceExportService`, `ReviewTraceMapper`, `ReviewTraceWriter` |
| `server/Api/Endpoints/ReviewRunEndpoints.cs` | Changed | The route |
| `server/Composition/AntiphonComposition.cs` | Changed | Registers the service |
| `tests/Antiphon.Tests/Review/ReviewTraceExportTests.cs` | New | Unit tests |
| `tests/Antiphon.Tests/Review/ReviewTraceExportApiTests.cs` | New | Integration test |

- **`ReviewTraceExportService`** loads the run with `IReviewStore.FindRunAsync(reads.ScopeFor(viewer), id, ReviewRunGraph.Detail, …)`. This is the same grant-before-load path as the run detail, so a missing or denied id is the same 404. The route carries `AllowRepositoryReview` and `Cache-Control: no-store`.
- **`ReviewTraceMapper`** is the pure mapping: no I/O, with "now" passed in.
- **`ReviewTraceWriter`** writes the OTLP/JSON encoding (hex ids; 64-bit integers and nanosecond times as strings) and the JSONL.
- No migration, no new storage, no new package and no csproj change.

The integration test follows `ReviewExecutionArtifactApiTests`. The route is in both API documents and in the read-scope table, as `ReviewEngineRouteDocumentationTests` requires.

### Loading a run into a viewer

Export a run (the server is on 17202 locally; in GitHub auth mode, send the session cookie):

```bash
curl -fsS "http://localhost:17202/api/review-runs/$RUN_ID/trace" -o trace.json
curl -fsS "http://localhost:17202/api/review-runs/$RUN_ID/trace?format=jsonl" -o trace.jsonl
```

**Langfuse** accepts OTLP/HTTP JSON directly. The keys come from the environment; never paste them on a command line that is logged:

```bash
curl -fsS -X POST "$LANGFUSE_HOST/api/public/otel/v1/traces" \
  -H "Authorization: Basic $(printf '%s:%s' "$LANGFUSE_PUBLIC_KEY" "$LANGFUSE_SECRET_KEY" | base64 -w0)" \
  -H "Content-Type: application/json" --data-binary @trace.json
```

**Phoenix** takes only protobuf over HTTP. Relay through an OpenTelemetry Collector, whose OTLP receiver accepts JSON:

```yaml
# otelcol.yaml (otel/opentelemetry-collector-contrib)
receivers:
  otlp:
    protocols:
      http: { endpoint: 0.0.0.0:4318 }
exporters:
  otlp/phoenix:
    endpoint: phoenix:4317        # Phoenix gRPC (port UNVERIFIED this session; 4317 is its documented default)
    tls: { insecure: true }
service:
  pipelines:
    traces: { receivers: [otlp], exporters: [otlp/phoenix] }
```

```bash
docker run -d --name phoenix -p 6006:6006 -p 4317:4317 arizephoenix/phoenix:latest   # pin a version in real use
curl -fsS -X POST http://localhost:4318/v1/traces -H "Content-Type: application/json" --data-binary @trace.json
```

Open http://localhost:6006. The run is one trace in project `default`, and its session is the run id.

**Jaeger v2** (all-in-one) takes the same `POST :4318/v1/traces` with JSON directly.

A backend that drops spans older than its retention window or ingestion horizon will not show an old run. **UNVERIFIED** per backend; re-export a recent run to check.

### Proof of concept on one real run

This phase did not build, run or query the server, so the proof of concept has not been run against a real run yet. In the build phase:

1. Run the tests listed below.
2. Pick one finished real run (`GET /api/review-runs?status=Closed`) and export both formats.
3. Post the OTLP export to a scratch Phoenix through the Collector above.
4. Record the span count and a screenshot reference in this section.

## Proposed follow-up issues

Not created; these are drafts.

1. **Review run page: trace waterfall and links to the viewer per node, reviewer and session.** Done in GitHub #124: the run page's **Trace** tab (`?tab=trace`; `client/src/features/review/run/trace/`), with an "Include sessions" switch for `sessions=true`, collapse and expand per span, and 300 rows at a time. A reviewer row's session button reads the task (`GET /api/agent-tasks/{id}`, an existing route) for its `agentSessionId` and opens `SessionTranscriptPanel` in a drawer. `Review:Trace:ViewerUrl` is a `{traceId}` URL template, checked at startup and sent to the client as `traceViewerUrl` on `GET /api/review-me`. Reference: the review engine's getting-started, "The run's trace: the Trace tab". Not done: per-node viewer links in the Workflow tab's side panel, and a one-shot (`cli`) reviewer's row has no session button (its transcript is the execution's artifact).
   - Add a Trace tab on the run page that renders `GET /api/review-runs/{id}/trace?format=jsonl` as a waterfall (run → iteration → node → call), with tokens, cost and latency per bar.
   - Each reviewer bar links to its task's session in `SessionTranscriptPanel`, through the `antiphon.agent_task` event's task id → `AgentSessionId`.
   - When `Review:Trace:ViewerUrl` is set, add an "Open in Phoenix/Langfuse" link built from the trace id.
2. **OTLP trace exporter for review runs, off by default.** Done in GitHub #125. The reference is the review engine's getting-started settings tables (`Review:Trace:Otlp`).
   - **Code:** `server/Application/Review/ReviewTraceOtlpExport.cs` holds:
     - `ReviewTraceOtlpPayload`, which picks the spans a node completion or a run finish carries;
     - `ReviewTraceProtobufWriter`, a hand-written OTLP protobuf encoding;
     - `ReviewTraceOtlpExporter`, the hosted service.
   - **Other code:** `server/Application/Settings/ReviewTraceOtlpSettings.cs` holds the settings, and `server/Infrastructure/Data/ReviewTraceExportFeed.cs` the scan. Tests: `ReviewTraceOtlpExporterTests`.
   - **Trigger:** a poll of committed review state, not the #106 outbox.
     - The outbox records events only while Kafka events are on.
     - It has one `PublishedAt` cursor, which the Kafka publisher owns.
     - A second consumer would need a migration.
     - The scan position is in memory, with a startup lookback, so a restart re-sends with the same ids rather than losing spans. Completions older than the lookback are lost unless `ReconcileOnFinish` sends the whole trace again.
   - **Protocols:** `http/json` and `http/protobuf`. `grpc` is refused at startup.
   - **Headers** come from a configuration key (`HeadersConfigKey`) and are never logged.
   - **Not done:** live export of a run's root and iteration spans before the run finishes, and coordination between replicas.
   - The original scope: add `Review:Trace:Otlp` with `Enabled` (default false), `Endpoint`, `Protocol` (`http/json`, `http/protobuf`, `grpc`), `Headers` from a secret reference, and `IncludeContent` (default false).
   - On each node completion, export that node's spans with the same deterministic ids, after the state change commits (or from the #106 outbox), with retry and no effect on the run.
   - Reuse `ReviewTraceMapper`. Add metrics for lag and failures.
3. **Capture one-shot CLI event streams and native session transcripts as run artifacts (#111 slice).**
   - Run `claude -p` with `--output-format stream-json --verbose`, and tee the stream to an artifact as it arrives.
   - Snapshot delegated sessions' native JSONL, partial and final, under the #110 store, with the `index.json` above.
   - Serve them with `GET /api/review-runs/{id}/executions/{executionId}/transcript?format=native|otlp`, redacted, capped and read-scoped.
4. **Session transcripts as GenAI spans: `chat` and `execute_tool` under the reviewer span.** Done in GitHub #127 for the trace export, behind `GET /api/review-runs/{id}/trace?sessions=true` (default off). Code: `server/Application/Review/ReviewTraceSessions.cs`; the reads are `IReviewStore.ReviewerSessionsAsync`, through the run's scope and windowed to each task. Not done:
   - Content stays off: no prompt, response, thinking or tool result text, only character counts and the tool arguments redacted and cut to 256 characters. `gen_ai.input.messages` and `gen_ai.output.messages` are not written.
   - Tool spans are siblings of the chat spans under `invoke_agent`; Task sidechains are not nested as sub-agents.
   - One-shot (`cli`) reviewers get none: the #111 snapshot keeps raw stream events without per-event times, and drops the middle of a long stream.
   - Codex transcripts record no tool calls (one `chat` span per turn only), and Grok's record results only for question tools.
   - The exporter (#125) includes them only with `Review:Trace:Otlp:IncludeSessions`, which is off by default.
   - Map `TranscriptEntry` rows to child spans as specified above: one chat span per `ApiCallId`, tool spans paired by `ToolUseId`, and compaction, thinking and turn-end events.
   - Include them in the trace export and the exporter when the session belongs to a reviewer or delegate task of the run.
   - Codex and Grok rows follow the same mapping where their transcript kinds allow.
5. **Persist each decision-chain call (`DecisionCall`) on its execution.** Done in GitHub #128: `decisionCalls` in the execution's output (at most 64 calls, 16 question names each, text cut to 128 characters, `decisionCallsOmitted` past the cap), one `chat` span per stored call, and the escalated calls' extra cost in the `ShowCost` footer.
   - Decision and Completion executions keep only aggregated usage and a summary string today, so the trace cannot show escalations (#104) call by call.
   - Store the bounded call list (chain, entry, provider, transport, model, outcome, questions, tokens, cost, basis, latency, start time) in `OutputJson`, as Prompt nodes already do.
   - The mapper then emits one `chat` span per call.
6. **Propagate `TRACEPARENT` and an OTLP endpoint into CLI reviewers and delegate sessions.** Done in GitHub #129, ahead of the exporter (#125), under its own switch.
   - Settings: `Review:Trace:Propagation` with `Enabled` (false), `OtlpEndpoint` (none; an absolute http(s) URL without user information, checked at startup), `CliTelemetry` (false; needs `OtlpEndpoint`) and `IncludeContent` (false). Reference: the review engine's getting-started settings tables.
   - With `Enabled`, every reviewer is launched with `TRACEPARENT` = `00-{run id as 32 hex}-{invoke_agent span id}-01`. The ids come from `ReviewTraceIds`, the same function `ReviewTraceMapper` uses, so the CLI's spans nest under the exported reviewer span.
     - One-shot (`cli`) reviewers, any profile: in the child process environment (`ClaudeCliRequest.LaunchEnvironment`, merged under the profile adapter's own changes).
     - Delegated (seat) reviewers: in the task's existing launch overlay (`LaunchEnvOverride`), the same channel `REVIEW_PACK_ACCESS` uses. No session runner change. As with any overlay, the task then gets a fresh process instead of a warm one.
   - With `CliTelemetry`, Claude Code reviewers (one-shot `claude-code` profile, or delegation `Kind` ClaudeCode) also get `CLAUDE_CODE_ENABLE_TELEMETRY=1`, `CLAUDE_CODE_ENHANCED_TELEMETRY_BETA=1`, `OTEL_TRACES_EXPORTER=otlp`, `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_PROTOCOL=http/json`. Inherited OTLP headers and trace-specific endpoint and headers are cleared, so the server's own collector credential does not reach the reviewer's endpoint.
   - Content flags (`OTEL_LOG_USER_PROMPTS`, `OTEL_LOG_TOOL_DETAILS`) are cleared unless `IncludeContent` is set.
   - **Not done: Codex's own spans.** Codex reads its exporter only from an `[otel]` section in `config.toml`, not from the environment, and Antiphon does not write a reviewer's Codex configuration. A Codex reviewer gets `TRACEPARENT` alone. A later option is a `-c otel.…` argument override, once the `[otel]` syntax is verified.
   - Off (the default), the launched command line and environment, and the delegate's create request, are exactly as before (`ReviewTracePropagationTests`).
7. **Trace diff for eval replays (#94).**
   - Add `GET /api/review-evals/runs/{evalId}/trace-diff?baseline=` that aligns two runs' spans by (iteration, node id, item key) and reports changes in outcome, model, tokens, cost and latency per node, plus nodes only in one run.
   - Render it next to the eval score. In an external backend, use its experiment comparison on the exported traces.
8. **Normalise provider aliases to GenAI `gen_ai.provider.name` values.** Done in GitHub #131; see "Provider names" above.
   - Map Antiphon provider and chain-entry aliases to well-known semconv values (`anthropic`, `openai`, `x_ai`, …) in the trace export, and keep the alias as `antiphon.provider.alias`.
   - Then cost and model dashboards in Phoenix and Langfuse group correctly.

## Unverified items

- Whether Langfuse reads `gen_ai.usage.cost` as cost, and the cache-token attribute names in the current genai conventions.
- Phoenix's gRPC port, its retention settings, and whether it shows spans of a trace that is still open.
- The OpenInference licence and the exact current attribute list.
- Opik's OTLP JSON support; Agenta's OTLP endpoint; Helicone's OTLP ingest.
- Whether Claude Code's beta traces set `gen_ai.*` attributes; the exact Codex `[otel]` syntax.
- Reverse-proxy header authentication for Langfuse and Phoenix; Grafana auth-proxy behaviour.
- The licence of `claude-code-viewer` and `claude-trace`; maintenance of the Codex viewers.
- The proof of concept has not been compiled, tested or run against a real run (edit-only phase).
