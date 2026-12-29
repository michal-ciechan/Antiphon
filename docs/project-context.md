# Antiphon Project Context

This document is the project constitution. All AI coding agents and human developers MUST follow these conventions.

## Threat model (operator decision 2026-11-29)

> Antiphon runs in a HIGH-TRUST environment: a private network, a small number of known operators and users, NOT exposed to the public internet; most Antiphon data (task goals, results, transcripts, review packs, repository names, PR titles/authors/branches, run ids, timestamps) is not treated as secret between signed-in users.

Classify findings by their worst-case harm. If the worst outcome is “a signed-in colleague can see something,” record at most one **NOTE** or follow-up card. This covers read-side confidentiality and isolation across signed-in users, repositories, grants and identity issuers. Examples include disclosed names, titles, IDs and counts, timing or size differences that reveal existence, lack of byte-identical masking of “missing” and “denied,” identifiers in SignalR or other events, and overbroad read endpoints for signed-in callers. These findings never trigger another review round or require new masking layers, witnesses or mutants.

The following remain blocker classes:

- **Data loss or destructive actions**, including wrong files, databases or worktrees, cross-mount deletes and stale-generation overwrites.
- **Integrity**, including wrong or forged receipts, false delivery or confirmation, duplicate or lost prompts, lost tasks, double dispatch and corrupted state.
- **Availability**, including stalls, hangs, unbounded waits, stranded queues and leaked seats or processes.
- **Secrets, credentials and authentication**. Never print, log or commit secrets or credentials. Reject unauthenticated callers.
- **Write-side authorization** when a write can cause data loss or integrity damage.

**Sole ownership (CARD-2590).** A task owns its worktree for its lifetime. A checkpoint run likewise owns its run, output and evidence folders. Only git operations the owner runs, such as merges and commits, may touch them concurrently. Check each invariant once when admitting the path, before the first write or delete. Another process creating, linking, staging or replacing files there is **UNSUPPORTED** and can cause unexpected state and behaviour at the operator's own risk. A stale-generation overwrite that requires such an outside writer merits at most a **NOTE**. Never demand a TOCTOU recheck for it.

## Tech Stack

| Layer | Technology | Version |
|-------|-----------|---------|
| Backend runtime | .NET / ASP.NET Core | runtime target `net9.0`; SDK pinned by `global.json` (currently 10.0.204) |
| Backend API pattern | Minimal APIs (REST) | — |
| Database | PostgreSQL | 16 |
| ORM | EF Core (code-first) | — |
| Frontend framework | React | 19.x |
| Build tool | Vite | 8.x |
| UI components | Mantine | 8.x |
| Server state | TanStack Query | 5.x |
| Client state | Zustand | 5.x |
| Routing | React Router | 7.x (single package) |
| Real-time | SignalR | — |
| Containerization | Docker Compose | — |

## Naming Conventions

### Database (EF Core + PostgreSQL)

| Element | Convention | Example |
|---------|-----------|---------|
| Tables | PascalCase plural | `Workflows`, `Stages`, `GateDecisions`, `CostLedgerEntries` |
| Columns | PascalCase | `WorkflowId`, `CreatedAt`, `StageExecutionId` |
| Foreign keys | `{Entity}Id` | `WorkflowId`, `StageId` |
| Indexes | `IX_{Table}_{Columns}` | `IX_Stages_WorkflowId` |

### API (Minimal APIs)

| Element | Convention | Example |
|---------|-----------|---------|
| Endpoints | lowercase plural, kebab-case | `/api/workflows`, `/api/cost-ledger` |
| Nested resources | hierarchical | `/api/workflows/{id}/stages` |
| Route params | `{id}` | ASP.NET Core convention |
| Query params | camelCase | `?sortBy=createdAt&status=active` |
| JSON serialization | camelCase | C# `WorkflowId` -> JSON `workflowId` |

### C# Code

| Element | Convention | Example |
|---------|-----------|---------|
| Classes/interfaces | PascalCase | `WorkflowEngine`, `IChatClient` |
| Methods | PascalCase + `Async` suffix | `ExecuteStageAsync()`, `ApproveGateAsync()` |
| Properties | PascalCase | `WorkflowId`, `CreatedAt` |
| Private fields | `_camelCase` | `_workflowRepository`, `_eventBus` |
| Constants | PascalCase | `DefaultPollingInterval`, `MaxRetryCount` |

