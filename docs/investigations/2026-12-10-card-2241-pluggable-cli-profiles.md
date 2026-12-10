# CARD-2241 pluggable CLI profiles against master

Confirmed at `origin/master` `300db028cbb5bee3a07d44d5393d5c87a7686a4d` on 2026-12-10. Reconstructed from source, the board card, public GitHub #120, and `grok --help` on this runner. No product build or test was run.

CARD-2241 (`0b5eec8d-d5df-44d9-9a23-3b71cbe0ecdb`, board `8988ca03-7414-47ad-b0b6-51556c701703`) is **InProgress**, High/Normal, rank 7, external **#120**. `gh` is not installed here (exit 127). The public issue page is still **open**, labels `enhancement` and `status:review`, body identical to the card, no comments. It references `04247d40f0d47645c9b7ee95098a69e35a7e2890` and `c88e1e22ef2329f308fa34ed2331a294390ff83a`. Both are ancestors of this master.

The card stays open. Points 3 and 4 are met. Points 1 and 2 are open on the Grok profile: master still refuses it because no read-only flag was documented for Grok 1.0.13, while this host's `grok 1.0.41 (4220f3b224a6) [stable]` advertises `--tools`, `--disallowed-tools`, `--sandbox` and `--permission-mode`, and `GrokTurnArguments` already launches read-only with `--permission-mode dontAsk`.

## Acceptance

### 1. CLI profiles for the reviewer and the decision/completion one-shot transports — open

Claude Code and Codex meet the shape, including decision and completion. The Grok profile is a refused stub whose argument template is the 1.0.13 `-p` line.

`ReviewCliProfiles` defines `claude-code`, `codex` and `grok` (`server/Application/Interfaces/ReviewCliProfiles.cs:64-81`). Each descriptor carries an executable, an output mode and a read-only mode. Adapters supply the argument list, stdin, environment and parser (`server/Infrastructure/Review/CliProfileAdapters.cs:15-46`). The working directory is the child process directory (`ClaudeCliProcess.cs:83`).

- Claude Code: `claude -p` with `--model`, `--output-format json` (or `stream-json` when events are captured), `--tools` / `--allowedTools`, and settings isolation `--setting-sources "" --no-session-persistence --strict-mcp-config` (`ClaudeCliProcess.cs:195-206`). Output mode `Json`, enforcement `ToolAllowlist` (`ReviewCliProfiles.cs:68-69`). Parser is `ClaudeCliProcess.Parse` (`CliProfileAdapters.cs:108`).
- Codex: `codex exec --json --skip-git-repo-check -c sandbox_mode="read-only" [-m model] -`, prompt on stdin (`CliProfileAdapters.cs:128-137`). Output mode `StreamJson`, enforcement `ReadOnlySandbox` (`ReviewCliProfiles.cs:71-72`). Parser reads `agent_message` / `turn.completed` (`CliProfileAdapters.cs:143-192`). No flag isolates `CODEX_HOME` or the checkout's `AGENTS.md` (`CliProfileAdapters.cs:117-118`, `docs/features/012-review-engine/getting-started.md:735-736`). The profile still runs.
- Decision and completion dialects `claude-cli` pass the provider's `CliProfile` into the same process (`server/Infrastructure/Review/ClaudeCliModels.cs:36`, `:87`; `ClaudeCliScratch.RunAsync` at `:347-367` sends an empty tool list and a scratch directory). Startup validation refuses a profile that cannot run read-only (`server/Api/ReviewChainRegistration.cs:62-64`). Witness: a `grok` decision provider is a startup failure (`tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs:113-115`).

Grok's template is still `grok -p <prompt> [--model] --no-subagents --disable-web-search`, plain text, enforcement `None` (`ReviewCliProfiles.cs:74-77`, `CliProfileAdapters.cs:199-239`). Those lines are still `04247d40f0d` (blame). The adapter comment says this template is what a run would use once a read-only flag exists, and `RequireReadOnly` throws before launch (`ReviewCliProfiles.cs:102-108`, `ClaudeCliProcess.cs:54-61`).

`grok --help` on this runner (version line `grok 1.0.41 (4220f3b224a6) [stable]`) lists `--tools` (built-in tools to allow), `--disallowed-tools`, `--sandbox <PROFILE>` (env `GROK_SANDBOX`), `--permission-mode` (`default`, `acceptEdits`, `auto`, `dontAsk`, `bypassPermissions`, `plan`), `--output-format` (`plain`, `json`, `streaming-json`, `streaming-messages-json`), `--prompt-file` and `-p`. The review template uses none of the restriction or JSON flags.

### 2. Map the read-only reviewer contract, and fail clearly when a CLI cannot enforce it — open

Claude Code and Codex are mapped. Grok fails clearly, and the reason it fails is stale.

