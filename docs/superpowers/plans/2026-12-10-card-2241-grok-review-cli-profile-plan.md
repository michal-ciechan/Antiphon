# CARD-2241 — Grok review CLI profile, read-only one-shot

Replace the refused `grok` review CLI profile with the read-only one-shot `grok` 1.0.41 already exposes. Claude Code, Codex, profile selection, and CLI name/version recording stay as they are on this base. One product slice: a red test commit, then the launch, the parser, the docs, and the green witnesses.

## Ground truth

Read at `db4359f27188e80b3668339b8745a36f2934110c` (this branch tip and `origin/master`). Investigation `11d005761d9c61eb1e1cb5806fde0f5bed0e3950:docs/investigations/2026-12-10-card-2241-pluggable-cli-profiles.md`. Card CARD-2241 (`0b5eec8d-d5df-44d9-9a23-3b71cbe0ecdb`, board `8988ca03-7414-47ad-b0b6-51556c701703`) is InProgress, High/Normal, rank 7, platform Any, external GitHub #120. The public issue is open, labels `enhancement` and `status:review`, no comments, body the same as the card. Points 3 and 4 of the card are already on this base. Points 1 and 2 remain for Grok.

`grok --version` on this runner: `grok 1.0.41 (4220f3b224a6) [stable]`. `grok --help` lists `-p` / `--single`, `--prompt-file`, `--output-format` (`plain`, `json`, `streaming-json`, `streaming-messages-json`), `--permission-mode` (`default`, `acceptEdits`, `auto`, `dontAsk`, `bypassPermissions`, `plan`), `--sandbox <PROFILE>` with no profile names, `--tools`, `--disallowed-tools`, `--no-subagents`, `--disable-web-search`, `--cwd`, `--model`, and `--max-turns`. It does not list a stdin prompt. `GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this worktree (connection refused on the local server port). This plan names no host.

| Card / current text | What the code and the CLI do |
| --- | --- |
| A Grok reviewer needs an argument template, an output mode, and a parser. | `ReviewCliProfiles.Grok` is `grok -p`, output `Text`, enforcement `None`, with `ReadOnlyGap` citing docs that predate 1.0.41 (`ReviewCliProfiles.cs`). `CanRun` is false. `RequireReadOnly("grok")` throws before any process (`ClaudeCliProcess.RunAsync`). |
| The reviewer contract is read-only, and a CLI that cannot enforce it fails clearly. | Claude Code sends `Read,Grep,Glob`. Codex sends `sandbox_mode="read-only"`. Grok's adapter still builds `grok -p <prompt> [--model] --no-subagents --disable-web-search` and parses plain text (`GrokCliAdapter`). The refusal is pinned in `ReviewCliProfileTests` and in `ReviewModelRoutingTests.Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup`. |
| Grok 1.0.41 can launch read-only. | `GrokTurnArguments` maps read-only to `--permission-mode dontAsk` and passes no sandbox unless `GrokSandbox` sets one (`GrokTurnRunner.cs`). The review adapter does not call that mapping. `--help` confirms the flag and does not name sandbox profiles. |
| The answer is a `review-findings/1` document. | The engine parses that document from whatever text the adapter returns. Grok's parser returns trimmed stdout. The session runner's `GrokStreamParser` already reads `streaming-json` lines (`text`, `thought`, `end`, `error`) from the shape recorded for grok's headless docs. The server does not reference that parser. This host's 1.0.41 stdout was not captured. |
| Selection order and CLI name/version are open. | `CliProfileFor` and the `--version` probe are on this base. A refused Grok call never reaches the probe. `ParseVersion` already reads `grok 1.0.13 (5e9a58528b76) [stable]` as `1.0.13`. The same token rule reads `1.0.41`. |
| A review prompt on argv is bounded by the OS command line. | `getting-started.md` says so. `GrokTurnArguments` uses `--prompt-file` for that reason. `ICliProfileAdapter` can return argv and a stdin string. It cannot name a file the host has not written. |

## Decisions

- **D-1. The enforcement is `--permission-mode dontAsk`.** Add `CliReadOnlyEnforcement.PermissionMode`. Set `ReviewCliProfiles.Grok` to that value, output `StreamJson`, `ReadOnlyGap` null, `ReportsCost` still false. `CanRun` becomes true, so startup, run create, eval create, and `ClaudeCliProcess` accept `grok`. `PermissionMode` means the CLI denies actions that need approval and does not prompt. Read tools and Grok's built-in read-only shell commands still run. The launch passes no `--sandbox` and no `--tools`. `--help` names no sandbox profile, and it names no built-in tool id, so those flags are not the contract. Rejected: keep `None` until a live write is observed denied. Rejected: reuse `ReadOnlySandbox` or `ToolAllowlist`. Rejected: pass `--sandbox read-only` or `--tools Read,Grep,Glob`.
- **D-2. The argument list is the one-shot form of the session runner's read-only launch, plus the two restrictions `--help` still lists.** `GrokCliAdapter.Arguments` returns, in order: `--output-format`, `streaming-json`, `--cwd`, `request.WorkingDirectory`, `--permission-mode`, `dontAsk`, `--no-subagents`, `--disable-web-search`. Append `--model` and the trimmed model when the model is non-blank. Append `--max-turns` and the invariant-culture number when `MaxTurns` is greater than 0. Omit `--max-budget-usd` (`--help` has no such flag; the caller's existing `Stop` token remains the spend cap, as it does for Codex). Omit `-s`, `--session-id`, `--resume`, and `--continue`. Omit `--always-approve` and `--sandbox`. Ignore `request.Tools`: a reviewer trio and a decision's empty list produce the same argv. `--no-subagents` and `--disable-web-search` remove subagent spawning and web search/fetch. They are not a tool allowlist and not a sandbox.
- **D-3. The prompt is a file, written by the process and deleted after the child returns.** Add `bool PromptFromFile` on `ICliProfileAdapter`. Claude Code and Codex return false. Grok returns true. `Stdin` stays null. `ClaudeCliProcess.RunAsync`, when `PromptFromFile` is true, writes `request.Prompt` as UTF-8 without a BOM to a new file under the temp directory (`antiphon-review-grok-` plus a new guid, `.txt`), prepends `--prompt-file` and that path to the adapter's list, passes null stdin, and deletes the file in a `finally` (swallow `IOException` and `UnauthorizedAccessException`). The prompt is not logged. The adapter list itself has no path, so the unit assertion stays stable. Rejected: `-p` and the prompt on argv. Rejected: a server reference to `GrokTurnArguments`.
- **D-4. The parser reads `streaming-json` and returns the review text.** `GrokCliAdapter.Parse` splits stdout on `\n`. A line that is not a JSON object with a string `type` is ignored. `text` appends `data` in order, with no separator. `thought` and every other type except `error` and `end` are ignored, including a separate `usage` line. `end` marks the turn complete and is the only usage source: `usage.input_tokens` and `usage.output_tokens` (0 when absent). Cache fields on that same `usage` object are `cache_read_input_tokens` and `cache_creation_input_tokens` (0 when absent). Uncached input is `max(0, input - cacheRead - cacheWrite)`, the same split Codex records, on `ClaudeCliResult.Models` as one `ClaudeCliModelUsage` with null model cost. Result `InputTokens` / `OutputTokens` are the end totals. `CostUsd` stays 0. `total_cost_usd` on the `end` line is ignored. The model is the requested model, or `unknown` when blank. An `error` line wins over `end`; its message is `message`, or `Grok reported an error.` Success requires exit 0, an `end` line, no `error`, and non-whitespace text. Otherwise throw `ClaudeCliException` with the Codex wording and the label `grok -p`: `reported an error`, `exited after the turn completed`, or `did not complete the turn`, then `ClaudeCliProcess.SafeDiagnostic`. Kind is `Unavailable` when exit is 0 and `Exit` otherwise. When the error message or stderr contains `grok login`, `Not signed in`, `Not logged in`, or `No cached credentials`, kind is `Authentication` and the message is `grok -p authentication failed (exit N). Sign in on the server with grok login.` Empty text after a clean `end` throws `grok -p answered with no text.` This shape is the one `GrokStreamEvent` and `GrokLines` already record. It is not a capture from grok 1.0.41. The fake executable prints it. Update the `ClaudeCliResult.Models` comment that says Grok reports no token split, and the `ClaudeCliProcess` comment that says grok is refused.
- **D-5. Docs say the same thing as the launch.** In `docs/features/012-review-engine/getting-started.md` section CLI profiles, replace the `grok` table row, the refused bullet, and the startup example that uses `grok` as the profile that cannot run. State D-1 and D-2 in that section, including that the only read-only enforcement is `--permission-mode dontAsk`, that `--sandbox` and `--tools` are not passed, and that `GROK_HOME` and the checkout's instructions are not isolated. The refusal example becomes an unknown name (`gemini`). In the same file, the model front-matter comment and the eval-import sentence that list `claude-code` or `codex` also list `grok`. `docs/agent-kinds.md` stays out of this slice. `ReportsCost` stays false, so a price row may use the token split and the CLI's own `total_cost_usd` is not the recorded cost.
- **D-6. Tests.** S1 adds one method whose only assertion is the adapter list below, and commits that test before any production edit. S2 makes that assertion green, rewrites the Grok parser and refusal witnesses, adds one fake-executable launch, and updates the one routing assertion that still requires the refusal. No session waits for input. Parking stays as it is (CARD-1083).

## Slices

- **S1, red witness.** In `tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs` add `The_grok_profile_arguments_are_permission_mode_dontAsk`. No other file changes. No production edit. The method body is only:

```csharp
var adapter = CliProfileAdapters.For(ReviewCliProfiles.Grok);
var request = new ClaudeCliRequest("the prompt", "grok-4.6", ["Read", "Grep", "Glob"], "/repo", TimeSpan.FromMinutes(1), "grok");
adapter.Arguments(request).ShouldBe([
    "--output-format", "streaming-json",
    "--cwd", "/repo",
    "--permission-mode", "dontAsk",
    "--no-subagents",
    "--disable-web-search",
    "--model", "grok-4.6"]);
