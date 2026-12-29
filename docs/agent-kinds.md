# Agent kinds — what Antiphon can run, and how each is launched

An **agent kind** is which terminal program a session actually runs: `claude.exe`, `grok.exe`,
`codex.cmd`, or something raw. Antiphon does not talk to any model API for these sessions — it
starts the vendor's own TUI in a pseudoconsole (or a herdr pane), types into its composer, and
reads its transcript back. Everything a kind can and cannot do follows from that.

This document is the reference for **which kinds exist, how each is launched, and what each
supports**. Credentials and the launch environment are a separate concern with their own
document: [agent-credentials.md](agent-credentials.md). Profile management through the UI is
[ai-agent-tui-configuration.md](ai-agent-tui-configuration.md).

CARD-0490 adds an opt-in phone-home Linux Grok lane: one named cardless PtyHost session in a
container, registered over an outbound WebSocket. Local Windows sessions keep `SessionRunner:BaseUrl`.
See [testing-and-build.md](testing-and-build.md) (CARD-0490).

CARD-0710 adds a task `requiredPlatform` (`Any`, `Windows`, `Linux`) and runtime runner defaults.
A supported worker (Grok, Claude Code, or Codex) with no explicit runner follows the per-kind
default, then the global default, then the built-in fallback. Codex workers are included.
CARD-0796 restored desktop Codex task admission after the [accepted Windows qualification and dated operator decision](superpowers/plans/2026-09-30-card-0796-qualify-desktop-codex-plan.md#s3-execution-outcome-2026-10-01):
explicit local tasks, desktop defaults, Windows fallback, legacy queued tasks, and later
kind reroutes can run Codex on the canonical desktop host. The remote runner kind rules and
required-platform checks still apply.
The operator accepted live run #4 as S2 evidence for published `d07c7e07`, with a D-4
deviation: the operator's existing auth was copied/used in place of a separate login in the isolated Codex home.
Named Codex agents, Codex orchestrators, specialists, and Codex SourceLanding stay refused.
`Delegation:DefaultRunnerId` is import-only after the first runtime revision. Windows evidence
is commissioned with `--platform Windows`; it is not inferred from the runner's name.

CARD-0604 widens that lane on the production `server2` runner from one pinned agent to a bounded
pool: **runner-bound named agents** (`POST /api/agents` with `runnerId`) may be Grok, Claude Code, or
**Raw** with an image-owned executable from the allow-list (`/bin/sh`, `/bin/bash`,
`/usr/local/bin/pwsh`) — the runner keeps that list itself and refuses any other path, including a
host path that ends in the same name. **Runner-bound delegated Worktree tasks** (`scripts/antiphon delegate create
--runner server2`) are Grok or Claude Code (CARD-0628). Card-backed starts, OnAgent, Shared,
ReadOnly, pins, Herdr and custom wrappers stay refused, and SourceLanding is refused until CARD-0604
Cut B ships the Linux custody backend. Grok and Claude Code are the agents the image carries (Claude
Code 2.1.354, pinned by SHA-256 `90de4f327e39b750d9592f5c5254b398f43b5dbc6faa91dc688b7006966ed7e5`); Codex is not installed there and stays refused.

A runner-bound Claude launch is projected to the image's `claude` with
`CLAUDE_CONFIG_DIR=/state/claude`. Its credential is the runner container's own
`CLAUDE_CODE_OAUTH_TOKEN` (a `claude setup-token` token, inherited by every pty child), with an
interactive `claude auth login` on `/state/claude` as the fallback; a launch env that names
`ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN` or another Anthropic
credential variable is refused `phone_home_env_refused` — a caller never supplies the credential.
Remote control is refused for runner-bound Claude (`phone_home_remote_control_refused`). See
[agent-credentials.md](agent-credentials.md) §5.

## Source of truth

Do not treat the tables below as authoritative when they disagree with the code. Three files own
these facts, and each states its own evidence:

| Fact | Owner |
|---|---|
| What a live session of a kind can *signal* (transcript, turn end, delivery verification, resume, compaction, usage, blocking modals, local commands) | `server/Application/Services/ProviderContractCatalog.cs` |
| What a *profile* of a kind can be configured to do (model argument, discovery, permission bypass, remote control, system-prompt append) | `server/Application/Services/AgentTuiRunnerCatalog.cs` (Codex: `CodexAgentKindIntegration.TuiRunnerProfile`) |
| Which model a tier resolves to | `server/Application/Services/ModelLevelAliases.cs` (Codex: `src/Antiphon.Server.Codex/CodexModelLadder.cs`) |
| The env/args that point a CLI at a non-default API endpoint | `src/Antiphon.FakeLlmApi/RealCliStubEnv.cs` |

`ProviderContractCatalog` in particular is written as measured facts with the card that measured
them. If you need to know whether Codex can resume, read that file — the answer there is
`Unknown` with the reason "not probed", which is a different and more useful answer than a table
guessing "no".

## 1. The kinds

`AgentKind` (`server/Domain/Enums/AgentKind.cs`) has five members:

| Kind | Program | Delegatable? | Orchestrator? | Structured activity | herdr? |
|---|---|---|---|---|---|
| `ClaudeCode` | `claude.exe` | yes | **yes — the only one** | transcript (JSONL) | yes |
| `Grok` | `grok.exe` (xAI Grok Build TUI) | yes, worker only | no | transcript (ACP `updates.jsonl`) | yes (CARD-0187) |
| `Codex` | `codex.cmd` rewritten to `node.exe` + installed `codex.js` on Windows (CARD-0497); native `codex.exe` unchanged | yes, worker only | no | transcript (rollout JSONL) | yes (CARD-0187) |

| `OpenCode` | `opencode` / a wrapper | no | no | quiet-time only | **no** — refused |
| `Raw` | any command (`pwsh.exe`, …) | no | no | quiet-time only | **no** — refused |

On Linux phone-home runners, ingested Codex transcripts currently contain prompts, assistant
text and turn ends but no tool-call rows (CARD-0779). Git push output therefore cannot be
audited from that transcript; the runner mirror's SHA, relation and dirty flag in task progress
evidence are the available settlement facts. Tool-call ingestion is a separate follow-up.

Capacity auto-resume (CARD-0412) paces recovery **per execution kind**: supervisor reconciliation grants at most one outstanding slot per `AgentKind`, oldest blocked wait first. A Claude wait does not consume Grok's admission clock.

"Delegatable" is `AgentTaskService.DelegatableKinds` — `[ClaudeCode, Grok, Codex]`. A task asking
for `OpenCode` or `Raw` is **refused with a 422 naming the reason**, never silently substituted.
An orchestrator is `ClaudeCode` only: its contract (the PreToolUse deny hook, `scripts/antiphon delegate`, the
check interpreter) has only ever run on Claude, and an explicit orchestrator kind of `Grok`/`Codex`
is rejected rather than reinterpreted. On a Linux placement the deny hook runs the same script
under `pwsh` (CARD-1225); a Windows placement keeps `powershell`. ChatGPT is not Codex remote control. A named Codex session
token can still delegate (kind-blind `MayDelegate`); `scripts/antiphon delegate create --orchestrator --kind Codex` stays
422. External ChatGPT dispatch uses a Delegation Capability (`docs/ops-http.md`).

`OpenCode` and `Raw` are screen-only lanes: no transcript is tailed, delivery is a blind
`SendLineAsync` with no composer evidence and nothing to confirm against, and turn completion is
PTY quiet time. They exist; they are not a place to put work that matters.

## 2. How a launch is composed

A session's command line is built in layers, and no single file holds the whole thing:

1. **Definition or profile** — `Agents:Definitions:<name>` in `server/appsettings.json`, or a
   managed TUI profile revision (`AgentTuiLaunchResolver`). Supplies `Exe`, `ArgsTemplate`, `Env`,
   working directory.
2. **Model argument** — one appender per path, never two, and never from ExtraArgs
   (CARD-0182 D2). Callers that have a tier offer it as `AgentLaunchOptions.TierModelAlias`;
   `AgentTuiLaunchResolver` (profile path) or `AgentRegistry.Resolve` (no-profile path) is the
   only place that may write the flag. For a profile revision the four-step rule is:

   1. `ModelArgumentName` blank ⇒ append nothing (the program owns its model). An exact
      `ModelId` on that profile is 409 `model_argument_unsupported`, never dropped or rewritten.
   2. Else `agent.ModelId` set ⇒ `[<argName>, <ModelId>]`, catalogue-checked.
   3. Else a tier alias supplied ⇒ `[<argName>, <alias>]`.
   4. Else nothing (card-spawn today).

   There is always a tier (`Agent.ModelLevel` is non-nullable and defaults to High). A blank
   *agent* model on Claude/Grok/Codex therefore fills in the tier alias unless the *profile*
   field is blank. Raw's catalogue default is already null. The argument name is per-revision;
   `--model` is the default for every kind that takes one.
3. **Standing instructions** — the channel differs per kind, and it is branched explicitly at each
   launch site (`AgentControlService`, `AgentTaskDispatcher`):

   | Kind | Argument |
   |---|---|
   | `ClaudeCode` | `--append-system-prompt <text>` |
   | `Grok` | Typed full-content payload to the runner; one short literal `--rules` file-read bootstrap |
   | `Codex` | `-c developer_instructions=<text>` — no `--append-system-prompt`, no `--rules` |

   Claude and Codex use argv for the full composed text. Grok uses a runner-owned rules file
   and an internal queued read/acknowledgement turn (CARD-0395). This alone does not establish live model compliance:
   CARD-0395 measured that Grok 1.0.13 retains the old `--rules` on native resume and ignores a
   replacement value. Claude/Codex's argument bound remains the command line. The composer
   `InstructionBundleComposer.EnsureWithinCommandLineBudget` (`Delegation:CommandLineBudgetChars`)
   is an early estimate that throws rather than truncating. CARD-0497: on Windows the session
   runner is the final check. A recognized npm `codex.cmd` is rewritten to `node.exe` plus the
   installed `codex.js` (sibling `node.exe` first, then PATH) before any child is created, and
   both Node hops are measured with the CRT quoting used by `CreateProcessW`. The effective
   ceiling is `min(configured, 30_000)` UTF-16 units; a configured value above 30,000 cannot raise
   it. A remaining explicit batch/cmd Codex launcher is capped at `min(configured, 7_000)` and is
   not rewritten. Oversized or unmeasurable launches return 409 `codex_command_line_too_long`,
   `codex_launcher_unavailable`, or `codex_launcher_unsupported` with the session id, launcher,
   measured length and effective budget — never the instruction text. Composition order is
   attachments → `ReplyStyle` block → `SystemPromptAppend`; `Normal` composes nothing. A change
   takes effect at the next launch — the drift badge is informational, not an action.

   Select `ReplyStyle.Phone` explicitly for human Telegram/Slack replies. The
   [Phone bundle](../server/Bundles/style-phone.md) exempts internal reports and terminal
   work. Binding an agent or applying a channel preamble never selects it automatically.
   A saved style or Notify response is not loaded policy: verify the actual session stamp
   and successful supported launch/resume before collecting after replies.

   On Windows, Grok `--rules` is also fail-closed (CARD-0382): a payload containing CR, LF, or
   NUL, or more than 4,096 UTF-16 code units, is refused as 409 `grok_rules_argv_unsafe` before
   any session starts. Spaces are allowed and passed unchanged. The full Grok composition stays
   off argv on every OS; the runner checks the generated bootstrap and actual argv budget.
   Warm reuse requires a matching receipt and acknowledged revision. Existing sessions are not mass-restarted.

   CARD-0395's [measured transport plan](superpowers/plans/2026-09-06-card-0395-grok-rules-file-plan.md)
   has an initial implementation; mandatory real-model and endurance acceptance remain open. On the installed 1.0.13, `--rules @path` and `--rules path` pass literal
   text; they do not load a file. Native `--agent`/`GROK_AGENT`/`[agent] definition` can load a valid
   definition file, but change the builtin prompt/tool configuration. The plan therefore selects
   an explicit file-read bootstrap and queued rereads, with live behavioral verification required.
4. **Session identity** — appended last, by `AgentSessionService.BuildSessionIdentityArgs`, and
   only for kinds whose `SessionResume` contract is `Supported`. Any pre-existing
   `--session-id` / `-s` / `--resume` / `-r` / `--continue` / `-c` in the profile args is stripped
   first, then exactly one of `--session-id <guid>` / `--resume <guid>` / `--continue` is added.
   Standing Grok resume always preserves `--resume`; unavailable storage cannot authorize
   create. The card-only path retains `AgentSessionService.EffectiveResumeMode`.
5. **Claude remote-control overlay** — `ClaudeRemoteControlLaunchArgs.ApplyOff` appends
   `--settings <file>` with `remoteControlAtStartup: false` for `AgentKind.ClaudeCode` only,
   at `AgentSessionService.BuildRuntimeLaunchSpecAsync` (the one funnel that actually starts
   the process). Antiphon then types `/remote-control` only when `remoteControlName` is set.
   Operator-launched `claude` in a terminal is untouched.
6. **Environment** — merged and resolved separately; see
   [agent-credentials.md](agent-credentials.md).

The tracked definitions in `server/appsettings.json` today:

| Definition | Kind | Exe | `ArgsTemplate` |
|---|---|---|---|
| `claude` (default) | `ClaudeCode` | `claude.exe` | `--dangerously-skip-permissions` |
| `codex` | `Codex` | `codex.cmd` | `--no-alt-screen`, `--dangerously-bypass-approvals-and-sandbox` |
| `grok` | `Grok` | `grok.exe` | `--always-approve`, `--no-alt-screen` |
| `raw-pwsh` | `Raw` | `pwsh.exe` | `-NoLogo`, `-NoProfile` |

Permission bypass is **not implied by the kind** — `AgentTuiRunnerCatalog` reports
`permissionBypass: Supported` only when the profile's own arguments contain the kind's bypass flag
(`--dangerously-skip-permissions`, `--dangerously-bypass-approvals-and-sandbox`,
`--always-approve` / `--permission-mode bypassPermissions`, `--auto`). A profile without it
launches a TUI that will sit on approval prompts nobody is there to answer.

Antiphon also exports its own orchestration identity into the agent process — this is how
`scripts/antiphon delegate` and the card command (`scripts/antiphon card`) know who they are without being told:

| Launched as | Gets |
|---|---|
| A **named agent** (`AgentControlService`) | `ANTIPHON_API`, `ANTIPHON_AGENT_ID`, `ANTIPHON_TASK_TOKEN` |
| A **delegated task** (`AgentTaskDispatcher`) | the above plus `ANTIPHON_SESSION_ID`, `ANTIPHON_TASK_ID` |

(`ANTIPHON_WORKSPACE_PATH`, `ANTIPHON_WORKTREE_PATH` and `ANTIPHON_CARD_ID` are a different
surface — they are set on **workspace hook** processes, not on agent sessions.)

These outrank every configured env layer and **may not be overridden** from a task's env
overlay — `ANTIPHON_*` is refused 422 by name. See
[agent-credentials.md](agent-credentials.md).

## 3. Model levels

**Changing a CLI version or a model on this ladder** follows [cli-upgrade.md](cli-upgrade.md):
upgrade the CLI in a throwaway environment, capture its screens and run the tests first, roll the
runner image before the AppHost, and change routing last (operator, 2026-11-21).

Antiphon dispatches at a *tier* (`Frontier` / `High` / `Medium` / `Low`), not a model id.
`ModelLevelAliases` maps a tier to a per-provider identifier at launch:

| Tier | Claude | Grok | Codex |
|---|---|---|---|
| `Frontier` | `fable` | `grok-4.7` | `gpt-6.3-astra` |
| `High` (default) | `opus` | `grok-4.7` | `gpt-6.2-sol` |
| `Medium` | `sonnet` | `grok-4.7` | `gpt-6.2-sol` |
| `Low` | `haiku` | `grok-4.7` | `gpt-5.6-luna` |

**Model-tier names are not `AgentKind` values.** Fable (Frontier), Opus (High), Sonnet
(Medium), and Haiku (Low) are tiers within `ClaudeCode`; Astra (Frontier), Sol (High),
Sol (Medium), and Luna (Low) are tiers within `Codex`. `scripts/antiphon delegate` accepts
`--kind ClaudeCode|Grok|Codex` and `--level Frontier|High|Medium|Low`; model-tier names
are not accepted by either parameter. Optional `--model` names one delegatable alias,
for example `gpt-6.2-astra`, and is sent only when set. An omitted `--model` keeps the
table. `--model` does not move Frontier, High, Medium, Low, or Review; the level still
sets reasoning effort. Unknown text, `*`, or a slug the resolved kind does not delegate
is HTTP 422, and a hold refuses that alias only. For example:

```powershell
# Fable review
scripts/antiphon delegate create --role Review --kind ClaudeCode --level Frontier --goal "Review the change; Frontier requested"
# Astra review
scripts/antiphon delegate create --role Review --kind Codex --level Frontier --goal "Review the change; Frontier requested"
```

Use the corresponding `--level` from the table for the other tiers, never `--kind Fable`,
`--kind Opus`, or `--kind Astra`. The [orchestrator bundle](../server/Bundles/orchestrator.md)
carries the same dispatch rule. The mappings above come from `ModelLevelAliases.ForClaude`
and `CodexModelLadder.ModelFor`; Codex's short family names describe the tiers but are not CLI model IDs.

Three things worth knowing about that table:

- **Claude rides family aliases, never versioned ids**, so a launch picks up the family's current
  model known by the installed CLI without a code change. Claude Code 2.1.280+ is required for
  `opus` to resolve to Opus 5.5; a live `--model opus` probe on this Linux host on 2026-09-27
  returned `claude-opus-5-5` in `modelUsage`.
  Claude Code 2.1.284+ is likewise required for `sonnet` (the Medium tier) to resolve to
  Sonnet 5.5: on 2026-09-29 on the server2 runner, `--model sonnet` returned `claude-sonnet-5` in
  `modelUsage` on the image's then-pinned 2.1.280 (2.1.281-2.1.283 carry the same mapping) and
  `claude-sonnet-5-5` on 2.1.284. The runner image then pinned Claude Code 2.1.327 by version and
  SHA-256 (`docker/session-runner-grok/Dockerfile`), which is above that floor. A desktop binary
  scan of 2.1.327 reported `latest_per_family` sonnet as `claude-sonnet-5-5`. This pin change
  did not execute the linux-x64 binary. The rebuilt image's Medium mapping is confirmed by the
  rollout canary, not by the pin commit.
  Claude Code 2.1.354+ is required for Opus 5.6 and Sonnet 5.6: on 2026-12-22 the linux-x64
  and win32-x64 2.1.354 binaries sent `claude-opus-5-6` for `opus`, `opus[1m]` and no `--model`,
  and `claude-sonnet-5-6` for `sonnet`, where 2.1.327 and 2.1.348 sent the 5.5 ids (`haiku` stays
  `claude-haiku-5-5`, `fable` stays `claude-fable-5-2`). The runner image pins 2.1.354. To keep
  a host on Opus 5.5, set `ANTHROPIC_DEFAULT_OPUS_MODEL=claude-opus-5-5` for its Claude launches.
- **Grok is collapsed to `grok-4.7` at every tier** (CARD-0169 collapse; 2026-09-21 bump from
  `grok-4.6`) — the operator's instruction, not a capability judgement. `grok-4.6` and `grok-4.5`
  remain selectable model ids in the profile catalogue and in historical records; they are only
  gone from the ladder new dispatches resolve through.
- **Codex pins full slugs and needs a deliberate bump.** Measured against codex-cli 0.147.0:
  `-m luna` is rejected locally ("Model metadata for `luna` not found") *and* by the service
  (HTTP 400). Bare `-m astra` 400s the same way. There are no unversioned aliases in Codex's
  catalogue. Frontier runs `gpt-6.3-astra` at `xhigh` and Low runs `gpt-5.6-luna`.
  High and Medium both pin `gpt-6.2-sol` (operator 2026-11-19), with explicit
  `high` and `medium` reasoning effort respectively. The 0.170.0 bundled catalog supports both
  and still defaults those slugs to `low`. Medium→High is a same-model fresh-context escalation
  at deeper effort. Low→Medium and High→Frontier change models. Earlier `gpt-6.1-sol`,
  `gpt-6-sol` and `gpt-5.6-terra` stay selectable profile model ids and recognized historical
  aliases; bare `sol` still normalizes to `gpt-6-sol` and bare `astra` still normalizes to
  `gpt-6-astra`. A caller can still select `--model gpt-6-astra` (create field `model`).
  Explicit aliases are recorded and keep the selected level's `model_reasoning_effort`.
  They use a fresh pool process even when the slug matches the ladder. A warm Codex Frontier
  process must have the current Frontier slug recorded at launch.
  On 2026-11-21 the operator overrode the earlier decision to keep GPT-6.2 Astra off
  Codex Frontier and promoted it for Frontier, including Review when routed to Codex Frontier.
  The GPT-6.2 system card records a Blocker Deception regression of 22.28% for GPT-6.2 Astra
  against 11.09% for GPT-6 Astra.
  On 2026-12-15/16, after explicit `--model gpt-6.3-astra` canaries succeeded on the desktop
  and server2 (codex-cli 0.177.4), the operator promoted Frontier to `gpt-6.3-astra`.
  `gpt-6.2-astra` stays an explicit alias (`--model gpt-6.2-astra`, create field `model`).
  GPT-6.2 Astra and Sol require codex-cli 0.169.1+. Frontier requires codex-cli 0.177.3+.
  GPT-6.3 Astra requires codex-cli 0.177.3+, the first linux-x64 binary whose bundled catalog
  lists `gpt-6.3-astra` (CARD-2437; 0.177.1 does not, although OpenAI names it as the
  ChatGPT-auth floor). It can also be selected explicitly with `--model gpt-6.3-astra`
  (create field `model`). The runner image pins codex-cli 0.177.4.
  A fresh runner-local version for the matching launcher can refuse a cold launch below
  that floor with `codex_cli_model_unsupported`, and refuses `gpt-6.3-astra` (so a Codex
  Frontier launch) below 0.177.3 the same way. The documented floor for explicit `gpt-6-astra` is
  0.153.4+ and `gpt-6.1-sol` keeps its 0.159.1 metadata.
  CARD-0959 runner observations remain advisory for task create, retry, dispatch, and
  warm reuse. The cold-launch check uses the runner's cached observation and verifies
  the launcher identity. Existing provider-auth, model-hold and placement rules still apply.
  Catalogue/status fields describe the default launcher independently of the runner build.
  Freshness uses a fixed fifteen-minute display threshold; missing or invalid evidence has
  null freshness. Explicit launcher diagnostics are observations, not placement permission.
  Activate reporting runners first and verify their completed observations over two refresh
  periods, then activate server readers. Older runners display unknown and remain subject
  to existing placement rules. No CLI upgrade is required by this reporting feature.
  CARD-1023 owns any future compatibility matrix beyond this bundled-catalog floor.
  Production activation remains a separate commissioned action.

`ModelLevelAliases.For(kind, level)` is what every *human-facing* string goes through — task
events, escalation notes, the check digest, completion-note headers. Launch arguments deliberately
do **not**: they branch explicitly at the sites that build them, because a wrong alias in an
argument is a wrong process, not a wrong word.

**Per-role Claude effort override (task 8333e231).** `Delegation:ClaudeEffortByRole` is a map of
`AgentTaskRole` name → Claude effort (`low`, `medium`, `high`, `xhigh`, `max`) that wins over the
tier table for a ClaudeCode *delegate task*; a role absent from the map keeps the tier's effort,
and the shipped default is **empty**, so nothing changes until an operator sets it. It exists so
"opus at xhigh" can be expressed (opus is tier High, which maps to `high`). An unknown role or
value fails `DelegationSettingsValidator` at startup and is never passed to argv. Set it in the
per-machine overlay (`appsettings.Development.json` or `dotnet user-secrets --id antiphon-server`,
keys `Delegation:ClaudeEffortByRole:<Role>`) and restart; the operator's 2026-10-22 map names
every role except **Review**, which is intentionally absent so Review keeps the tier's effort, and
**Check**, which runs on the standing Check seat (below). Keys are role names only; a number or a
comma list fails validation. Warm Claude pool reuse requires the candidate's persisted
`PoolClaudeEffort` launch stamp to equal the incoming task's resolved effort. Role identity is
not a reuse key: matching overridden launches can be reused, including free pins; a Review
requiring `high` rejects a process launched at `xhigh`. A busy pinned delegate still waits.
Unknown legacy stamps decline reuse even with an empty map. Those rows retire through ordinary
pool cleanup; rollout can temporarily increase cold starts and retained idle seats, without a
forced flush or a fixed one-start-per-row bound. Every replacement invalidates the stamp, then
records the resolved launch argv before enqueue. Adopting an external pane leaves it unknown.
The stamp records launch intent; manual runtime effort changes are not detected. Empty-map argv
is unchanged. Standing agents ignore the setting: a task pinned to one,
including every Check task on the AlwaysOn Check seat, runs at the seat's own launch effort under
the seat's rules (CARD-1481 repair). Codex and Grok keep their own switches. Escalation events say when the target rung
launches at an overridden effort.

## 4. Claude Code

**Launch.** `claude.exe --dangerously-skip-permissions [--model <alias>]
[--append-system-prompt <text>] (--session-id <guid> | --resume <guid> | --continue)`.

**Environment applied automatically** (`AgentTuiLaunchResolver.ApplyClaudeEnvironmentDefaults`,
only when a key is not already set):

| Variable | Value | Why |
|---|---|---|
| `DISABLE_AUTOUPDATER` | `1` | an update mid-session rewrites the binary under a live pty |
| `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN` | `1` | alt-screen output cannot be scraped |
| `CLAUDECODE`, `CLAUDE_CODE_CHILD_SESSION`, `CLAUDE_CODE_SESSION_ID`, `CLAUDE_CODE_BRIDGE_SESSION_ID`, `CLAUDE_CODE_ENTRYPOINT` | empty string | nesting markers, cleared so a session launched from inside another Claude does not inherit an "already nested" refusal |

**Credentials.** Normal operation is *wrapper-managed*: `claude.exe` is already logged in as the
Windows user and Antiphon holds nothing. To point it somewhere else — a proxy, a stub, a gateway —
the two variables are `ANTHROPIC_BASE_URL` and `ANTHROPIC_API_KEY` (which travels as the `x-api-key`
header, not `Authorization`). `CLAUDE_CONFIG_DIR` isolates the config/credential directory.

**Transcript.** Per-cwd JSONL under `~/.claude/projects/<enc-cwd>/`. The file is **discovered**,
not computed, and binding it requires the full C1–C4 claim rules (CARD-0006) — several agents and
the human operator share one cwd, so "most recently written file in the right directory" once bound
an agent to a stranger's live conversation. Never add a code path that picks a transcript file
outside `TranscriptTailer`.

**Behaviour worth knowing:**
- First launch into a directory nobody has run Claude in parks on the **trust dialog**, which makes
  no output and therefore reads as "ready" to every quiet-period detector. `ClaudeBlockingPromptDetector` answers it by layout in both Claude adapters (digit `"1"` on the numbered menu; on 2.1.258's unnumbered list, `j` then Enter **after** "Yes, I trust this folder" is highlighted — measured modern ConPTY only; inbox conhost does not deliver the Select binding). Standing specialists seed `hasTrustDialogAccepted` at provision; a stuck dialog is `LaunchBlock: TrustDialogNotCleared`. Worktrees inherit trust from the canonical repo root.
- Claude can show an effort-default picker even with `--effort`. Both adapters preserve the
  resolved launch value (or Keep when no value was supplied), verify the selected highlight,
  then require two consecutive settled, remnant-free, non-parsing frames before completing the
  composer round trip — not composer chrome, whose wording the CLI is free to change. The bounded
  failure is `LaunchBlock: EffortDialogNotCleared`, and its reason carries
  `[polls= clear= last= composer=]` naming the gate that blocked (for a remnant, the offending
  row). `ClaudeEffortPromptSettleMs` defaults to
  15,000 ms; the shared startup/probe deadline never restarts for recurring dialogs.
  This is a narrow startup exception, not authorization to confirm arbitrary choice menus.
  The launch value is the tier's (`ClaudeLaunchArgs.Effort`) unless `Delegation:ClaudeEffortByRole`
  names the task's role (section 3).
- Remote control (`/remote-control`) is supported and is what puts a session in the claude.ai
  session list. A failed or unknown `/remote-control` degrades (`RcDegraded` / `RemoteControlArmSuppressed` /
  `RemoteControlMonitoringDegraded`); it never fails the launch. CARD-0514: never type it into an
  already-armed child; a standing management menu is an open `RemoteControlModalEpisode` (Attention:
  "Remote Control menu blocks input"), not a reason to restart. Claude RC connection count is a supported omission off Windows. A missing count is not zero connections.
- `--append-system-prompt` is supported.
- Manual `/compact` is a turn **end**; auto-compaction is mid-turn housekeeping. Both need the
  CARD-0041 handling — see AGENTS.md / CLAUDE.md gotchas.
- Subscription-usage polling is `Unknown`: there is no established TUI command that renders it.
  Do not guess one.

## 5. Grok (xAI Grok Build TUI)

**Runner image (CARD-0986).** The Linux runner image installs the pinned Grok 1.0.41,
matching the captured 120x30 startup dashboard below. This is an image build pin,
not a live-version claim: the Windows CLI auto-updated to 1.0.46 on 2026-10-03,
the version recorded in the accepted CARD-1011 evidence below. CARD-1023 owns
the compatibility matrix; other CLI versions require separate qualification
before changing the image pin.

**Startup readiness (CARD-0778 / CARD-1004).** The Grok adapter waits for the captured
120x30 Grok Build 1.0.41 dashboard with an empty complete composer box, a blank
status row two rows above it, and the exact enabled hint
`  Shift+Tab:mode  │  Ctrl+x:shortcuts`. It scans upward from the bottom to find
the box; header spinner, MCP counts and footer model/quota labels may redraw
without resetting the one-second settle. `Starting session…` is still blocked:
an early prompt was measured queuing until startup ended. Other terminal sizes
fail closed until separately captured. Sign-in blocks without input; the
measured 1.0.13 trust dialog is answered once with `y`, then the composer must
still settle. A real 1.0.41 trust capture remains outstanding. The sixty-second
maximum and two-second minimum process age remain within one bounded wait.

The empty composer contains only ASCII `>` on Windows ConPTY or `❯` (U+276F)
on Linux; both exact markers are accepted, with typed text and ghost suggestions
still blocked. Windows 1.0.41 captures remain under
`tests/Antiphon.Tests/Agents/Fixtures/card0778/`; Linux 1.0.40 and 1.0.41 captures
and dated provenance are under `tests/Antiphon.Tests/Agents/Fixtures/card1004/`.
See the [platform/version/size qualification matrix](ai-agent-tui-configuration.md#local-grok-build-tui-profile).
Linux screen qualification still needs the orchestrator's post-rollout unpinned
server2-temp real first-prompt canary with a complete matching `UserPrompt` receipt.
CARD-0861 size qualification and the 1.0.41 runner-image pin remain separate.

**Windows routing qualification (CARD-1011).** WQ-2 and amended WQ-3 are met;
WQ-1 is operator-excluded for CARD-1022, not passed. The prompt change landed,
and 2026-10-04 effective pin reads confirm Review and Debug on every platform
use Human Required Grok/High then ClaudeCode/High. WQ-4 remains post-activation
acceptance work.
See [the routing owner](orchestration-loop.md#windows-review-and-debug-routing)
and [the evidence ledger](investigations/2026-10-03-card-1011-windows-grok-qualification.md).

| CLI/build | Actual host | Geometry/marker | Trust | Task/session/source | Receipt/release |
|---|---|---|---|---|---|
| 1.0.41 / `4220f3b224a6` (reported) | Unknown; WQ-1/2 attribution pending | 120x30 / ASCII `>` to confirm | Not observed | `d6e4138e` / `26d8a18c` / `5f214b0c` | Complete task UserPrompt/report accepted; runner release ownership pending |
| Historical inbox tuple | WQ-1 operator-excluded for CARD-1022 | 120x30 / ASCII `>` | No new real inbox launch | Existing fake coverage retained | Excluded, not passed |
| 1.0.46 / `2765805b9442` [stable] | ModernConPty 1.24.260710001; WQ-2 and amended WQ-3 met | 120x30 / ASCII `>` | WQ-3: trust not observed; startup inputs []; Ready after 6.6 s | WQ-2 `02e5b9b7`; WQ-3 `d7e561a7` at `189042da`; full identities in the ledger | WQ-2 complete UserPrompts/report and clean pty-host exit; WQ-3 exact nonce turn and confirmed release; binary provenance reconciled |

Existing captures and FakeGrok cases are fixture evidence. Other sizes remain
unqualified. Diagnose Windows startup failures using the session's server-log
`screenReason` and named `%TEMP%\antiphon-grok-startup\grok-startup-*.txt`
(`Agents:GrokStartupCaptureDirectory` overrides it); capture keys are `outcome`
and `lastScreenReason`. Sign-in contents are suppressed. Preserve the failed
task and use the owner's authorized same-platform Opus recovery, without a pin bypass.

**Launch.** `grok.exe --always-approve --no-alt-screen [--model grok-4.7] [--rules <text>]
(--session-id <guid> | --resume <guid>)` — decided from the on-disk session directory
(`GROK_HOME/sessions/*/{id}/`), never from the row (CARD-0383).

`--rules`, not `--append-system-prompt` — Grok's `systemPromptAppend` capability is
`Supported` *through `--rules`*, and the launch sites branch on the kind for exactly this reason.

**Environment applied automatically** (`ApplyGrokEnvironmentDefaults`, when unset):
`GROK_TELEMETRY_ENABLED=0`, `GROK_FEEDBACK_ENABLED=0`.

**Credentials.**

| Variable | What it does |
|---|---|
| `GROK_CODE_XAI_API_KEY` | the API key. Presented as `Authorization: Bearer <key>` on `GET /api-key`. |
| `GROK_CLI_CHAT_PROXY_BASE_URL` | **the chat redirect.** This is the one that moves real turns. |
| `GROK_XAI_API_BASE_URL` | redirects the `/api-key` credential lookup **only**. |

> **`GROK_XAI_API_BASE_URL` is a proven false safety.** Setting it alone makes the CLI *look*
> redirected — the credential probe goes to your endpoint — while every actual turn still hits real
> xAI and spends real money. It is defence-in-depth for the credential oracle and nothing more.
> `RealCliStubEnv.ForGrok` makes this executable rather than advisory: it sets both, and throws if
> `GROK_CLI_CHAT_PROXY_BASE_URL` is missing, so a caller cannot construct a safe-looking overlay
> without it. Never touch `GROK_AUTH_PATH` to force API-key-only auth — chat-path auth is expected
> to be an OAuth JWT when locally logged in.

**Endpoints Grok actually uses** (re-probed on CARD-0167/0168 — the earlier claim that the user
turn went to `/responses` was wrong and was corrected in that card's revision 2):

| Path | Used for |
|---|---|
| `GET /api-key` | credential lookup |
| `GET /models`, `GET /settings` | startup |
| `POST /responses` | **session title only** |
| `POST /chat/completions` | **the user turn** |

**Transcript.** `GROK_HOME/sessions/<url-encoded-cwd>/<session-id>/updates.jsonl` — an ACP update
stream. The path is **deterministic**, because grok honours `--session-id` (measured 1.0.5), so
none of Claude's discovery/claim/fork machinery applies and the CARD-0006 hazard cannot arise. The
file is created lazily at the first submit (~1.1 s after Enter), is held open with a `.lock` for
the whole session (reads must share write/delete), and is flushed per update.

**Version-specific transport evidence (CARD-0395, 1.0.13 / grok-4.6).** The local capture probe
observed the actual tool-bearing user turn on `POST /responses`, as well as helper calls there.
The older endpoint table above records CARD-0167/0168's measurement, not an invariant across CLI
versions. A canary must identify its task nonce and full user-turn body, in addition to the
synthetic `/api-key` credential hit. See the [measurement record](investigations/2026-09-06-card-0395-rules-transport-measurements.md).

**Behaviour worth knowing:**
- First launch into a directory nobody has run Grok in parks on **Do you trust the contents of
  this directory?** (`y` / `n`). `--always-approve` is already on the shipped Grok
  `ArgsTemplate` and does not skip this (it is tool-execution approval, a different gate).
  There is no `--trust` on `grok` or `grok agent`. Nested git worktrees are separate
  workspaces: trusting `C:\src\Antiphon` covers `C:\src\Antiphon\server` (same repo), but
  trusting `C:\Antiphon\worktrees` does **not** cover `C:\Antiphon\worktrees\card-task-*`
  (`grok inspect --json` `projectTrusted`, measured 1.0.13). Exact-path seed of the worktree
  itself does. `GrokTrustPromptDetector` answers `y` in `RunnerGrokAdapter.WaitForReadyAsync`
  after the quiet wait (CARD-0315); Enter is not safe because both options render bold. An
  **unauthenticated `GROK_HOME` parks on Grok 1.0.13's OAuth device-approval screen**
  (`Approve in your browser to finish signing in` / `Waiting for approval...`) or the
  welcome token input (`Paste your token here`) — sign-in gates the trust dialog, so
  a missing store never paints `Do you trust…` first. **Fail-fast, never auto-answered**,
  global per `GROK_HOME`. `GrokSignInPromptDetector` (CARD-0324) types nothing and
  fails the launch with `AuthenticationRequired` naming `grok login`. The store going
  missing is Grok clearing `auth.json` after a *permanent* refresh failure (the lock
  file is a permanent artefact and is not evidence of a hung refresh). Registry-path
  pool launches also refuse at create with **409 `provider_sign_in_required`**; pass
  `allowUnauthenticatedProvider` (`scripts/antiphon delegate create --allow-unauthenticated-provider`) to
  queue anyway. Do not put `XAI_API_KEY` on the registry `grok` definition by default
  — that moves pool spend onto console.x.ai metered billing.
- No remote control. Refused at create/PATCH/start/card-spawn with `409 remote_control_refused`
  and never typed (`RemoteControlPolicy`, CARD-0212). No claude.ai session entry.
- Context occupancy is Grok's own numbers: `auto_compact_completed.tokens_after` and single-call
  `turn_completed.usage.inputTokens`, against a self-reported **500 000** token window. A multi-call
  turn does not move the badge.
- `/usage` opens a focus-stealing overlay and writes no prompt row; the usage poll is `Degraded`
  (tab navigation and bar polarity unmeasured), so Grok stays behind `IncludeDegradedProviders`.
- There is **no measured manual compaction command.** `RefocusCompact` is `Unknown`, and the
  idle-compaction sweep therefore never types `/compact` into Grok.
- Queue delivery is **not** proven by a redraw. A Grok `Sent` requires a matching `UserPrompt` or
  a sustained composer departure (head gone for `PostEvidenceSettleMs` of consecutive snapshots,
  still gone at the unobservable deadline). Sequence advance, startup redraw, MCP `(0/2)`, quiet,
  and a raw OSC title are not submit evidence. A body still visible at that deadline is
  `NoSubmitOutput` and stays retryable via Enter-only recovery (CARD-0342, sharing CARD-0340 S3's
  persisted verdict). The named/card-launch `SendPromptAsync` path is unchanged.
- **Grok Build 1.0.13 has no first-token timeout, and this is how a session hangs forever**
  (CARD-0353). It retries an HTTP 500 up to 15 times per request, but a request the provider simply
  never answers is never abandoned: measured 2026-09-03, three inference calls (13:22Z, 13:47Z,
  14:03Z) were accepted and produced no `first_token`, no retry and no error for the full 16
  minutes until the orchestrator cancelled — inside an xAI capacity window that also logged 289
  HTTP 500s ("The model is currently at capacity due to high demand") between 14:25Z and 15:39Z.
  Antiphon's boot-turn deadline is what detects this (`Delegation:BootModelWaitDeadlineMinutes`).
  For a session owned by an open delegate task, since CARD-1151 no deadline ends the boot episode automatically: the task asks for an operator decision at the operator threshold, and an operator cancels or retries it explicitly.
  The operator threshold is `prompt + max(positive boot wait, operator wait)`: the boot wait is `Delegation:BootModelWaitDeadlineMinutes` (zero when `<= 0`), and the operator wait is `Delegation:ModelWaitDeadlineMinutes`, or 20 minutes when that is `<= 0`, so a disabled model-wait deadline still waits for a boot wait above 20 minutes.
  A taskless AlwaysOn boot stall is detection, never a stop (CARD-1156, operator decision option A): the boot reply watchdog records at most one Warning receipt per episode (accepted generation, launch clock and boot prompt sequence) from the boot due (`Delegation:BootModelWaitDeadlineMinutes`, 8 minutes) and at most one Error receipt from the operator threshold (20 minutes with defaults), each in its own context and transaction, keeps the watch armed, and never stops, kills, fails, restarts, latches or types into the session or writes its supervision state.
  A hung taskless AlwaysOn boot is reported, not recovered: the session keeps running and keeps its seat until the model replies, an operator acts or the process exits; CARD-0079 remains the only automatic stop of a Working session, and no deadline releases the seat.
- **Grok's own diagnostics, for a human — never a verdict.** Next to the `updates.jsonl` the runner
  tails, Grok writes `~/.grok/sessions/<id>/events.jsonl` (`turn_started` →
  `phase_changed: waiting_for_model` → `first_token` → …) and `~/.grok/logs/unified.jsonl`
  (`shell.turn.inference_start`, `inference_done` with `ttft_ms`, `inference_retry` with `kind` and
  `reason`, `inference_failed` with `status_code`). A session sitting on "Waiting for response…"
  whose `events.jsonl` ends at `waiting_for_model` is a hung provider call. Antiphon consumes
  neither file and must not start: the transcript is the verdict
  (`docs/session-runtime-invariants.md`), and these are where a human looks.

## 6. Codex (OpenAI codex-cli)

**Codex tests (owner decision 2026-12-01).** The tests whose subject is the Codex integration live in
`tests/Antiphon.Agents.Codex.Tests`, the manual `codex` suite: it runs only when the Codex integration is
deliberately tested (`dotnet run --project tests/Antiphon.Agents.Codex.Tests`, or one class with
`--treenode-filter "/*/*/<Class>/*"`), never in default, nightly or rc qualification. The real-CLI canaries in it
stay `OptIn`. Shared helpers (`CodexNpmLayout`, `CxSession`, `CodexStartupFixtures` and its captures) stay in their
source test projects and are linked in.

**Standing subscription quota (CARD-0290).** The server's
`SubscriptionUsageMonitoring:StandingCodexEnabled` and the runner's
`PhoneHome:CodexQuota:Enabled` default to false. Keep them off until the deployed
binary and the account/workspace binding have been qualified. The qualified
protocol is Codex App Server 0.169.1 over stdio.

The runner owns an absolute `PhoneHome:CodexQuota:Executable` and an absolute
`HomeRoot` outside its interactive Codex homes. Each binding uses a dedicated
`<BindingId in N format>-<Generation>` directory under that root. Provision and
maintain that account locally. The runner binding holds `BindingId`, `Generation`,
`UserId`, and `WorkspaceId`. Set `QualifiedVersion` only after verifying the
deployed binding. Rotate the generation and use its new dedicated directory
when the account or workspace changes.

The server's `SubscriptionUsageMonitoring:CodexEnrollments` holds the same
opaque `BindingId` and `Generation`, the designated phone-home `RunnerId`, and
its registered `RunnerStoreId`. The ledger retains one outcome per UTC half-hour
slot under the existing quota retention setting. Verified readings require
matching identity before and after the rate-limit read plus the backend's
active-owner proof. Roll back by disabling standing collection or deploying the
previous binary against the expanded database.

**Launch.** `codex.cmd --no-alt-screen --dangerously-bypass-approvals-and-sandbox
[--model gpt-6.2-sol] -c model_reasoning_effort=<level> -c disable_paste_burst=true
[-c developer_instructions=<text>]`
— **and no session-identity argument**, because `SessionResume` is `Unknown` for Codex and
`BuildSessionIdentityArgs` only fires for kinds whose resume contract is `Supported`.

Codex has **no `--name`, no `--append-system-prompt` and no `--rules`.** Everything that is not
the model rides `-c` TOML config overrides, all of which live in
`src/Antiphon.Server.Codex/CodexLaunchArgs.cs`. Three of them matter:

| `-c` override | Why |
|---|---|
| `developer_instructions=<text>` | the standing-instructions channel. **Measured, not read off the docs**: it lands as an additional `input_text` block at the head of the first developer message and *appends*, leaving Codex's own base instructions byte-identical. The neighbouring key `instructions` is **inert** in this CLI version — a bundle sent that way is silently dropped. Passed as one argv element with no quoting of our own; Codex parses it as TOML and falls back to the raw literal, which is what a multi-line markdown bundle always does (newlines, tabs, quotes, backticks and Windows backslashes all survive). |
| `model_reasoning_effort=<low\|medium\|high\|xhigh>` | set **explicitly on every launch**, from the tier. The 0.170.0 catalog defaults `gpt-6-astra`, `gpt-6.2-sol` and `gpt-6.1-sol` to `low`, while a local `~/.codex/config.toml` can override that. The tier is therefore authoritative: Frontier `xhigh`, High `high`, Medium `medium`, Low `low`. `ultra` is available in Astra and Sol but is not wired. |
| `disable_paste_burst=true` | CARD-0133. Codex's PasteBurst heuristic suppresses Enter for 120 ms after a typed burst and re-extends that window on every suppressed Enter; the queue's ~20 ms body→Enter gap lands inside it (9 of 78 cold Codex delegate launches). A static launch flag, not a delay. Official top-level boolean (default false); `-c` outranks `~/.codex/config.toml`, which does not set this key. Applied to both delegate and named-agent Codex launches. |

**Startup readiness (CARD-0574).** Cold Codex work is withheld until a positively identified
loaded-model, empty-composer, model/effort/cwd-footer layout has settled for
`CodexReadyQuietPeriodMs` (1 s) inside `CodexReadyMaxWaitMs` (60 s). An absent MCP marker, a quiet
terminal, `model: loading`, queue-mode (`tab to queue message`), or a nonempty composer cannot
authorize input. `CodexBootStatusMaxWaitMs` is a once-per-wait diagnostic after MCP is first
seen; zero suppresses that warning only and is not a bypass. Ready is not delivered: the queue
still requires a native UserPrompt. Passive layout evidence does not prove the CLI will process
the next byte (CARD-0133 S0-P4/S4 remain deferred). Automatic queue delivery admits only
`SessionStatus.Running`; `SendNow` / Mode.Now refuse a non-Running session with "still starting".
The launch disables Codex's startup update check (CARD-0777). If an update picker still appears,
the readiness wait sends Escape once to skip it, then requires a fresh settled ready screen
within the original deadline. The accepted CARD-0796 desktop run qualified task admission;
the original 60-second readiness gate remains in force.

Tier → reasoning effort: `Frontier`→`xhigh`, `High`→`high`, `Medium`→`medium`, `Low`→`low`.

**Compaction ownership (CARD-0395).** Codex reconstructs its instruction/context state through
provider-owned compaction paths. This is not a claim that every developer instruction is sent
unchanged in every network request. Grok's new queued file rereads do not apply to Codex; no new
authenticated Codex multi-compaction canary is claimed by this change.

**Credentials.** `OPENAI_API_KEY` — plus, to point Codex at a different endpoint, **five `-c`
launch arguments**, because Codex has no base-URL environment variable at all:

```
-c model_providers.stub.name="Stub"
-c model_providers.stub.base_url="https://your-endpoint/v1"
-c model_providers.stub.env_key="OPENAI_API_KEY"
-c model_providers.stub.wire_api="responses"
-c model_provider=stub
```

The provider base URL **must end in `/v1`** — Codex requests `/v1/models` and `/v1/responses`
relative to it. `RealCliStubEnv.ForCodex` appends `/v1` if you did not.

**Transcript.** `CODEX_HOME/sessions/YYYY/MM/DD/rollout-<local-ts>-<uuid>.jsonl`
(`CODEX_HOME` defaults to `~/.codex`). There is no `--session-id` flag and the interactive TUI
never prints its id on screen, so the path is **discovered under the full C1–C4 rules**, same as
Claude. The file is created lazily at the first submit — 30 s of an idle rendered composer wrote
zero bytes — and is held open by Codex, so reads must share write+delete.

**Headed-test home.** Opt-in real-service headed tests (`ANTIPHON_CODEX_HEADED_TESTS=1`) use the
dedicated persistent home `%LOCALAPPDATA%\Antiphon\codex-test-home`, never the user's
`~/.codex`. Seed it once, by choice, with
`CODEX_HOME=%LOCALAPPDATA%\Antiphon\codex-test-home codex login`; tests skip with that message
until the home contains `auth.json`. Do not copy the user's normal `auth.json` programmatically.
The headed tests export this `CODEX_HOME` on every launch, so their rollouts and thread rows cannot
appear in the user's Codex Desktop sidebar.

For an ad-hoc `codex exec` probe from an agent scratchpad, set
`CODEX_HOME=<scratchpad>\codex-home` first. Scratchpad probes are not attributable to a committed
test helper and must never write into the user's normal Codex home.

**Behaviour worth knowing:**
- Delivery verification (owner: `ProviderContractCatalog` Codex `DeliveryVerification`): after a
  settled pre-Enter screen, a submit is proven by the Working indicator or an emptied composer
  sustained `PostEvidenceSettleMs`; sequence advance is not evidence. A body still visible at 30 s
  with no Working is `NoSubmitOutput`. A cold-delegate first-delivery `NoSubmitOutput` relaunches
  once (`BootWedged`).
- Turn completion is an explicit `event_msg/task_complete` row. Codex renders **no "Worked for Ns"
  done-line**, so the screen fallback is the *lifecycle* of the `Working (Ns — esc to interrupt)`
  indicator — appeared, then left. Bare quiet time was the CARD-0108 defect: it certified a
  non-turn as complete in ~3.2 s and returned the status bar as the answer. The runner adapter
  uses the first `TurnEnd` past the submitted prompt's transcript baseline and forwards its
  stop reason. Exact `cancelled` returns `TurnCompleted=false` with diagnostic text/snapshot
  before screen fallback can report success. The caller handles that interruption before its
  timeout branch, retaining the Running session and unfinished attempt in nonterminal
  `AwaitingInput` without after-run hooks, kill or disposal. The streaming-turn stall scan
  does not select this idle phase, even after its normal timeout; refreshing a timestamp
  alone would merely defer the kill. Null/other reasons retain their completion semantics,
  including the adapter's existing API-error policy (CARD-1322 S3/S4).
- `event_msg/turn_aborted` normalizes to a `TurnEnd` with exact `StopReason=cancelled` and
  optional `turn_id` attribution. It is an idle boundary excluded by `IsReportBoundary`;
  abort error metadata does not become an API error. Both abort and completion consume the
  latest observed cumulative usage delta once, advancing the baseline with cached input
  de-overlapped and negative deltas clamped. Without a new `token_count`, all usage fields
  stay null. An interrupted turn retains its Working task and session; a stall is a decision
  state, and disabled parking supplies no automatic release deadline. Native replacement-turn
  ordering and counts arriving after an abort remain unmeasured (CARD-1322 I1); this accounting
  change does not establish identity-based attribution for overlapping turns.
- A per-directory **trust prompt fires on first launch into any unseen cwd, even under
  `--dangerously-bypass-approvals-and-sandbox`**, plus a startup update-available modal that
  swallows keystrokes the same way. `AcceptTrustPromptIfVisibleAsync` auto-accepts the trust prompt.
- `/status` is the usage-poll command — it renders the weekly-limit panel into scrollback with no
  overlay.
- **`/usage` is FORBIDDEN on Codex.** It opens a `1. Show usage` / `2. Redeem usage limit reset`
  picker, and an auto-confirming send can redeem the account's one usage-limit reset. It is listed
  in `ProviderContractCatalog`'s `Forbidden` map for exactly this reason.
- No remote control. Refused at create/PATCH/start/card-spawn with `409 remote_control_refused`
  and never typed (`RemoteControlPolicy`, CARD-0212). Compaction is marked (`compacted` + `event_msg/context_compacted`) and happens
  mid-turn as pure housekeeping, so unlike Claude's manual `/compact` it needs no turn-end
  treatment.
- Bracketed-paste and large-body behaviour are **unmeasured**, so the conservative spill policy
  applies and briefs/refinements travel by file.

### Codex boundary

Progress, the remaining slices and lessons: [Herdr and Codex extraction plan](superpowers/plans/2026-12-02-herdr-codex-extraction.md).

Owner decision 2026-12-01: Codex moves into its own project(s), and the rest of the server reaches
Codex-specific behaviour only through `IAgentKindIntegration`
(`server/Application/Interfaces/IAgentKindIntegration.cs`, Core layer). The interface is per agent
kind, resolved through `IAgentKindIntegrations.For(kind)`; a kind with no kind-specific behaviour in
the covered operations gets `NeutralAgentKindIntegration`. `AgentKind.Codex` as an enum value for
routing, settings and display is generic plumbing and stays. Today it covers:

- A, adapter creation: `CreateAdapter(AgentAdapterContext)` (the factory's runner client, registry
  and supervision options, logger factory and Grok rules settings). `AgentProtocolAdapterFactory`
  asks the integration first and keeps its own arms for Raw, Claude, OpenCode and Grok.
  `MergeStartupFailureReason` replaces `AgentSessionService`'s direct call to
  `CodexAccountBootstrap.MergeFailureReason`.
- B, launch composition: `ComposeLaunch(AgentKindLaunchContext)` returns the kind's flags (Codex's
  effort, paste-burst and update-check `-c` overrides), whether the CLI takes `--name`, and whether
  it launches with the composed bundle; `InstructionArgs` is the kind's own instruction channel
  (Codex's `-c developer_instructions=`). `AgentSessionLaunchComposer` and `AgentTaskDispatcher`
  both use it, so the once-duplicated Codex block lives in one place; `InstructionBundleComposer`'s
  pin payload uses `InstructionArgs` too. `LaunchEffort` backs `AgentTaskService`'s escalation
  effort text, and `RequiresProviderKeyName` backs both `RequiresKeyName` statics.
  `ProjectProviderEndpoint(url, keyPlaceholder)` is the kind's provider-endpoint projection:
  `ProviderEndpointProjection.Build` asks the integration first (Codex's five `-c model_providers`
  overrides and `OPENAI_API_KEY`) and keeps its own Claude and Grok arms.
- F, delivery evidence: `DeliveryEvidence` is an `IAgentKindDeliveryEvidence` with
  `UsesPointerDelivery`, `PointerComposerIsComplete` / `PointerComposerPrefixLength`,
  `JudgesSubmitFromComposer`, `IsWorking(screen)` and `BootWedgeHint(screen)`.
  `SessionMessageQueueService` (a singleton; it takes the singleton `IAgentKindIntegrations`,
  falling back to the stateless default) keeps every decision, timeout, re-Enter and log template
  and only asks these screen questions: pointer delivery and its composer evidence
  (`CodexPointerComposerEvidence`), the Working-indicator latch (`CodexWorkingIndicator`), which
  kinds judge submit from the emptied composer and the deadline frame (Codex through the
  integration, Grok still named in the service because Grok has no integration yet), and the
  boot-wedge incident's MCP-boot clause (`CodexMcpBoot`). Codex's member set is
  `CodexDeliveryEvidence`.
- H, usage parsing: `CleanUsageScreen` and `ReadUsagePanel` (an `AgentUsagePanel`: percent and
  polarity, plan, raw reset text, excerpt matches). `SubscriptionUsageParser` asks the integration
  first and keeps Grok's arm; Codex's panel is `CodexUsagePanel`.
- I, CLI-version display: `CliVersionDisplayError` / `CliVersionDisplayStale` carry
  `CodexCliObservation`'s display policy for `SessionRunnerCatalogue` and
  `PhoneHomeRunnerDirectory`. The wire DTO and `GetCodexCliVersionAsync` stay at the wire boundary.
  `RunnerVersionLine` (an `AgentKindRunnerVersionLine`: display name and version-line regex) backs
  `AgentTuiProfileService.NormalizeRunnerVersion`, which keeps its Claude, OpenCode and Grok arms;
  Codex's is `"Codex"` and the same `codex`/`codex-cli` regex as before.
- E, runner sign-in preflight and credential custody: `RunnerAuthProvider` (the provider a
  runner-bound create/retry asks the selected runner about, Codex's `"codex"`),
  `RunnerAuthProbeEnabled(entry)` and `RunnerSignInRequired(entry, runnerId)` back
  `AgentTaskService.RefuseUnauthenticatedRunnerSignInAsync` (same gate order, five-second budget,
  409 `provider_sign_in_required`, `CODEX_HOME` and `codex login --device-auth` remedy).
  `RunnerRefusedCredentialEnvNames` and `RunnerHome(entry)` (an `AgentKindRunnerHome`) back
  `PhoneHomeLaunchPolicy.Project`: the same three refused names and `phone_home_env_refused`
  message (it names the kind), and `CODEX_HOME` replaced in any spelling by the runner's own home.
- G, Herdr transcript format: `TranscriptFormat` is the format an attached Herdr pane of the kind
  reports; `HerdrLane.AttachPaneAsync` asks the integration first (Codex's rollout format) and keeps
  its Grok and Claude arms.
- C, model ladder: `LevelModel(level)` is the kind's own ladder (Codex's is `CodexModelLadder`,
  full slugs and the same rungs as before), `MinimumCliVersionForModel(model)` its CLI floors, and
  `PinsWarmModel(level)` says a pool launch stamps the ladder model and warm reuse requires that
  stamp (Codex Frontier). `ModelLevelAliases.For`/`ForLaunch`/`MinimumCodexCliVersion` ask the
  integration first and keep the Claude and Grok arms; `AgentTaskDispatcher`'s tier alias and
  `AgentTuiRunnerCatalog.MapLegacyModel` are `ForLaunch`.
- D, admission and capability: `RunnerAdmission` (an `AgentKindRunnerAdmission`:
  `AdmitsWorkerTasks`, `WorkerTasksOnly`, `RefusesSourceLanding`) backs
  `PhoneHomeLaunchPolicy.IsWorkerAdmittedKind` and `RefuseUnsupportedStart`,
  `DefaultRunnerRoutingPolicy.ExclusionFor` and `AgentTaskService`'s runner-bound create checks,
  with the same refusals, codes and messages (the message names the kind). `SupportsPinnedInstructions`
  backs `AgentPinnedInstructionService.IsRuntimeSupported`, which `InstructionBundleComposer` and
  `NamedAgentInstructionSelection` now share. `TuiRunnerProfile(profileArguments)` is the kind's TUI
  catalogue row content (display name, description, curated models, capability rows, guidance);
  the shared capability builders are `AgentTuiCapabilities`. `ProviderEndpointSettings.IsSupported`
  reads its existing `SupportedKinds` list.
- L, specialist seats and routing: `Specialist` (an `AgentKindSpecialistSupport`: `IsCandidate`,
  `PendingDependencyReason`, `CheckLaunchRefusal`) backs `SpecialistInputPolicy.Fit`,
  `StandingSpecialistRoutingPolicy.Validate`, the PendingDependency holds in
  `StandingSpecialistRoutingService.PutAsync` and `StandingSpecialistSeatService`, and
  `StandingSpecialistProvisioner.RequireCheckLaunchToolPolicy` (Codex Check execution stays pending
  CARD-0167/CARD-0415).

DI-constructed services take `IAgentKindIntegrations` as an optional last constructor parameter
(`AgentTaskDispatcher`, `AgentTaskService`, `PhoneHomeLaunchPolicy`, `PhoneHomeRunnerDirectory`,
`AgentTuiRunnerCatalog`, `HerdrLane`, `StandingSpecialistRoutingService`, `StandingSpecialistSeatService`,
among others); static helpers (`ModelLevelAliases`, `ProviderEndpointProjection`, `SubscriptionUsageParser`,
`SessionRunnerCatalogue`, `AgentTuiProfileService`'s version parse, the static policy predicates) read
`AgentKindIntegrations.Default`.

The Codex implementation is `CodexAgentKindIntegration` (launch composition, delegating to
`CodexLaunchArgs` and `CodexAccountBootstrap`) and `CodexRunnerAgentKindIntegration`, which adds the
`RunnerCodexAdapter` and is the form production composition registers. Since slice 13b both live in
`src/Antiphon.Server.Codex` (below). Hand-built services and statics use `AgentKindIntegrations.Default`
(launch only) and the adapter factory falls back to `AgentKindIntegrations.RunnerDefault` (the runner
form). Argv and environment are unchanged for every kind.

**Codex projects (slices 13 and 13b).** `src/Antiphon.Agents.Pty.Codex` and slice 13's three
`src/Antiphon.Server.Codex` files compile by link, so their paths and the guard's exemptions are
unchanged; slice 13b moved the Codex integration into `src/Antiphon.Server.Codex` with `git mv`.
Namespaces are unchanged throughout.

| Project | Holds | References |
|---|---|---|
| `src/Antiphon.Agents.Pty.Codex` | The Codex screen detectors: `CodexAccountBootstrap.cs`, `CodexDetectors.cs`, `CodexPointerComposerEvidence.cs`, `CodexStartupReadiness.cs` (all still under `src/Antiphon.Agents.Pty/`, namespace `Antiphon.Agents.Pty`) | `Antiphon.Agents.Pty` only. Server.Codex, the server and `Antiphon.Agents.Pty.Tests` reference it; since slice 13b Server.Core and Server.Runners do not. |
| `src/Antiphon.Server.Codex` | By link (slice 13): `CodexAdapter` (the in-process PTY adapter production never builds), `PhoneHomeCodexQuotaRunnerProbe` and `CodexCliProbeDescriptor`. In the project directory (slice 13b): `CodexAgentKindIntegration`, `CodexRunnerAgentKindIntegration`, `CodexLaunchArgs`, `CodexModelLadder`, `CodexDeliveryEvidence`, `CodexUsagePanel`, `CodexCliObservation`, `RunnerCodexAdapter`, `CodexSubmitConfirmation`, `CodexStartupCaptureStore` and `CodexAgentKindRegistration` | Server.Core, Server.Runners, Agents.Pty, Agents.Pty.Codex, SessionRunner.Contracts. The server (composition) and the test assemblies reference it. Layer `Codex -> Core, Runners` in `src/Antiphon.Analyzers/Layering/layers.txt`. |

**The static default registries (slice 13b).** Core and Runners cannot name the Codex integration, so
`AgentKindIntegrations.Default` (the launch forms) and `AgentKindIntegrations.RunnerDefault` (the runner
forms, the adapter factory's fallback) are filled by `AgentKindIntegrations.RegisterDefaults` before
first use. `CodexAgentKindRegistration.RegisterDefaults()` (Server.Codex) registers the same two forms
the statics held before: `CodexAgentKindIntegration` in `Default`, `CodexRunnerAgentKindIntegration` in
`RunnerDefault`. It is called by:

- a module initializer in the server assembly (`server/Composition/AgentKindDefaultsRegistration.cs`), which
  runs before any server code, so every Application static and hand-built fallback sees Codex in the
  server process and in any test assembly that touches a server type;
- `AntiphonComposition.AddAntiphonRunners`, next to the DI registration (idempotent; it states the
  dependency at the composition root);
- a module initializer in each test assembly that builds services by hand or calls the Core statics
  directly (`tests/Shared/CodexAgentKindTestRegistration.cs`, linked into `Antiphon.Tests`,
  `Antiphon.Tests.Tui`, `Antiphon.Agents.Codex.Tests` and `Antiphon.Server.Runners.Tests`).

Registration is idempotent for the same kinds and throws for a different set. Both properties forward
each lookup to the registered registry at lookup time, so a service that captured one before
registration still sees Codex. A lookup before registration answers `NeutralAgentKindIntegration` for a
kind with no integration project (what the registered registry answers too) and throws
`InvalidOperationException` for Codex (`AgentKindIntegrations.IntegratedKinds`), so a missed registration
fails loudly instead of silently dropping Codex behaviour. `RunnerCodexAdapter` reaches the
Runners-internal `RunnerTerminalSession` and `TranscriptTurnBaseline` through Server.Runners'
`InternalsVisibleTo` (no port).

What stays, and why:

- `CodexWorkingIndicator` and `CodexOutputText` stay in `Antiphon.Agents.Pty`, moved verbatim from
  `CodexDetectors.cs` into `CodexScreenSignals.cs`, because kind-neutral code there uses them
  (`SubmitEvidence`, `TuiResponseAnalyzer`). `TuiResponseAnalyzer` and `StartupFailureReason` stay too.
- `ICodexQuotaRunnerProbe` (a Core port) and `SessionMessageQueueService.CodexPointers.cs` (a part of
  the queue service) stay.
- Slice 13's three linked files keep their `server/` paths.

What stays, and why: the legacy `"codex"` last-resort relaunch definition name (string plumbing),
the Claude and Grok launch and projection arms (not Codex), and the allow-listed branches below.
`ComposerlessUnknownAttempts` in `SessionMessageQueueStore` (the queue service's store) keeps `AgentKind.Codex` because it is
an EF Core query: the kinds with their own composer reader must stay constants in the translated
SQL.

The check is `CodexBoundaryAnalyzer` (`src/Antiphon.Analyzers`, ANT1009-ANT1011; it replaced
`CodexBoundaryGuardTests` and its allow-list file on 2026-12-26). It fails the server build on two
kinds of reference in a server file, with names bound so a local that only shares a name does not
count:

- Codex-specific types and statics (launch args, account bootstrap, CLI observation and probe
  descriptor, the adapters, submit confirmation and options, startup capture and readiness, the
  screen detectors and pointer composer evidence, `CodexDeliveryEvidence`, `CodexUsagePanel`,
  `CodexModelLadder`, and since slice 13b the integrations `CodexAgentKindIntegration`,
  `CodexRunnerAgentKindIntegration` and `CodexAgentKindRegistration`, which only `server/Composition/` names),
  keyed `Type`.
- Branches on the enum: `AgentKind.Codex` as an `==`/`!=`/`is` operand, a constant pattern (`is`,
  `or`, `not`, a switch-expression arm, a property pattern) or a `case` label, keyed
  `AgentKind.Codex@Member` by the enclosing member. Naming the value as data (a kind list,
  an argument, an assignment) is not a branch.

Exempt for both: files named `Codex*` or `RunnerCodex*`, `IAgentKindIntegration.cs`, the registry
`AgentKindIntegrations.cs`, `server/Composition/**` and the runner wire boundary. Exempt for
branches only (`BranchExemptFiles`, each with its reason in the analyzer): `ProviderContractCatalog.cs`
(catalog data), `OrchestratorWorkspaceLayout.cs` and `HerdrAgentKindMap.cs` (kind-to-enum maps),
`AgentTuiMetrics.cs` and `ProviderCapacityNotice.cs` (display), and `ReviewTraceProviders.cs` (the
kind-to-GenAI-provider name map for review traces). Every other reference needs a row in
`CodexBoundaryAnalyzer.Allowed`, tagged with its group and an operation name; a stale row fails
(ANT1010), so the list only shrinks. No Codex type reference remains outside the exempt files. Slice 10 left 26
branch rows; slice 11 moved C model ladder (7), D admission and capability policy (9) and L
specialist seats and routing (5) behind the interface, leaving 5; slice 12 moved E sign-in
preflight and credential custody (2), G Herdr transcript format (1) and I runner CLI-version line
parsing (1), leaving 1: F the SQL composerless-recovery filter. J Codex settings and K workspace
(`.codex/config.toml`) have no branch rows on the enum. Slice 13b added no rows: the moved files left
`server/`, and ANT1011 keeps them out: Server.Core and Server.Runners compile no `Codex*.cs` or
`RunnerCodex*.cs` file and reference neither Server.Codex nor Agents.Pty.Codex. Later work added four
rows: GitHub #157's two credential-overlay seats, and the GitHub review pickup's kind admission and
review-API endpoint. An analyzer sees only the files its project compiles, so
`RepositoryAnalyzerTableGuardTests` checks that every file the tables name exists.

#### Codex boundary in the session runner (slice 14)

Inside the session runner, non-Codex runner code reaches the runner's Codex code (since slice 15 the
`src/Antiphon.SessionRunner.Codex` project, below) only through
the internal `ICodexRunnerBackend` (`ICodexRunnerBackend.cs`), the same shape as the Herdr runner port
(`IHerdrRunnerBackend`, [Herdr boundary in the session runner](herdr-sessions.md#herdr-boundary-in-the-session-runner-slice-7)).
It is Codex-specific, not a per-kind runner interface: the runner has no per-kind registry, and its
Claude and Grok arms (tailers, resume flags, auth probes) stay inline where they were. The sealed
`CodexRunnerBackend` is built per `SessionRunnerRuntime` (`SessionRunnerRuntime.Codex`) over a delegate
that reads the runtime's `CodexCliProbe` property on every call, so a probe set after construction is
still the one used. The stateless operations are interface statics that forward to the same Codex type
with the same arguments. The operations, by group:

- R1 Windows launch policy and launch refusals: `ApplyWindowsLaunchPolicy` (`CodexWindowsLaunchPolicy.Apply`,
  CARD-0497: the npm shim rewrite and the launcher-aware command-line budget, at the same point in
  `StartCoreAsync`), `IsLaunchRefusal` and `MapLaunchRefusal` (`POST /sessions` and `/sessions/platform-constrained`: 409 with the
  refusal code), `IsCliModelUnsupported` (the phone-home launch catch).
- R2 CLI-version probe: `CliVersionCapability`, `CliSnapshot` (`/capabilities`, the phone-home
  capabilities and heartbeat), `RequireSupportedModel` (the launch pre-check), `ProbeCliVersionAsync`
  (the phone-home CodexCliVersion operation).
- R3 transcript tailing: `CreateTranscriptTailer` (the `CodexTranscriptTailer` constructor's parameters
  and defaults; launch, Herdr attach and sidecar restore), `ResolveSessionsRoot`, `ResolveApiErrorTimeZoneId`.
- R4 rollout probe: `ReadRolloutSessionId` (the 64 KiB lead scan `TranscriptSidecar` reads a native
  conversation id with).
- R5 auth probe: `AuthProviderName` (`"codex"`) and `AuthProbe(services)`; `RoutingProviderAuthProbe`
  takes the Codex probe as an `IProviderAuthProbe`.
- R6 resume detection: `IsResumeLaunch` (`resume`/`fork` subcommands; separate from the Claude
  predicate, whose `-c` means `--continue`).
- R8 composition: `CodexRunnerComposition.AddCodexRunner<PhoneHomeSettings>` (CLI-version settings validated on start, the
  probe, its refresh service and the quota probe), `AddCodexAuthProbe<PhoneHomeSettings>` and
  `PrepareCodexCliAdvertisementAsync` (the refresh before adoption releases registration), called where
  those lines were. The route stays `app.MapCodexCliVersionRoutes()`.

- R7 subscription quota probe (slice 15): `QuotaProbe(services)` resolves the registered
  `CodexSubscriptionUsageProbe` as an `ICodexQuotaProbe` (`Enabled`, `ReadAsync`), which
  `PhoneHomeCommandDispatcher` takes as its `codexQuota` argument for `PhoneHomeOperation.ReadCodexQuota`.

What stays, and why (the rows of `RunnerBoundaryAnalyzer.CodexAllowed`; ANT1023 reports any other reference and ANT1024 a stale row):

- R2: the runtime constructor's `CodexCliVersionProbe?` parameter and its internal `CodexCliProbe`
  property. DI injects the probe there, and tests pass it by name or set the property (two by
  reflection on its name).
- R7: `PhoneHomeSettings.CodexQuota`, typed `CodexQuotaProbeSettings`. `PhoneHomeSettings` is the object
  bound from the `PhoneHome` section, so this property is the `PhoneHome:CodexQuota` configuration shape.
  Slice 15 closed the other two R7 rows (the dispatcher parameter and the `Program.cs` line).
- Not type references, so not rows: `PhoneHomeCommandDispatcher.IsCodexExe`, `ImageCodexPath`,
  `WithImageCodexPath` and the signed-out Codex launch backstop (phone-home admission beside the Claude
  and Grok ones), `TranscriptTailerKind.Codex`, and `IPhoneHomeRuntimeSurface.RequireSupportedCodexModel`
  / `GetCodexCliVersionAsync`.

#### Codex project in the session runner (slice 15)

The runner's Codex code is its own assembly, `src/Antiphon.SessionRunner.Codex` (namespaces unchanged:
`Antiphon.SessionRunner`, and `Antiphon.SessionRunner.Agent2Agent` for `A2A/`). It holds every former
runner `Codex*.cs` and `ICodex*.cs` file (git mv): the Windows launch policy, launch exception and problem
mapper, the CLI-version probe, routes, settings and refresh service, the transcript tailer and normaliser,
the rollout probe, the auth probe, the quota probe and its credential metadata, `ICodexRunnerBackend`,
`CodexRunnerBackend` and `CodexRunnerComposition`; and the whole `A2A/` folder (the optional headless
`codex exec` Agent2Agent endpoint; the `A2A.AspNetCore` package moved with it). It references
`Antiphon.SessionRunner.Abstractions`, `.Contracts`, `Antiphon.Agents.Pty`, `Antiphon.PtyHost.Protocol` and
`Antiphon.GitInProcess`, never the runner or the Herdr project; the runner references it.

Cycles broken:

- Moved verbatim down to `src/Antiphon.SessionRunner.Abstractions` (git mv unless noted), because the
  runner and the Codex code both use them: `ITranscriptTailer`, `TranscriptNormalizer` (`TranscriptPart`),
  `TranscriptEntries` (`TranscriptPageFormat`), `TranscriptClaimRegistry`, `SessionInputLog`,
  `TerminalTranscriptCompletion`, `TerminalSeatReleaseObservation`, `PhoneHomeProcessIdentity`,
  `PhoneHomeAdoptionGate` (`IPhoneHomeAdoptionGate`), `RunnerWorkspaceNoFollowDelete`, and, cut out of
  their files, `SessionRunnerEventHub` with `ISessionRunnerEventLease` (from `SessionRunnerRuntime.cs`),
  `IProviderAuthProbe` (from `ClaudeAuthProbe.cs`) and `TempSweepNative` (from `RunnerTempSweep.cs`).
- Ports the Codex project declares and the runner uses or implements: `ICodexPhoneHomeSettings`
  (`CodexHome`, `CodexQuota`; `PhoneHomeSettings` implements it, so the auth and quota probes read the same
  bound, validated and post-configured `PhoneHome` object, through `IOptions` and `IOptionsMonitor` as
  before) and `ICodexQuotaProbe` (the dispatcher's quota read). `AddCodexRunner<PhoneHomeSettings>` and
  `AddCodexAuthProbe<PhoneHomeSettings>` take the settings type. The configuration shape is unchanged.

`CodexRunnerBoundaryGuardTests` (tests/Antiphon.Tests.Invariants, the same syntax scan as the Herdr
runner guard) takes the Codex types (every `Codex*`/`ICodex*` type) from the Codex project, scans the
runner and the abstractions with no file-name exemption, and fails on a reference from there without an
allow-list row, on a stale row, on a Codex-named type or a `Codex*.cs`, `ICodex*.cs` or `A2A/` file there,
and when the Codex project or the abstractions reference the runner. The ports `ICodexRunnerBackend`,
`ICodexQuotaProbe` and `ICodexPhoneHomeSettings` are exempt. The list only shrinks (2 rows).

### Codex contract tests

Herdr/Codex extraction slice 18 (owner direction 2026-12-04): Codex has one behavioural suite that runs
every row against BOTH the real codex CLI and **FakeCodex** (`tests/Antiphon.FakeCodex`, staged as
`fakecodex/`), so a real run proves the fake faithful. Our-side tests stay on FakeCodex in the main
suites. The suite is `CodexContractTests` and `CodexComposerContractTests` in
`Antiphon.Agents.Codex.Tests` (the manual `codex` suite), over `CodexContractTarget`: an owned
FakeLlmApiServer as the model provider through `RealCliStubEnv.ForCodex` (a disposable CODEX_HOME and
the `-c model_providers.*` overrides; no row spends a model turn or reads the operator's Codex home), a
fresh cwd, the in-process session runner with the production rollout tailer, and the production
`RunnerCodexAdapter`. The targets differ only in the executable. Each row names the production reader it
pins:

- trust dialog on a fresh cwd, answered by the ready gate (`CodexStartupScreen`, `CodexReadyWait`);
- the production adapter round trip, reply and verdict from the rollout rows (the stub-provider half
  of the former `CodexAdapterIntegrationTests`);
- `--version` prints `codex-cli <semver>` for the real CLI, FakeCodex and `CodexVersionChild`
  (`CodexCliVersion.ParseBanner`);
- the composer facts of the former `CodexComposerCanaryTests`: empty Enter submits nothing, a body
  typed with its CR in one write lands after Enter-only retries (whether that CR submitted is only
  recorded: a coin flip on the real CLI), a typed LF body lands byte-identical, a raw CRLF body lands
  as one prompt with doubled newlines, a bracketed paste lands as the body (not a chip), a large typed
  body lands with Enter-only retries;
- the production launch (`disable_paste_burst=true`) submits on the first separate Enter (CARD-0133);
- a typed brief pointer is whole in the composer before Enter (`CodexPointerComposerEvidence`).

On Windows every row also asserts the session got the modern ConPTY backend it requested (ADR 0002).
The fake rows need no codex. The real rows skip unless `ANTIPHON_REAL_CLI_STUB_TESTS=1` and a codex CLI
is installed; `ANTIPHON_CODEX_EXE` names a candidate build, and a candidate path that does not exist
fails the opted-in real row instead of falling back. **Run the real rows on every Codex CLI upgrade**
([cli-upgrade.md](cli-upgrade.md) Step 2); a red real row means fix FakeCodex, then the code it hid.

```powershell
$env:ANTIPHON_REAL_CLI_STUB_TESTS = '1'
# Optional: $env:ANTIPHON_CODEX_EXE = '<absolute path to the candidate codex binary>'
pwsh -NoProfile -File scripts/build-slot.ps1 -Label codex-contract -- dotnet run --project tests/Antiphon.Agents.Codex.Tests -- --treenode-filter "/*/*/Codex*ContractTests/*" --report-trx
```

The contract suite never spends a real model turn, so the real-model round trip is its own real-only
class, `CodexRealServiceAdapterTests` (the real-service half of the former
`CodexAdapterIntegrationTests`: headed and opt-in, `ANTIPHON_CODEX_HEADED_TESTS=1` and a seeded headed
test home, `gpt-5.6-luna`, round-trip log in `TestOutput/CodexCanary`; selection set
`provider.codex.tui-live`). FakeCodex ignores a launch argument it does not model and logs
`fakecodex: ignoring unknown argument <x>` to stderr and to a `fakecodex-*.unknown-args.txt` file beside
its rollout, so a new production Codex flag cannot fail a main-suite test on the fake with a usage error;
it cannot tell whether an unknown flag takes a value, so a separate value is ignored the same way.

The real-only Codex classes that are not contract rows live beside the suite in
`Antiphon.Agents.Codex.Tests` (opt-in, unchanged gates): `CodexBootWedgeProbeTests`,
`CodexCommandLengthSessionTests` and the A-tier and runner methods of `CodexRealCliStubProxyCanaryTests`
(moved from Antiphon.Tests). `CodexBootPointerCanaryTests` stays in Antiphon.Tests: it drives the
database-backed message queue.


## 7. Pointing a CLI at a different API endpoint

Production redirects use the provider endpoint setting in the project's or agent's **LLM endpoint**
group (CARD-0167). `ProviderEndpointProjection` generates the kind-specific launch shape from a
URL and a key name; the existing encrypted API-key store supplies the value. No key value is stored
on the endpoint. Set, rotate, clear, scope and merge ranks 3b/5b are documented in
[agent-credentials.md](agent-credentials.md#provider-endpoint-operations-card-0167).

The following names match `ProviderEndpointProjection.Describe`. Key variables are optional for
Claude/Grok when no name is set; Codex requires a name. Grok always sets both routing variables:
`GROK_XAI_API_BASE_URL` alone redirects only the credential lookup, not chat. Codex appends `/v1`
when absent and emits five `-c` pairs with provider id `antiphon`, name `"Antiphon endpoint"`,
`env_key="OPENAI_API_KEY"` and `wire_api="responses"`. `OPENAI_BASE_URL` is not a Codex redirect.

<!-- provider-endpoint-names:start -->
| Kind | Environment names | Argument keys |
|---|---|---|
| `ClaudeCode` | `ANTHROPIC_BASE_URL`, `ANTHROPIC_API_KEY` | none |
| `Grok` | `GROK_CLI_CHAT_PROXY_BASE_URL`, `GROK_XAI_API_BASE_URL`, `GROK_CODE_XAI_API_KEY` | none |
| `Codex` | `OPENAI_API_KEY` | `model_providers.antiphon.name`, `model_providers.antiphon.base_url`, `model_providers.antiphon.env_key`, `model_providers.antiphon.wire_api`, `model_provider` |
<!-- provider-endpoint-names:end -->

OpenCode/Raw do not support this setting. A gkp wrapper still needs its wrapper-specific generic
env; the typed Grok setting does not supply `GROK_BASE_URL` or `X_LLM_PROJECT`. `Direct` suppresses
typed endpoint inheritance, but leaves generic env intact. Runner-bound Claude/Codex key
projections remain subject to `phone_home_env_refused`.

RealCliStubEnv remains the test builder (`src/Antiphon.FakeLlmApi/RealCliStubEnv.cs`). Use it for
real-CLI stub tests: it owns Grok's mandatory chat redirect and isolated Claude/Codex configuration.
The provider-setting canary instead exercises the production projection, cross-checks its launch
against this builder before spawning, and takes only isolated-home setup from the test overlay.

```csharp
var overlay = RealCliStubEnv.ForGrok(stub.BaseUrl, syntheticKey);
// overlay.Env  -> environment variables to set
// overlay.Args -> extra launch arguments (Codex only, today)
```

`src/Antiphon.FakeLlmApi` is the matching stub server (`FakeLlmApiServer`), speaking the Anthropic
Messages API, the OpenAI Responses API and the OpenAI Chat Completions API, with a scripted-turn
store and a request recorder. The `*RealCliStubProxyCanaryTests` in `tests/Antiphon.Tests/Agents/`
run the real binaries against it; they are `[Explicit]` and gated on
`ANTIPHON_REAL_CLI_STUB_TESTS=1`, and they use a **dual-hit oracle** — a nonce must reach the stub
on the chat path *and* the injected key must arrive on the credential path — because either alone
would pass while real turns leaked to the vendor.

### Operator-owned acceptance

The automated sentinel variant is
`ProviderEndpointSentinelCanaryTests.C0167_agent_launch_resolves_project_key_and_clear_removes_projection`
(ClaudeCode and Codex). It uses an isolated database, a synthetic key store and capturing adapters
to check `AgentControlService.StartAsync`, key scope, projected argv/env, then clear and fresh launch.
It launches no CLI, calls no provider and proves no transcript delivery.

The Codex-to-local-stub acceptance is `CodexProviderEndpointProjectionTests` (Antiphon.Tests, main
suite, Herdr/Codex extraction slice 18). It was the opt-in real-CLI method
`CodexRealCliStubProxyCanaryTests.B_agent_launch_projects_project_endpoint_and_hits_stub`; its subject
is our projection, so it now launches FakeCodex. It creates a throwaway home and synthetic key, uses the
project setting through `AgentControlService`, checks the projected `-c model_providers.antiphon.*`
arguments and the key in the child env before the child starts, and requires the nonce on
`/v1/responses` plus the synthetic bearer on `/v1/models`. That FakeCodex consumes the projection the
way the real CLI does is proved by the Codex contract suite (section 6, "Codex contract tests"), whose real rows run the same
provider round trip against the installed codex.

Real proxy/key acceptance is separately **operator-owned** and is not run by delegates:

1. Select a disposable project and a local desktop Claude agent on its board. Confirm no generic
   profile/project/agent/inherited/launch override supplies `ANTHROPIC_BASE_URL`, and select Inherit.
   Record the original URL/name/mode configuration, never credential values.
2. Through the approved credential flow, provision a project key name for the already-running
   trusted proxy. Set that project's ClaudeCode endpoint in the UI (or PUT the complete project
   update with the replacement map and other required fields preserved).
   Read it back and check only URL/name. Do not send a real key in shell arguments or logs.
3. Start fresh with a unique prompt token, then pull `/api/sessions/{id}/transcript` and require a
   complete matching `UserPrompt`; a Running status or screen redraw is insufficient. Confirm the
   trusted proxy received that turn using names/nonce-only operator telemetry.
4. Stop that test session, clear the project's entry, and start fresh. Through approved names-only
   launch diagnostics, verify `ANTHROPIC_BASE_URL` is absent; do not dump the environment. Restore
   the original configuration and stop the test agent. If names-only diagnostics are unavailable,
   leave this check pending; an absent log line is not proof of absence.

Record these two acceptances separately. A sentinel pass does not discharge either live acceptance.

## 8. What is deliberately not supported

- **`OpenCode` and `Raw` as delegates.** Refused at task creation with the reason.
- **Remote control on Grok / Codex / OpenCode / Raw.** The catalog marks `remoteControl`
  Unsupported; `RemoteControlPolicy` refuses an explicit ask (`409 remote_control_refused`) at
  create, PATCH, start and card-spawn, and `SendRemoteControlCommandsAsync` types nothing.
  ChatGPT cannot attach to a Codex TUI this way (CARD-0398).
- **Grok or Codex as an orchestrator.** Refused; the orchestrator contract has only run on Claude.
  A named Codex AlwaysOn session token can still delegate workers. A Delegation Capability is the
  ChatGPT-as-orchestrator path; it does not lift this clamp.
- **A fourth delegatable kind without a `ModelLevelAliases` arm.** `For()` falls back to the Claude
  ladder, so a kind admitted to `DelegatableKinds` without its own arm would silently tell its own
  delegates they are running on `fable`.
- **Numeric enum values on the wire.** The API accepts enum *names* only.

## Standing specialist seats (CARD-0079 / CARD-0352 / CARD-0330)

Three AlwaysOn haiku `ClaudeCode` rows are furniture, not workers. They share the
`StandingSpecialistProvisioner` (deny-all hook, `IgnoreSubscriptionQuota` on start, scratch
directory, reconciled `SystemPromptAppend` from a bundle). They are not pool delegates and
they do not take attachments.

| Slug | Job | Kill switch | Mode |
|---|---|---|---|
| `antiphon-check-interpreter` | Turn a running task's check probe into one reading line, at most 240 characters (contract v5) | `Delegation:CheckInterpreterEnabled` | n/a |
| `antiphon-diagnose` | Title and labels for cards | `Delegation:DiagnoseEnabled` | `DiagnoseLabelMode` ships **Shadow** |
| `antiphon-output-distiller` | Distil a finished delegate report after it is written | `Delegation:OutputDistillerEnabled` | `OutputDistillerMode` ships **Shadow** (record, never replace the note). Flip to **Apply** after a week of ledger. |

Scratch directories: `C:\logs\antiphon\check-interpreter`, `diagnose`, `output-distiller`. A
`[task … done]` note in Apply mode may be the distilled bullets plus a pointer to the task;
the raw `Result` is never rewritten. `OutputDistillerEnabled=false` returns today's
byte-for-byte completion note.

**A manual kind swap does not establish a specialist fallback (CARD-0415).** The recorded
2026-09-06 Codex mitigation answered only the liveness probe. Check task `7fa88286` was rejected
before delivery: its requested kind was still ClaudeCode, while its pinned live session was
Codex. CARD-0415's identity slice now snapshots the seat's kind, tier, exact model,
availability alias and existing session generation on both specialist runner paths.
Standing dispatch preserves its public kind-mismatch guard and rejects a changed specialist
model or session generation before enqueue. Existing tasks without a snapshot retain legacy
pin behavior. Failure digests retain the bounded original reason. These changes do not qualify
or activate a fallback candidate. The interpreter's instructions are reconciled into
`SystemPromptAppend` and composed for Codex as `developer_instructions`; empty Details or no
attachments is not evidence that those instructions were omitted.

There are further acceptance gates beyond that identity fix: ordinary Codex briefs still spill
to file pointers, incompatible with an interpreter that cannot read files, and the specialist's
Claude deny-all hook does not enforce a Codex tool policy. A ready reply is not a valid
interpretation. The [CARD-0415 plan](superpowers/plans/2026-09-07-card-0415-interpreter-fallback-plan.md)
defines qualified candidate routing and durable Attention. The follow-up implements typed
primary/alternate seats, durable requests and attempts, a two-fixture qualification worker,
native-turn reading validation, durable health/Attention and routing controls in agent settings.
The production capability catalog is still empty: synthetic canaries and test certificates do
not activate any real candidate. Current acceptance evidence and remaining gates are recorded in
[the continuation ledger](investigations/2026-09-09-card-0415-continuation-evidence.md).
`CheckInterpreterFirstAttemptSeconds` defaults to null (full remaining budget); a configured shorter
value still needs matching capability calibration before the executor can use it.
`CheckInterpreterTransientFailureThreshold` defaults to 3 and validates between 2 and 10.

Check provisioning and a fresh standing Check launch now refuse if the Claude deny-hook file cannot
be armed. The launch boundary rearms the file even when supervision bypasses provisioning. Codex
Check launch refuses with `specialist_tool_policy_pending_dependency` until CARD-0167's production
agent-path injection and CARD-0415 capability gates exist. File creation is not proof of tool denial:
inherited-setting rejection, actual CLI/tool challenges, full-input transport certification and
behavioral qualification are still required. Existing ordinary Codex launches are unaffected.

Check attempts use one durable request deadline and at most two distinct declared candidates.
They carry a full-inline UTF-8 input policy through dispatcher and queue; oversize input refuses
before submission. Native full-prompt confirmation pulls on fresh and warm sessions, so earlier
history never makes a missing live transcript stream sufficient evidence of failed delivery.
An interpretation can win only from the current task's complete native prompt and successful
tool-free final response. A persisted task Result or a ready process is insufficient.

Managed alternates retain a typed owner relation across rename and use separate scratch seats.
An active identity edit returns `specialist_identity_busy`; deleting a live or task-owned managed
seat returns `specialist_delete_busy`. Qualification does not resolve an interpreter outage.
Only a current successful real Check does, and an older request completion cannot reset a newer
health episode. A committed caller note keeps its durable queue identity through retries.

## See also

- [agent-credentials.md](agent-credentials.md) — where keys live and how a launch environment is
  assembled.
- [ai-agent-tui-configuration.md](ai-agent-tui-configuration.md) — creating and editing runner
  profiles through the UI.
- [herdr-sessions.md](herdr-sessions.md) — the optional herdr session lane (ClaudeCode, Grok, Codex).
- [orchestration-loop.md](orchestration-loop.md) — picking a tier and a kind when delegating.
- [cli-upgrade.md](cli-upgrade.md) — upgrading Codex, Claude Code or Grok so new models are
  picked up: capture, test, roll, then route.
- `docs/adr/0002-modern-conpty-backend.md` — the pseudoconsole these TUIs run in, and the delivery
  ceilings that follow from it.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #13

- **The AppHost no longer names a messaging broker** (CARD-0185): `Antiphon.AppHost/Program.cs` forwards `AntiphonMessaging:BootstrapServers` from its own configuration only when set. Fresh clones stay on `localhost:19092` (the `docker-compose.dev.yml` Redpanda). Live gateways are provisioned per machine; the [desktop Slack sidecar](slack-bot-ops.md#desktop-slack-sidecar) uses that local broker. An intentional override belongs in AppHost user-secrets (id `aspire-antiphon-apphost`) or the gitignored `Antiphon.AppHost/appsettings.Development.json`; [channel ops](telegram-bot-ops.md#per-bot-deployment-model) explains explicit broker selection. Never put a broker hostname in `Program.cs` or forward the override to FakeGateway. Its configuration stays independent, but separation exists only when effective brokers differ. Local does not imply fake-only; synthetic tests require a broker with no real gateway attached.

### Preserved Gotcha #55

- **Orphaned claude.ai rows are Claude Code auto-connect, not Antiphon typing `/remote-control`** (CARD-0145, rewritten CARD-0306): a plain `claude --dangerously-skip-permissions` launch creates a claude.ai session because the CLI's unset `remoteControlAtStartup` follows the org default (`true` here). Antiphon's pool delegates used to inherit that default even with `remoteControlName: null`. Antiphon now forces `remoteControlAtStartup: false` on its own Claude launches via `--settings` (CARD-0306); **manual** operator launches are untouched, so the operator advice still holds — `/exit` rather than closing the window, and do not duplicate a Running orchestrator on claude.ai. CARD-0144 remains the cleanup owner for disconnected backlog.

### Preserved Gotcha #58

- **A 409 `subscription_quota_low` is a launch refusal, not a footnote on a launch that already happened** (CARD-0136): `AgentControlService.StartAsync` and `AgentTaskService.CreateAsync` check the latest CARD-0143 sample against remaining-%-vs-time-to-reset (defaults 10%/>1 day, 5%/>2 h). No reading, a stale sample, or a reset already in the past always passes — Claude will never have a sample, and `SubscriptionUsageMonitoring.Enabled` ships false so the gate is inert until an operator turns monitoring on. Two ways forward: pick another `agentKind`/agent, or re-send with `ignoreSubscriptionQuota` (`scripts/antiphon delegate create --ignore-subscription-quota`). The dispatcher never refuses; it only records an informational Warning. Internal AlwaysOn/channel/check-interpreter/diagnose/output-distiller starts pass the flag in code. Never silently reroute.

- **Usage walls are per-model, not fleet-wide** (CARD-0022 / CARD-0309 / CARD-0335): a Fable 5 cap pauses `fable` on `ClaudeCode` and leaves Sonnet/Haiku/Grok running. Session-limit stubs (`You've hit your session limit · resets 6:10pm (Europe/London)`) pause that model until `ResetAt + 2 min` and schedule one same-session resume. Per-model caps (`You've reached your Fable 5 limit…`) write `DisabledUntil = now + Supervision:ApiErrorRecovery:ModelCapFallbackHoldHours` (default 6) and **never** the CARD-0072 30-minute `WallPrompt`. After the fallback expires, future dispatch is eligible again; if the provider still refuses, the next wall detection renews the hold with fresh evidence. Create/start of a held alias is **409 `model_disabled`** with the remaining aliases listed; already-queued work is skipped until the hold clears. `/usage-credits` is a spend/redeem action, not a readout — do not type it. A Fable AlwaysOn orchestrator restart is refused; do not silently reroute. Operators write `Source = Manual` onto the same `ModelAvailabilityHold` table (`PUT /api/model-availability/{kind}/{alias}`, alias `*` for kind-wide). Omitted `disabledUntil` on that PUT is still a Manual open-ended hold. Manual outranks AutoDetected: a later wall must not shorten a human `DisabledUntil` or demote `Source`. `scripts/antiphon delegate create --ignore-model-disabled` queues only; Start never ignores. CARD-0090 consumes that same `IsHeldAsync` as the chain walk's availability filter — it does not invent a second pause list. Pass `--complexity Hard|Medium|Easy` to walk an ordered fallback; exhausted lists Block for a human instead of 409ing an orchestrator into a guess.



### Preserved Gotcha #59

- **`/remote-control` is typed only into a kind whose catalog row says Supported** (CARD-0212):
  `RemoteControlPolicy` refuses an explicit ask with `409 remote_control_refused` at create,
  PATCH, start and card-spawn, ignores an inherited stale flag at start with a Warning, and
  `SendRemoteControlCommandsAsync` types nothing on any other kind. The fact lives on
  `AgentTuiRunnerCatalog.SupportsRemoteControl`; never add a `kind == ClaudeCode` check beside it.

### Preserved Gotcha #66

- **A mechanism is only a redirect once the stub has seen the request** (CARD-0168): never trust an unverified base-URL variable name. The test oracle for every real-CLI stub-proxy canary is stub receipt of a per-run nonce via `RealCliStubEnv.ForClaude`/`ForGrok`/`ForCodex` — never the CLI's own exit code or output, and never a hand-rolled stub env dictionary. **`GROK_XAI_API_BASE_URL` is a false safety** — it redirects only `GET /api-key`; chat still hits real xAI. Canonical Grok chat redirect is `GROK_CLI_CHAT_PROXY_BASE_URL`. Opt-in: `ANTIPHON_REAL_CLI_STUB_TESTS=1` (distinct from `ANTIPHON_HEADED_TESTS` / `ANTIPHON_CODEX_HEADED_TESTS`); category `RealCliStubProxy`. Isolated `CLAUDE_CONFIG_DIR` must be seeded (`RealCliStubClaudeConfig.SeedOnboarding`) or interactive Claude parks on first-run dialogs. CARD-0167 adds the explicit B-agent Codex project-setting canary through `AgentControlService`; its operator run remains separate acceptance. A-tier `codex exec` and B-runner `RunnerLaunchRequest` cover the direct mechanism. Interactive Grok also `GET /billing`.

### Preserved Gotcha #67

- **Never delete a Codex rollout file by hand — `codex delete --force <uuid>` is the only delete; a hand-deleted file leaves a `threads` row that `codex doctor` reports as stale and the desktop/mobile sidebar still lists.**

### Preserved Gotcha #68

- **Headed and stub-proxy Codex tests must set `CODEX_HOME`; a launch that inherits the user's `~/.codex` writes into the user's Codex Desktop thread list.**

### Gotcha #76

- **Antiphon's `remoteControlEnabled` / `/remote-control` preamble do not control whether claude.ai lists a session** (CARD-0306): the CLI auto-connects unless `remoteControlAtStartup` is false. Antiphon forces that false on its own launches via `--settings <file>` at `BuildRuntimeLaunchSpecAsync`; a pool delegate with `remoteControlName: null` must not appear on claude.ai. `/remote-control` remains the opt-in for seats that set a name. Do not write `~/.claude/settings.json` and do not set `disableRemoteControl` (that refuses the opt-in). CARD-0292's menu Esc stays the backstop if a CLI upgrade ignores `--settings`.

### Gotcha #77

- **A routing pin can list more than one (kind, level).** CARD-0322 stores the list on the pin (`CandidatesJson`); the walker is CARD-0090's. A one-candidate Required pin is still 409 `model_disabled` on hold. Two or more candidates walk in order; exhausted is Blocked for a human. Write lists with `scripts/antiphon routing-pin set --candidates Kind/Level,...`. Do not append a guessed default.

### CARD-0144 — Remote Control cleanup follow-up

CARD-0144 remains the separate owner for Remote Control cleanup. CARD-0254 files no duplicate:
closing or resuming a terminal must identify and clean stale remote sessions without terminating a
live one.

<!-- CARD-0254 preserved source ends -->

Standing conversation selection and explicit Fresh are documented in
[session continuity](session-runtime-invariants.md#standing-conversation-continuity-card-0466).
Codex/OpenCode retain ordinary new-session behavior with `ResumeUnsupported` audit evidence;
explicit historical selection is refused for unsupported native-resume kinds. Changing an
existing Claude/Grok conversation to another kind requires explicit Fresh.
