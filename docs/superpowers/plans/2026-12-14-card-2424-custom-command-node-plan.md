# CARD-2424 custom command node

Plan date: 2026-12-14. Card CARD-2424 (Antiphon board, Backlog, GitHub #81 point 4). Stage: Plan. The brief required slices, a closed `### Checkpoints` table, red tests first, decisions, coverage IDs, and guards. It did not fold TestDesign and it did not say `next: code`.

Assigned tip at write time: `33badc2a632eff4aebad2bef56a10ada3ea233de` on `feat/card-task-cf9f11e6` (investigation `docs/investigations/2026-12-14-card-2424-custom-command-node.md` on master `72e8c1a044f353f297c3390516a0cf0d9f23bfa1`). Line numbers below are that tip.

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

### Inspection

| Bodies | Witness |
|---|---|
| `ReviewWorkflowYaml.ParseNode`, `TryParseKind`, `ReviewWorkflowValidator` command arm, `ReviewWorkflowPolicy.OnFailure`, `ReviewWorkflowOverlay` insert | V-1, V-2, R-1, R-2 |
| `ReviewCommandSteps.RunAsync`, `ReviewCommandRunner`, fake `IReviewCheckout` and `IReviewCommandProcess` | V-3, V-4, V-5, V-7, R-3, R-4, R-5, R-7 |
| `ReviewSarif.Parse` / `ToFindings`, the shared findings helper, `CollateAsync` | V-4, V-6, R-6, R-8 |
| `ScriptReviewExtensionBackend.RunCommandAsync` and `InvokeAsync`, `ScriptFixture` | V-8, R-9, R-10 |
| `getting-started.md:4756` and `:5054`, `api.md:41`, client `NodeKind` | V-9, R-11 |
| `AppDbContext.HasPendingModelChanges` via the existing model test | R-12 |

### Proves it works now

| ID | Test | Recipe and oracle |
|---|---|---|
| V-1 | `ReviewCommandAdmissionTests.Command_kind_parses_and_omitted_onFailure_continues` (Unit, CP-1 red, CP-2 green) | A two-node YAML document, `command -> done`, no `onFailure`. After S2 the graph validates, `OnFailure` is `continue` / `StepDefault`, and an explicit `stop` is `stop`. An instance map entry `analyse: stop` wins. Before S2 the kind is unknown. |
| V-2 | `ReviewCommandAdmissionTests.Shell_string_runner_label_and_bad_arguments_are_rejected` (Unit, CP-1, CP-2) | Separate documents: a `command:` string, a `shell:` string, `runner:`, `label:`, a relative executable, `output: xml`, `timeout: 31`, `timeout: 0`, an argument `{token}`, `onFailure: default`, and `run: AnalyseSarif`. Each diagnostic is the specific code in the table above, not `invalid-kind`. |
| V-3 | `ReviewCommandNodeTests.Disabled_flags_start_no_process` (Unit, CP-7 red, CP-9 green) | Fake checkout and fake process. Flag off: zero `AddAsync`, zero `RunCommandAsync`, status `command-nodes-disabled`. Command flag on and no process registration: zero `AddAsync`, status `script-extensions-disabled`. |
| V-4 | `ReviewCommandNodeTests.Sarif_findings_and_jsonl_stdout_become_findings` (Unit, CP-7, CP-9) | One method, three variants, one fake process. `sarif` with one result on a right-side diff line becomes one finding and an off-diff result is counted out. `findings` with one valid object becomes one finding. `jsonl` with one valid line becomes one finding. A 33rd finding, a bad line, and a non-JSON SARIF body are `invalid-output` and store no findings. |
| V-5 | `ReviewCommandNodeTests.Rejected_exit_timeout_and_oversize_continue_without_findings` (Unit, CP-7, CP-9) | Exit 1 with `acceptExit` default `[0]` is `process-error` even when stdout is SARIF. Exit 1 with `acceptExit: [0, 1]` parses. Timeout and `response-too-large` store a null output. `OnFailure` for the node is `continue`. |
| V-6 | `ReviewCommandNodeTests.Collate_joins_a_succeeded_command_node_only` (Unit, CP-7, CP-9) | A succeeded command output is added as `command:analyse`. A `FailedContinued` row with a stale body is not added. |
| V-7 | `ReviewCommandNodeTests.Checkout_uses_the_pinned_head_and_a_fork_pull_ref` (Unit, CP-7, CP-9) | The fake `AddAsync` receives the mirror path, the PR number, and the pinned head. A thrown `ReviewAgentRunnerException` yields `checkout-failed`, zero process calls, and `RemoveAsync` if the directory was created. `RepoPath` null yields `checkout-unavailable` and zero `AddAsync`. The run request type has no credential property. |
| V-8 | `ScriptReviewExtensionBackendTests.Command_checkout_is_read_only_and_has_no_credential_environment` (Unit, CP-8 red, CP-10 green) | Parent environment has `GH_TOKEN=canary`. Allowlist containing `GH_TOKEN` returns `invalid-configuration` and the child marker is absent. Isolation `none` with a checkout returns `isolation-unavailable` and the marker is absent. Isolation `sandbox` with the fixture wrapper as bubblewrap: recorded argv contains `--unshare-all`, `--ro-bind`, the worktree path, `/work/checkout`, and `--chdir` `/work/checkout`; argv does not bind the worktree's parent; the recorded environment has no `GH_TOKEN`; stdin length is 0. |
| V-9 | `ReviewCommandAdmissionTests.Getting_started_names_the_command_node` (Unit, CP-1, CP-2) | `getting-started.md` contains the new `:5054` sentence and does not contain `custom command node is still not built`. |

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | V-1: omitted `onFailure` is `continue`; authored `stop` stays `stop`; the instance override `stop` wins. |
| R-2 | V-2: a shell string, `runner`, and `label` are `invalid-parameter` after the kind exists. A relative executable never reaches the process. |
| R-3 | V-3: both disabled paths perform zero checkouts and zero process starts. |
| R-4 | V-5: a non-accepted exit discards SARIF-looking stdout. |
| R-5 | V-4: the 33rd finding and one bad JSON line store nothing. |
| R-6 | V-4: SARIF off the diff is not a finding. The 21st on-diff diagnostic follows `MaxFindings` 20 and is not a 21st finding. |
| R-7 | V-7: the checkout arguments are the pinned head and the PR number. A failed checkout does not start a process. |
| R-8 | V-6: collate's group is `command:<nodeId>` and a continued failure contributes none. |
| R-9 | V-8: a denied environment name does not start the child. `none` does not start the child. |
| R-10 | V-8: bubblewrap argv binds the worktree read-only at `/work/checkout`, unshares all, and does not bind the parent directory. |
| R-11 | V-9 and CP-3: the old "not built" sentence is gone; the C2164 constructor pins still hold. |
| R-12 | CP-4: `HasPendingModelChanges` is false. No migration file is added. |
| R-13 | CP-11: the five existing extension rows still return `ok`, `invalid-output`, `response-too-large`, `timeout`, and `invalid-configuration`. |

### Guard inventory

| Guard | Invariant | Witness | Control |
|---|---|---|---|
| G-1 | D-2 omitted command failure continues | V-1, R-1 | PC-1 |
| G-2 | D-2 an authored stop is kept | V-1, R-1 | PC-2 |
| G-3 | D-4 no shell string and no runner label | V-2, R-2 | PC-3 |
| G-4 | D-4 executable is absolute and allowlisted | V-2, V-8 | PC-4 |
| G-5 | D-3 command flag off starts nothing | V-3, R-3 | PC-5 |
| G-6 | D-3 script flag off starts nothing | V-3, R-3 | PC-6 |
| G-7 | D-6 rejected exit does not ingest stdout | V-5, R-4 | PC-7 |
| G-8 | D-6 over-cap findings are not partial | V-4, R-5 | PC-8 |
| G-9 | D-6 SARIF stays on the diff and under the cap | V-4, R-6 | PC-9 |
| G-10 | D-7 checkout is the pinned head; failure starts no child | V-7, R-7 | PC-10 |
| G-11 | D-6 collate ignores a continued failure | V-6, R-8 | PC-11 |
| G-12 | D-9 denied environment names do not start | V-8, R-9 | PC-12 |
| G-13 | D-8 `none` does not start a command child | V-8, R-9 | PC-13 |
| G-14 | D-8 the worktree bind is read-only and unshared | V-8, R-10 | PC-14 |
| G-15 | D-11 extension launch is unchanged | R-13 | PC-15 |

### Positive controls

Each control is one method filter `/*/*/Class/ExactMethod` on the bound pack, after land. A compile, fixture, or zero-test result is not red. Restore the source before the green run.

| PC | Mutation | Red assertion |
|---|---|---|
| PC-1 | `OnFailure` returns `stop` for a command node with no authored value. | V-1: the policy value is `continue`. |
| PC-2 | An authored `stop` is rewritten to `continue`. | V-1: authored `stop` stays `stop`. |
| PC-3 | Drop the `shell` / `runner` / `label` rejection. | V-2: those documents are `invalid-parameter`. |
| PC-4 | Accept a relative executable. | V-2: the relative path is `invalid-parameter`. |
| PC-5 | Ignore `CommandNodesEnabled` and call the runner. | V-3: zero `AddAsync` while the flag is off. |
| PC-6 | Call `AddAsync` when the process port is missing. | V-3: zero `AddAsync` and status `script-extensions-disabled`. |
| PC-7 | Parse stdout when the exit is not accepted. | V-5: exit 1 with default `acceptExit` stores no findings. |
| PC-8 | Keep the first 32 findings when the 33rd is present. | V-4: status `invalid-output` and no stored findings. |
| PC-9 | Skip the off-diff drop in the command SARIF path. | V-4: the off-diff diagnostic is not a finding. |
| PC-10 | Start the process when `AddAsync` throws. | V-7: zero process calls. |
| PC-11 | Collate a `FailedContinued` command row. | V-6: that group is absent. |
| PC-12 | Start the child when the allowlist names `GH_TOKEN`. | V-8: status `invalid-configuration` and the marker is absent. |
| PC-13 | Treat command isolation `none` as the script default and start. | V-8: status `isolation-unavailable` and the marker is absent. |
| PC-14 | Omit `--ro-bind` of the worktree. | V-8: argv contains that bind at `/work/checkout`. |
| PC-15 | Apply the credential denylist inside `InvokeAsync`. | CP-11 echo row: status stays `ok`. |

### Checkpoints

One isolated build and one filter per row. A reused build shares `After` with the row it names. `Min` is TUnit executed results. Red rows count failures as executed. No `[Arguments]` on the new methods, so each new method is one result. CP-11's existing method is five argument results.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2424-s1/` | admit-red | `/*/*/ReviewCommandAdmissionTests/*` | V-1, V-2, V-9, R-1, R-2 | 3 executed, 3 failed | 3 | 12 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2424-s2/` | admit-green | `/*/*/ReviewCommandAdmissionTests/*` | V-1, V-2, V-9, R-1, R-2 | 3 executed, 0 failed | 3 | 12 | false |
| CP-3 | S2 | `CP-2` | doc-pin | `/*/*/ReviewWorkflowOverlayReMergeTests/C2164_ReviewService_trailing_parameters_and_getting_started_sentences` | R-11 | 1 executed, 0 failed | 1 | 3 | false |
| CP-4 | S2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2424-model/` | model | `/*/*/AppDbContextModelTests/*` | R-12 | 11 executed, 0 failed | 11 | 10 | false |
| CP-5 | S2 | `CP-4` | transcript-model | `/*/*/SessionTranscriptSummaryMigrationInvariantTests/*` | R-12 | 2 executed, 0 failed | 2 | 3 | false |
| CP-6 | S2 | n/a | client-types | `pwsh -NoProfile -Command "Set-Location client; npx tsc -b --pretty false"` | V-9 | exit 0 | n/a | 4 | false |
| CP-7 | S3 | `tests/Antiphon.Tests -> bin-c2424-s3/` | node-red | `/*/*/ReviewCommandNodeTests/*` | V-3, V-4, V-5, V-6, V-7, R-3, R-4, R-5, R-6, R-7, R-8 | 5 executed, 5 failed | 5 | 12 | false |
| CP-8 | S3 | `tests/Antiphon.Review.Extensions.Scripts.Tests -> bin-c2424-script/` | script-red | `/*/*/ScriptReviewExtensionBackendTests/Command_checkout_is_read_only_and_has_no_credential_environment` | V-8, R-9, R-10 | 1 executed, 1 failed | 1 | 6 | true |
| CP-9 | S4 | `tests/Antiphon.Tests -> bin-c2424-s4/` | node-green | `/*/*/ReviewCommandNodeTests/*` | V-3, V-4, V-5, V-6, V-7, R-3, R-4, R-5, R-6, R-7, R-8 | 5 executed, 0 failed | 5 | 12 | false |
| CP-10 | S4 | `tests/Antiphon.Review.Extensions.Scripts.Tests -> bin-c2424-script2/` | script-green | `/*/*/ScriptReviewExtensionBackendTests/Command_checkout_is_read_only_and_has_no_credential_environment` | V-8, R-9, R-10 | 1 executed, 0 failed | 1 | 6 | true |
| CP-11 | S4 | `CP-10` | script-extension | `/*/*/ScriptReviewExtensionBackendTests/Enforces_the_child_process_contract` | R-13 | 5 executed, 0 failed | 5 | 3 | true |

Rows run through the checkpoint tool, which takes the build slot. CP-6 is the non-TUnit command in `Filter`. CP-8, CP-10, and CP-11 are serial because they spawn a child.

### Cost

No row was timed in Plan. The figures are provisional ceilings, not a measured p95. A fresh `Antiphon.Tests` or persistence build is the long phase. Discovery, the unit body, and teardown are each under 5 seconds per method. The script child is a fixture process that exits immediately; its production deadline in the test is 2 seconds. There is no container, no migration apply, no AppHost, and no live database (the model tests use `Host=127.0.0.1;Port=1` and do not open it). Slot wait is not part of the body budget. The longest row ceiling is 12 minutes. A row whose measured total exceeds 30 minutes is a Debug task with the TRX. TestDesign replaces these ceilings with a sample.

## Performance budget

Selections are the eleven rows above, each its own checkpoint invocation. Projects: `tests/Antiphon.Tests` (CP-1, CP-2, CP-3, CP-7, CP-9), `tests/Antiphon.Server.Persistence.Tests` (CP-4, CP-5), `tests/Antiphon.Review.Extensions.Scripts.Tests` (CP-8, CP-10, CP-11), and the client `tsc -b` (CP-6). No downstream app suite.

Phases, provisional: build and slot wait reported on the CHECKPOINT line and not inside the body; no container start; no data seed; no host startup; no migration; model construction is in-memory; test body under 5 seconds for a unit method and under 5 seconds for the script child including process start; teardown under 2 seconds. The script fixture's module initializer is once per test process. Unit tests construct fakes per method and share nothing that needs a reset. The script test uses a unique temp checkout directory and deletes it.

Recording is the row TRX. Membership is the method names in `Expect`. The only external-call bound is the script child's 2-second deadline, about twice a sub-second fixture exit. No TUnit timeout is widened. No row is expected over 30 minutes. The ceilings are unmeasured; the sample and the replacement p95 belong to TestDesign.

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
