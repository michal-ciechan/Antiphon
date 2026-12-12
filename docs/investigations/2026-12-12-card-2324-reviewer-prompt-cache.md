# CARD-2324 — reviewer packs and the provider prompt cache

Date: 2026-12-12. Read-only comparison against current `origin/master` `fa527c2af06bac90b9d38c15cfe745795b4baf49` (fetched this session). The brief named `d631c8e103b5b9c31aa138574d496ec3f7d2dc52`; that commit is the task-branch base and is four commits behind the fetched tip. Those four commits are CARD-2225 owner-fallback only (`0497585878`, `f3744b2874`, `21779a7b91`, `fa527c2af0`). `git diff d631c8e..origin/master` does not touch the prompt-cache files cited below, and `git diff origin/master` for those files is empty.

Card: CARD-2324, InProgress, external GitHub [#162](https://github.com/michal-ciechan/Antiphon/issues/162) (public issue, read-only). Issue body matches the card. The issue is still open, labelled `bug` and `status:review`. No comment after 2026-12-08.

Verdict: every acceptance point is met on current master, including the two follow-ups the issue author added after the first land. The card can close Done.

## Acceptance

| # | Wanted | Verdict | Where it landed |
|---|---|---|---|
| 1 | Stable bytes before the shared pack: one working directory per run, no per-call values ahead of the pack, group text after the pack | met | `b71b95022ccd54c8e0de43f8dfad9e73ba30f463` (2026-12-06), block split in `464b90495b69d3ca7e392d186a75a6e3cbf2eeb3` (2026-12-07) |
| 2 | `Review:Reviewers:PrefixWarmup=auto\|off`: first reviewer starts alone; the others start after its first output | met | `b71b95022ccd54c8e0de43f8dfad9e73ba30f463` |
| 3 | Record cache read, cache write and uncached input on the node and in the cost footer | met | `b71b95022ccd54c8e0de43f8dfad9e73ba30f463`; footer shape kept by `d088951a174643e275defe762360b59b8504791c` (2026-12-12, #233) |
| 4 | Test: two reviewers of one iteration, one after the other, second `cache_read_input_tokens` at least the prefix size | met | `tests/Antiphon.Tests/Review/ReviewPromptPrefixCacheTests.cs` in `b71b95022c`, extended for the block cache in `464b90495b` |

### 1. Stable prefix

Reviewers of one iteration share `antiphon-review-cli/<runId>-<iteration>`.

- `CliReviewAgentRunner.FolderFor` builds that path (`server/Application/Review/CliReviewAgentRunner.cs:401-402`).
- `AcquireFolderAsync` cuts the folder once and the reviewers share it (`CliReviewAgentRunner.cs:440-452`). The per-call `antiphon-review-cli/<guid>` folder from the card is not this path.

The brief ahead of the pack has no group key, attempt, checks or pack hash. Those follow the pack.

- `DelegationReviewAgentRunner.FormatBrief` (`server/Application/Review/DelegationReviewAgentRunner.cs:313-360`).
- Built-in sections use repo, head, run id, iteration and round, which are the same for every group of the iteration (`DelegationReviewAgentRunner.cs:385-418`).

Claude Code's cache matches at block ends. The 2026-12-06 live check on the issue (comment after `b71b95022c`) showed reviewers 2 and 3 reading only 4,459 tokens, the CLI header, while the first 58,006 characters of the prompts matched. `464b90495b` answers that: for `claude-code`, with `PrefixAsSystemPrompt=auto` (the default), the shared prefix is `--append-system-prompt-file` and stdin is only the group's part (`CliReviewAgentRunner.cs:248-256`, `405-418`). The file path includes the group and attempt so a retry names the same file; the comment states the CLI caches the file text, not the path (`CliReviewAgentRunner.cs:405-408`). `ReviewPromptPrefix.SharedEnd` is the end of that shared text (`server/Application/Review/ReviewPromptPrefix.cs:19-25`).

The `api` transport sends the same shared text as its own system block with `cache_control` (`server/Infrastructure/Review/ReviewApiHttpModel.cs:69-83`; `ApiReviewAgentRunner.cs:265-270`).

Codex stays a byte-prefix user prompt (getting-started: "Codex and `openai-chat` (prefix-cached providers) are unchanged", `docs/features/012-review-engine/getting-started.md:690`). It uses the same shared folder and the same brief order.

### 2. Prefix warm-up

`Review:Reviewers:PrefixWarmup` defaults to `auto`. `off` is the only other accepted value; anything else fails startup (`server/Application/Settings/ReviewReviewerSettings.cs:29-49`, `250-254`).

`ReviewPrefixWarmups.Join` makes the first reviewer of a key the lead and every later one a follower (`server/Application/Review/ReviewPrefixWarmups.cs:21-28`). The CLI key is run, iteration, profile and model (`CliReviewAgentRunner.cs:432-438`). The lead opens the gate on the first output event that is not `system`, `thread.started` or `turn.started` (`ReviewCliLiveUsage.cs:49-64`; `CliReviewAgentRunner.cs:548-561`), or when the lead ends (`CliReviewAgentRunner.cs:387-389`). Followers wait at most `PrefixWarmupMaxWaitSeconds` (default 20) (`ReviewPrefixWarmups.cs:31-48`). The `api` runner uses the same gate (`ApiReviewAgentRunner.cs:22-23`, `62`, `80`).

### 3. Recorded on the node and in the footer

Per call, `ReviewAgentUsage.CacheReadTokens`, `CacheWriteTokens` and `UncachedInputTokens` are summed onto the node (`ReviewReviewSteps.Usage`, `server/Application/Review/Execution/ReviewReviewSteps.cs:1605-1611`). Columns are nullable bigint (`ReviewNodeExecution`, `server/Domain/Entities/ReviewEngine.cs:308-319`). Migration `20261206230000_AddReviewNodePromptCacheTokens` round-trips them (`tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewNodePromptCacheSchemaTests.cs:15-57`). The run DTO copies them (`ReviewService.ToDto`, `server/Application/Review/ReviewService.cs:3642-3644`). The node panel renders `cache N read · N write · N uncached` (`client/src/features/review/run/workflow/NodeSidePanel.tsx:51-54`, `158-167`).

ShowCost run totals still append `prompt cache: N read, N written, N uncached` when any call recorded a split (`ReviewRunUsage.PromptCacheText` and `Totals`, `server/Application/Review/Execution/ReviewRunUsage.cs:340-353`, `644-645`). #233 kept that line inside the collapsed totals bullet.

The 2026-12-06 issue comment also asked for a per-reviewer prefix hit. That is stored on the reviewer output and rendered as `prefix hit: security 0/14.5k, data-loss 14.5k/14.5k` on each round bullet (`ReviewRunUsage.cs:272-295`, `606-609`). A later reviewer at 0 is the documented miss signal (`getting-started.md:700-705`).

### 4. Test

`ReviewPromptPrefixCacheTests.Two_reviewers_of_one_iteration_run_one_after_the_other_read_the_shared_prefix_from_the_provider_cache` (`tests/Antiphon.Tests/Review/ReviewPromptPrefixCacheTests.cs:35-86`).

The fake provider caches at block ends. Its system block is the CLI header (working directory, model, tools) plus the appended shared prefix (`ReviewPromptPrefixCacheTests.cs:362-403`). The second call's `cache_read_input_tokens` is that system block. The test asserts it is greater than `ReviewPrefixCacheUse.Tokens(SharedPack.Length)` (`ReviewPromptPrefixCacheTests.cs:66-70`) and that both calls share one working directory and the same appended text (`ReviewPromptPrefixCacheTests.cs:48-52`). Companion tests cover the old one-user-block miss, warm-up ordering, the silent-lead timeout, and settings validation (`ReviewPromptPrefixCacheTests.cs:88-173`, `300-323`).

No tests or builds were run in this investigation.

## Issue follow-ups, also met

The issue author's 2026-12-07 comment says a byte-identical cached system block is still not sufficient behind a load-balancing gateway (8 reads in 18 identical calls) and asks for three things:

- Document that cross-reviewer reads need gateway sticky routing. Done: `getting-started.md:691-699`.
- Send `x-session-affinity`. Done: `ReviewPromptPrefix.AffinityHeader` (`ReviewPromptPrefix.cs:46-52`). Default is `pack` since `e992d541d3ff1fee00a684bd8ff8e0d7f045f9e1` (2026-12-08); owner steer in `docs/agent-steering-log.md:878-890`.
- Show cache read versus write per reviewer. Done: the node columns and the round `prefix hit` line above.

A gateway that ignores the header still misses. That is the documented deployment condition, not a missing code path.

## Not done, noted

Decision and completion one-shot calls still use a fresh `antiphon-review-cli/calls/<guid>` folder (`ClaudeCliScratch.RunAsync`, `server/Infrastructure/Review/ClaudeCliModels.cs:311-350`). Grok reviewer launches pass a new `--prompt-file` path each call (`ClaudeCliProcess.cs:87-95`, CARD-2241 `8682a5129e4`). Neither is a CARD-2324 reviewer-pack acceptance point; the shared working directory still applies to Grok reviewers.

## Remaining uncertainties

This pass did not replay a live Claude or gateway transcript. The last live numbers on issue #162 are the 2026-12-06 run (pack not read; predates the system-block commit) and the 2026-12-07 gateway probe (reads and writes on a fixed system block). The acceptance test models that block cache; it does not start `claude`.

## In-flight overlap

No remaining slice. The named in-flight files (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`, and `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`) are not part of this fix. `ReviewService.ToDto` only copies the three cache columns onto the node DTO (`ReviewService.cs:3642-3644`).
