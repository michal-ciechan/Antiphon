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

## Verification design

Appended for TestDesign. Decisions D-1 through D-6, the slices, and the product out-of-scope list are unchanged. This section is the only verification design. The closed rows stay the one `### Checkpoints` table below. There is no second `### Checkpoints` heading.

Enforcement is `--permission-mode dontAsk` only. The launch passes no `--sandbox` and no `--tools`. `PermissionMode` means the CLI denies actions that need approval and does not prompt. Read tools and Grok's built-in read-only shell commands still run. The product records that flag on argv. It does not observe a denied write.

The accepted red is one assertion, and it is the only red row. After the S1 commit and before any production edit, `ReviewCliProfileTests.The_grok_profile_arguments_are_permission_mode_dontAsk` fails at its only statement, `adapter.Arguments(request).ShouldBe([...])`. The actual list at this base is `["-p", "the prompt", "--model", "grok-4.6", "--no-subagents", "--disable-web-search"]`. The first mismatch is index 0: actual `-p`, expected `--output-format`. A pass, a compile error, or a `CliProfileRefusedException` is not that witness. `Arguments` returns the list and does not throw.

The fake-executable witness proves our launch wiring. `A_grok_profile_runs_its_executable_with_permission_mode_dontAsk` starts a shell script on Linux and a batch file on Windows, copied from `WriteFakeCodex` in `ReviewCliProfileProcessTests`. The script's `--version` prints `grok 1.0.41 (4220f3b224a6) [stable]`. The launch prints `{"type":"text","data":"pong"}` and an `end` line with `input_tokens` 3 and `output_tokens` 1, and copies the `--prompt-file` bytes into the test directory before it exits. The assertions then prove: result text `pong`; tokens 3 and 1; cost 0; `CliName` `grok` and `CliVersion` `1.0.41` on both calls; one version probe; argv starts with `--prompt-file` and a path whose copied text is the prompt, then the D-2 list, including `--permission-mode` `dontAsk` and `--cwd` equal to the working directory; the prompt, `-p`, `--sandbox`, `--tools`, and `--always-approve` are absent from argv. The child is that script. The witness does not prove that grok 1.0.41 honors `dontAsk`, denies a write, emits this `streaming-json` shape, or isolates `GROK_HOME` or the checkout's instructions. A live launch that would prove those behaviours is the exclusion under Out of scope.

Classification of every row is Unit. `ReviewCliProfileTests` and `ReviewCliProfileProcessTests` already carry `[Category("Unit")]`. The process class also carries `ParallelLimiter<ProcessSpawnLimit>`. Do not mark these methods Integration or Slow. The process child is a fixture script in the same Unit class as the Codex witness. A real grok process is out of scope. No session waits for input. Parking stays as it is (CARD-1083).

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `ReviewCliProfiles.cs`: `CliReadOnlyEnforcement` (`ToolAllowlist`, `ReadOnlySandbox`, `None`), `Grok` (`Text`, `None`, `ReadOnlyGap` set), `CanRun`, `RequireReadOnly`, `Problem` | Admission gate. Today `RequireReadOnly("grok")` throws. V-2 and R-8. |
| `CliProfileAdapters.cs`: `ICliProfileAdapter` has `Arguments`, `Stdin`, `Environment`, `Parse`, `VersionArguments`. No `PromptFromFile`. `GrokCliAdapter.Arguments` returns `["-p", prompt, "--model", model, "--no-subagents", "--disable-web-search"]` when the model is set. `Parse` returns trimmed stdout. | Argv and parser. V-1, V-3, R-1 through R-6, R-10. |
| `ClaudeCliProcess.RunAsync`: `RequireReadOnly`, then `ReviewChildProcess.RunAsync(command, adapter.Arguments, adapter.Stdin, ...)`. No prompt file. | Process boundary. V-4 and R-7 once S2 prepends `--prompt-file`. |
| `ReviewCliProfileTests.cs`, the whole class. 12 non-version `[Test]` methods plus `The_version_is_the_version_token_of_the_first_line` with 6 `[Arguments]` rows (18 executed). The grok shape test expects the `-p` list and plain `PONG`. `A_grok_request_is_refused_before_anything_is_launched` expects `Refused` before launch. | V-1, V-2, V-3, V-5, V-6. S2 deletes the refused-before-launch method and adds one version row. |
| `ReviewCliProfileProcessTests.cs`, the whole class, including `WriteFakeCodex`. One Unit method. Two `RunAsync` calls and one `--version` probe. | Nearest fixture. V-4 copies this script shape. |
| `ReviewModelRoutingTests.Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup`. One `[Test]`, no `[Arguments]`. `problems[3]` requires the grok read-only refusal for category `d`. | V-7 and R-9. CP-3. |
| `getting-started.md` CLI profiles (the `grok` table row, the refused bullet, the startup example), the model front-matter comment (`claude-code or codex`), and the eval-import sentence | D-5. Review reads the diff. No checkpoint row. |