### TypeScript/React Code

| Element | Convention | Example |
|---------|-----------|---------|
| Components | PascalCase file + export | `WorkflowCard.tsx` |
| Hooks | `use` prefix, camelCase file | `useWorkflow.ts`, `useSignalR.ts` |
| Utilities | camelCase file | `formatDate.ts`, `parseMarkdown.ts` |
| Constants | UPPER_SNAKE_CASE | `SIGNALR_HUB_URL`, `DEFAULT_POLLING_INTERVAL` |
| Zustand stores | `use{Name}Store` | `useConnectionStore`, `useStreamingStore` |
| Query keys | Tuple arrays | `['workflows']`, `['workflow', id, 'stages']` |

### SignalR Events

| Element | Convention | Example |
|---------|-----------|---------|
| Event names | PascalCase verb+noun | `AgentTextDelta`, `WorkflowStatusChanged`, `GateReady` |
| Payloads | Typed DTOs, camelCase JSON | `{ workflowId, stageId, text }` |
| Correlation | All events carry `workflowId` | For routing and logging |

## Layer Boundaries (Onion Architecture)

**HARD ENFORCEMENT — violations break the architecture.**

### Backend

CARD-1729's staged solution split uses the ordered, first-match path map in
[`src/Antiphon.Analyzers/Layering/layers.txt`](../src/Antiphon.Analyzers/Layering/layers.txt)
as the future project boundaries; namespaces remain unchanged. `LayeringAnalyzer`
(`src/Antiphon.Analyzers`, which embeds the map and the grouped `allowlist.txt` beside it) fails
each server project's build on a type reference across an edge the map forbids, and on a stale row.
`C1729LayeringGuardTests` checks the tracked server paths: every file mapped, no dead rule, rows
naming tracked files.

```
server/
  Domain/           # ZERO infrastructure dependencies (no EF Core, no SignalR, no HTTP)
  Application/      # Depends on Domain only. Interfaces for external I/O seams.
  Infrastructure/   # Implements Application interfaces. All external I/O.
  Api/              # Composition root. Minimal API endpoints, middleware, DI wiring.
  Migrations/       # EF Core migrations (CLI-generated only)
```

- `Domain/` — Pure C#: entities, value objects, enums, state machine. ZERO external packages.
- `Application/` — Services, typed settings, DTOs, exceptions. Depends on Domain only. Interfaces ONLY for external I/O seams.
- `Infrastructure/` — EF Core, SignalR hub, git, LLM clients. Depends on Domain + Application.
- `Api/` — Composition root. Depends on all layers. DI wiring in Program.cs.

**Violation example:** If `AppDbContext` or `[JsonProperty]` appears in `Domain/`, the architecture is broken.

### Frontend

```
client/src/
  features/         # Domain feature folders (dashboard, workflow, gate, artifact, settings)
  shared/           # Reusable components, layout, shared hooks
  stores/           # Zustand stores
  api/              # TanStack Query hooks + API client functions
  hooks/            # Shared hooks (useSignalR, useAuth)
```

## Enforcement Rules

All AI agents and developers MUST follow these 13 rules:

