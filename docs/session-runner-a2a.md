# SessionRunner A2A endpoint: Grok, Codex and Claude

The session runner can serve an [Agent2Agent](https://a2a-protocol.org) (A2A v1.0) endpoint that runs headless coding-agent
turns on its host: **Grok** (`grok -p`, the default), **Codex** (`codex exec`) and **Claude** (`claude -p`). A2A clients (Microsoft Agent Framework's
`A2AAgent`, the A2A SDK clients, the A2A inspector, a plain JSON-RPC call) drive them directly, with no AppHost, server or
phone-home. It is off by default (`SessionRunner:A2A:Enabled=false`); nothing else in the runner changes when it is on.

History: [2026-11-27 standalone A2A plan](superpowers/plans/2026-11-27-session-runner-standalone-a2a.md) (Codex only);
Grok was added on 2026-12-09 ("Can we get this runner working with grok on this machine?"), and Claude on 2026-12-22
(GitHub #369, so A2A clients can reach Opus 5.6). The Codex details (cancel, job object, access guard) are also in
[docker-stack.md](docker-stack.md#standalone-runner-with-an-a2a-endpoint).

## Protocol and agent choice

- JSON-RPC at `POST /a2a` (`Path`) and the agent card at `GET /.well-known/agent-card.json`, through the official .NET SDK
  (`A2A.AspNetCore`). The card lists one skill per agent (`grok`, `codex`, `claude`).
- **One endpoint, the agent chosen per context.** A message's metadata key `antiphon.agent` (`"grok"`, `"codex"` or
  `"claude"`) picks the
  agent of a new context; without it the context gets `DefaultAgent` (`grok`). The context then stays with that agent,
  because it holds that agent's session: later messages may repeat the name or leave it out, and naming the other agent is
  `rejected` (start a new context for it). An unknown name, or an agent not in `Agents`, is `rejected`. Message metadata is
  A2A's extension point for per-message parameters, so any client can set it; separate paths per agent were not used
  because the SDK maps one request handler and one card per endpoint.
- **One session per context.** Grok: the first turn runs `grok -p --session-id <uuid>`, a new session whose id the runner
  chooses; later turns run `--resume <uuid>`. A first turn that fails before Grok created the session (a sign-in or start
  error) leaves the next turn creating it again with the same id. Codex: `codex exec --json`, then
  `codex exec resume <thread>`. Claude: `claude -p --session-id <uuid>`, then `--resume <uuid>`, like Grok. Claude
  stores the session as soon as it starts (its `init` line), even when the turn then fails. When Claude's store
  disagrees with the context, the runner flips once: a resume of a session Claude never stored
  (`No conversation found`) starts it, and a new id Claude already holds (`is already in use`) is resumed.
- **Progress and result.** Grok's `--output-format streaming-json` lines map like Codex's events: assistant text between
  tool calls and each tool call (`ran: <command>`, `read: <path>`, `edited: <path>`, `searched: <query>`, `tool: <name>`,
  `failed: <tool>`) arrive as `working` status updates; the text after the last tool call is the `response` artifact, then
  `completed`. Thinking chunks are not reported. The artifact and the final update carry metadata `antiphon.agent`,
  `antiphon.grok.sessionId` (Codex: `antiphon.codex.threadId`) and `antiphon.grok.usage` (the `end` line's `usage`,
  `num_turns`, `total_cost_usd`, `total_cost_usd_ticks`, `modelUsage` and incompleteness flags, when Grok reports them;
  Codex: `antiphon.codex.usage`).
- **Claude progress and result.** `--output-format stream-json --verbose` maps the same way:
  - updates: assistant text blocks and tool calls (`ran:`, `read:`, `edited:`, `searched:`, `fetched:`, `tool: <name>`),
    `denied: <tool>` for a permission refusal, `failed: <tool>` for a tool error, `API retry <n>/<max>: <error>`;
  - the `result` line's text is the `response` artifact;
  - thinking blocks and subagent lines (a non-null `parent_tool_use_id`) are not reported;
  - metadata: `antiphon.claude.sessionId` and `antiphon.claude.usage` (the result's `usage`, `num_turns`,
    `total_cost_usd`, `modelUsage`, `duration_ms` and `duration_api_ms`; the cost is notional on a subscription).
- **Failures** are `failed` with the reason: Grok's `error` line, a stop reason other than `end_turn` (`Grok stopped the
  turn: max_turn_requests.`), a non-zero exit, no `end` line, or the timeout; the stderr tail is bounded to 1,000 characters
  for the caller (4 KB in the runner log). Claude: an error result (`Claude stopped the turn: Reached maximum number of
  turns (3).`, or its `errors`), a non-zero exit without a result, or the timeout.
- **Claude sign-in.** No probe runs first: `claude -p` without a credential fails at once (`Not logged in`). The
  runner answers that, and an `api_retry` with status 401 (killed at the first retry, not after Claude's ten), with
  "Claude Code is not signed in on this runner. Sign in as the runner's user (run `claude`, then /login), or give the
  runner a CLAUDE_CODE_OAUTH_TOKEN from `claude setup-token`, then send the message again." The turn never inherits
  `ANTHROPIC_API_KEY` or `ANTHROPIC_AUTH_TOKEN` (no API-key fallback, as `ClaudeAuthProbe`), and runs with
  `DISABLE_AUTOUPDATER=1`.
- **Grok sign-in.** Before each turn `GrokAuthProbe` checks the Grok home's `auth.json` unless a positive result is
  cached (five minutes). A missing or unreadable file fails the task before Grok starts. If all access has expired,
  Grok can still try to refresh when an expired credential has its own `refresh_token` property. If Grok reports
  `Not signed in` or `Token expired ... grok login`, the runner drops the cache and fails the task with
  "Grok is not signed in on this runner. Run `grok login` as the runner's user (or `grok login --device-auth`
  without a browser), then send the message again."
  Headless Grok would otherwise start its interactive sign-in and wait. See [Troubleshooting](#troubleshooting).
- **Cancel and timeout.** `CancelTask` kills the turn's process tree (a kill-on-close Windows Job Object, as for Codex);
  `TurnTimeoutMinutes` kills and fails it. A second turn in a busy context, or over `MaxConcurrentTurns` (shared by all
  agents), is `rejected`.
- **Metadata on a new context.** `antiphon.cwd`: working directory under `WorkspaceRoot`, no junction or symlink on the way
  (Grok also gets it as `--cwd`). `antiphon.grok.sessionId` / `antiphon.codex.threadId` / `antiphon.claude.sessionId`:
  continue an existing session, only with `AllowThreadAttach=true`.
- The prompt goes to Grok in a temporary file (`--prompt-file`, deleted after the turn) and to Codex and Claude on stdin,
  never on a command line.

## Access mapping for Grok

`Sandbox` is Codex's `sandbox_mode`. For Grok it maps to a permission mode and a `--sandbox` profile:

| `Sandbox` | Grok flags | Effect |
|---|---|---|
| `read-only` (default) | `--permission-mode dontAsk` | Read tools and Grok's built-in read-only shell commands run; edits and other commands are denied, never prompted. No kernel sandbox needed. |
| `workspace-write` | `--always-approve --sandbox workspace` | Every tool runs; Grok's kernel sandbox limits writes to the working directory, temp and the Grok home. Grok refuses to start where it cannot apply the profile. |
| `danger-full-access` | `--always-approve --permission-mode bypassPermissions --sandbox off` | No limits. Use this for real coding work on Windows, as for Codex. |

`GrokSandbox` overrides the profile (`off`, `workspace`, `read-only`, `strict` or a custom profile from `sandbox.toml`).
Grok's `deny` rules and hooks still apply under always-approve.

## Access mapping for Claude

For Claude, `Sandbox` maps to `--permission-mode`. The effects below were measured on Claude Code 2.1.354 in `-p` mode:

| `Sandbox` | Claude flag | Effect |
|---|---|---|
| `read-only` (default) | `--permission-mode dontAsk` | Read, Glob, Grep and Claude's built-in read-only commands (`echo`, `ls`) run. Write, Edit and other commands (`mkdir`) are refused (`denied: <tool>`), never prompted. |
| `workspace-write` | `--permission-mode acceptEdits` | File edits and file-system commands such as `mkdir` in the working directory run. A command that needs approval (`node -e ...`) is refused: `-p` has no one to ask. There is no kernel sandbox. |
| `danger-full-access` | `--permission-mode bypassPermissions` | Every tool runs. |

The runner user's Claude settings, hooks and MCP servers apply, as in an interactive session. Use `ClaudeConfigDir` to
give the A2A turns their own Claude home.

## Settings (`SessionRunner:A2A:`)

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Maps the endpoint and the card. |
| `WorkspaceRoot` | (required) | Default working directory and the root `antiphon.cwd` must stay under. |
| `Agents` | `grok,codex,claude` | The agents served, comma-separated. |
| `DefaultAgent` | `grok` | The agent of a new context whose first message names none. Must be in `Agents`. |
| `Sandbox` | `read-only` | `read-only`, `workspace-write` or `danger-full-access` (mappings above). |
| `GrokExecutable` | `grok` | Must resolve to a native `grok.exe` on Windows (`C:\Users\<you>\.grok\bin\grok.exe`). |
| `GrokModel` | (Grok default) | `--model`. |
| `GrokReasoningEffort` | (Grok default) | `--reasoning-effort`. |
| `GrokMaxTurns` | (Grok default) | `--max-turns` per task. |
| `GrokHome` | (inherited) | `GROK_HOME` for the turns and the sign-in check; unset uses `GROK_HOME` or `~/.grok`. |
| `GrokSandbox` | (from `Sandbox`) | Grok `--sandbox` profile override. |
| `Model` | (Codex default) | Codex `-m`. |
| `CodexExecutable` | `codex` | Must resolve to a native `codex.exe` on Windows, not the npm `.cmd` shim. |
| `CodexHome` | (inherited) | `CODEX_HOME` for Codex turns. |
| `ClaudeExecutable` | `claude` | Must resolve to a native `claude.exe` on Windows (`C:\Users\<you>\.local\bin\claude.exe`). |
| `ClaudeModel` | (Claude default) | `--model`: `opus` (Opus 5.6 on Claude Code 2.1.354+), `sonnet`, or a full model id. |
| `ClaudeEffort` | (Claude default) | `--effort`: `low`, `medium`, `high`, `xhigh` or `max`. Anything else fails validation, because the CLI ignores an unknown level without a warning. |
| `ClaudeMaxTurns` | (no limit) | `--max-turns` per task. |
| `ClaudeConfigDir` | (inherited) | `CLAUDE_CONFIG_DIR` for Claude turns: sign-in, settings and sessions. Unset uses `CLAUDE_CONFIG_DIR` or `~/.claude`. |
| `MaxConcurrentTurns` | `2` | Turns over this, across all agents, are `rejected`. |
| `TurnTimeoutMinutes` | `30` | The turn is killed and fails after this. |
| `MaxContexts` | `1000` | Idle contexts per agent beyond this are forgotten, least recently used first. |
| `AllowThreadAttach` | `false` | Allows `antiphon.grok.sessionId`, `antiphon.codex.threadId` and `antiphon.claude.sessionId` on a new context. |
| `BearerTokenFile` | (none) | Without it only direct loopback callers are served; with it every JSON-RPC call needs `Authorization: Bearer <token>`. |
| `Path`, `PublicUrl` | `/a2a`, first `--urls` | Route and the URL the card advertises. |

## Publish and run the standalone runner on the laptop

Publish one folder per commit under `C:\Antiphon\standalone\bin` (never `C:\Antiphon\runner`, the desktop
runner's tree) and point `current.txt` at it. Run from the worktree, under the heavy lock like any build:

```powershell
$sha = git rev-parse --short=10 HEAD
$out = "C:\Antiphon\standalone\bin\$sha"
dotnet publish src\Antiphon.SessionRunner\Antiphon.SessionRunner.csproj -c Release -o $out `
  -m:1 -nodeReuse:false -p:UseSharedCompilation=false
Set-Content C:\Antiphon\standalone\bin\current.txt $sha -NoNewline
```

Then start it from a normal terminal (an agent shell's Job Object would kill it), on a port other than the desktop
runner's 17204, with its own logs. Stop the old standalone runner first if it holds the port:

```powershell
$bin  = "C:\Antiphon\standalone\bin\$(Get-Content C:\Antiphon\standalone\bin\current.txt)"
$logs = 'C:\Antiphon\standalone\logs'
& "$bin\Antiphon.SessionRunner.exe" --urls http://localhost:17291 `
  --SessionRunner:SessionLogPath $logs --Serilog:LogPath $logs `
  --SessionRunner:Herdr:Enabled false --SessionRunner:CpuWatchdogEnabled false `
  --SessionRunner:HostStats:Enabled false `
  --SessionRunner:A2A:Enabled true --SessionRunner:A2A:WorkspaceRoot C:\src `
  --SessionRunner:A2A:Sandbox danger-full-access --SessionRunner:A2A:TurnTimeoutMinutes 60 `
  --SessionRunner:A2A:GrokExecutable C:\Users\lndco\.grok\bin\grok.exe
```

`grok login` must have been run once as the same Windows user, and Claude Code signed in (`claude`, then `/login`) for
the Claude agent; add `--SessionRunner:A2A:ClaudeModel opus` to pin Opus. The startup log line names the agents, the
default, the sandbox and the workspace.

Keep `HostStats:Enabled false` on this runner (measured 2026-12-22 on `0c4c4a78b7`). Private memory after four Claude
turns and 30 seconds idle:

- 114 MB with the defaults;
- 30 MB with host stats off;
- 24 MB with the three runtime variables below as well.

With host stats on, the runner writes a host-load sample every 5 seconds to `%LOCALAPPDATA%\antiphon\host-load`. This
is the desktop runner's default spool too. The runner keeps every unacknowledged sample in memory. Only the server's
phone-home acknowledges samples, and no server reads a standalone runner. So the runner holds the whole 24-hour cap:
about 17,000 samples, around 85 MB.

Set these in the runner's environment: `DOTNET_GCgen0size=0x200000`, `DOTNET_TieredPGO=0` and
`DOTNET_GCConserveMemory=7`. ReadyToRun and invariant globalization made no difference.

The process that starts the runner adds to the total:

- a hidden `pwsh` that tees the console costs about 47 MB;
- `cmd.exe` costs a few MB.

The console output is not needed: the runner's own `session-runner-<date>.log` gets the same lines.

## Example requests

First turn, Grok (the default), with a working directory; then a follow-up in the same context:

```powershell
$body = @{ jsonrpc = '2.0'; id = '1'; method = 'SendMessage'; params = @{ message = @{
    role = 'ROLE_USER'; messageId = [guid]::NewGuid().ToString('N')
    parts = @(@{ text = 'Summarise the README in two lines.' })
    metadata = @{ 'antiphon.agent' = 'grok'; 'antiphon.cwd' = 'my-repo' } } } } | ConvertTo-Json -Depth 10
$task = (Invoke-RestMethod http://localhost:17291/a2a -Method Post -ContentType application/json -Body $body).result.task
$task.status.state                      # TASK_STATE_COMPLETED
$task.artifacts[0].parts[0].text        # the answer
$task.artifacts[0].metadata.'antiphon.grok.sessionId'

$next = @{ jsonrpc = '2.0'; id = '2'; method = 'SendMessage'; params = @{ message = @{
    role = 'ROLE_USER'; messageId = [guid]::NewGuid().ToString('N'); contextId = $task.contextId
    parts = @(@{ text = 'Now list its sections.' }) } } } | ConvertTo-Json -Depth 10
(Invoke-RestMethod http://localhost:17291/a2a -Method Post -ContentType application/json -Body $next).result.task.artifacts[0].parts[0].text
```

The same request as raw JSON-RPC (Codex or Claude instead: `"antiphon.agent": "codex"` or `"claude"`):

```json
{"jsonrpc":"2.0","id":"1","method":"SendMessage","params":{"message":{
  "role":"ROLE_USER","messageId":"9f1c...","parts":[{"text":"Summarise the README in two lines."}],
  "metadata":{"antiphon.agent":"grok","antiphon.cwd":"my-repo"}}}}
```

`SendStreamingMessage` streams the same task as server-sent events (`working` updates, the `response` artifact, the final
state); `GetTask`, `ListTasks` and `CancelTask` take the task or context id. A Microsoft Agent Framework client:

```csharp
var agent = new A2AClient(new Uri("http://localhost:17291/a2a"), http).AsAIAgent();
var session = await agent.CreateSessionAsync();   // one A2A context = one Grok session
Console.WriteLine((await agent.RunAsync("Summarise the README in two lines.", session)).Text);
```

## Limits

- Contexts and tasks live in memory; a restarted runner forgets them. A client can rebind a context to its Grok session with
  `antiphon.grok.sessionId` when `AllowThreadAttach` is on.
- Grok's streaming-json shapes come from grok 1.0.67's built-in headless documentation; the tests use a fake grok process,
  and no live Grok turn was run when this was built.
- Grok and Claude sessions are stored per working directory, so a context keeps its `antiphon.cwd` for life.
- Claude's stream-json shapes were captured from Claude Code 2.1.354 against a local fake Messages API (2026-12-22), and a
  one-off end-to-end run drove the real `claude.exe` through the production launcher. The tests use a fake claude process.

## Troubleshooting

The task fails at once with the `grok login` message and grok never starts when the probe says signed out. grok 1.0.67
(`grok --help`, `grok help`, `grok agent --help`, `grok login --help`) has no `auth`, `whoami` or `status` subcommand, and
`grok login` itself starts a sign-in, so the probe does not run it. It looks for `auth.json` under
`SessionRunner:A2A:GrokHome`, then `GROK_HOME`, then `~/.grok`, using the first configured home.
It checks `expires_at` or `expiresAt` (ISO-8601, including the nine-digit fraction Grok writes) and the exact
property name `refresh_token` in the same object. It skips the marker's value and never logs or returns store contents.

| What the file shows | Probe | What the turn does |
|---|---|---|
| No `auth.json` | signed out | Fails before Grok starts |
| Read failure, oversized file or invalid JSON | signed out (`unreadable`) | Fails before Grok starts. Check file access and integrity before retrying |
| Any future expiry | signed in | Runs Grok |
| An expired credential with its own `refresh_token` property | signed in | Grok can attempt a refresh |
| Valid JSON with no expiry or an unparseable expiry | signed in (presence) | Runs Grok |
| All expiries parsed and at or before now, none with its own refresh marker | signed out (`expired`) | Fails before Grok starts |
| Home unconfigured | cannot tell | Runs Grok |

A signed-in answer is not re-read for five minutes, so a logout in that window is still treated as signed in. When a turn
then fails because grok said `Not signed in`, `Not logged in`, `No cached credentials` or `grok login`, the runner drops
the cache and answers with the same message. The next turn reads the file again. A stale refresh marker left in
place can allow another attempt even if Grok requires a new sign-in.

To sign in again, as the same Windows user and with the same `GROK_HOME` the runner uses: `grok login`, or
`grok login --device-code` where there is no browser (`--device-code` is the alias of `--device-auth`). Then send the
message again. Do not copy `auth.json` from another machine.