`GrokTurnRunner.cs`, `GrokTurnArguments`, `docs/agent-kinds.md`, and the session-runner files named in the slice exclusion are unread as change targets. They stay out of this design.

### Delivery inventory

No queue, no session input, and no UserPrompt transcript. The new handoff is the child process plus one temp file.

Producer: `ClaudeCliProcess.RunAsync`, only when `PromptFromFile` is true. Destination: the child's argv (`--prompt-file` then the path) and the UTF-8 bytes of `request.Prompt` with no BOM. Persistence boundary: a new file under the temp directory, name prefix `antiphon-review-grok-`, a new guid, suffix `.txt`. The prompt is not logged. `finally` deletes the file and swallows `IOException` and `UnauthorizedAccessException`. There is no durable product row and no replay.

Recovery cases for a queue do not apply. A failed write fails the launch. A crash after the write and before `finally` can leave the file; that residue is not a reviewer-contract receipt.

Observable receipt, by the test's own copy: the fixture copies the `--prompt-file` bytes into the test directory before exit, and the test reads that copy and the recorded argv. Parsed text `pong` is the stdout receipt. A result that only checked `pong` would miss the prompt path. The copy plus argv is the recipient evidence.

Substitute: the shell or batch fixture stands in for the grok executable. It prints the two lines the parser accepts. It does not implement permission mode. Busy, already-eligible, and enqueue-failure cases are declared inapplicable because there is no queue.

### Proves it works now

- V-1: The tools-bearing request gets the D-2 list. | Unit | `ReviewCliProfileTests.The_grok_profile_arguments_are_permission_mode_dontAsk` | `ShouldBe` the ten-element list in S1 (`--output-format` through `--model` `grok-4.6`).
  Recipe: `CliProfileAdapters.For(ReviewCliProfiles.Grok).Arguments` on `ClaudeCliRequest("the prompt", "grok-4.6", ["Read", "Grep", "Glob"], "/repo", 1 minute, "grok")`. Variant: S1's method body is only this equality. Case: tools are non-empty. Oracle: exact list equality. Reachability: the adapter method, in process, zero child processes. Classification: Unit. Unfixed red at the `ShouldBe`. First mismatch index 0, actual `-p`, expected `--output-format`. CP-1.
- V-2: Blank model, max turns, prompt-from-file, and admission. | Unit | the same method, assertions S2 adds after the list | Blank model omits `--model`. `MaxTurns = 40` appends `--max-turns`, `40`. `PromptFromFile` is true. `Stdin` is null. `RequireReadOnly("grok").ReadOnly` is `PermissionMode`. `OutputMode` is `StreamJson`. `CanRun` is true.
  Recipe: three more `Arguments` or property reads on that adapter and profile, after the V-1 equality. Variant: none of these statements exist in the S1 commit. Case: blank model and `MaxTurns` 40. Oracle: list equality, then `ShouldBe(CliReadOnlyEnforcement.PermissionMode)`. Reachability: in process. Classification: Unit. First run is on the S2 commit, with the production edit, so this is a green witness. The pre-fix red for the contract is V-1.
