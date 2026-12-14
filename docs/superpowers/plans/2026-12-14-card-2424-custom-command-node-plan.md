# CARD-2424 custom command node

Plan date: 2026-12-14. Card CARD-2424 (Antiphon board, Backlog, GitHub #81 point 4). Stage: Plan. The brief required slices, a closed `### Checkpoints` table, red tests first, decisions, coverage IDs, and guards. It did not fold TestDesign and it did not say `next: code`.

Assigned tip at write time: `33badc2a632eff4aebad2bef56a10ada3ea233de` on `feat/card-task-cf9f11e6` (investigation `docs/investigations/2026-12-14-card-2424-custom-command-node.md` on master `72e8c1a044f353f297c3390516a0cf0d9f23bfa1`). Line numbers below are that tip.

TestDesign amendment (2026-12-14, task b2134331, base master `c9b55c8e394ab61b08e1f220089e7a944b7b42a2`): `## Verification design` and the `### Checkpoints` table below are amended in place and frozen for Code. The decisions, slices and fix design above are unchanged. The `getting-started.md` sentences cited as `:4756` and `:5054` are at `:4818` and `:5116` on that base; Code edits them by their text, not by line.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this runner (connection refused on `127.0.0.1:17202`). The checkpoints are portable Unit tests plus one in-process child. Omit `--runner` and `--platform`.

No session waits for input, so the parking release question does not apply (CARD-1083).

This plan does not close the card and does not split it. The analyse runner label, toolchain detection, and a time budget beyond the script launcher's 1–30 seconds stay on CARD-2216. Landing these slices leaves CARD-2424 open: the acceptance sentence that names a runner label is still unmet.

## Decisions

| ID | Decision and reason | Rejected alternative |
|---|---|---|
| D-1 | Add `ReviewNodeKind.Command` at the end of the enum (next ordinal, no explicit value). YAML kind `command`. It is a control kind, like Prompt: `run` is forbidden. The embedded `pr-review.yaml` does not gain a node. An overlay inserts it with the existing `insert` / `add` / `replace` operations once the kind parses. | A `kind: code` step named `Command`. That hides the new kind the card asks for and collides with the step registry. Folding it into `Extension` would keep the executable in server configuration and would not put the child in the head checkout. |
| D-2 | Omitted `onFailure` is `continue` for this kind only. An authored `continue` or `stop` is kept. `Review:Policy:OnFailure:<nodeId>` still wins, including a forced `stop`. `default` is rejected (no authored fallback document). The validator's no-callback fallback uses the same default, so a command node with an unlabelled successor validates and a command node with no outgoing edge is `missing-failure-route`. The executor already turns `Fail` plus `continue` into `FailedContinued` (`ReviewWorkflowExecutor.cs:528-571`). Do not add a second continuation path. | Leaving the global default `stop` (`ReviewWorkflowPolicy.cs:16`). The card's acceptance is that an omitted value continues. Treating `default` like an extension would invent a fallback body this node does not have. |
| D-3 | Two flags, both default false. `Review:CommandNodesEnabled` is new. `Review:ScriptExtensionsEnabled` stays the launcher registration. The step checks the command flag first and returns `command-nodes-disabled` without a checkout or a process. The runner then requires the script backend to be registered; if it is absent the status is `script-extensions-disabled` and it does not call `AddAsync`. A well-formed node still validates while the flags are off, so the next run stops launching immediately when a flag is turned off. Reviews continue because of D-2. | Rejecting the overlay while the flag is off. CARD-2164 would then keep the last good graph, and turning the flag off would not remove a node that was already accepted. Registering the script backend just because the command flag is on would turn on extension launches as a side effect. |
| D-4 | The executable is an absolute path that is also in `Review:ScriptAllowedExecutables` (ordinal on Linux, ordinal-ignore-case on Windows). Arguments are a YAML sequence of strings, at most 16, each at most 512 characters, total UTF-8 at most 4 KiB. The only placeholders are `{checkout}`, `{scratch}`, and `{headSha}`. `{headSha}` expands to the pinned iteration head. `{checkout}` and `{scratch}` expand inside the process launcher to the path the child sees. Any other `{...}` is a validation error. A string `command` or `shell`, or params `runner` or `label`, is a validation error. `UseShellExecute` stays false and arguments go through `ArgumentList`. | A shell string. A repo-relative executable (that would run a PR-controlled binary). Silently ignoring `runner` / `label` (those are CARD-2216 and must not look configured). A shell-filename denylist on top of the allowlist (an administrator who allowlists `bash` has opted into that binary; the node still will not parse a shell line). |
| D-5 | Timeout is whole seconds, 1 through 30. The node param wins when it is present. Otherwise `Review:CommandTimeoutSeconds` (default 10). A value outside 1–30 is a validation error on the node and `invalid-configuration` on the setting. It is not clamped. `acceptExit` is a list of 1–4 distinct integers 0–255, default `[0]`. Any other exit is `process-error` and stdout is discarded. YAML numbers arrive as `long` (`ReviewWorkflowYaml.ToValue`). | A per-node budget above 30 seconds, or a runner time budget. Both are CARD-2216. Treating every non-zero exit as success would hide crashes. Requiring a wrapper script to force exit 0 would be a second executable. |
| D-6 | `output` is required and is `sarif`, `findings`, or `jsonl`. Stdin is empty. Stdout and stderr stay at 16 KiB. Stderr is discarded. Over the cap the status is `response-too-large` and nothing is parsed. `sarif` goes through `ReviewSarif.Parse` and `ToFindings` with the repo's `ReviewSarifSettings` (default `MaxFindings` 20, off-diff dropped). `findings` is one JSON object checked by the same rules as `ReviewExtensionEvidence` (at most 32 findings; severity `blocker`/`major`/`minor`/`nit`; the file, line, message, and rule bounds in `HttpReviewExtensionRegistry.cs:246-259`). `jsonl` is one finding object per non-empty line, same field rules, at most 32 lines, and one bad line fails the node with no partial ingest. Collate reads succeeded command nodes only and adds group `command:<nodeId>`. | Raising the 16 KiB cap. The brief keeps the launcher caps; a real analyzer log that does not fit fails the node and the review continues. A named workflow output or edge label. The consumer is collate, the same place SARIF and extension findings already join. Parsing stdout after a rejected exit. |
| D-7 | The child runs against a detached worktree of the pinned head, cut by `IReviewCheckout` / `GitReviewCheckout` the same way the one-shot reviewers do (`CliReviewAgentRunner.RepoPath`, mirror under `Review:Agents:MirrorRoot`, `refs/pull/<n>/head` when the SHA is missing). The fetch credential stays in that git process's `GIT_CONFIG_*` environment (`ClaudeCliProcess.FetchEnvironment`) and is not a field on the command request. No repo path returns `checkout-unavailable`. A thrown checkout, including "the PR moved", returns `checkout-failed`. `RemoveAsync` runs in `finally` whenever the directory exists. The command node does not take a fork URL from YAML. | Copying the tree to drop the `.git` file (a second full checkout). Sharing one worktree across runs. Passing the git credential environment to the child. |
| D-8 | Command isolation is server configuration, `Review:CommandIsolation`, default `sandbox`. The node cannot ask for a mode. `none` is refused before checkout (`isolation-unavailable`) even though script extensions still allow it. `job-limits` and `sandbox` use the existing launcher meanings. A mode that cannot start (`job-limits` on Linux, `sandbox` without an absolute existing bubblewrap) is `isolation-unavailable` with no fallback to `none`. Linux `sandbox` adds `--ro-bind <worktree> /work/checkout`, `--chdir /work/checkout`, and keeps `--unshare-all` (no network) and the private `/tmp`. The main git directory is not in the bind set. `{scratch}` is `/tmp` there and the empty temp directory on Windows. The worktree bind is read-only. | Inheriting the script default `none`. Per-node isolation. A read-write mount of the worktree. Mounting the host git directory. |
| D-9 | The command child environment is cleared and then filled only from `Review:ScriptEnvironmentAllowlist`, except a denied name fails the call with `invalid-configuration` and no process. Denied, case-insensitive: `GH_TOKEN`, `GITHUB_TOKEN`, `GITHUB_PAT`, `GIT_ASKPASS`, any `GIT_CONFIG_COUNT` / `GIT_CONFIG_KEY_*` / `GIT_CONFIG_VALUE_*` / `GIT_CONFIG_PARAMETERS`, and any name containing `TOKEN`, `SECRET`, `PASSWORD`, `CREDENTIAL`, or `AUTHORIZATION`. This denylist applies to the command path only. Extension `InvokeAsync` is unchanged. The node summary and audit record status, isolation, and exit code. They do not record stdout, the environment, or a credential. | An empty environment (analyzers need `PATH` and runtime roots). A second allowlist. Stripping the denied name and continuing (the operator would not see that the allowlist is unsafe for commands). |
| D-10 | Windows `job-limits` and `sandbox` stay the existing Job Object and low-integrity token. That token can still read what the service account can read, including the worktree `.git` pointer, and can use the network (`http-extensions.md` script isolation). This slice does not add a Windows network filter or a filesystem filter. The docs say so. Linux without `bwrap` on `PATH` (this runner, 2026-12-14, `command -v bwrap` printed nothing) does not get a kernel-enforcement witness. The ordinary proof is the launcher argv recorded by a fixture wrapper. | Claiming Windows is sandboxed the way bubblewrap is. Blocking the slice on a real `bwrap` denial when this host has no `bwrap`. |
| D-11 | Seams: `IReviewCommandRunner` and `IReviewCommandProcess` in `server/Application/Interfaces/` (Core). `ReviewCommandSteps` in Application calls the runner. `ReviewCommandRunner` in Infrastructure composes `IReviewCheckout` and the process port. `ScriptReviewExtensionBackend` implements the process port and keeps `InvokeAsync` for extensions. The server project already references the script project. No new project reference and no new layering exemption. | One method on `IReviewExtensionBackend`. HTTP and MCP would have to grow a command. The workflow step calling `ScriptReviewExtensionBackend` directly. Application would then depend on the script assembly. |
| D-12 | While the kind line is edited, `docs/features/012-review-engine/api.md` lists the server enum, including the already-shipped `Prompt` and `Extension` and the new `Command`. The client `NodeKind`, `NODE_KIND_META`, and `WorkflowNodes` `KIND_ICON` gain `Command` and `Extension` so `tsc` and the graph icons match that line. No Extension behavior changes. The Storybook mock kind in `mockData.ts` is a separate union and stays as it is. | Leaving `api.md` missing `Prompt` and `Extension` on a line this card has to publish. A client-only `Command` while the doc still omits it. |

Deletion test for D-11: if the two ports were removed, `ReviewCommandSteps` would take a checkout and a process start, and `ScriptReviewExtensionBackend` would be called from Application. The ports stay because checkout and process start are external I/O, the script project may reference only Core, and HTTP/MCP must not implement a command. [Architecture principles](../../architecture-principles.md). [Layer boundaries](../../project-context.md#layer-boundaries-onion-architecture).

## Ground truth

| What the card assumes | What this tip does |
|---|---|
| A command node runs in the head worktree, with a time limit and a runner label, and parses SARIF, JSON lines, or a findings schema. Omitted `onFailure` continues. | `ReviewNodeKind` is `Code`, `Decision`, `Completion`, `Agent`, `FanOut`, `Join`, `Gate`, `Wait`, `Prompt`, `Extension` (`ReviewEngineEnums.cs:45-59`). No command kind. No review node has a runner label. |
| Overlay can insert a node (CARD-2164, on this master). | `ReviewWorkflowOverlay` inserts a node whose kind `TryParseKind` accepts (`ReviewWorkflow.cs:133-139`). `getting-started.md:4756` and `:5054` still say a custom command node is not built. `ReviewWorkflowOverlayReMergeTests.cs:332` pins the second sentence. |
| SARIF ingestion exists. | `ReviewSarif.Parse` (`ReviewSarif.cs:24-55`) and `ToFindings` (`:68-100`). `AnalyseAsync` (`:118`) only reads SARIF that already exists. Collate joins that step at `ReviewReviewSteps.cs:604-606`. |
| A findings record exists. | `ReviewExtensionEvidence` / `ReviewExtensionFinding` (`IReviewExtensionRegistry.cs:41-43`). The 32-finding check is private in `HttpReviewExtensionRegistry.Validate` (`:246-259`). Collate joins extension evidence at `ReviewReviewSteps.cs:618-644`. There is no JSON-lines parser. |
| A sandboxed launcher exists. | `ScriptReviewExtensionBackend`: absolute allowlisted executable, `UseShellExecute` false, cleared environment, empty temp directory, 16 KiB stdin/stdout, timeout 1–30 seconds, isolation `none` / `job-limits` / `sandbox` (`ScriptReviewExtensionBackend.cs:15-98`). The review worktree is not the working directory and is not a bubblewrap bind. `Review:ScriptExtensionsEnabled` defaults off (`AntiphonComposition.cs:1601-1605`). |
| A head checkout exists. | `IReviewCheckout.AddAsync` (`IClaudeCli.cs:167`) and `GitReviewCheckout` (`ClaudeCliProcess.cs:499-566`). Callers are the reviewer runners, not a workflow step. The fetch token is `GIT_CONFIG_*` on that git process only (`:663-674`). |
| Omitted `onFailure` continues. | Omitted `onFailure` is `stop` (`ReviewWorkflowPolicy.cs:16`). `continue` is already a legal value (`ReviewWorkflowValidator.cs:436-438`). |
| The published kind list matches the server. | `api.md:41` stops at `Wait`. `client/src/api/reviewEngine.ts:41` adds `Prompt` and still omits `Extension`. `WorkflowNodes.tsx:25-35` has no Extension icon. |

## Exact behaviour

A node:

```yaml
insert:
  - node: analyse
    between: "group -> packs"
    section: intake
    definition:
      kind: command
      description: Run the allowlisted analyzer on the pinned head.
      executable: /usr/bin/analyzer
      arguments: ["--format", "sarif", "{checkout}"]
      output: sarif
      acceptExit: [0, 1]
      timeout: 30
```

`onFailure` is omitted, so the policy value is `continue`. With both flags off, the node ends `FailedContinued`, summary starting `Failed, continued (onFailure: continue):`, status `command-nodes-disabled`, no checkout, no process, no findings. With both flags on, isolation `sandbox`, and the executable allowlisted, the runner checks out the pinned head (fetching `refs/pull/<n>/head` when the SHA is missing), the child is started with empty stdin and the expanded arguments, and a parsed SARIF result is stored for collate under `command:analyse`. A non-accepted exit, a timeout, an oversized stream, or a body that is not the declared format is `FailedContinued` and collate does not read it.

`{checkout}` is `/work/checkout` under Linux bubblewrap and the host worktree path on Windows. `{scratch}` is `/tmp` under bubblewrap and the empty temp directory on Windows. `{headSha}` is the pinned head and nothing else.

## Config and validation errors

Graph validation (overlay conflict, last good graph kept):

| Condition | Result |
|---|---|
| `kind` not a defined kind | `invalid-kind` (today's message, until D-1) |
| `run` set on a command node | `kind-mismatch`: the kind handles the node |
| `executable` missing or not fully qualified | `invalid-parameter` |
| `arguments` missing, not a sequence of strings, more than 16, an item over 512 characters, or UTF-8 over 4 KiB | `invalid-parameter` |
| a placeholder other than `{checkout}`, `{scratch}`, `{headSha}` | `invalid-parameter` |
| `output` missing or not `sarif`, `findings`, or `jsonl` | `invalid-parameter` |
| `timeout` present and not a whole number 1–30 (`long` or a decimal string rejected) | `invalid-parameter` |
| `acceptExit` present and not 1–4 distinct integers 0–255 | `invalid-parameter` |
| param `command`, `shell`, `runner`, or `label` | `invalid-parameter` |
| `onFailure` other than `continue` or `stop` | `on-failure` |
| command node whose failure outcome has no route | `missing-failure-route` |

Allowed params besides those fields: `title`, `fallback`, `overlay`, `overlayLayer`. Unknown other params are `invalid-parameter` so a typo is not stored as a silent extra.

Execution statuses, no process start unless the row says so:

| Status | When |
|---|---|
| `command-nodes-disabled` | command flag off or absent |
| `script-extensions-disabled` | command flag on, script backend not registered |
| `isolation-unavailable` | effective isolation is `none`, or the requested mode cannot start |
| `invalid-configuration` | executable not allowlisted, timeout setting outside 1–30, or the environment allowlist names a denied variable |
| `checkout-unavailable` | `RepoPath` is null |
| `checkout-failed` | `AddAsync` throws |
| `response-too-large` | stdout or stderr over 16 KiB; process tree killed |
| `timeout` | the deadline fires; process tree killed |
| `process-error` | exit not in `acceptExit`, or the process cannot start |
| `invalid-output` | body does not match `output` |
| `ok` | accepted exit and a parsed body |

The allowlist is checked at execution, not validation, because it is instance configuration and can change without a graph edit.

## Slices

### S1 — red admission tests

New `tests/Antiphon.Tests/Review/ReviewCommandAdmissionTests.cs` only. No production edit. The three methods assert the behaviour in V-1, V-2, and V-9 against today's parser and policy, so they fail. V-1 is one method: omitted `onFailure` continues, an authored `stop` stays stop, and an instance override wins.

### S2 — kind, policy, validation, docs, client

- `ReviewEngineEnums.cs`: add `Command` after `Extension`.
- `ReviewWorkflowSteps.ControlSteps`: register `Command` with an empty output list and `ReviewCommandSteps.RunAsync`.
- `ReviewWorkflowValidator`: the command arm (no `run`; the parameter rules above). `ContinuesOnFailure` treats an omitted command `onFailure` as continue when the callback is null.
- `ReviewWorkflowPolicy.OnFailure`: omitted command `onFailure` returns `continue` / `StepDefault`. Instance override and an authored value stay first.
- `ReviewCommandSettings` in `server/Application/Settings/`: `CommandNodesEnabled` false, `CommandIsolation` `sandbox`, `CommandTimeoutSeconds` 10. Bind from the `Review` section in `AntiphonComposition`.
- `ReviewCommandSteps.RunAsync`: flags only. Command flag off returns `NodeResult.Fail` with status `command-nodes-disabled` and a null output. Command flag on returns `script-extensions-disabled` until S4 wires the runner. No checkout and no process in this slice.
- Docs: replace the two "not built" sentences. `getting-started.md:4756` keeps the `AnalyseSarif` example and adds the command insert above, the two flags, the allowlist, empty stdin, the 16 KiB caps, omitted `onFailure: continue`, and the pointer that the runner label is CARD-2216. `:5054` replaces the last sentence with the kind, the two flags defaulting off, and omitted `onFailure` continuing. `api.md:41` becomes the server kind list through `Command`. `http-extensions.md` gains a "Command nodes" section after "Script isolation" with the boundary in D-3 through D-10, including the Windows residual. `.claude/skills/antiphon-review-extensions/SKILL.md` gains one sentence that a command node is a different kind and is off unless both flags are on.
- Client: `reviewEngine.ts` `NodeKind`; `reviewMeta.ts` `NODE_KIND_META` (`Command` label `command`, color `gray`; `Extension` label `extension`, color `blue`); `WorkflowNodes.tsx` `KIND_ICON` (a terminal icon for Command, a plug icon for Extension); `validateWorkflow.ts` `KINDS` includes both. `mockData.ts` is not edited.
- `ReviewWorkflowOverlayReMergeTests.C2164_ReviewService_trailing_parameters_and_getting_started_sentences`: replace the "still not built" assertion with the new `:5054` sentence. Leave the constructor assertions alone.
- `IReviewCommandProcess.RunCommandAsync` exists and returns `invalid-configuration` without a process, so S3's script test compiles. `InvokeAsync` is unchanged.

### S3 — red behaviour tests

`tests/Antiphon.Tests/Review/ReviewCommandNodeTests.cs` and one new method on `ScriptReviewExtensionBackendTests`. Production behaviour is still the S2 refusal, so these fail.

The script fixture grows a mode that is selected by an argument prefix anywhere on the command line, before the existing `argv.Length == 2` JSON-stdin path. In wrapper mode it writes the full argv and whether `GH_TOKEN` is set, then exits 0. In command-child mode it does not parse stdin, writes whether a nonce file in the current directory was readable and whether `GH_TOKEN` is set, then exits 0. The existing echo / invalid / overflow / delay modes stay on the length-2 path.

### S4 — checkout, parse, collate, sandbox mount

- Move the findings-record checks from `HttpReviewExtensionRegistry.Validate` into a public helper beside `ReviewExtensionEvidence`. The registry calls it. The command step calls it. Field limits stay the ones at `:246-259`.
- `ReviewCommandSteps` parses `output`, expands `{headSha}` only, calls `IReviewCommandRunner`, and on `ok` builds a `ReviewerOutput`. Failures pass a null output.
- `ReviewCommandRunner`: D-3, D-7, D-8's refusal of `none` before `AddAsync`, `RemoveAsync` in `finally` when the directory exists. It does not take `IReviewGitCredentials`.
- `ScriptReviewExtensionBackend.RunCommandAsync` shares the existing start / cap / kill path. Command-only differences: empty stdin, checkout bind and chdir, `{checkout}` / `{scratch}` expansion, accept-exit, credential denylist, refusal of `none` when a checkout is set. `InvokeAsync` keeps its JSON stdin, empty temp working directory, and current isolation default.
- `ReviewReviewSteps.CollateAsync`: after the extension loop, for each command node whose latest row is `Succeeded` and whose output has findings, add `(command:<id>, that output)`.
- Composition registers one script backend instance as both `IReviewExtensionBackend` and `IReviewCommandProcess` when `Review:ScriptExtensionsEnabled` is true. `IReviewCommandRunner` is always registered.

Do not edit `pr-review.yaml`, `ReviewService.cs`, `DeltaAsync`, `SimpleChangeAsync`, `SelectChecksAsync`, or the shipped-range section of `getting-started.md`.

## Overlap

CARD-2154 (`docs/superpowers/plans/2026-12-13-card-2154-review-thread-verdicts-plan.md`) edits `ReviewService.cs` (finish call near `:739`), the settings row near `getting-started.md:1847`, and `api.md` near the reconcile row (`:447` in that plan). This plan's `getting-started.md` hunks are `:4756` and `:5054`. Its `api.md` hunk is the `NodeKind` line at `:41`. It does not edit `ReviewService.cs`. If both touch `ReviewWorkflowSteps.cs`, the command registration is a new control-kind entry and is not the thread-verdicts step.

CARD-2418 is Backlog, revision 1, read on 2026-12-14. Its remaining work is OCI / CI / release-note resolvers, non-YAML bump detection in the delta step, the pack commit list, and deployment checks. The landed selection plan is `docs/superpowers/plans/2026-12-10-card-2185-shipped-range-selection-plan.md`. No later 2418 plan file is in this worktree. This plan does not edit those selection or delta methods. The only shared doc is `getting-started.md`, and not the shipped-range sentences.

CARD-2216 stays the runner label, toolchain, and any time budget above 30 seconds. A `runner` or `label` param is a validation error so it cannot be half-configured here.

CARD-2225's script isolation work is already on this tip (`ScriptReviewExtensionBackend`, default isolation `none` for extensions). This plan does not change that default. Command nodes refuse `none` on their own path.

TestDesign overlap check (base `c9b55c8e`):

- **CARD-2154 has landed.** `ReviewThreadVerdictSteps.Step` is registered in `ReviewWorkflowSteps.Steps`. The command entry goes in `ControlSteps` and does not edit the thread-verdicts line.
- **CARD-2418 now has a plan,** `docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md`. Its S7 registers an image reader beside `AddHttpClient<GitHubCodeHost>` in `server/Composition/AntiphonComposition.cs` (about `:1843`). This plan's composition hunks are the `Review` section binding (S2) and the script backend and runner registrations near `:1601-1605` (S4). Those are different hunks, and a land rebase resolves them textually. CARD-2418 also edits `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`, which holds `ScriptedCodeHost`. V-4 and V-7 use `ScriptedCodeHost` as it is, and no slice here edits that file.
- **The CARD-2452 repair branch** edits `server/Application/Review/ReviewFindingSync.cs` and `server/Application/Review/ReviewThreadVerdicts.cs`. No slice here touches those files, `ReviewThreadVerdictSteps.cs`, `IReviewFindingSyncStore.cs`, `ReviewFindingSyncStore.cs`, or their tests (`ReviewFindingSyncUnitTests`, `ReviewThreadVerdictTests`, `Phase9ReviewFindingSyncStoreTests`). If a Code diff touches any of them, that is scope drift and Review rejects it.
- `tests/checkpoint-retired-selections.json` is shared with CARD-2338, 2188, 2418 and 2448. The CARD-2424 edits change only this plan's own entry and its own `note` clause. Each sits on its own line, apart from the shared `note` line, so a concurrent edit to another clause of `note` is a one-line merge.

## Existing tests affected

CARD-1782 globs: `server/Domain/Enums/ReviewEngineEnums.cs` selects `persistence-model-checks` (`AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`). `client/src/api/reviewEngine.ts` selects `contracts` (`ContractSnapshotTests`, category OptIn, shared app and Postgres). No migration glob, no route glob, no remote-script glob, and no statement-budget glob matches the other files. `server/Migrations` contains no `ReviewNodeKind` text. The enum is stored as its integer ordinal. Do not add a migration. If `Current_model_matches_migration_snapshot` reports a pending model change, stop and report it; a migration is not the fix this plan allows.

`ContractSnapshotTests.Review_workflow_validation_problem_contract` snapshots malformed bodies, not the kind list. It is not a checkpoint row. Code does not boot the shared app for it. If a local read of `client/src/test/fixtures/contract/review-workflow-validation-problems.json` shows a kind list this change would alter, report that instead of recapturing.

| Existing test | Change | Row |
|---|---|---|
| `ReviewWorkflowOverlayReMergeTests.C2164_ReviewService_trailing_parameters_and_getting_started_sentences` | The "still not built" sentence becomes the D-12 sentence. Constructor pins stay. | CP-3 |
| `ScriptReviewExtensionBackendTests.Enforces_the_child_process_contract` | No expected change. Run after the launcher edit. | CP-11 |
| `AppDbContextModelTests` (11 methods) | No snapshot edit expected. | CP-4 |
| `SessionTranscriptSummaryMigrationInvariantTests` (2 methods) | No change expected. Dead Npgsql port, no live database. | CP-5 |

## Verification design

TestDesign b2134331 froze this section. The V/R/G/PC/CP ids are the plan's, so the retirement ledger keys in `tests/checkpoint-retired-selections.json` (CP-1, CP-2, CP-7, CP-9) stay valid. New rows and ids are appended. No row was renumbered.

### Inspection

| Bodies read | Boundary | Witness or exclusion |
|---|---|---|
| `ReviewWorkflowYaml.ParseNode`, `TryParseKind`, `ReviewWorkflowValidator` (the `ContinuesOnFailure` fallback at `:379`, the failure-route rule at `:359`, the Prompt arm at `:118`), `ReviewWorkflowPolicy.OnFailure` (`:9-17`), the `ReviewWorkflowOverlay` insert | graph parse and validation, in process | V-1, V-2, R-1, R-2, R-14 |
| `ReviewWorkflowSteps.ControlSteps` (`:58-66`), `ReviewExtensionSteps.RunAsync` and `Evidence` (`:98-104`), `ReviewExtensionTests.Extension_posts_named_inputs_and_review_context` (the in-process `ReviewWalk(services, null!, null!, ...)` pattern), `ReviewFileConventionsTests` (`CodeHostRouter([ScriptedCodeHost])` for the diff) | step execution over a fake runner and a scripted code host | V-3 to V-7 |
| `ReviewSarif.ToFindings` (`:69`) and `AnalyseAsync` (`:118-160`) | SARIF to findings, `MaxFindings` 20, off-diff count | V-4, R-6 |
| `ReviewReviewSteps.CollateAsync` (`:580-645`) | collate reads the context-read store, the diff, open findings and the policy. No test drives it in process; only `ReviewEndToEndApiTests` (shared app, PostgreSQL) reaches it | V-6 tests the selector collate iterates (below). The one-line call site is a residual (Out of scope) |
| `IReviewCheckout` (`IClaudeCli.cs:157-177`), `GitReviewCheckout` | checkout port | V-7 over a fake checkout. The real `git worktree add` is excluded (CARD-2216 owns runner placement; the one-shot reviewer tests already exercise `GitReviewCheckout`) |
| `ScriptReviewExtensionBackend` (all 192 lines), `ScriptReviewExtensionSettings`, `ScriptReviewExtensionBackendTests` and its `ScriptFixture` module initializer, `tests/expected-platform-skips.json` and `tests/test-execution-policy.json` rows for that class | child-process launcher, real child | V-8, R-4, R-9, R-10, R-17, R-19, R-20, R-21, CP-11 |
| `PlanCheckpointClassSelectionGuardTests` and `PlanCheckpointClassAudit` (it reads the first table under the first `### Checkpoints` heading and checks every class operand against `tests/**/*.cs` or the ledger; an unused ledger entry fails) | retirement ledger | R-18, CP-12, CP-13 |
| `getting-started.md:4818` and `:5116` (base `c9b55c8e`), `api.md:41`, `client/src/api/reviewEngine.ts:41`, `client/src/features/review/fake/validateWorkflow.ts:38-39` | docs and client types | V-9, R-11, CP-6 |
| `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests` | EF model | R-12 |

### Delivery inventory

None. The command node returns a `NodeResult` inside the walk. Its output is stored on the node's own `ReviewNodeExecution` row by the existing walk save, and collate reads it in the same iteration. No queue, event, outbox row, session input or acknowledgement is added or changed. No delivery or recovery guard is added, so there is no delivery positive control.

### Reachability preconditions for Code

A red row whose class does not compile is not red (`zero tests or build/fixture errors are not red`). So:

- **S1** `ReviewCommandAdmissionTests` names no new symbol. It parses YAML strings, reads `node.Kind.ToString()` as a string (`"Command"`), and compares diagnostic codes and `OnFailure(...).Value` as strings. At S1 the kind is unknown, so all three methods fail on assertions, not on compilation.
- **S2** adds the compile surface that S3 names, all refusing: `IReviewCommandRunner` with its request and result records (Core, D-11), a `ReviewCommandRunner` (Infrastructure) that returns `script-extensions-disabled` without a checkout, and `ReviewCommandSteps.Evidence(ReviewWalk)` (internal, the same shape as `ReviewExtensionSteps.Evidence`) that returns no groups. The plan already does this for `IReviewCommandProcess.RunCommandAsync`. `CollateAsync` iterates `ReviewCommandSteps.Evidence` in S4.
- **S3** test classes construct only those types, fakes of `IReviewCheckout`, `IReviewCommandRunner` and `IReviewCommandProcess`, `ScriptedCodeHost`, and `ScriptReviewExtensionBackend`.

### Proves it works now

| ID | Test | Layer and row | Recipe, variants, oracle | Reachability and classification |
|---|---|---|---|---|
| V-1 | `ReviewCommandAdmissionTests.Command_kind_parses_and_omitted_onFailure_continues` | Unit, CP-1 red, CP-2 green | Two-node document `analyse (command) -> done`, no `onFailure`. Oracle: validation has no diagnostics; `OnFailure(new ReviewPolicySettings(), node)` is (`continue`, `StepDefault`). Variant: authored `onFailure: stop` gives (`stop`, `WorkflowRevision`). Variant: instance map `analyse: stop` over an omitted value gives (`stop`, `InstanceOverride`). | Pure parse and policy, 0 process starts. Red at S1: the kind is unknown. Safety: G-1, G-2. |
| V-2 | `ReviewCommandAdmissionTests.Shell_string_runner_label_and_bad_arguments_are_rejected` | Unit, CP-1, CP-2 | One minimal document per case. Each asserts a diagnostic with the exact code on node `analyse` and no `invalid-kind`. `invalid-parameter`: `command: "x"`, `shell: "x"`, `runner: r`, `label: l`, `executable: bin/analyzer`, no `executable`, `output: xml`, no `output`, `timeout: 31`, `timeout: 0`, `timeout: "10"`, an argument `{token}`, 17 arguments, one 513-character argument, nine 512-character arguments (4,608 UTF-8 bytes), `acceptExit: [256]`, `acceptExit: [0, 0]`, `acceptExit: [0, 1, 2, 3, 4]`, `acceptExit: []`, unknown param `colour: red`. `kind-mismatch`: `run: AnalyseSarif`. `on-failure`: `onFailure: default`. `missing-failure-route`: a command node with no outgoing edge. Control case in the same method: the V-1 document has no diagnostic, so a validator that rejects every command node fails it. | 0 starts. Red at S1. Safety: G-3, G-4, G-16. Hygiene, asserted but not positively controlled: placeholder allowlist, argument count and size, `acceptExit` shape, unknown params, failure route (reason under Guard inventory). |
| V-3 | `ReviewCommandNodeTests.Disabled_flags_start_no_process` | Unit, CP-7 red, CP-9 green | Arm A, command flag off: the step returns `Fail`, status `command-nodes-disabled`, zero fake-runner calls. Arm B, command flag on, real `ReviewCommandRunner` built with the fake checkout and no `IReviewCommandProcess`: status `script-extensions-disabled`, zero `AddAsync`. Arm C (reachability control), both flags on, fake process registered, isolation `sandbox`, executable allowlisted: exactly one `AddAsync` and one `RunCommandAsync`. | 0 starts. Arm C is red at S3 because the S2 step never calls the runner, so the method is red at S3 although arms A and B already pass. Safety: G-5, G-6. |
| V-4 | `ReviewCommandNodeTests.Sarif_findings_and_jsonl_stdout_become_findings` | Unit, CP-7, CP-9 | Fake runner returns `ok` with stdout. A `ScriptedCodeHost` PR supplies a diff with right-side line `src/a.cs:3`. `sarif`: two results, one on `src/a.cs:3` and one on `src/a.cs:40` (unchanged), give one finding and summary off-diff count 1. `sarif` with 21 results on changed lines gives 20 findings and an over-cap count of 1. `findings`: one valid object gives one finding. `jsonl`: one valid line gives one finding. `findings` with 33 entries, `jsonl` with one valid line and one line `{"file":`, and `sarif` body `not json` each give `invalid-output`, a `Fail` result and a null output. Payloads are C# raw-string literals in the test. Review checks that each one reaches its stated branch. | 0 starts. Red at S3 (the S2 step refuses). Safety: G-8, G-9, G-26. |
| V-5 | `ReviewCommandNodeTests.Rejected_exit_timeout_and_oversize_continue_without_findings` | Unit, CP-7, CP-9 | Fake runner statuses `process-error`, `timeout` and `response-too-large`: each node result is `Fail` with that status in the summary and a null output; `OnFailure` for the node is `continue`, so the executor's existing path ends it `FailedContinued`. | 0 starts. Status mapping only; the backend decides exit acceptance, the cap and the deadline, so R-4 and R-20 sit on V-8. Red at S3: the S2 step returns `script-extensions-disabled` for every status. |
| V-6 | `ReviewCommandNodeTests.Collate_joins_a_succeeded_command_node_only` | Unit, CP-7, CP-9 | Run nodes: `analyse` latest row `Succeeded` with a `ReviewerOutput` holding one finding, and `lint` latest row `Failed` with a stale `ReviewerOutput` in `OutputJson`. `ReviewCommandSteps.Evidence(walk)` yields exactly (`command:analyse`, that output). | 0 starts. Red at S3 (the S2 selector is empty). Safety: G-11. |
| V-7 | `ReviewCommandNodeTests.Checkout_uses_the_pinned_head_and_a_fork_pull_ref` | Unit, CP-7, CP-9 | Iteration `HeadSha` `aaaa...` differs from the run's live head `bbbb...`. The step's request carries `aaaa...`, and an argument `--sha={headSha}` arrives as `--sha=aaaa...`. The runner's fake `AddAsync` receives the mirror path, PR number 42 and `aaaa...`. A thrown `ReviewAgentRunnerException` gives `checkout-failed`, zero `RunCommandAsync`, and one `RemoveAsync` because the fake created the directory. `RepoPath` null gives `checkout-unavailable` and zero `AddAsync`. `Review:CommandIsolation` `none` gives `isolation-unavailable` and zero `AddAsync`. `Review:CommandTimeoutSeconds` 31 gives `invalid-configuration` and zero `AddAsync`. After `ok` and after `process-error`, `RemoveAsync` runs once. Reflection: the request type has no property whose name contains `Credential`, `Token`, `Remote` or `Environment`, and `ReviewCommandRunner` has no constructor parameter of type `IReviewGitCredentials`. | 0 starts. Red at S3 (the S2 runner refuses). Safety: G-10, G-17, G-27. Defence in depth, asserted but not positively controlled: the runner's own `none` refusal and `RemoveAsync`. Structural: request shape. |
| V-8 | `ScriptReviewExtensionBackendTests.Command_checkout_is_read_only_and_has_no_credential_environment` | Unit, CP-8 red, CP-10 green, serial | Fixture: a temp root `r/` with worktree `r/wt/` holding `nonce.txt`; the parent process has `GH_TOKEN=canary` (set in the method, restored in `finally`); a marker path `r/started` that the fixture child writes when it starts. **Refusals, no start**: the allowlist names `GH_TOKEN` (`invalid-configuration`); isolation `none` with a checkout (`isolation-unavailable`); the executable is not in `ScriptAllowedExecutables` (`invalid-configuration`); on Linux, `sandbox` with no `ScriptBubblewrapExecutable` (`isolation-unavailable`). Each asserts the marker is absent. **Linux runs**: `ScriptBubblewrapExecutable` is a wrapper script under `r/` (`#!/bin/sh` then `exec <dotnet> <test dll> --antiphon-review-script-fixture=wrapper "$@"`, written, closed and chmodded before the first start). Wrapper mode records argv, whether `GH_TOKEN` is set, and the stdin length as JSON on stdout. Oracle: argv contains `--unshare-all`, the triple `--ro-bind <r/wt> /work/checkout`, and `--chdir /work/checkout`; no `--bind`; no argv element equals `r/` or another proper ancestor of `r/wt`; after `--`, the argument `{checkout}` arrives as `/work/checkout` and the argument `a b;echo x` arrives as one element; `GH_TOKEN` is unset; the stdin length is 0. **Windows runs**: isolation `sandbox` (low-integrity job), the child is the test host in command-child mode with working directory `r/wt`; it records that `nonce.txt` was readable, `GH_TOKEN` is unset and the stdin length is 0, and `{checkout}` arrives as the host path. **Both platforms**: a child argument `--fixture-exit=1` prints a SARIF-looking body and exits 1: `acceptExit` `[0]` gives `process-error` and null stdout, `[0, 1]` gives `ok` and that body. `--fixture-overflow` writes 17 KiB to stdout: `response-too-large`, null stdout. `--fixture-delay` sleeps 10 s with timeout 1: `timeout`. | 5 child starts per platform (the sh wrapper execs dotnet, so it is one process). The method never skips: the bind-set assertions exist only on Linux because Windows has no bind set (D-10 residual), so no `expected-platform-skips.json` entry and no NativeLinux row. Red at S3 (the S2 stub returns `invalid-configuration` for everything, so the `isolation-unavailable` variant fails). Safety: G-7, G-12, G-13, G-14, G-18 to G-25. |
| V-9 | `ReviewCommandAdmissionTests.Getting_started_names_the_command_node` | Unit, CP-1, CP-2 | `getting-started.md` contains the new `:5116` sentence and does not contain `custom command node is still not built` or `A custom command node is not built yet`. | 1 file read, 0 starts. Red at S1. Docs, not a safety guard. |

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | V-1: omitted `onFailure` is `continue`; authored `stop` stays `stop`; the instance override `stop` wins. |
| R-2 | V-2: a shell string, `command`, `runner` and `label` are `invalid-parameter` once the kind exists. A relative executable is `invalid-parameter`. |
| R-3 | V-3: both disabled paths make zero checkouts and zero process calls, while arm C proves the enabled path does call them. |
| R-4 | V-8: exit 1 with the default `acceptExit` is `process-error` and returns no stdout, even when stdout is SARIF; `[0, 1]` returns it. |
| R-5 | V-4: the 33rd finding and one bad JSON line store nothing. |
| R-6 | V-4: SARIF off the diff is not a finding. The 21st on-diff diagnostic is not a 21st finding (`MaxFindings` 20). |
| R-7 | V-7: a failed checkout starts no process and removes the directory it created. |
| R-8 | V-6: the group is `command:<nodeId>`, and a failed row with a stale body contributes nothing. |
| R-9 | V-8: a denied environment name and isolation `none` each start nothing. |
| R-10 | V-8: the worktree is bound read-only at `/work/checkout` and is the working directory. |
| R-11 | V-9 and CP-3: the old sentence is gone; the C2164 constructor pins still hold. |
| R-12 | CP-4 and CP-5: `HasPendingModelChanges` is false. No migration file is added. |
| R-13 | CP-11: the five existing extension cases still return `ok`, `invalid-output`, `response-too-large`, `timeout` and `invalid-configuration`. |
| R-14 | V-2: `timeout` 0, 31 and the string `"10"` are `invalid-parameter`. |
| R-15 | V-7: `Review:CommandTimeoutSeconds` 31 is `invalid-configuration`. It is not clamped and nothing is checked out. |
| R-16 | V-7: the checkout and `{headSha}` use the iteration's pinned head, not the run's live head. |
| R-17 | V-8: an executable that is not allowlisted, and a `sandbox` that cannot start, each start nothing and do not fall back to `none`. |
| R-18 | CP-12 and CP-13: `Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` is green after S1 and after S3. The retirement ledger has no unused entry and no unresolved row. |
| R-19 | V-8: the child does not see the parent's `GH_TOKEN`, and an argument with a space and `;` arrives as one argv element. |
| R-20 | V-8: 17 KiB of stdout is `response-too-large`, and a 1-second deadline over a 10-second child is `timeout`. |
| R-21 | V-8: the Linux argv has `--unshare-all` and binds nothing above the worktree. |

### Guard inventory

Every safety-critical guard is listed, each with exactly one positive control. There are 27 guards and 27 controls; none is missing and none is shared.

| Guard | Plan ref and invariant | Witness | Control |
|---|---|---|---|
| G-1 | D-2: an omitted command `onFailure` continues | V-1, R-1 | PC-1 |
| G-2 | D-2: an authored `stop` is kept | V-1, R-1 | PC-2 |
| G-3 | D-4: no `command` or `shell` string and no `runner` or `label` | V-2, R-2 | PC-3 |
| G-4 | D-4: the executable is fully qualified at validation | V-2, R-2 | PC-4 |
| G-5 | D-3: command flag off starts nothing | V-3, R-3 | PC-5 |
| G-6 | D-3: no script backend means no checkout | V-3, R-3 | PC-6 |
| G-7 | D-5 and D-6: an exit outside `acceptExit` discards stdout | V-8, R-4 | PC-7 |
| G-8 | D-6: over-cap findings or a bad line are not partly stored | V-4, R-5 | PC-8 |
| G-9 | D-6: command SARIF stays on the diff | V-4, R-6 | PC-9 |
| G-10 | D-7: a failed checkout starts no child | V-7, R-7 | PC-10 |
| G-11 | D-6: collate ignores a failed command row | V-6, R-8 | PC-11 |
| G-12 | D-9: an allowlist that names a denied variable starts nothing | V-8, R-9 | PC-12 |
| G-13 | D-8: isolation `none` does not start a command child in the backend | V-8, R-9 | PC-13 |
| G-14 | D-8: the worktree bind is read-only | V-8, R-10 | PC-14 |
| G-15 | D-11: an extension launch is unchanged (JSON on stdin) | R-13 | PC-15 |
| G-16 | D-5: the node `timeout` is a whole number 1-30 at validation | V-2, R-14 | PC-16 |
| G-17 | D-5: `Review:CommandTimeoutSeconds` outside 1-30 is refused at execution | V-7, R-15 | PC-17 |
| G-18 | D-4: the executable must be allowlisted at execution | V-8, R-17 | PC-18 |
| G-19 | D-9: the child environment is cleared before the allowlist fills it | V-8, R-19 | PC-19 |
| G-20 | D-8: an isolation mode that cannot start does not fall back to `none` | V-8, R-17 | PC-20 |
| G-21 | D-8: nothing above the worktree (its parent, the main git directory) is bound | V-8, R-21 | PC-21 |
| G-22 | D-8: the command sandbox unshares the network (`--unshare-all`) | V-8, R-21 | PC-22 |
| G-23 | D-4: arguments go through `ArgumentList`, never a shell line | V-8, R-19 | PC-23 |
| G-24 | D-6: command stdout over 16 KiB is refused and not parsed | V-8, R-20 | PC-24 |
| G-25 | D-5: the command deadline stops the child | V-8, R-20 | PC-25 |
| G-26 | D-6: command SARIF keeps `MaxFindings` | V-4, R-6 | PC-26 |
| G-27 | D-7: the checkout and `{headSha}` are the pinned iteration head | V-7, R-16 | PC-27 |

Changed from the plan's list: G-7 is now witnessed in V-8, because S4 puts exit acceptance in `RunCommandAsync` and a fake process cannot show it. G-9, G-10 and G-14 are narrowed to one property each, and the other halves are G-26, G-27 and G-21/G-22. PC-15's plan mutation (the credential denylist inside `InvokeAsync`) could not go red, because CP-11's allowlist names no denied variable. PC-15 now mutates the extension's stdin, which is what a shared-path refactor would break.

Asserted, not positively controlled (not safety-critical): the placeholder allowlist, the argument count and size bounds, the `acceptExit` shape and unknown params (input hygiene: an unknown placeholder stays literal and none of these reaches a shell); `missing-failure-route` (graph liveness, enforced by the existing route rule); the runner's own `none` refusal before checkout (defence in depth behind G-13); `RemoveAsync` after success (disk hygiene); the request and constructor reflection (structural, and G-12 and G-19 hold the behaviour); empty stdin and `{checkout}` / `{scratch}` expansion (function, not containment); extension `InvokeAsync` not applying the command denylist (compatibility).

### Positive controls

Each control is one compiling defect, run after land on the bound pack with a method-scoped filter `/*/*/<Class>/<ExactMethod>`. A compile error, a fixture error or zero executed tests is not red. Restore the source and run the same methods green.

| PC | Break (file: method) | Expected red: method at assertion |
|---|---|---|
| PC-1 | `ReviewWorkflowPolicy.OnFailure`: return `stop` for a command node with no authored value | `Command_kind_parses_and_omitted_onFailure_continues`: omitted value is `continue` |
| PC-2 | `ReviewWorkflowPolicy.OnFailure`: rewrite an authored `stop` on a command node to `continue` | same method: authored `stop` stays `stop` |
| PC-3 | `ReviewWorkflowValidator` command arm: drop the `command` / `shell` / `runner` / `label` rejection | `Shell_string_runner_label_and_bad_arguments_are_rejected`: `shell: "x"` is `invalid-parameter` |
| PC-4 | `ReviewWorkflowValidator` command arm: accept an executable that is not fully qualified | same method: `bin/analyzer` is `invalid-parameter` |
| PC-5 | `ReviewCommandSteps.RunAsync`: ignore `CommandNodesEnabled` | `Disabled_flags_start_no_process`: arm A has zero runner calls |
| PC-6 | `ReviewCommandRunner`: call `AddAsync` before checking for the process port | same method: arm B has zero `AddAsync` |
| PC-7 | `ScriptReviewExtensionBackend.RunCommandAsync`: accept any exit code | `Command_checkout_is_read_only_and_has_no_credential_environment`: `--fixture-exit=1` with `[0]` is `process-error` |
| PC-8 | the shared findings helper (or the jsonl parser): keep the first 32 findings, or the valid lines, instead of failing | `Sarif_findings_and_jsonl_stdout_become_findings`: 33 findings is `invalid-output` with a null output |
| PC-9 | `ReviewCommandSteps` SARIF path: build a finding from every parsed diagnostic instead of calling `ToFindings` (a null diff would drop every finding, so it is not this control) | same method, whose off-diff case runs first: the `src/a.cs:40` result is not a finding |
| PC-10 | `ReviewCommandRunner`: start the process when `AddAsync` throws | `Checkout_uses_the_pinned_head_and_a_fork_pull_ref`: zero `RunCommandAsync` |
| PC-11 | `ReviewCommandSteps.Evidence`: drop the `Succeeded` filter | `Collate_joins_a_succeeded_command_node_only`: `lint` is absent |
| PC-12 | `RunCommandAsync`: skip the denied-name check | V-8 method: allowlist `GH_TOKEN` is `invalid-configuration` and the marker is absent |
| PC-13 | `RunCommandAsync`: treat isolation `none` as allowed when a checkout is set | V-8 method: `none` is `isolation-unavailable` and the marker is absent |
| PC-14 | `RunCommandAsync`: bind the worktree with `--bind` | V-8 method: the `--ro-bind <r/wt> /work/checkout` triple and no `--bind` |
| PC-15 | `InvokeAsync`: write an empty stdin instead of the request JSON | `Enforces_the_child_process_contract(echo, ok, True)`: status `ok` |
| PC-16 | `ReviewWorkflowValidator` command arm: accept `timeout` 31 | `Shell_string_runner_label_and_bad_arguments_are_rejected`: `timeout: 31` is `invalid-parameter` |
| PC-17 | where S4 reads `ReviewCommandSettings.CommandTimeoutSeconds`: clamp 31 to 30 instead of refusing | `Checkout_uses_the_pinned_head_and_a_fork_pull_ref`: `invalid-configuration` and zero `AddAsync` |
| PC-18 | `RunCommandAsync`: skip the `ScriptAllowedExecutables` check | V-8 method: not-allowlisted is `invalid-configuration` and the marker is absent |
| PC-19 | `RunCommandAsync`: omit `start.Environment.Clear()` | V-8 method: the recorded `GH_TOKEN` is unset |
| PC-20 | `RunCommandAsync`: fall back to an unwrapped start when the bubblewrap path is missing | V-8 method: `isolation-unavailable` and the marker is absent |
| PC-21 | `RunCommandAsync`: add `--ro-bind <parent> <parent>` for the worktree's parent | V-8 method: no argv element is a proper ancestor of `r/wt` |
| PC-22 | `RunCommandAsync`: drop `--unshare-all` from the command argv | V-8 method: argv contains `--unshare-all` |
| PC-23 | `RunCommandAsync`: put the joined arguments in `start.Arguments` instead of `ArgumentList` | V-8 method: `a b;echo x` is one argv element |
| PC-24 | `RunCommandAsync`: raise the command stdout cap to 32 KiB | V-8 method: `--fixture-overflow` is `response-too-large` |
| PC-25 | `RunCommandAsync`: ignore the node timeout and use 30 s | V-8 method: `--fixture-delay` with timeout 1 is `timeout` |
| PC-26 | `ReviewCommandSteps` SARIF path: pass `MaxFindings = int.MaxValue` | `Sarif_findings_and_jsonl_stdout_become_findings`: 21 on-diff results give 20 findings |
| PC-27 | `ReviewCommandSteps`: build the request from the run's live head instead of the iteration head | `Checkout_uses_the_pinned_head_and_a_fork_pull_ref`: `AddAsync` receives `aaaa...` |

Post-land Mutation: break, red, restore, green. Code runs only the V/R rows; Review judges the controls before land. Batches follow git-common: mutations batch only when they touch different files and methods and are witnessed by different test methods. Antiphon.Tests takes five batches: {PC-1, PC-3, PC-5, PC-8, PC-10}, {PC-2, PC-4, PC-6, PC-9}, {PC-16, PC-17, PC-26}, {PC-27}, {PC-11}. (PC-17 belongs to whichever file reads the setting; if that is `ReviewCommandSteps`, move it to its own batch.) The 13 script controls (PC-7, PC-12 to PC-15, PC-18 to PC-25) all edit `ScriptReviewExtensionBackend.cs`, and 12 of them share the V-8 method, so each is its own cycle.

### Out of scope

- The `CollateAsync` call site that iterates `ReviewCommandSteps.Evidence`. No in-process seam reaches collate, and the only driver is `ReviewEndToEndApiTests` (shared app and PostgreSQL), which ordinary scope does not run. V-6 proves the selection; Review reads the call site; rc qualification runs `ReviewEndToEndApiTests` through the derived impact index.
- A real `git worktree add` from the command runner. `GitReviewCheckout` is unchanged and already used by the one-shot reviewers.
- A kernel bubblewrap denial and a Windows filesystem or network denial (D-10).
- The Windows arms of V-8 on this Linux runner. They run in the Windows rc qualification.
- Client Vitest. `fakeReviewApi.test.ts` (Prompt graph) and `WorkflowTab.test.tsx` do not assert the kind set. CP-6 `tsc -b` proves the type closure of `NodeKind`, `NODE_KIND_META`, `KIND_ICON` and `KINDS`.
- The 42 derived-impact classes `scripts/antiphon impacted-classes` lists for the touched paths (for example `ReviewWorkflowValidatorTests` and `ReviewEndToEndApiTests`). Under the 2026-11-30 rule these are rc-qualification scope, not Code scope.

### Existing tests affected

CARD-1782 kinds, from `scripts/antiphon impacted-classes --path <the S2/S4 file list> --json` on base `c9b55c8e`: `persistence-model-checks` (`AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`: CP-4, CP-5) and `contracts` (`ContractSnapshotTests`, OptIn, not a row; see the plan's section above). There is no migration, no public DTO or route, no operation label, no remote script function and no statement budget. `ReviewEngineRouteDocumentationTests` reads `api.md` for routes only; the `NodeKind` line is not a route, so no change is expected and it is not a row. `ReviewWorkflowOverlayReMergeTests.C2164_...` changes (CP-3). `ScriptReviewExtensionBackendTests.Enforces_the_child_process_contract` keeps its five cases (CP-11). The retirement ledger loses its CARD-2424 entries (below).

**Ledger edits, owned by Code, each in the same commit that adds the class:**

- S1 red commit (adds `ReviewCommandAdmissionTests`): delete `"CP-1"` and `"CP-2"` from the `docs/superpowers/plans/2026-12-14-card-2424-custom-command-node-plan.md` entry of `tests/checkpoint-retired-selections.json`, and delete the clause `CARD-2424 S1 deletes CP-1 and CP-2 ReviewCommandAdmissionTests ... adds that class, and` from its `note` (keep the S3 clause). CP-12 proves it.
- S3 red commit (adds `ReviewCommandNodeTests`): delete `"CP-7"` and `"CP-9"`, which empties the entry, so delete the plan key, and delete the remaining CARD-2424 sentence from `note`. CP-13 proves it.
- No other row of this table names an undeclared class: CP-8, CP-10 and CP-11 name `ScriptReviewExtensionBackendTests`, and CP-3, CP-12 and CP-13 name existing classes. This TestDesign commit does not change the ledger.

### Test timeouts

Measured on base `c9b55c8e`, server2, load average 24 on 24 cores, n = 69 in-process review unit tests (`ReviewExtensionTests`, `ReviewSarifTests`, `ReviewFileConventionsTests` on one build): p50 0.12 s, p95 0.40 s, max 0.46 s. Script children (CP-11 TRX): 0.05 to 0.75 s per start, and the 1-second deadline case took 1.17 s. All are provisional under R5 and CARD-1563: the class sample is a proxy, the new methods do not exist yet, and the bounded collection plan is 20 comparable samples within 14 days.

- `ReviewCommandAdmissionTests` and `ReviewCommandNodeTests`: class-level `[Timeout(5_000)]`. `ceil(2 * p95)` is 1 s, which sits inside the server2 scheduling stalls already seen to fail sub-second bounds (`TimeoutTests` 200 ms flake) and would make pass or fail depend on host speed (R10). 5 s is a recorded exception: measurement is this proxy sample, card CARD-1563.
- `Command_checkout_is_read_only_and_has_no_credential_environment`: `[Timeout(20_000)]`. Estimated body 3 to 5 s (5 starts at up to 0.75 s, plus the 1 s deadline). The product timeout is 5 s for every variant except the 1-second deadline case, so one hung child is cut by its own deadline first. 20 s matches the sibling review classes' `20_000`, and is recorded as a provisional CARD-1563 exception until measured.
- Every new method is `async Task`, so TUnit enforces `[Timeout]`. No existing timeout is widened.

### Checkpoints

One isolated build and one filter per row. A reused build shares `After` with the row it names. `Min` is TUnit executed results; a red row counts its failures as executed. The new methods have no `[Arguments]`, so each is one result. CP-4's class is 11 methods and 22 results (one method has 12 argument cases). CP-11's method is 5 argument results. CP-12 and CP-13 run after their slice's red row on the same build; they are listed last so the ledger-keyed CP ids above them keep their numbers. EstimatedMinutes comes from the base measurement under Cost.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2424-s1/` | admit-red | `/*/*/ReviewCommandAdmissionTests/*` | V-1, V-2, V-9, R-1, R-2, R-14 | 3 executed, 3 failed | 3 | 15 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2424-s2/` | admit-green | `/*/*/ReviewCommandAdmissionTests/*` | V-1, V-2, V-9, R-1, R-2, R-14 | 3 executed, 0 failed | 3 | 15 | false |
| CP-3 | S2 | `CP-2` | doc-pin | `/*/*/ReviewWorkflowOverlayReMergeTests/C2164_ReviewService_trailing_parameters_and_getting_started_sentences` | R-11 | 1 executed, 0 failed | 1 | 5 | false |
| CP-4 | S2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2424-model/` | model | `/*/*/AppDbContextModelTests/*` | R-12 | 22 executed, 0 failed | 22 | 5 | false |
| CP-5 | S2 | `CP-4` | transcript-model | `/*/*/SessionTranscriptSummaryMigrationInvariantTests/*` | R-12 | 2 executed, 0 failed | 2 | 1 | false |
| CP-6 | S2 | n/a | client-types | `pwsh -NoProfile -Command "Set-Location client; npx tsc -b --pretty false"` | V-9 | exit 0 | n/a | 3 | false |
| CP-7 | S3 | `tests/Antiphon.Tests -> bin-c2424-s3/` | node-red | `/*/*/ReviewCommandNodeTests/*` | V-3, V-4, V-5, V-6, V-7, R-3, R-5, R-6, R-7, R-8, R-15, R-16 | 5 executed, 5 failed | 5 | 15 | false |
| CP-8 | S3 | `tests/Antiphon.Review.Extensions.Scripts.Tests -> bin-c2424-script/` | script-red | `/*/*/ScriptReviewExtensionBackendTests/Command_checkout_is_read_only_and_has_no_credential_environment` | V-8, R-4, R-9, R-10, R-17, R-19, R-20, R-21 | 1 executed, 1 failed | 1 | 4 | true |
| CP-9 | S4 | `tests/Antiphon.Tests -> bin-c2424-s4/` | node-green | `/*/*/ReviewCommandNodeTests/*` | V-3, V-4, V-5, V-6, V-7, R-3, R-5, R-6, R-7, R-8, R-15, R-16 | 5 executed, 0 failed | 5 | 15 | false |
| CP-10 | S4 | `tests/Antiphon.Review.Extensions.Scripts.Tests -> bin-c2424-script2/` | script-green | `/*/*/ScriptReviewExtensionBackendTests/Command_checkout_is_read_only_and_has_no_credential_environment` | V-8, R-4, R-9, R-10, R-17, R-19, R-20, R-21 | 1 executed, 0 failed | 1 | 4 | true |
| CP-11 | S4 | `CP-10` | script-extension | `/*/*/ScriptReviewExtensionBackendTests/Enforces_the_child_process_contract` | R-13 | 5 executed, 0 failed | 5 | 1 | true |
| CP-12 | S1 | `CP-1` | ledger-s1 | `/*/*/PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | R-18 | 1 executed, 0 failed | 1 | 5 | false |
| CP-13 | S3 | `CP-7` | ledger-s3 | `/*/*/PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | R-18 | 1 executed, 0 failed | 1 | 5 | false |

Rows run through the checkpoint tool, which takes the build slot, one run per committed slice group: S1 = CP-1, CP-12; S2 = CP-2 to CP-6; S3 = CP-7, CP-8, CP-13; S4 = CP-9 to CP-11. CP-6 is the non-TUnit command in `Filter`. CP-8, CP-10 and CP-11 are serial because they start children. No `totalTimeoutMinutes` line is set, so each run's allowance is the derived `max(30, 2 * sum + 10)`: S1 50, S2 68, S3 58, S4 50, and 196 for the whole table.

### Cost

Base measurement, all on `c9b55c8e`, server2, load average 24/24, slot wait 0 s, every row green:

| Row (base equivalent) | Measured wall | Of which | EstimatedMinutes |
|---|---:|---|---:|
| CP-3 own build (`bin-c2424-td/`) | 634 s | MSBuild 6 m 48 s; test host 14 s; first-run checkpoint-tool bootstrap 112 s before it, not counted | (fresh Antiphon.Tests build row: CP-1, CP-2, CP-7, CP-9) 15 |
| guard class, `--no-build` on that build | 249 s | 6 tests 121 s (`Plan_checkpoint_rows_...` 24.8 s, `C2082_Repository_readers_...` 112 s); reuse overhead about 128 s | (one method: CP-12, CP-13) 5 |
| CP-3 reuse equivalent | about 142 s | 128 s overhead plus 14 s host | 5 |
| CP-4 | 128 s | MSBuild 68 s; host 14.6 s; 22 results | 5 |
| CP-5 `--no-build` | 23 s | 2 results | 1 |
| CP-6 `tsc -b` | 70 s | exit 0 | 3 |
| CP-11 own build | 99 s | MSBuild 66 s; host 5.3 s; 5 results | (CP-8, CP-10) 4 |
| CP-11 reuse equivalent | about 20 s | host 5.3 s | 1 |
| mutation rebuild, Antiphon.Tests (one body edit in `server/Application`) | 150 s | incremental, same output and properties | n/a |
| mutation rebuild, script tests (one body edit in the script backend) | 24 s | MSBuild 7.5 s | n/a |

EstimatedMinutes is about twice the measured wall, rounded up to whole minutes. One exception: the four fresh Antiphon.Tests build rows measured 10.6 min, so twice that is 21, which would make the derived row deadline `3 * 21 = 63` minutes, past the importer's 45-minute advisory. They carry 15, which gives a 45-minute deadline, 4.2 times the measured wall. This is a provisional single sample under load (R5).

- **Ordinary V/R floor (Code)** = sum of EstimatedMinutes = 15+15+5+5+1+3+15+4+15+4+1+5+5 = **93 minutes** over 13 rows and 7 builds. The measured-basis expectation is about 58 minutes, plus a one-time 2-minute tool bootstrap in a fresh worktree.
- **PC floor (Mutation)**, estimated from the measured rebuilds. One bound-pack build (Antiphon.Tests 10.6 min plus script tests 1.7 min) is about 12.5 min. Five Antiphon.Tests batches: red rebuild 2.5 plus methods 0.5, then restore, green rebuild 2.5 plus 0.5, is 6 min each, so 30 min. Thirteen script cycles: red 0.4 plus 0.3, then green 0.4 plus 0.3, is about 1.5 min each, so 20 min. PC floor is about **50 minutes** plus 12.5 setup, so **about 63 minutes**.
- **Total** = Code about 93 (estimated floor; about 60 measured basis) plus Mutation about 63 = **about 156 minutes estimated**.
- **Savings.** Batching and incremental rebuilds replace 27 fresh isolated builds (14 × 2 × 10.6 + 13 × 2 × 1.7, about 341 min) with about 63 min, saving about 278 min. Batching the 14 Antiphon.Tests controls into five saves 54 min over one cycle each (84 min). Running one guard method instead of the whole guard class saves 96 s per guard row (the C2082 method alone is 112 s). Proving the ledger with the existing build instead of a second Antiphon.Tests build saved one 10.6-minute build in this TestDesign.
- **R10 process starts.** `ReviewCommandAdmissionTests`: 0 per test (one doc read in V-9). `ReviewCommandNodeTests`: 0 per test (fake checkout, runner and process; `ScriptedCodeHost` diff). V-8: 5 child starts per platform and 0 for the four refusal variants. Its setup is in process: temp directories, the nonce file, and the wrapper script written and chmodded once inside the `ProcessSpawnLimit` slot, so no concurrent fork holds its write handle (ETXTBSY). CP-11: 4 starts, unchanged. The only host-speed-sensitive case is V-8's 1-second deadline, and its oracle (`timeout`) holds however slow the start is. The other product deadlines are 5 s against sub-second children.
- **Seam and budget gaps:** none that route back to Plan. The selector `ReviewCommandSteps.Evidence` and the S2 compile surface are test-reachability preconditions inside the plan's own D-11 seams. They do not change the fix design. Collate's missing in-process seam is a pre-existing gap, recorded under Out of scope.

## Performance budget

Selections are the eleven rows above, each its own checkpoint invocation. Projects: `tests/Antiphon.Tests` (CP-1, CP-2, CP-3, CP-7, CP-9), `tests/Antiphon.Server.Persistence.Tests` (CP-4, CP-5), `tests/Antiphon.Review.Extensions.Scripts.Tests` (CP-8, CP-10, CP-11), and the client `tsc -b` (CP-6). No downstream app suite.

Phases, provisional: build and slot wait reported on the CHECKPOINT line and not inside the body; no container start; no data seed; no host startup; no migration; model construction is in-memory; test body under 5 seconds for a unit method and under 5 seconds for the script child including process start; teardown under 2 seconds. The script fixture's module initializer is once per test process. Unit tests construct fakes per method and share nothing that needs a reset. The script test uses a unique temp checkout directory and deletes it.

Recording is the row TRX. Membership is the method names in `Expect`. The only external-call bound is the script child's 2-second deadline, about twice a sub-second fixture exit. No TUnit timeout is widened. No row is expected over 30 minutes. The ceilings are unmeasured; the sample and the replacement p95 belong to TestDesign.

TestDesign refinement (measured on base `c9b55c8e`; see `### Cost` and `### Test timeouts`): the table now has 13 rows. CP-12 and CP-13 are the guard rows, which add no build. The longest row is a fresh Antiphon.Tests build: 10.6 minutes measured, EstimatedMinutes 15. The test bodies are seconds: the in-process proxy p95 is 0.40 s, CP-4's host is 14.6 s, CP-11's host is 5.3 s, and the guard method is 24.8 s. V-8's product deadlines are 5 s per child, plus one deliberate 1-second deadline case; this replaces the plan's 2-second figure, so a loaded host cannot turn a sub-second child into a spurious `timeout`. New `[Timeout]` attributes are 5 s per in-process class and 20 s for V-8. Both are provisional CARD-1563 exceptions with their reasons recorded. No existing timeout is widened. No slice group's run exceeds 30 minutes at its measured basis (S1 13, S2 17, S3 15, S4 13 minutes).

## Out of scope

- CARD-2216: runner label, analyzer toolchain detection, and a timeout above 30 seconds.
- A free shell string, a repo-relative executable, and a read-write worktree mount.
- Raising the 16 KiB caps.
- A kernel bubblewrap denial. This runner has no `bwrap` on `PATH`. V-8 witnesses the argv.
- A new Windows filesystem or network filter. The residual is documented (D-10).
- Changing extension isolation away from its default `none`.
- Closing CARD-2424. The runner-label acceptance remains.
- `pr-review.yaml`, thread verdicts (CARD-2154), and shipped-range resolvers (CARD-2418).
- An EF migration for the new enum ordinal.

## Plan evidence

Read-only inspection of this tip, of CARD-2424, CARD-2216, and CARD-2418, and of the files cited above. `GET /api/runner-defaults` and `GET /api/session-runners` refused the connection. No application build, test suite, or migration was run. The checkpoint rows are a commissioned design, not a claim that those tests already pass.
