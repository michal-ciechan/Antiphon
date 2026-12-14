# CARD-2424 custom command node

Confirmed on `origin/master` `72e8c1a044f353f297c3390516a0cf0d9f23bfa1` (ancestor of the card's cited tip `6fe47b94482e398faeeaa1b8c31ee9033ee60429`). A workflow node kind that runs a command in the reviewed checkout does not exist. Plan the card. Do not close it. Do not split it: the analyse runner, label, and time budget are already CARD-2216.

## What the card asks

CARD-2424 (Backlog) is GitHub #81 point 4, split off CARD-2164 so that card can stay open while points 1, 2, 3, and 5 are already on master.

Wanted: a custom command node kind for a step such as `analyse`. It runs a command in the run worktree at the head SHA, with a time limit and a runner label, and parses SARIF, JSON lines, or a findings schema into findings or a named output. `onFailure` defaults to continue.

Acceptance: a workflow node of that command kind runs the command under the time limit on the runner label and parses one of those outputs, and a failing command continues when `onFailure` is left at the default.

The card's line citations were taken at `6fe47b94`. Two have moved and the claims have not: `ReviewNodeKind` is now `server/Domain/Enums/ReviewEngineEnums.cs:45-59` (the card said 42-56), and the two "not built" sentences are now `docs/features/012-review-engine/getting-started.md:4756` and `:5054` (the card said 4551 and 4849). `server/Application/Review/ReviewSarif.cs:14-18` still matches.

## What already exists

### Node kinds and the step registry

`ReviewNodeKind` is `Code`, `Decision`, `Completion`, `Agent`, `FanOut`, `Join`, `Gate`, `Wait`, `Prompt`, `Extension`. There is no `Command`.

`server/Application/Review/Workflows/ReviewWorkflowSteps.cs:58-66` registers five control kinds (`Gate`, `Wait`, `FanOut`, `Extension`, `Prompt`). `:68-99` registers named C# steps, including `AnalyseSarif`. `Resolve` (`:107`) runs the control handler for the kind, otherwise the step named by `run`. The validator rejects an unknown kind (`ReviewWorkflowValidator.cs:95-99`) and a `run` that is not a registered step (`:123-127`). An extension node must be `run: ext.<name>` with an enabled backend (`:112-116`).

The published contract is behind the server enum and still has no command kind. `docs/features/012-review-engine/api.md:41` lists eight kinds and omits `Prompt` and `Extension`. `client/src/api/reviewEngine.ts:41` lists those eight plus `Prompt`, and omits `Extension`.

### CARD-2164 points 1, 2, 3, and 5

These are on this master. Point 4 is the gap this card is.

| Point | Where |
|---|---|
| Overlay format (`extends`, `insert`, `add`, `remove`, `override`, plus `set` / `skip` / `replace`) | `server/Application/Review/Workflows/ReviewWorkflowOverlay.cs`; operator text at `getting-started.md:4701-4756` |
| Apply to the current default, stamp both hashes, keep the last good graph on conflict | `ReviewWorkflowService.ResolveEffective` (`server/Application/Review/ReviewWorkflowService.cs:84-117`); layer stack `ResolveLayered` (`:134-147`) |
| Three-way re-merge, gate on conflict or low confidence, runs keep the last good graph | `ReviewWorkflowOverlayReMerge.cs` (type comment at `:39-41`; intake pin at `:188` and `:442`) |
| Audit as `ReviewSourcePinEvent` (method, confidence, approver) | same re-merge type writes `ReviewSourcePinEvent` rows (`:97-105`, `:442`, `:483`); `getting-started.md:5054` |

`tests/Antiphon.Tests/Review/ReviewWorkflowOverlayReMergeTests.cs:332` still requires the getting-started sentence "custom command node is still not built". An overlay can insert only a registered step, for example `{ kind: code, run: AnalyseSarif, onFailure: continue }` (`getting-started.md:4756`).

### SARIF ingestion, not an analyzer run

`ReviewSarif` (`ReviewSarif.cs:14-18`) reads SARIF that CI, a repo file, or GitHub code scanning already produced. "Running the analyzers is not built: the step only ingests." `Parse` is `:24-55`. Collate joins that step's findings at `ReviewReviewSteps.cs:604-606`. There is no JSON-lines parser for a command's stdout. The `jsonl` writers under `server/Application/Review/ReviewTraceExport.cs` export a review trace.

### Registered extensions are a different node

CARD-2225 / GitHub #103 is in the Review column, and the extension commits are already on this master (`9eec89bbf0` HTTP, `5a0f9c9649` MCP, `3b1d9414f9` script, `ee1a20aef3` path check and script isolation). Search `command node` on the Antiphon board returned four cards: CARD-2424, CARD-2164, CARD-2216, CARD-2225.

What landed:

- Node kind `Extension`, `run: ext.<name>` (`ReviewExtensionSteps.cs:23-47`, handler `:106-129`).
- Backends, off unless flagged: HTTP in `HttpReviewExtensionRegistry` (HTTPS, exact host allowlist, no redirects, 16 KiB, timeout 1-30s). MCP when `Review:McpExtensionsEnabled` (`AntiphonComposition.cs:1595-1599`). Script when `Review:ScriptExtensionsEnabled` (`:1601-1605`). Built-in `path_check`.
- A `ResultContract` of `review` accepts a JSON object with up to 32 findings (`HttpReviewExtensionRegistry.cs:246-259`). Each finding is `severity`, `file`, `line`, `message`, `ruleId` (`IReviewExtensionRegistry.cs:41-43`). Collate turns those into findings (`ReviewReviewSteps.cs:618-644`). Decisions are read at `ReviewDecideSteps.cs:357-358`.
- Docs and the agent skill: `docs/features/012-review-engine/http-extensions.md`, `.claude/skills/antiphon-review-extensions/SKILL.md`.

That is not the command node. The executable, arguments, timeout, and isolation live in server configuration. The workflow names a registered extension. The child does not receive the review worktree. The proposal text on CARD-2225 said the extension node "builds on the custom command node in #81"; the node that landed does not.

`onFailure` with no authored value is `stop` (`ReviewWorkflowPolicy.cs:16`). An extension may also say `default` (`:14`, validator `:430-437`). Nothing defaults a new kind to `continue`. `AnalyseSarif` continues only when the node authors `onFailure: continue` (`getting-started.md:4758`).

### A head checkout exists for reviewer CLIs only

`IReviewCheckout` (`server/Application/Interfaces/IClaudeCli.cs:153-167`) cuts a detached worktree at the head SHA. `GitReviewCheckout` (`server/Infrastructure/Review/ClaudeCliProcess.cs:499-560`) fetches when the commit is missing and runs `git worktree add --detach`. Callers are the one-shot reviewer runners: `CliReviewAgentRunner.cs:239` and `ApiReviewAgentRunner.cs:250`, plus package folders. No workflow step uses it. Git timeouts there are 1, 3, and 5 minutes (`ClaudeCliProcess.cs:501-503`). No review-node field names a runner label. CARD-2216 (Backlog) owns "run analyzers on a runner with an analyse label and time budget" and says the command node kind stays on #81.

Repo `workflow.yaml` is read at the base SHA, not the PR head (`ReviewLayerResolver.cs:280-296` and `:490-496`; folder `.antiphon/review` at `ReviewBundle.cs:49-50`). A pull request cannot put a new node into the effective graph until that file is on the base. The instance overlay is the server file `Review:WorkflowOverlayPath`. A run may also carry its own overlay as the last layer (`ReviewWorkflowService.cs:132-133`).

## What the card still lacks

All of the acceptance, on this master:

- No command kind in the enum, the step registry, the validator, `api.md`, or the client `NodeKind`.
- No step runs a workflow-specified command in the head worktree.
- No per-node time limit. The script backend's timeout is server configuration, 1 to 30 seconds (`ScriptReviewExtensionBackend.cs:24-25`).
- No runner label on a review node.
- No parser from a command's stdout. SARIF parse and the extension findings record exist and are not connected to a command. JSON lines as a command output do not exist.
- A failing node does not continue unless the workflow authors `onFailure: continue`.

## Security: what a command may run today

Nothing of the command-node kind runs. The nearest sandbox is the script extension, and it is not a workflow command.

`ScriptReviewExtensionBackend` (`src/Antiphon.Review.Extensions.Scripts/ScriptReviewExtensionBackend.cs`):

- The executable must be an absolute path listed in `Review:ScriptAllowedExecutables` (`:21-23`). Arguments come from that extension's configuration (`:58-59`), not from the node.
- `UseShellExecute` is false (`:52`). The environment is cleared, then filled only from `Review:ScriptEnvironmentAllowlist` (`:60-65`).
- The working directory is a new empty temp directory (`:48`), removed afterwards only if it is still empty (`:109-110`). The review worktree is not mounted.
- Stdin is one JSON value of the extension arguments and review context, capped at 16 KiB (`:41-43`, `:10`). Stdout must be one JSON value within 16 KiB. Stderr is read and discarded (`:145-151`). A nonzero exit is `process-error` (`:149-150`). Timeout or an oversized stream kills the process tree (`:121-123`, `:181-186`).
- `Isolation` defaults to `none` (`ScriptReviewExtensionSettings.cs:15`), which is an unsandboxed child of the server. `job-limits` and `sandbox` are the other accepted spellings (`ScriptReviewExtensionBackend.cs:23`). A requested mode that cannot start returns `isolation-unavailable` (`:27-39`). The audit records `none`, `windows-job`, `windows-job-low-integrity`, or `linux-bubblewrap` (`:27-35`).

Windows `job-limits` and `sandbox` (`WindowsScriptProcess.cs:23-46`) put the process in a Job Object with kill-on-close, one active process, a CPU-time budget equal to the timeout, and a 512 MiB job memory limit, and pass only the three standard pipe handles. `sandbox` also launches a restricted token at low integrity `S-1-16-4096` (`:64-68`, `:148-161`). The operator doc says that token can still read what the service account can read and can use the network (`http-extensions.md:167-169`). Linux has no `job-limits` mode.

Linux `sandbox` rewrites the start onto `Review:ScriptBubblewrapExecutable` with `--unshare-all`, `--disable-userns`, `--die-with-parent`, a private `/tmp` and `/work`, and a read-only bind of the executable plus each `SandboxReadOnlyPaths` entry (`ScriptReviewExtensionBackend.cs:74-91`). Network is unshared. The checkout is not in that mount set. A missing or relative bubblewrap path fails the call (`:32-36`).

The command the card wants is a different boundary. It executes inside a checkout of the head SHA, so a command such as an analyzer entrypoint runs that repo's own programs. The command text, if it is taken from workflow YAML, comes from the instance file, a layer bundle, the repo bundle at the base SHA, or the run overlay. It does not come from the pull request's head `workflow.yaml`. The files the process would execute still do. The script sandbox cannot see those files unless a later change bind-mounts the worktree, which it does not do today. Placing the process on a session runner is CARD-2216 and is outside this sandbox.

## Smallest first slice

Plan a server-side command kind that composes three pieces already on master, and stop before CARD-2216:

- A node kind whose executable and arguments use the script extension's admission (absolute allowlisted executable, argument array, no shell, scrubbed environment, byte caps).
- A detached worktree at the head SHA through `GitReviewCheckout`, which reviewer CLIs already cut. Giving that directory to the child is the new composition: the script launcher's temp directory and the Linux bubblewrap mount list do not include it.
- Output `sarif` through `ReviewSarif.Parse`, or a findings object through `ReviewExtensionEvidence`. `onFailure` defaults to `continue` for this kind only.
- No runner label, no analyser toolchain detection, and no free-form shell string. Those stay off this slice. The label and the toolchain are CARD-2216. A shell string is not what the existing launcher does.

Size: small-to-medium for that slice. The enum, validator, client kind, and `api.md` are the mechanical part. The behavior is wiring the existing launcher, checkout, and parsers together, plus the bubblewrap mount change if the child must read the worktree under `sandbox`. The acceptance sentence that requires a runner label is the large half and is already another card.

Not done, noted: no command kind was added.

## Uncertainties

- The card says "a command" and does not say whether that is an allowlisted executable or a shell line. Only the allowlisted form exists as a sandbox. A shell line is a larger threat and was not treated as in scope for the first slice.
- "Runner label" has no review-node field. CARD-2216 calls it an analyse label. This investigation did not find a session-runner label wired to review nodes.
- CARD-2164 and CARD-2225 remain in the Review column while the code cited above is on this master. Their open review threads were not re-read. Closing CARD-2424 would not close them.

## Evidence

- `git rev-parse origin/master` = `72e8c1a044f353f297c3390516a0cf0d9f23bfa1`. `git merge-base --is-ancestor 6fe47b94482e398faeeaa1b8c31ee9033ee60429 HEAD` exited 0.
- `scripts/antiphon card get` for CARD-2424, CARD-2164, CARD-2216, and CARD-2225 on board Antiphon.
- `scripts/antiphon card search 'command node' --board Antiphon --all` returned those four cards and no others.