- V-3: The parser returns findings text and the D-4 usage split. | Unit | `The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line`, rewritten in S2 | Findings text is the concatenated `text` data. A `thought` line is absent from the result. `end.usage` supplies tokens and cache fields. `total_cost_usd` is present and `CostUsd` is 0. Missing `end`, empty text, `type=error`, and the authentication message throw as D-4 says.
  Recipe: `adapter.Parse` on fixture stdout lines. Variant: the current method expects the `-p` list and plain `PONG`. Case: success line, then the failure lines. Oracle: result equality, `Models` split, and `ClaudeCliException` message and `Kind`. Reachability: in process. Classification: Unit. Green on S2. CP-2.
- V-4: The process witness launches the fixture with the prompt file and `dontAsk`. | Unit | `ReviewCliProfileProcessTests.A_grok_profile_runs_its_executable_with_permission_mode_dontAsk` | Text `pong`, tokens 3 and 1, cost 0, name `grok`, version `1.0.41` on both calls, one version probe, argv and copied prompt as the witness paragraph states.
  Recipe: `ClaudeCliProcess.RunAsync` twice against the temp script, command set on `Review:Agents:Cli:Profiles:grok:Command`. Variant: Linux shell script, Windows batch file. Case: two calls, version cached on the second. Oracle: result fields, `calls` count 1, argv order, copied file text. Reachability: `RunAsync` to `ReviewChildProcess` to the script. Three process starts. Classification: Unit. The method does not exist at S1. Green on S2. CP-2.
- V-5: A configured `grok` is accepted, and `gemini` and `opencode` still fail. | Unit | `The_built_in_profiles_are_claude_code_by_default_and_an_unknown_or_unsafe_one_is_refused`, `An_eval_case_carries_its_cli_profile_both_ways`, `Startup_validation_names_each_unknown_or_unsafe_profile_by_its_key`, `A_group_on_an_unsafe_profile_fails_at_run_start_without_a_checkout_or_a_call` | `RequireReadOnly("grok")` returns `PermissionMode`. `Problem(..., "grok")` is null. A settings object whose profile, group, repo, and decision provider are `grok` validates. Startup failures that remain are `gemini` and `opencode`. The group-start test points at `gemini` and still throws before checkout and before `IClaudeCli`. `A_grok_request_is_refused_before_anything_is_launched` is deleted.
  Recipe: the existing methods, with those inputs retargeted in S2. Variant: unknown name `gemini`. Case: grok on every admission key, gemini on the unsafe group. Oracle: null problem, validator success, and the gemini refusal message before any checkout call. Reachability: validators and `CliReviewAgentRunner` with `RecordingCli`. Classification: Unit. CP-2.
- V-6: The 1.0.41 banner parses as `1.0.41`. | Unit | `The_version_is_the_version_token_of_the_first_line` | New `[Arguments]` row `grok 1.0.41 (4220f3b224a6) [stable]` yields `1.0.41`. The existing `1.0.13` row stays.
  Recipe: `CliProfileAdapters.ParseVersion`. Variant: one added arguments row, seven rows total. Case: the banner this runner printed. Oracle: exact version string. Reachability: the static parser. Classification: Unit. CP-2. Counted inside the 19 profile-class results.
- V-7: Category `d` names an unknown profile. | Unit | `ReviewModelRoutingTests.Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup` | Profile `gemini`. `problems[3]` starts with `CLI profile 'gemini' is not a built-in profile`. Count stays 4.
  Recipe: `ReviewReviewerSettingsValidator.Problems` on the in-memory bad settings. Variant: the current code sets category `d` to `grok` and expects the read-only refusal. Case: one `[Test]`, one executed result. Oracle: `ShouldStartWith` on `problems[3]`. Reachability: the validator, in process. Classification: Unit. CP-3, reusing CP-2's build.

