# CARD-2161: generic AI workflows beyond pr-review (GitHub #69): acceptance check

Date: 2026-12-13. Read-only investigation against `origin/master` at
`fa1bfd756ddc813eb7f79600a181e85f13924e44`. The brief named 8682a5129, but this master was newer when fetched. No builds or tests were run.

## Verdict

Four of the five "Wanted" points are already on master (items 1, 4 and 5 landed under GH-63/GH-62
before 2026-12-01; item 3 landed in `81ec96cc6c`). **Item 2, non-PR workflow subjects, is still
open**, and commit `81ec96cc6c` says so in its message: "Not built: non-PR subjects (item 2), a CLI
flag for ReviewRun schedules, and a schedules UI."

The card's motivating case was the upstream watch-and-merge flow. It was later built as dedicated C#
(`ReviewSourceWatcher`, GitHub #68/#119, first slice `88bc1761ce`, 2026-12-01), not as a
workflow-engine graph.

## Per point

| # | Wanted | State | Evidence |
|---|---|---|---|
| 1 | Generic prompt node in YAML: template, named inputs, model chain, output schema, `onFailure` fallback | **Met** (Prompt kind) | `f4695139d8` (2026-11-30, "GH-63 S2 Prompt node kind executes through the completion chain with schema admission"). Control registration: `server/Application/Review/Workflows/ReviewWorkflowSteps.cs:64-65` (`ReviewNodeKind.Prompt`, completion chain, `AcceptsInputs`). Allowed YAML fields `inputs, chain, onFailure, fallback, outputSchema, prompt, context, timeout`: `ReviewWorkflowValidator.cs:236-239`. Validation of template tokens, inputs (max 8), schema and timeout: `ReviewWorkflowValidator.cs:241-275`. Execution: `server/Application/Review/Execution/ReviewPromptSteps.cs:64`. Residual: no generic tool-using *agent* node. `Agent` is only the fan-out reviewer child (`ReviewWorkflowValidator.cs:105`). `Extension` nodes (`ext.<name>`, `ReviewWorkflowSteps.cs:63`, #103) cover external tools. |
| 2 | Subjects that are not PRs (external source, repo path, nothing) | **Open** | See "Gap" below. `ReviewHost` is still only `GitHub, Local` (`server/Domain/Enums/ReviewEngineEnums.cs:7-11`). |
| 3 | Manual and cron triggers per workflow | **Met** | `81ec96cc6c` (2026-12-01, "cron and manual triggers per workflow (ReviewRun schedule kind, workflowRevisionId)"). Manual: `POST /api/review-runs` takes `workflowRevisionId`, checked in `NamedRevisionAsync`, `server/Application/Review/ReviewService.cs:2340-2358`. Cron: `ScheduleKind.ReviewRun` with `ScheduledReviewRunRequest(Host, Repo, PrNumber?, BaseSha?, HeadSha?, WorkflowRevisionId?, DryRun)`, `server/Application/Dtos/ScheduleDtos.cs:174-185`, and `server/Application/Review/ScheduledReviewRuns.cs`. Residual, per the commit message: no CLI flag for ReviewRun schedules and no schedules UI. Triggers still need a PR or Local commit-pair subject (item 2). |
| 4 | Save, version and activate revisions through the API | **Met** (GH-62) | `f3db9e77d0` (2026-11-30, "GH-62 S2: save a validated workflow revision at instance or repository scope; fresh intake pins the narrowest"). Routes: `POST`/`GET /api/review-workflows/revisions`, `server/Api/Endpoints/ReviewWorkflowEditorEndpoints.cs:17-30`. `GET /api/review-workflows/revisions/{id}`: `server/Api/Endpoints/ReviewRunEndpoints.cs:673`. Save validates, takes a scope lock and refuses a stale `baseRevisionId` unless `force`: `server/Application/Review/ReviewWorkflowEditorService.cs:34-118`. Activation is "newest at the narrowest scope": `SelectIntakeRevisionAsync`, `ReviewService.cs:2369-2400`. Next-round scope: `ReviewWorkflowEditorService.cs:40-53`. There is no separate activate or rollback verb; rollback means saving the older graph again. |
| 5 | Validator rejects `run:` names with no step | **Met** | `b35f8e6d96` (2026-11-27, "validate workflow steps and expose effective policy"). `ReviewWorkflowValidator.cs:74` resolves via `ReviewWorkflowSteps.Find`. `:122-125` emits `unknown-step` ("Node '…' has no registered step '…'"), and `:126-127` emits `KindMismatch`. The card's "Today" note that `StepNames` is unused is stale. |

## Gap (item 2): every run is still a PR or a Local commit pair

Places that hard-wire the subject to a code change:

- **Entity:** `ReviewRun.SubjectId`/`Subject` is required (`server/Domain/Entities/ReviewEngine.cs:57-58`). `ReviewSubject`
  carries `Host`, `Repo`, `PrNumber`, `BaseRef/HeadRef/BaseSha/HeadSha` (`ReviewEngine.cs:9-43`).
- **Request shapes:** `CreateReviewRunRequest(ReviewHost Host, string Repo, int? PrNumber, BaseSha, HeadSha, …)`
  (`server/Application/Review/ReviewDtos.cs:679`), and `ScheduledReviewRunRequest` has the same fields (`ScheduleDtos.cs:178-185`).
  `ReviewService.CreateRunAsync` is at `ReviewService.cs:246-266`.
- **Fixed entry:** a saved graph must have exactly one node running `Intake` with id `intake`
  (`ReviewWorkflowEditorService.cs:168-177`, `ReviewWalk.EntryRun = "Intake"` at `server/Application/Review/Execution/ReviewWalk.cs:154`,
  router `server/Application/Review/Workflows/ReviewWorkflowRouting.cs:9`). Intake reads a PR or commit pair through the code host
  (`server/Application/Review/ReviewIntake.cs:66-71`, `server/Application/Review/Execution/ReviewIntakeSteps.cs:29-34`).
- **Walk state:** `ReviewWalk` is keyed on `(Run, ReviewIteration)` (`ReviewWalk.cs:145,181-184`). Iterations carry head/base SHAs.
- **Fan-out:** it always iterates the `GroupChecks`/`BuildPacks` outputs (`ReviewWorkflowSteps.cs:62` RequiredSteps;
  `server/Application/Review/Execution/ReviewReviewSteps.cs:295-303`), so a non-review graph cannot fan out over its own items.

## Overlap with in-flight areas

Work on item 2 would touch `ReviewService.cs` (intake and revision selection near `:246-266` and `:2340-2400`, next to the in-flight
`RefreshAsync`/`RequestRoundAsync`/`DecideAsync`/`SyncThreadsAsync`). It would also touch `ReviewIntake`/`ReviewIntakeSteps` (which read through
`ICodeHost`, also in flight) and the `ReviewRun`/`ReviewSubject` entity, which needs a migration. `ScheduleService`/`ScheduledReviewRunRequest`,
`ReviewWorkflowEditorService.EntryChange`, `ReviewWorkflowRouting`, `ReviewWorkflowExecutor` and the run UI/DTOs are touched too. It does not touch
RunnerTerminalSession, AgentSessionService, AgentTaskDispatcher*, PhoneHome*, HostStats*, ReviewIdentity*, ReviewViewer,
CurrentUserMiddleware, ReviewFixVerifier, ReviewThreadSync or the check parser/catalogue files.

## Recommendation

Close items 1, 3, 4 and 5 as done. Item 2 is a design-sized change, size L: a subject model, an entry or intake per subject kind, a
migration, fan-out over arbitrary items, and trigger/request shapes. It needs a Plan, starting with whether the operator still wants it
now that the motivating upstream flow exists as `ReviewSourceWatcher`. A first slice could be a `None` subject kind: a run with no code
subject whose graph has no `Intake` entry and only Prompt/Extension/gate nodes, with manual and schedule triggers.

## Remaining uncertainties

- GitHub issue #69's live state and comments were not read (`gh` is not installed on this runner). Whether the operator narrowed item 2
  there is unknown.
- The prompt node's `onFailure`/`fallback` semantics were checked against the validator field list and commit subject only, not by a run.

## Not done, noted

- Fix idea: add a `ReviewSubjectKind` (Code/None/Source) with a per-kind entry step and make `Intake` optional for non-Code subjects.