The contract is tools Read, Grep and Glob (`CliReviewAgentRunner.cs:47`) and a `review-findings/1` document parsed from whatever CLI produced the text (`getting-started.md:729-730`).

- Claude Code sends that exact allowlist (`ClaudeCliProcess.cs:203-205`).
- Codex sends `sandbox_mode="read-only"` and does not name tools (`CliProfileAdapters.cs:114-117`, `:130`).
- Grok: `RequireReadOnly("grok")` throws `CLI profile 'grok' cannot enforce the read-only reviewer contract: ... Choose claude-code or codex.` (`ReviewCliProfiles.cs:105-107`). The same refusal is pinned at startup (`ReviewCliProfileTests.cs:98-108`), at run create (`ReviewService.cs:246-257`), at eval create (`ReviewEvalService.cs:155-161`) and before any process (`CliReviewAgentRunner.cs:101-111`, `ReviewCliProfileTests.cs:201-229`). `A_grok_request_is_refused_before_anything_is_launched` points `Command` at a missing executable and still gets the refusal, so the executable is never started (`ReviewCliProfileTests.cs:201-211`).

The refusal text says Grok's headless mode has no documented tool allowlist or read-only sandbox (`ReviewCliProfiles.cs:76-77`), citing `docs/agent-kinds.md` and the getting-started section. Getting-started still says the repository documents no tool allowlist, read-only sandbox, settings isolation, stdin prompt or JSON result (`getting-started.md:738-745`). `docs/agent-kinds.md` still records Grok 1.0.13 behaviour (`:132`, `:471`) and does not mention `--tools`, `--sandbox` or `--permission-mode dontAsk`.

The session runner already maps a read-only Grok turn. `GrokTurnArguments` documents `read-only` as `--permission-mode dontAsk`: read tools and Grok's built-in read-only shell commands run, and anything that would need approval is denied (`src/Antiphon.SessionRunner/GrokA2A/GrokTurnRunner.cs:46-57`, `:73-94`). `RunnerA2ASettings.GrokSandbox` names sandbox profiles `off`, `workspace`, `read-only` and `strict` (`src/Antiphon.SessionRunner.Codex/A2A/RunnerA2ASettings.cs:63-67`). The review adapter does not call that mapping.

This pass did not launch `grok -p` or `--prompt-file` to show a write being denied, and `--help` does not list the sandbox profile names or the built-in tool ids. Whether `--tools` can be set to the reviewer trio, and whether `dontAsk` or `--sandbox read-only` holds for a one-shot review prompt, is unread.

### 3. Select the profile per reviewer group, per repo, or per eval — met

`CliProfileFor` resolves, most specific first: the run (eval case or create-run `cliProfile`), the check-chosen model profile, `Cli:GroupProfiles` (a `security-2` split uses `security`), the repo row, `Cli:Profile`, else `claude-code` (`server/Application/Settings/ReviewAgentSettings.cs:226-247`). Create-run stores the name only after `RequireReadOnly` (`ReviewService.cs:246-257`, `:459`). An eval case or named variant supplies `cliProfile`, and a bad name is rejected before any run exists (`ReviewEvalService.cs:155-161`; parse/write witness `ReviewCliProfileTests.cs:79-83`). Getting-started records the same order (`getting-started.md:750-760`). `c88e1e22ef` is the later eval-variant commit GitHub links, and it is on this master.

### 4. Record the CLI name and version on each execution — met

A launch that returns stamps `CliName` and `CliVersion` from one `--version` probe per command (`ClaudeCliProcess.cs:115-118`, `:159-186`). The reviewer node copies them onto the execution (`ReviewReviewSteps.cs:1538-1539`). Run detail returns `nodes[].cliName` / `cliVersion` (`ReviewService.cs:3146`). The model-call cache key includes profile and version (`ReviewModelCache.cs:114-128`, `ReviewModelCacheKey.cs:225-241`), and the trace span sets `antiphon.cli.name` and `antiphon.cli.version` from the attempt header (`ReviewTranscriptTrace.cs:119-124`). The Codex process witness expects `codex` / `0.172.0` (`ReviewCliProfileProcessTests.cs:49-55`). A refused Grok call never launches, so it has no version row; that follows point 2.

## In-flight overlap

The open work is `ReviewCliProfiles.cs`, `CliProfileAdapters.cs` (`GrokCliAdapter`), `ClaudeCliProcess.RunAsync`'s refusal, `getting-started.md` § CLI profiles, and `tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs` plus `ReviewCliProfileProcessTests.cs`.

Those paths do not include `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*` or `HostStats*`. `GrokTurnArguments` is evidence of a launch shape already on master. This slice does not need to edit it.

## Not done, noted

Plan the Grok one-shot launch from `GrokTurnArguments` read-only (`--permission-mode dontAsk`, and `--sandbox` only if a profile is shown to hold) plus a parser for the chosen `--output-format`, then witness one fake-executable launch in `ReviewCliProfileProcessTests`.