### Guards the regression

- R-1: The adapter list does not return to `-p` plus the prompt. V-1's `ShouldBe`. PC-1 and PC-4.
- R-2: The same list contains no `--sandbox` and no `--tools`, including when `Tools` is `Read,Grep,Glob`. V-1's `ShouldBe`. PC-2 and PC-3.
- R-3: The answer is concatenated `text` data, and `thought` is absent. V-3's findings equality. PC-5.
- R-4: Exit 0 with no `end` throws `grok -p did not complete the turn`. V-3. PC-6.
- R-5: `Not signed in` is `ClaudeCliFailureKind.Authentication`, with the `grok -p authentication failed` message. V-3. PC-7.
- R-6: `end.total_cost_usd` stays off `CostUsd` (`CostUsd` is 0). V-3. PC-8.
- R-7: Child argv starts with `--prompt-file` and the copied file holds the prompt. V-4. PC-9.
- R-8: `RequireReadOnly("grok").ReadOnly` is `PermissionMode`. V-2's equality, placed after the argv `ShouldBe`. PC-10. `CanRun` and the startup acceptance in V-5 are the same admission, read by CP-2, and they are not a second control.
- R-9: The routing row no longer uses grok as the profile that cannot run. V-7. No separate control: the production edit that admits grok makes the old expected prefix fail, and S2 changes the input to `gemini`.
- R-10: Empty text after a clean `end` throws `grok -p answered with no text.` V-3, in the parser method, after the missing-`end` assertion. This is not a separate control. The four parser edits are PC-5 through PC-8. An error line's generic message is the same method and is not a control either.

### Guard inventory

| ID | Decision and guard | V/R | Control |
|---|---|---|---|
| G-1 | D-2. The adapter list contains `--permission-mode` `dontAsk`. | V-1, R-1 | PC-1 |
| G-2 | D-1. The adapter list contains no `--sandbox`. | V-1, R-2 | PC-2 |
| G-3 | D-1. `request.Tools` does not add `--tools`. | V-1, R-2 | PC-3 |
| G-4 | D-2. The adapter list does not put the prompt on `-p`. | V-1, R-1 | PC-4 |
| G-5 | D-4. The answer is concatenated `text` data, and `thought` is absent. | V-3, R-3 | PC-5 |
| G-6 | D-4. A turn with no `end` line fails. | V-3, R-4 | PC-6 |
| G-7 | D-4. `Not signed in` is `Authentication`. | V-3, R-5 | PC-7 |
| G-8 | D-5. `total_cost_usd` does not become `CostUsd`. | V-3, R-6 | PC-8 |
| G-9 | D-3. The child argv starts with `--prompt-file` and the file holds the prompt. | V-4, R-7 | PC-9 |
| G-10 | D-1. `ReviewCliProfiles.Grok.ReadOnly` is `PermissionMode`, so `CanRun` is true. The argv list does not read this field today, so G-1 can stay green while the profile is still `None` or is retagged `ReadOnlySandbox`. | V-2, R-8 | PC-10 |

guards=10, mapped=10, missing=0, duplicate PC maps=0.

File deletion in the `finally` is specified in D-3 and is not a guard. The delete swallows `IOException` and `UnauthorizedAccessException`. The safety-critical receipt is G-9: the child was given the file. A leftover temp file is not a read-only admission.

### Positive controls

Code runs V-1 through V-7 and does not run these controls. SourceLanding Mutation runs them after land, one control at a time, on the landed tip. Each control is a baseline, one compiling edit, a red run, a restore, and a green run. Filter `/*/*/ClassName/ExactTestMethod`. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit.

These payloads are unbound: binding required after Code. Classification of every row is `higher-tier-required` with reason `binding-missing`.