1. **Follow naming conventions exactly** — see tables above (C# PascalCase, TypeScript camelCase, API kebab-case, DB PascalCase plural). No creative variations.

2. **Use concrete classes by default** — interfaces ONLY for external I/O seams: `IEventBus`, `IChatClient`, `IGitService`, `ICurrentUser`, `IStageExecutor`. No `IWorkflowService` + `WorkflowService` pairs. Owner decision 2026-12-01: a provider or backend integration boundary (the Herdr session backend; agent-kind integrations such as Codex) may also be an interface where the work behind it is in-process, so that the integration can live in its own project (`IHerdrLane`, [docs/herdr-sessions.md](herdr-sessions.md#herdr-boundary); `IAgentKindIntegration`, [docs/agent-kinds.md](agent-kinds.md#codex-boundary)).

3. **Respect layer boundaries** — `Domain/` has zero infrastructure dependencies. No EF Core, no SignalR, no HTTP, no external packages in Domain.

4. **Use `HttpException` hierarchy for all error responses** — never return status codes manually. Throw `NotFoundException`, `ConflictException`, `ValidationException`, `ForbiddenException`. Middleware maps to Problem Details.

5. **Push events through `IEventBus`** — never call SignalR hub directly from services. Services depend on `IEventBus` interface, not the hub.

6. **Use EF Core `AppDbContext` directly** — no repository wrapper pattern. EF Core DbContext IS the abstraction.

7. **Use `IOptions<TSettings>` for configuration** — never inject `IConfiguration` directly into services. Each feature gets a typed settings class. Only `Program.cs` touches `IConfiguration`. Admitted read retries use `Resilience` (`IOptions<ResilienceSettings>` / `IOptionsMonitor<ResilienceSettings>`), not EF Core `EnableRetryOnFailure`. The section and `Resilience__` environment variables are validated at startup; configuration may narrow the allowlists and the 120-second total budget. A configured allowlist replaces the built-in list. `Enabled: false` keeps a single attempt. Owner: [docs/resilience.md](resilience.md). `Postgres` (`Postgres__DisableJit`, default true) appends startup `-c jit=off` on the server's EF and health-check connection. `Postgres__DisableJit=false` restores JIT after a process recycle; there is no schema change. Hangfire and the administrative CREATE DATABASE connection keep the server default.

8. **Include `CancellationToken` as last parameter on every `Async` method** — API layer passes `HttpContext.RequestAborted`. Agent execution uses linked token source.

9. **Create EF Core migrations via CLI only** — `dotnet ef migrations add`. Never auto-generate.

10. **Use TanStack Query for all REST data** — never raw `fetch` + `useEffect`. API function in `api/`, query hook in feature folder, component consumes hook.

11. **Use Zustand stores for client state** — never React Context for frequently-changing state. Zustand for UI state, SignalR status, streaming buffer.

12. **No static state anywhere** — everything through DI. Only exception: `AsyncLocal` for Serilog correlation context.

13. **Follow SignalR -> Query Invalidation Mapping** — `useSignalRInvalidation` hook subscribes to SignalR events and calls `queryClient.invalidateQueries()` with mapped keys. All features benefit automatically.

### EF Core migrations

Operator rule (2026-11-07, reaffirmed 2026-11-08): "Migrations expand within a major and contract only at a major cut." Each new migration is also sorted after master's latest migration. The rule, its fixture guidance and the downgrade selector have one owner: [Additive migrations](testing-and-build.md#additive-migrations-operator-rule-2026-11-07).

## SignalR -> Query Invalidation Mapping

| SignalR Event | Invalidates Query Keys | Trigger |
|--------------|----------------------|---------|
| `WorkflowStatusChanged` | `['workflows']`, `['workflow', id]` | Workflow created, paused, resumed, abandoned, completed |
| `StageCompleted` | `['workflow', id, 'stages']`, `['workflow', id]` | Stage execution finishes |
| `GateReady` | `['workflow', id]`, `['workflows']` | Stage output ready for review |
| `GateActioned` | `['workflow', id]`, `['workflows']` | Gate approved, rejected, or go-back |
| `ArtifactUpdated` | `['workflow', id, 'artifacts']` | New artifact version created |
| `CascadeTriggered` | `['workflow', id, 'stages']`, `['workflow', id]` | Course correction cascade initiated |
| `ScheduleChanged` | `['schedules']`, `['schedules', 'agent', agentId]`, `['schedules', 'card', cardId]`, `['attention']` | Schedule created, patched, deleted, or a fire completed |
| `DispatchConcurrencyChanged` | `['dispatchConcurrency']`, `['agentTasks', 'pipeline']` | A committed PUT (event count in `DispatchConcurrencyWireTests.Revision_conflict_returns_current_revisions`); seed import (`DispatchConcurrencySettingsTests.Concurrent_initialization_writes_one_seed`: two concurrent initializers leave one `MockEventBus` event named `DispatchConcurrencyChanged`; not a recipient-delivery witness); client invalidation per `C506 V07 changed-event` (CARD-0506) |

## The record

Outstanding work belongs on the Antiphon board as a card (`scripts/antiphon card new --board <name> ...`),
not in a `TODO.md` file. Board and column identifiers are this deployment's data, not a portable
fact — name the board, do not hard-code its id.

Operational knowledge discovered in a session should be promoted into the tracked doc that owns the
topic before the session ends. The auto-memory system is a cache, not the record.