```

  At `db4359f27188e80b3668339b8745a36f2934110c` the same call returns `["-p", "the prompt", "--model", "grok-4.6", "--no-subagents", "--disable-web-search"]`. The accepted CP-1 red is that `ShouldBe` failure. A pass, a compile error, or a `CliProfileRefusedException` is not the witness. Commit and push S1 before CP-1 and before S2.

- **S2, launch, parser, docs, green witnesses.** Edit `server/Application/Interfaces/ReviewCliProfiles.cs`, `server/Infrastructure/Review/CliProfileAdapters.cs`, `server/Infrastructure/Review/ClaudeCliProcess.cs` (prompt file, class comment), and the one `ClaudeCliResult.Models` sentence in `server/Application/Interfaces/IClaudeCli.cs`. Edit the CLI profiles section of `docs/features/012-review-engine/getting-started.md`, plus the model comment and the eval-import sentence in that same file. In `ReviewCliProfileTests`: keep the S1 method and add, after its list assertion, the blank-model list (no `--model`) and `MaxTurns = 40` (`--max-turns`, `40`); assert `PromptFromFile`, null stdin, `RequireReadOnly("grok").ReadOnly == PermissionMode`, `OutputMode == StreamJson`, and `CanRun`. Rewrite `The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line` to the D-4 fixture (findings text, a `thought` that must be absent, end usage with cache fields, `total_cost_usd` present and `CostUsd` 0, missing `end`, empty text, `type=error`, and the authentication message). Replace the `RequireReadOnly("grok")` throw with the PermissionMode assertion. Make `Problem(..., "grok")` null and keep an unknown-name refusal (`gemini`). Make a settings object whose profile, group, repo, and decision provider are `grok` validate. Keep `gemini` and `opencode` as the startup failures. Point `A_group_on_an_unsafe_profile_fails_at_run_start_without_a_checkout_or_a_call` at `gemini` so it still throws before checkout and before `IClaudeCli`. Delete `A_grok_request_is_refused_before_anything_is_launched`. Add one `[Arguments]` row: `grok 1.0.41 (4220f3b224a6) [stable]` yields `1.0.41`. In `ReviewCliProfileProcessTests` add `A_grok_profile_runs_its_executable_with_permission_mode_dontAsk`, copied from the Codex fake: a shell script on Linux and a batch file on Windows. `--version` prints `grok 1.0.41 (4220f3b224a6) [stable]`. The launch prints two lines, `{"type":"text","data":"pong"}` and an `end` line with `input_tokens` 3 and `output_tokens` 1, and copies the `--prompt-file` contents into the test directory before it exits. Assert the result text `pong`, tokens 3 and 1, cost 0, `CliName` `grok`, `CliVersion` `1.0.41` on both calls, one version probe, argv `--prompt-file` then a path whose copied text is the prompt, then the D-2 list including `--permission-mode` `dontAsk` and `--cwd` equal to the working directory, and no argv equal to the prompt, `-p`, `--sandbox`, `--tools`, or `--always-approve`. In `ReviewModelRoutingTests`, change category `d` from profile `grok` to `gemini` and expect `CLI profile 'gemini' is not a built-in profile`. Commit and push S2 before CP-2.

Existing tests affected under the CARD-1782 categories: none. No migration, public DTO, route, operation label, remote script, or statement budget. `tests/impacted-classes.json` has no row for these files. `ReviewModelRoutingTests` is the neighbor assertion, and it is CP-3.

Files this slice does not edit: `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `GrokTurnRunner.cs`, `docs/agent-kinds.md`.