PC-1 through PC-9 are the pack this plan already stated. PC-10 is the admission control added here so G-10 has its own edit. Assertion order in `The_grok_profile_arguments_are_permission_mode_dontAsk`: the full-list `ShouldBe` first, then the blank-model list, then `MaxTurns`, then `PromptFromFile` and null stdin, then `RequireReadOnly("grok").ReadOnly.ShouldBe(CliReadOnlyEnforcement.PermissionMode)`. PC-1 through PC-4 fail the list. PC-10 leaves that list green and fails the `PermissionMode` equality. Parser order stays success, then missing `end`, then authentication, then cost.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | G-1. Remove `--permission-mode` and `dontAsk` from `Arguments`. | `The_grok_profile_arguments_are_permission_mode_dontAsk`. The `ShouldBe` list no longer matches. |
| PC-2 | G-2. Append `--sandbox` `read-only` in `Arguments`. | Same method. The same `ShouldBe` fails. The blank-model assertion is later and is not this red. |
| PC-3 | G-3. When `Tools` is non-empty, append `--tools` and the joined names. The S1 request carries `Read,Grep,Glob`. | Same method. The same `ShouldBe` fails. |
| PC-4 | G-4. Return the old `-p` list, including the prompt. | Same method. The same `ShouldBe` fails on index 0 (`-p` versus `--output-format`). |
| PC-5 | G-5. Return trimmed stdout as the text. | `The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line`. The findings text equality fails, and the result still contains `thought`. |
| PC-6 | G-6. Treat exit 0 with no `error` line as complete even when `end` is absent. The success fixture still has `end`, so it stays green. | Same method. The missing-`end` assertion does not throw `grok -p did not complete the turn`. |
| PC-7 | G-7. Skip the authentication markers and use `Exit`. | Same method. `Kind` is not `Authentication`. |
| PC-8 | G-8. Copy `end.total_cost_usd` onto `CostUsd`. | Same method. `CostUsd` is not 0. |
| PC-9 | G-9. Leave `PromptFromFile` false, so the prompt stays off the command and no file is written. | `A_grok_profile_runs_its_executable_with_permission_mode_dontAsk`. The recorded argv has no `--prompt-file`, or the copied prompt text is absent. |
| PC-10 | G-10. Set `ReviewCliProfiles.Grok`'s enforcement to `CliReadOnlyEnforcement.ReadOnlySandbox` and leave `ReadOnlyGap` null, so `CanRun` stays true. | `The_grok_profile_arguments_are_permission_mode_dontAsk`. `RequireReadOnly("grok").ReadOnly.ShouldBe(CliReadOnlyEnforcement.PermissionMode)` fails, actual `ReadOnlySandbox`. The argv `ShouldBe` stays green. Setting `None` throws `CliProfileRefusedException` before the equality and is not this red. |

| PC | Filter |
|---|---|
| PC-1, PC-2, PC-3, PC-4, PC-10 | `/*/*/ReviewCliProfileTests/The_grok_profile_arguments_are_permission_mode_dontAsk` |
| PC-5, PC-6, PC-7, PC-8 | `/*/*/ReviewCliProfileTests/The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line` |
| PC-9 | `/*/*/ReviewCliProfileProcessTests/A_grok_profile_runs_its_executable_with_permission_mode_dontAsk` |

### Out of scope

The product exclusions under the plan's `## Out of scope` stay: a live `grok` launch, a captured 1.0.41 transcript, sandbox profile names, built-in tool ids, `GROK_HOME` isolation, pricing from `total_cost_usd`, `docs/agent-kinds.md`, any edit to `GrokTurnArguments`, delegation's `AgentKind.Grok` mapping, profile selection order, the `--version` probe mechanism, and Claude Code's appended system prompt.

Verification exclusions on top of that list:

- The `finally` delete of the prompt file has no assertion and no control.
- R-10's empty-text throw and the generic `type=error` message have no separate control.
- D-5's doc sentences have no test. Review reads `getting-started.md`.
- No session, queue, migration, public DTO, route, operation label, remote script, or statement budget.

### Existing tests affected

CARD-1782 categories: none. No migration, public DTO, route, operation label, remote script, or statement budget. `tests/impacted-classes.json` has no row for `ReviewCliProfiles.cs`, `CliProfileAdapters.cs`, `ClaudeCliProcess.cs`, `IClaudeCli.cs`, or these test classes.

Classes this slice edits: `ReviewCliProfileTests` (one method added, one method deleted, the parser method rewritten, one version row added), `ReviewCliProfileProcessTests` (one method added; the Codex method stays), `ReviewModelRoutingTests` (category `d` and `problems[3]`'s expected prefix). The routing method is the neighbor, and it is CP-3.

The closed rows are the one table below. Red and green are different commits, so CP-1 and CP-2 do not share a build. `Min` is the executed count. Failed tests count as executed. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot. Each building row uses a fresh `bin-c2241-*` directory ending in a forward slash. CP-3 reuses CP-2 because both are `After` S2. Direct builds stay on native `bin/` and `obj/`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2241-grok-red/` | grok-profile-red | `/*/*/ReviewCliProfileTests/The_grok_profile_arguments_are_permission_mode_dontAsk` | V-1, R-1 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `adapter.Arguments(request).ShouldBe` against `["-p", "the prompt", "--model", "grok-4.6", "--no-subagents", "--disable-web-search"]`. First mismatch index 0: actual `-p`, expected `--output-format` | 1 | 14 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2241-grok/` | grok-profile-green | `/*/*/(ReviewCliProfileTests*)\|(ReviewCliProfileProcessTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8, R-10 | 21 executed, 21 passed, 0 failed, 0 skipped, exit 0. 19 are `ReviewCliProfileTests` (12 methods plus 7 version rows). 2 are `ReviewCliProfileProcessTests`. Classification Unit | 21 | 14 |
| CP-3 | S2 | `CP-2 (-NoBuild)` | grok-profile-routing | `/*/*/ReviewModelRoutingTests/Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup` | V-7, R-9 | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Classification Unit | 1 | 2 |

`ReviewCliProfileTests*` does not prefix `ReviewCliProfileProcessTests`. The parenthesized filter has a trailing `*` on each operand. A green CP-1 is a stub. A zero-test TRX is not a red witness. All three rows are Unit. None are Integration or Slow.

Current counts, read from the classes at this plan commit: `ReviewCliProfileTests` has 12 non-version `[Test]` methods and 6 version rows (18 executed). S1 adds the argv method. S2 deletes `A_grok_request_is_refused_before_anything_is_launched` and adds the `1.0.41` row, leaving 12 methods plus 7 version rows (19). `ReviewCliProfileProcessTests` has 1 method today and 2 after S2. The routing method is one result and is not in the CP-2 filter. 19 + 2 = 21.

Code runs:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2241-grok-review-cli-profile-plan.md --after S1 --expected-source-sha <S1 sha>`

and the same command with `--after S2` and the S2 sha. Direct builds stay on native `bin/` and `obj/`. The paths above are the row outputs, each ending in a forward slash. Do not pass `--row-timeout` or `totalTimeoutMinutes`. The derived row ceilings are `max(15, 3 * EstimatedMinutes)`: 42, 42, and 15 minutes. The derived total allowance is `max(30, 2 * 30 + 10)` = 70 minutes. No `totalTimeoutOverrideReason`.

### Cost

- Ordinary V/R floor (Code) = 14 + 14 + 2 = **30 minutes estimated**. That is the sum of `EstimatedMinutes`. CP-1's bin is `bin-c2241-grok-red/`. CP-2's bin is `bin-c2241-grok/`. CP-3 reuses CP-2's bin with `--no-build`. S1's invocation is CP-1 at 14 minutes. S2's invocation is CP-2 and CP-3 together at 16 minutes. Each invocation is under 30 minutes. Slot wait is outside the 30. These figures are the performance budget's provisional census ceiling (p90 build 784 seconds plus 12 seconds startup), not a measured p95 of these methods. No container, schema, AppHost, or git child.
- PC floor (Mutation) = **71 minutes estimated**, unmeasured. Ten controls, twenty phases. The first phase uses the cold row estimate, 14 minutes. Each later phase is one incremental rebuild of `tests/Antiphon.Tests`, provisional 3 minutes, plus the one method. Floor: 14 + 19 × 3 = 71 minutes, plus slot wait. One lease per build. Filters are the three method paths in the positive-control table.
- Total = build and setup inside those row estimates + V/R 30 minutes + PC red/restore/green 71 minutes = **101 minutes estimated** before slot wait. Code pays the 30. Mutation pays the 71. Code does not run the pack.
- Savings against a cold rebuild per later phase: 14 − 3 = 11 minutes each, 19 × 11 = 209 minutes of cold-build time not repeated. That is arithmetic on the provisional estimates, not a measurement. The red commit runs one method (Min 1) instead of the 21-result green selection; the cold build still dominates, so the test-body saving is unmeasured and small beside 14 minutes. Zero further process-start savings: dropping a script start would drop the witness.
- R10, counted from the call sites, not measured. V-1, V-2, V-3, V-5, V-6, and V-7 start zero processes. V-4 starts three short-lived fixture processes (two launches and one `--version` probe). The existing Codex method in the same class starts the same three. No dotnet child, database, or browser. The exact argv `ShouldBe` is the D-2 contract, so it stays. No missing seam or budget gap sends this back to Plan.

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
| G-10 | D-1. `ReviewCliProfiles.Grok.ReadOnly` is `PermissionMode`. | PC-10 |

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
| PC-10 | `The_grok_profile_arguments_are_permission_mode_dontAsk` | Set `Grok`'s enforcement to `ReadOnlySandbox` and leave `ReadOnlyGap` null. | `ReadOnly.ShouldBe(PermissionMode)` fails, actual `ReadOnlySandbox`. The argv `ShouldBe` stays green. `None` throws and is not this red. |

PC-1 through PC-4 and PC-10 share one method. Assertion order is the full list first, so PC-1 through PC-4 fail that list. PC-10 fails the later `PermissionMode` equality and leaves the list green. PC-5 through PC-8 share the parser method. The success parse is first, then missing `end`, then authentication, then cost, so each edit fails its own later assertion while the earlier ones stay green. PC-9 is the only process control. The verification-design tables are the same pack. Filters:

- PC-1 through PC-4 and PC-10: `/*/*/ReviewCliProfileTests/The_grok_profile_arguments_are_permission_mode_dontAsk`
- PC-5 through PC-8: `/*/*/ReviewCliProfileTests/The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line`
- PC-9: `/*/*/ReviewCliProfileProcessTests/A_grok_profile_runs_its_executable_with_permission_mode_dontAsk`

Ten controls, twenty phases. The first phase uses the cold row estimate, 14 minutes. Later phases are one-project incremental rebuilds: provisional 3 minutes, between a warm compile and the cold census, not a p95. The first PC receipt replaces that 3. Floor: 14 + 19 × 3 = 71 minutes, plus slot wait. One lease per build. A batch over 30 minutes gets a Debug task with the receipt. Code plus this pack is 101 minutes before slot wait.

## Activate

No EF migration and no schema change. The running server keeps refusing `grok` until that server process is restarted onto this build. A land onto master does not restart the hosts. After restart, startup accepts a `grok` profile, group, repo, eval case, and `claude-cli` decision or completion provider. No runner restart and no migration downgrade.

## Out of scope

A live `grok -p` or `--prompt-file` launch, a captured 1.0.41 transcript, sandbox profile names, built-in tool ids, `GROK_HOME` isolation, pricing from `total_cost_usd`, `docs/agent-kinds.md`, and any edit to `GrokTurnArguments`. Delegation already maps `grok` to `AgentKind.Grok` and is unchanged. Profile selection order and the `--version` probe are unchanged. Claude Code's appended system prompt stays Claude Code only; a Grok prompt file is the whole brief.