## Performance budget

No test was executed for this plan. The two new methods do not exist yet, so there is no measured p95. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. CP-1 and CP-2 use `EstimatedMinutes` 14, which covers 784 seconds plus that census's 12-second startup median. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, under the 45-minute advisory. CP-3 reuses CP-2's build. Its `EstimatedMinutes` is 2, a provisional host-startup ceiling for one unit method, not a measured p95. Do not add an explicit row timeout. Do not set `totalTimeoutMinutes`.

The ordinary Code floor is 14 + 14 + 2 = 30 minutes, the sum of `EstimatedMinutes`. Code runs one `--after` per commit: S1 is 14 minutes, S2 is CP-2 and CP-3 together at 16 minutes. Each invocation is under 30 minutes. A selection or run observed over 30 minutes gets a Debug task with that timing. Slot wait stays outside `EstimatedMinutes`. The same census reports slot-wait median 45 seconds and p90 421 seconds. Exit 4 is reported and is not retried unleased.

Phases, all provisional. No container, no schema, no AppHost, no git child, no phone-home process. CP-1 and the unit class start zero processes. CP-2's process test starts the same kind of short-lived fake executable the Codex row already starts, twice, plus one `--version` probe. Record wall, per-test duration, build, and slot wait in the checkpoint receipt and TRX. Unavailable phases stay unknown. [Performance standards](../../test-performance-standards.md).

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2241-grok-red/` | grok-profile-red | `/*/*/ReviewCliProfileTests/The_grok_profile_arguments_are_permission_mode_dontAsk` | D-2 red argv | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the `ShouldBe` against `["-p", "the prompt", "--model", "grok-4.6", "--no-subagents", "--disable-web-search"]` | 1 | 14 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2241-grok/` | grok-profile-green | `/*/*/(ReviewCliProfileTests*)\|(ReviewCliProfileProcessTests*)/*` | D-1 through D-4, both classes | 21 executed, 21 passed, 0 failed, 0 skipped, exit 0. 19 are `ReviewCliProfileTests` (12 methods plus 7 version rows). 2 are `ReviewCliProfileProcessTests` | 21 | 14 |
| CP-3 | S2 | `CP-2 (-NoBuild)` | grok-profile-routing | `/*/*/ReviewModelRoutingTests/Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup` | D-1 neighbor | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0 | 1 | 2 |

`ReviewCliProfileTests*` does not prefix `ReviewCliProfileProcessTests`. A green CP-1 is a stub. A zero-test TRX is not a red witness.

Code runs:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2241-grok-review-cli-profile-plan.md --after S1 --expected-source-sha <S1 sha>`

and the same command with `--after S2` and the S2 sha. Direct builds stay on native `bin/` and `obj/`. The paths above are the row outputs, each ending in a forward slash.

## Mutation pack

Code runs the checkpoint rows and does not run this pack. SourceLanding Mutation runs it after land, one control at a time, on the landed tip. Filter `/*/*/ClassName/ExactTestMethod`. Each control is a baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. These payloads are unbound: binding required after Code. Classification of every row is `higher-tier-required` with reason `binding-missing`.

| Guard | Contract | Control |
| --- | --- | --- |
| G-1 | D-2. The adapter list contains `--permission-mode` `dontAsk`. | PC-1 |
| G-2 | D-1. The adapter list contains no `--sandbox`. | PC-2 |
| G-3 | D-1. `request.Tools` does not add `--tools`. | PC-3 |
| G-4 | D-2. The adapter list does not put the prompt on `-p`. | PC-4 |
| G-5 | D-4. The answer is concatenated `text` data, not raw stdout, and `thought` is absent. | PC-5 |
| G-6 | D-4. A turn with no `end` line fails. | PC-6 |
| G-7 | D-4. `Not signed in` is `Authentication`. | PC-7 |
| G-8 | D-5. `total_cost_usd` does not become `CostUsd`. | PC-8 |
| G-9 | D-3. The child argv starts with `--prompt-file` and the file holds the prompt. | PC-9 |

| PC | Method | Edit | Red assertion |
| --- | --- | --- | --- |
| PC-1 | `The_grok_profile_arguments_are_permission_mode_dontAsk` | Remove `--permission-mode` and `dontAsk` from `Arguments`. | The `ShouldBe` list no longer matches. |
| PC-2 | same | Append `--sandbox` `read-only` in `Arguments`. | The same `ShouldBe` fails. The blank-model assertion is later and is not this red. |
| PC-3 | same | When `Tools` is non-empty, append `--tools` and the joined names. The S1 request carries `Read,Grep,Glob`. | The same `ShouldBe` fails. |
| PC-4 | same | Return the old `-p` list, including the prompt. | The same `ShouldBe` fails on the first element. |
| PC-5 | `The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line` | Return trimmed stdout as the text. | The findings text equality fails, and the result still contains `thought`. |
| PC-6 | same | Treat exit 0 with no `error` line as complete even when `end` is absent. The success fixture still has `end`, so it stays green. | The missing-`end` assertion does not throw `grok -p did not complete the turn`. |
| PC-7 | same | Skip the authentication markers and use `Exit`. | `Kind` is not `Authentication`. |
| PC-8 | same | Copy `end.total_cost_usd` onto `CostUsd`. | `CostUsd` is not 0. |
| PC-9 | `A_grok_profile_runs_its_executable_with_permission_mode_dontAsk` | Leave `PromptFromFile` false, so the prompt stays off the command and no file is written. | The recorded argv has no `--prompt-file`, or the copied prompt text is absent. |

PC-1 through PC-4 share one method. Assertion order is the full list first, so each of those edits fails that list. PC-5 through PC-8 share the parser method. The success parse is first, then missing `end`, then authentication, then cost, so each edit fails its own later assertion while the earlier ones stay green. PC-9 is the only process control. Filters:

- PC-1 through PC-4: `/*/*/ReviewCliProfileTests/The_grok_profile_arguments_are_permission_mode_dontAsk`
- PC-5 through PC-8: `/*/*/ReviewCliProfileTests/The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line`
- PC-9: `/*/*/ReviewCliProfileProcessTests/A_grok_profile_runs_its_executable_with_permission_mode_dontAsk`

Nine controls, eighteen phases. The first phase uses the cold row estimate, 14 minutes. Later phases are one-project incremental rebuilds: provisional 3 minutes, between a warm compile and the cold census, not a p95. The first PC receipt replaces that 3. Floor: 14 + 17 × 3 = 65 minutes, plus slot wait. One lease per build. A batch over 30 minutes gets a Debug task with the receipt. Code plus this pack is 95 minutes before slot wait.

## Activate

No EF migration and no schema change. The running server keeps refusing `grok` until that server process is restarted onto this build. A land onto master does not restart the hosts. After restart, startup accepts a `grok` profile, group, repo, eval case, and `claude-cli` decision or completion provider. No runner restart and no migration downgrade.

## Out of scope

A live `grok -p` or `--prompt-file` launch, a captured 1.0.41 transcript, sandbox profile names, built-in tool ids, `GROK_HOME` isolation, pricing from `total_cost_usd`, `docs/agent-kinds.md`, and any edit to `GrokTurnArguments`. Delegation already maps `grok` to `AgentKind.Grok` and is unchanged. Profile selection order and the `--version` probe are unchanged. Claude Code's appended system prompt stays Claude Code only; a Grok prompt file is the whole brief.
