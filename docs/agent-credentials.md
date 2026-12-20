# Agent credentials and the launch environment

Every agent session is a child process. Credentials arrive as **environment variables on that
process**; Codex endpoint routing also uses generated launch arguments. This document is the reference for
where those values come from, which layer wins when two disagree, and where a secret is allowed to
live.

Which *variables* a given agent kind needs — `ANTHROPIC_API_KEY`, `GROK_CLI_CHAT_PROXY_BASE_URL`,
`OPENAI_API_KEY` and the rest — is [agent-kinds.md](agent-kinds.md). This document is the
machinery underneath.

## Source of truth

| Fact | Owner |
|---|---|
| Merge order and kind defaults | `server/Application/Services/AgentTuiLaunchResolver.cs` |
| `{{key:NAME}}` syntax, where it is legal, the tripwire | `server/Application/Services/ApiKeyPlaceholder.cs` |
| Key lookup, scoping, failure messages | `server/Application/Services/ApiKeyEnvResolver.cs` |
| Provider endpoint selection and projection | `server/Application/Services/ProviderEndpointLayers.cs`, `ProviderEndpointProjection.cs` |
| Env name/value validation and the `ANTIPHON_*` refusal | `server/Application/Services/AgentLaunchEnv.cs` |
| Key-ring location and protection modes | `server/Application/Settings/AgentTuiSettings.cs` |

## 1. Four credential stores and an endpoint reference

They are not interchangeable. Pick by what the credential is *for*.

| Store | What it holds | Reached as | Use when |
|---|---|---|---|
| **Wrapper-managed auth** | nothing in Antiphon — `claude.exe` / `grok.exe` is already logged in as the Windows user, or a wrapper script owns the keys | n/a | **the default, and the right answer for normal operation** |
| **API keys** (`ApiKey` entity, `/api/api-keys`) | a named, Data-Protection-encrypted value, global or per project | `{{key:NAME}}` inside any env **value** | a secret several agents reference, under whatever variable name each one needs |
| **Profile managed secrets** (`AgentTuiSecret`, `/api/agent-tui/profiles/{id}/secrets/{name}`) | a Data-Protection-encrypted value whose **name *is* the environment variable name** | exported directly on any session launched from that profile | a credential that authenticates the runner program under one profile |
| **Provider endpoint setting** (`Project.ProviderEndpointsJson`, agent `ProviderEndpointMode` / `ProviderEndpointJson`) | URL and API key **name** only; no credential value or second secret store | projects kind-specific env and Codex arguments; the existing `ApiKey` store resolves the key reference last | a project-wide ClaudeCode, Grok or Codex proxy, or one agent's override |
| **LLM providers** (`LlmProvider`, `/api/settings/providers`) | the key for **Antiphon's own** model calls (drafting, the check interpreter, summarisation) — *not* agent sessions | server-side only, never returned to the frontend | configuring the server's own LLM access |

The last row is the one people conflate. `Llm:Providers:anthropic:ApiKey` has nothing to do with an
agent session: an empty provider key does not block a TUI agent from launching. See
[bootstrap.md](bootstrap.md) for how those are seeded (`dotnet user-secrets --id antiphon-server`,
or the Settings UI).

`ApiKey` and `AgentTuiSecret` coexist deliberately. A profile secret says *"this profile
authenticates with `ANTHROPIC_API_KEY=<this>`"*; an API key says *"the value called
`anthropic-default` is `<this>`, and anyone may reference it"*.

The generated orchestrator instructions file is not one of these stores and is not a credential.
The renderer refuses output that contains `{{key:` or a secret environment or header name, and it
never reads these stores or launch-environment JSON. See
[Generated orchestrator instructions (CARD-0822)](agent-instruction-file-contract.md#generated-orchestrator-instructions-card-0822).

Grok's OAuth session lives in `GROK_HOME/auth.json` (default `~/.grok/auth.json`). That file is
Grok's, never copied into Antiphon, never written by a launch, and never a secret Antiphon
stores. When it is missing, registry-path pool Grok fails fast (CARD-0324) rather than typing
into the sign-in screen. `auth.json.lock` is a permanent artefact of the last refresh and is
not evidence the store is present.

Putting `XAI_API_KEY` (or the gkp-style `GROK_CODE_XAI_API_KEY` + proxy) on
`Agents:Definitions:grok:Env` would make a cleared OAuth store degrade to API-key auth
instead of the sign-in screen. That is real resilience — and it moves pool spend from the
SuperGrok subscription onto console.x.ai metered billing without anyone choosing that. It is
an opt-in, not the default. The standing `gkp` profile already authenticates that way on
purpose; the registry `grok` definition does not.

## 2. Merge order

A fresh specialist process receives an attributable Worker task credential, including
when its Check, Distill or Diagnose task initially has no token hash. The common launch
boundary persists the matching hash before passing `ANTIPHON_TASK_TOKEN` in the launch
environment; a failed hash save prevents launch. Authentication binds it to that task
and its fresh session and grants no delegation permission. Attaching to or reusing a
live session does not rotate credentials. This ordering does not guarantee cleanup of
an already committed claim or Starting session after a save failure (CARD-1301).

`AgentTuiLaunchResolver` builds one dictionary, in this order. **Later wins.**

| # | Layer | Where it is set |
|---|---|---|
| 1 | Profile revision non-secret env | TUI profile revision |
| 2 | Profile managed secrets | `PUT /api/agent-tui/profiles/{id}/secrets/{name}` |
| 3 | Project default env | `Project.DefaultLaunchEnvJson` |
| 3b | Project provider endpoint | `Project.ProviderEndpointsJson`, selected by resolved kind in `Inherit` mode |
| 4 | Inherited caller env | task `InheritedLaunchEnvJson` (CARD-0260: snapshot of the caller's LLM-routing names at create) |
| 5 | **The agent's own launch env** | `Agent.LaunchEnvJson` (agent PATCH `launchEnv`) |
| 5b | Agent provider endpoint | `Agent.ProviderEndpointJson` in `Endpoint` mode; replaces the project endpoint selection |
| 6 | Launch-time override | task `envOverride` / `scripts/antiphon delegate create --env-override` |
| 7 | `ExtraEnv` — Antiphon's `ANTIPHON_*` orchestration identity | code |

The reasoning, which is worth keeping in mind when you are tempted to reorder it: the agent's own
field outranks inherited env and the profile because it is the more specific thing somebody wrote
about *this agent*; inherited env outranks the project default because the caller's actual routing
is more specific than the blanket; a project default outranks the shared profile because it is a
credential/endpoint fact about this project's agents; none of them outrank `ExtraEnv`, which
carries Antiphon's own identity plumbing. An explicit `--env-override` still wins over inherited.

These ranks apply to both managed-profile and legacy registry launches. `Inherit` selects the
project's endpoint for the resolved kind; `Endpoint` selects only the agent's own endpoint, so a
project's credential cannot follow a URL-only agent override to another host. `Direct` suppresses
the typed endpoint entirely. It removes no generic env entries: a URL/key in a profile, inherited
env or `launchEnv` still applies. Codex's five generated `-c` pairs follow `ExtraArgs` and count
against the existing command-line budget; an environment override cannot replace their base URL.

`scripts/antiphon delegate` also snapshots its live `X_LLM_PROJECT` and `X_LLM_KEY` process variables into the
inherited layer by default; this is the one caller environment the server cannot reconstruct from
stored agent/task layers. `--env-override` wins name-by-name, and `--no-inherit-env` opts out of that
client-side snapshot without disabling the server-side fallback.

**Then** three things happen, in this order:

1. **Profile argv whole-token `$env:NAME` / `${env:NAME}` is expanded** against that merged
   dictionary (CARD-0345). ExtraArgs are not expanded — the caller already resolved those.
   Unknown names stay literal; a present empty value becomes an empty string. Kind defaults do
   not feed this pass.
2. **Kind defaults are applied** (`ApplyClaudeEnvironmentDefaults`, `ApplyGrokEnvironmentDefaults`)
   — but only for keys nobody has set. See [agent-kinds.md](agent-kinds.md) §4/§5 for the values.
3. **`{{key:NAME}}` placeholders are resolved** over the fully-merged result. This is deliberately
   last, so a placeholder works identically whichever layer contributed the value.

## 3. `{{key:NAME}}` — API key placeholders

```
ANTHROPIC_API_KEY = {{key:anthropic-default}}
```

**Legal in environment VALUES only.** Not in variable names, not in launch arguments, not in
`--append-system-prompt` text, not in a brief. Arguments are visible to any process lister and are
quoted into failure reasons and argv-integrity tests; system-prompt text additionally lands in
transcripts. A secret in either is a secret published.

That rule is **enforced, not documented**: `ApiKeyPlaceholder.EnsureAbsent` refuses a launch whose
arguments still carry the marker, rather than silently stripping it — silently stripping would
launch an agent whose instructions lost a line nobody was told about.

**Detection is looser than resolution, on purpose.** The resolver replaces well-formed tokens; the
tripwire refuses anything still carrying the six characters `{{key:`. A malformed name such as
`{{key:has space}}` matches the marker but not the token, so a strict-only tripwire would export it
to the child as literal text. Loud beats literal. The documented cost: a value that genuinely
contains those six characters fails its launch by name, and there is no escape syntax.

**Names.** `[A-Za-z0-9_.-]+`, at most 128 characters, compared **Ordinal** (case-sensitive). The
stored-name charset and the placeholder charset are the same class by construction — a key that
cannot be spelled in a placeholder is a key nothing can ever reference.

**Scope.** A key is global (`ProjectId` null) or belongs to one project. `{{key:NAME}}` looks
in the project first, then falls back to the global key. `{{key:global:NAME}}` looks only in
global scope, including when a project has a key of the same name. Both forms can appear in the
same value. The project is resolved from the agent's `BoardId → Board.ProjectId` — the mapping an
operator actually set. Deriving a project from a working directory was rejected as unreliable
(worktrees are sibling directories, and a prefix match would silently mis-scope a secret). An
unscoped pool delegate resolves **global keys only**.

**Failures.** Every arm names the key and the scopes searched, and none of them carries a value.
The resolver logs key *names* only — never a value, never a substituted environment value.

**Endpoints.**

```
GET    /api/api-keys                              # every key, both scopes
GET    /api/api-keys/global
PUT    /api/api-keys/{name}                       # create or replace a global key
DELETE /api/api-keys/{id}
GET    /api/projects/{projectId}/api-keys
PUT    /api/projects/{projectId}/api-keys/{name}
```

Values are **write-only** — nothing reads a key back out over HTTP.

### Legacy TUI secret conversion

After database seeding, each server startup converts eligible managed-environment profiles,
including when `AgentTui:ImportProfilesOnStartup` is false. Each legacy secret becomes a
global API key named `tui-migrated-<legacy-secret-id>` with the UUID in compact form.
The successor profile revision keeps the stored environment variable spelling and uses a
global-qualified reference. Explicit later environment overrides still apply.

The conversion commits each profile in one transaction. A refusal preserves its active
revision and secrets and logs the profile ID and a fixed reason code. Repair the indicated
legacy data before the next startup. If the profile expands the credential into a whole
command-line argument, move the credential into the child environment before retrying.

`/metrics/agent-tui` reports `antiphon_agent_tui_secret_conversion_pending_profiles`.
Each scrape counts a profile once when its active revision is managed-environment or it
has a stored legacy secret row. A zero sample covers the current database state.
For a profile converted before global-qualified references were introduced, use a trusted
pre-conversion backup and confirm the intended credential with the operator before changing
its reference. See the [activation and rollback procedure](release-gates.md#activating-legacy-tui-secret-conversion).

### Provider endpoint operations (CARD-0167)

The **LLM endpoint** groups in project settings and agent settings take a base URL and an API key
name, never a key value. The project map supports `ClaudeCode`, `Grok` and `Codex`; Codex requires
a name, while Claude/Grok may use a key-injecting proxy with no name. API shape:

```json
{"providerEndpoints":{"Codex":{"baseUrl":"http://127.0.0.1:8088","apiKeyName":"proxy-codex"}}}
```

This shows the endpoint member of a project update, not a complete request or running endpoint.
Project updates use `PUT /api/projects/{id}` and must preserve the other required project fields
from a fresh read (including name, repository URL and integration/notification flags). Agent PATCH
also retains its required name, working directory and assignment fields; the UI supplies these.
Only an operator provisions a
real credential through the approved vault/write-only key-store flow; never paste a value into a
brief, terminal command, launch argument, log or report. Never inspect `auth.json` or an operator's
Codex home to obtain a credential. The setting does not change OAuth/subscription stores.

| Operation | Procedure |
|---|---|
| Set | Provision the named key with `PUT /api/api-keys/{name}` or `PUT /api/projects/{projectId}/api-keys/{name}` through the approved secret flow. PUT `/api/projects/{id}` with `providerEndpoints` (the complete replacement map), or use project settings. For one agent PATCH `/api/agents/{id}` with `providerEndpointMode: Endpoint` and `providerEndpoint: { baseUrl, apiKeyName }`. |
| Rotate | Rotation changes the key store under the same name. The next fresh launch resolves the new value. A running or warm process retains its old value until replaced; rotation alone does not invalidate its routing stamp. |
| Clear | PUT the project with `providerEndpoints: {}` to clear all entries (remove just one kind by sending the remaining map). PATCH the agent with `providerEndpointMode: Inherit` and `providerEndpoint: null` to clear its own endpoint; it then inherits the project again. Use `Direct` to suppress that inheritance. Neither operation removes generic env. |
| Inspect | GET the project/agent for URL, mode and name; GET `/api/agent-tui/runner-types` for `providerEndpoint` descriptors. Key-list routes return metadata, never values. Resolver diagnostics name the host and key name, never a full URL path or resolved value. |

Omitted/null project maps leave the map unchanged. Omitted/null agent fields together also leave
the setting unchanged; an explicit mode change clears an own endpoint when entering Inherit/Direct.
Keys remain case-sensitive and project-scoped keys win over a global key of the same name.
Saving an unknown name succeeds with a `warnings` entry; launch then refuses `api_key_not_found`
until the key exists. Deleting a referenced key is not a clear operation.

URLs must be absolute HTTP(S), at most 2,000 characters, without userinfo, query, fragment,
whitespace, control characters, quotes, backslashes or invalid ports. CARD-1827: path-embedded userinfo is accepted path text. A path may contain `@`, including `https://proxy/https%3A//u:pw@real/v1`, `https://proxy/https%3A%2F%2Fu:pw@h`, `https://proxy/http%3a/u:pw@h`, `https://proxy/socks5://u:pw@real:1080` and `https://proxy/redis://u:pw@h`. Neither the client nor the server reads that text as userinfo. Trailing slashes normalize;
loopback is allowed. Neither field accepts a `{{key:` marker. Save-time failures are 422;
unsupported kinds use `provider_endpoint_unsupported_kind`, and missing Codex names use
`provider_endpoint_key_required`. No save/launch reachability probe runs: the CLI reports a
connection/wire failure on use. Runner-bound Claude/Codex credential projections still refuse
with `phone_home_env_refused`; choosing this setting does not authorize metered runner credentials.
Warm-pool routing checks compare the process's launch-time projection stamp to the current map;
setting, changing or clearing routing does not retrofit a live process.

See [agent-kinds.md §7](agent-kinds.md#7-pointing-a-cli-at-a-different-api-endpoint) for the exact
projection table and the operator-owned canary procedure.

## 4. Validation limits

`AgentLaunchEnv.Validate` (agent `launchEnv`, project default, task override):

| Rule | Limit |
|---|---|
| Entries | 64 |
| Name length | 200 |
| Value length | 4 000 (same ceiling the key store enforces, at write time *and* after decrypt) |
| Name may not contain | `=`, `\0`, a `{{key:` marker, or a duplicate of another name |
| Value may not contain | a **malformed** placeholder — the 422 names the variable and restates the form |

`AgentLaunchEnv.ValidateOverride` adds one rule for the **newer** surfaces (task `envOverride`,
project default): **any name starting `ANTIPHON_` is refused 422 by name.** Reject, never strip — a
stripped key is a silent no-op the operator discovers only when the launch behaves as if they typed
nothing. This is deliberately *not* retrofitted onto the agent PATCH `launchEnv` surface, because
refusing there now could 422 an already-stored config on its next unrelated save.

A non-empty per-task override also **excludes that task from warm-pool reuse** — reuse launches no
process, so the overlay could never apply — and combining it with `--on-agent` is refused 422 for the
same reason.

```sh
scripts/antiphon delegate create --role Code --goal '...' \
  --env-override 'ANTHROPIC_BASE_URL=http://proxy:8080,ANTHROPIC_API_KEY={{key:proxy-key}}'
```

## 5. Key custody

Both encrypted stores use ASP.NET Data Protection. Ciphertext is in the database; **the keys are
not.**

| Platform | Default key ring |
|---|---|
| Windows | `%LOCALAPPDATA%\Antiphon\DataProtection-Keys` |
| Linux / macOS | `$XDG_DATA_HOME/antiphon/data-protection-keys`, else `~/.local/share/antiphon/data-protection-keys` |

- Override with `DataProtection:KeyRingPath`. **Absolute paths only** — a relative value is refused at
  startup.
- Production-like installs should protect the ring with an installation X.509 certificate
  (`DataProtection:KeyProtection`, modes under `Mode` / `CertificatePath` / `CertificateThumbprint` / …).
- **Back the key ring up *with* the database.** Losing it makes every managed ciphertext
  unrecoverable. The recovery is to replace the secrets, never to bypass encryption.
- Protection is per-row and keyed on the row's `Id`, never its `Name`, so renaming a key does not
  orphan its ciphertext.
- Wrapper-managed profiles still launch when the ring is missing. That is the fallback worth
  keeping.

### Key ring settings (renamed 2026-12-01)

This is the app-wide key ring, so its settings live in the `DataProtection` section. Until 2026-12-01
they were under `AgentTui`, because agent TUI profile secrets used the ring first.

| Setting | Environment variable | Deprecated alias, read until the next major |
|---|---|---|
| `DataProtection:KeyRingPath` | `DataProtection__KeyRingPath` | `AgentTui:KeyRingPath` (`AgentTui__KeyRingPath`) |
| `DataProtection:KeyProtection:Mode` | `DataProtection__KeyProtection__Mode` | `AgentTui:KeyProtection:Mode` |
| `DataProtection:KeyProtection:CertificatePath` | `DataProtection__KeyProtection__CertificatePath` | `AgentTui:KeyProtection:CertificatePath` |
| `DataProtection:KeyProtection:CertificatePrivateKeyPath` | `DataProtection__KeyProtection__CertificatePrivateKeyPath` | `AgentTui:KeyProtection:CertificatePrivateKeyPath` |
| `DataProtection:KeyProtection:CertificateThumbprint` | `DataProtection__KeyProtection__CertificateThumbprint` | `AgentTui:KeyProtection:CertificateThumbprint` |
| `DataProtection:KeyProtection:CertificateStoreName` | `DataProtection__KeyProtection__CertificateStoreName` | `AgentTui:KeyProtection:CertificateStoreName` |
| `DataProtection:KeyProtection:CertificateStoreLocation` | `DataProtection__KeyProtection__CertificateStoreLocation` | `AgentTui:KeyProtection:CertificateStoreLocation` |

- **Nothing has to change on a deployed machine.** The repo's own config (`appsettings.json`, the compose
  files) uses the new keys. A machine's own `.env`, env file or `appsettings.*.json` that still sets an
  `AgentTui` key keeps working: the old keys merge into the new ones, one setting at a time.
- The new key wins when it is set. When only the old key is set, its value is used and startup logs one
  warning per key, naming the old key and the new one to switch to. Empty means not set.
- When both are set to the **same** value, nothing is logged. When they are set to **different** values,
  the server does not guess: the key ring is not ready and the reason names both keys. A wrong guess would
  make every stored secret unreadable. Remove the `AgentTui` key to fix it.
- The default folder and the DataProtection application name (`Antiphon.AgentTui`) did not change.
  The application name is part of every ciphertext's purpose, so changing it would orphan every stored
  API key and profile secret. Existing keys are read from where they already are.
- The other `AgentTui` settings (`ProbeTimeoutSeconds`, `MaxProbeOutputBytes`, `ImportProfilesOnStartup`)
  stay in `AgentTui`.
- The aliases are removed in the next major ([release gates](release-gates.md#removed-in-the-next-major)).

### Key ring in containers (GitHub #84)

The server creates a key only when the ring folder is owner-only and outside the content root,
and the keys can be protected at rest: DPAPI on Windows, or an X.509 certificate anywhere. Without
key protection there is no key, because an unencrypted key next to the database would defeat the
encryption. In a Linux container with no certificate, the ring stays empty.

At startup an unready ring logs one message:
`Data protection key ring <path> is not ready (<reason>), so no key is created.` It says that
stored API keys and agent TUI managed secrets cannot be saved or read, and what happens to review
sign-in. The message is a warning, or an error when review sign-in is on and has no key ring of its
own. The framework's own `KeyRingFailedToLoadOnStartup` stack trace is dropped in that case,
because it says the same thing.

To give a container a ring that works and survives restarts:
1. Put `DataProtection:KeyRingPath` on a persistent volume, for example `/state/keyring`. An `emptyDir`
   or other ephemeral volume loses every key on restart. Everything protected before the restart
   then can't be read.
2. Mount an installation certificate and its private key read-only, for example from a Kubernetes
   Secret. Set `DataProtection:KeyProtection:Mode` to `X509Certificate`, and set
   `DataProtection:KeyProtection:CertificatePath` and `CertificatePrivateKeyPath` to the mounted files.
   They must be outside the key ring and the content root. The first start then creates the first
   key, protected with that certificate.
3. Review sign-in can instead keep its own ring in `Review:Auth:KeyRingPath`, which needs only a
   writable folder that survives restarts. A review-only server that stores no API keys needs
   nothing else. See the review engine's getting-started guide.

The server2 production deployment does all three. See
[Production server on the server2 host](docker-stack.md#production-server-on-the-server2-host-card-1744).

### Nightly watchdog (CARD-0545)

The independent nightly watchdog's credentials never enter Antiphon's stores. The operator places the Windmill
token (labelled, scoped, expiring), the Telegram bot token, the authorized destination chat id and the reader
`api_id`/`api_hash` in `<remoteRoot>/env` on the watchdog host (mode 0600), and creates the reader session with the
interactive `--reader-login`. The deploy profile that names the host is untracked. The ledger, snapshot and
qualification artifact record the destination only as `sha256(chatId)[..16]`. Names and locations only:
[nightly-watchdog.md § Custody](nightly-watchdog.md#custody).

### Operator token (CARD-0653, CARD-0658)

`POST /api/session-runners/{runnerId}/slots/.../release` and `.../release-orphans` require the header
`X-Antiphon-Operator-Token`. The value is 32 random bytes (hex) in an owner-only file the server creates
at startup or on first use: `%LOCALAPPDATA%\Antiphon\operator-token` on Windows (protected ACL, one allow
rule for the server's own account, same pattern as the key ring), else `$XDG_DATA_HOME/antiphon/operator-token`
(mode 0600). Override with an absolute local `Operator:TokenPath`. Windows requires a fixed drive and checks the opened file's resolved volume. macOS checks owner, mode, link count and the absence of extended ACLs on the opened file. The earlier `PhoneHomeRunner:OperatorTokenPath` remains its alias when unset (CARD-0676). First-use creation uses a no-overwrite rename, so concurrent callers get the same token and the published file has one link. The server and capability CLI read at most 4 KiB from a verified, owner-private regular file. The `runner-slots` command (`scripts\antiphon.cmd runner-slots`) reads it
(`ANTIPHON_OPERATOR_TOKEN_FILE` overrides the path) and never prints it; the server compares it in constant
time and never logs it. Rotate by deleting the file and restarting the server. A loopback client address is not
a credential: the public vhost reaches Kestrel through Caddy and Vite as loopback, and `X-Forwarded-*` is
neither trusted nor required.

After the CARD-1744 control-plane move, the desktop copy of that file holds the Linux server's token.
The server creates the 32-byte hex value at `Operator:TokenPath` on first start; the production path is
`/state/operator-token`. The operator copies it over SSH without display into
`%LOCALAPPDATA%\Antiphon\operator-token`, or into the path named by `ANTIPHON_OPERATOR_TOKEN_FILE`.
`scripts/antiphon deploy-server2` reads that copy for every phase except `check-census` and never prints it.
The operator owns the copy. Names and locations only.

The same token guards the Hangfire dashboard (CARD-0658). `/hangfire` admits a request carrying the header, or a
live dashboard session cookie, and nothing else; there is no address check. The browser path is
`scripts\antiphon.cmd hangfire-dashboard`: it sends the header to `POST /api/operator/dashboard-sessions`, which answers a
one-time login link (`/api/operator/dashboard-login?nonce=...`, single use, two minutes), and opens that link in
the default browser. Redeeming it sets `antiphon-operator-dashboard` (`HttpOnly`, `SameSite=Strict`,
`Path=/hangfire`, `Max-Age` 12 hours, `Secure` over HTTPS, including HTTPS terminated by the local proxy: `X-Forwarded-Proto: https` from a loopback peer, CARD-0676) and redirects to `/hangfire`. The server keeps only
SHA-256 hashes of nonces and session ids, in memory; a restart ends every dashboard session. The script prints
neither the token nor the link.

Runner defaults (`/api/runner-defaults`) store a runner id, a reason, and a revision. They do not
store provider secrets, executable paths, or phone-home shared secrets. `Delegation:DefaultRunnerId`
is an import input only: after revision 1 exists, placement does not read it again.

### BYOA keys (GitHub #113)

Personal BYOA keys let an agent on a person's own machine call Antiphon as that person
(`X-Antiphon-Api-Key`). They are inbound credentials, not launch environment: no Antiphon-launched agent
receives one. The server stores only each key's SHA-256 and an eight-character prefix (`ByoaKeys`), returns
the key once from `POST /api/byoa/keys`, compares hashes in constant time, and never logs the key or its
hash (logs carry the key id, name and owner). The person keeps the key in `ANTIPHON_API_KEY` on their own
machine; the copied prompt names that variable and contains no key unless a short-lived one is asked for.
A key can never reach the routes that make keys or hold secrets. Owner:
[docs/features/014-byoa/reference.md](features/014-byoa/reference.md).

### Runner absence-evidence key (CARD-1153)

Direct HTTP absence evidence requires its dedicated key-file configuration and signed request/response; missing authentication disables only absence certification. Phone-home uses its authenticated owning connection.
Pinned by `RunnerAbsenceEvidenceContractTests.C1153_Http_authentication_covers_request_and_response`,
`RunnerAbsenceEvidencePhoneHomeTests.C1153_Authenticated_operation_preserves_binding`,
`SessionRunnerAbsenceEvidenceClientTests.C1153_Rejects_noncertificate_wire_shapes` and
`SessionRunnerAbsenceEvidenceClientTests.C1153_Freshness_and_cancellation_are_bounded`.

- The setting is `SessionRunner:AbsenceEvidence:KeyPath`, on the server and on each direct-HTTP runner.
  Both name a file with the same content: base64 of at least 32 random bytes. The operator keeps
  it outside the repository under the same custody as the operator token.
- Requests and responses are HMAC-SHA256 signed, and a runner without a usable key does not
  advertise `sessionAbsenceEvidenceV1` over HTTP. `RunnerAbsenceEvidenceContractTests.C1153_Http_authentication_covers_request_and_response`
  pins both and checks that no key bytes or key path appear in a response or a captured log line.
- Provisioning or rotating the live key is an operator step. No delegate or stage creates, prints
  or rotates it.

### server2 runner credentials (CARD-0604)

Runner credentials never enter Antiphon's stores, the image or any evidence directory.
The generated deploy key and phone-home secret stay on server2; the GitHub token is streamed
from the vault by the operator's refresh script. Names and locations only:

| Secret | Where it is generated | Where it lives | How the runner sees it |
|---|---|---|---|
| Repo-scoped GitHub deploy key (ed25519, write, `michal-ciechan/Antiphon` only, titled `antiphon-server2-runner`) | `deploy-parent` on server2, with `ssh-keygen`; the private half is never copied | `/home/mc/antiphon-server2/secrets/deploy_key`, 0600, owner `mc` | Compose file secret at `/run/secrets/antiphon-deploy-key`; `dind-entrypoint.sh` installs it at `/run/antiphon/deploy-key`, 0400 uid 1654, on a **tmpfs** |
| Phone-home shared secret | `deploy-parent` on server2, `openssl rand -hex 32` | `/home/mc/antiphon-server2/secrets/phone-home`, 0600, owner `mc` | Compose file secret at `/run/secrets/phone-home`; `dind-entrypoint.sh` installs it at `/run/antiphon/phone-home`, 0400 uid 1654, on the same **tmpfs**, and points `PhoneHome__SecretPath` there |
| Grok OAuth session for the runner's agent | the operator runs `grok login` **once** inside the running container (CARD-0604 D-16) | `GROK_HOME/auth.json` on the `runner-state` volume, so it survives `compose stop`/`up` and container replacement | read by the Grok sessions the runner launches; never copied to the desktop, never printed |
| GitHub classic PAT (CARD-0817), token name `antiphon-all (desktop gh + server2/server2-temp) 2026-10-05` | Existing vault item **GitHub PAT - server2 push**, id `97819ca3-710f-43f8-99ce-b4da013e32c1`, password field; scopes `repo`, `workflow`, `write:packages`, `read:org`, `gist` (including `repo:status`, `repo_deployment`, `public_repo`, `repo:invite`, `security_events`, `read:packages`). Expires **2027-10-05**; Todoist reminder **2027-09-14**. Rotate with ClaudeBot skill `github-push-token`, then run `scripts\antiphon.cmd refresh-server2-github-token` | `/home/mc/antiphon-server2/secrets/github-token/token`, owner `1654:1654`, mode **0400**; parent directory **0700**, same owner. The refresh command streams the vault value over SSH stdin into an atomic replacement; no desktop credential file | `RUNNER_GITHUB_TOKEN_DIR` binds the directory read-only at `/run/antiphon/github-token:ro` in both runners. `/usr/local/bin/antiphon-github-credential` reads `token` only when git requests an admitted HTTPS credential; never an environment value, URL or argv |

The `runner-state` volume also carries the verification custody store at
`/state/session-runner/verification-custody` (CARD-0604 D-17). It is outside every verification
snapshot by construction, which is what lets a receipt survive the removal of the snapshot it is
about. It holds no secret -- bindings, intents, host identities and receipts only.

The public half of the deploy key is exported with the run's evidence and registered on GitHub from
the desktop bridge. The phone-home value is entered into the production server's user-secrets by the
operator, as the same `SharedSecret` on both `PhoneHomeRunner:Runners:server2` and
`PhoneHomeRunner:Runners:server2-temp` (CARD-0727 D-2). The temp runner mounts this same
`secrets/phone-home` file; a second secret would be a second custody file for one host and one
owner. The value never crosses the SSH bridge into a desktop script. The entrypoint refuses with exit 3
(`DeployKeyMissing` / `PhoneHomeSecretMissing`) rather than starting without either, and neither is
ever printed, logged or hashed. A Compose file secret arrives owned by the **host** uid at 0600, so
uid 1654 cannot open it: both secrets are staged onto the app-owned tmpfs, and the entrypoint proves
uid 1654 can actually read the staged phone-home copy before dockerd starts, refusing with
`PhoneHomeSecretUnreadable` if it cannot. Skipping that staging is what left the standing runner
registering zero times in 304 attempts while `/health` still answered healthy (CARD-0604 D-1). Git is wired through baked, non-secret configuration
(`/etc/gitconfig`, `/etc/antiphon/ssh_config`, pinned `github_known_hosts`): Antiphon fetches stay
anonymous HTTPS and its exact primary push URL uses SSH on `ssh.github.com:443`.

CARD-0812 allows secondary runner checkouts; CARD-0817 gives every admitted non-Antiphon
HTTPS push the same mounted token on server2 and server2-temp. Antiphon retains its existing
deploy key, primary checkout verification and SSH push smoke. Before creating a secondary
mirror, the runner sends a receive-pack dry-run to its push URL. A refusal keeps the task
Queued with `phone_home_repository_push_unauthorized` and a safe category/remedy:
`CredentialMissing`, `CredentialRejected`, `Forbidden`, `Unreachable` or `Unknown`.
The runner publishes its effective `PhoneHome:AllowedCloneSources` and normalized primary to
`/run/antiphon/push-allow-list` at startup; the credential helper fails closed without that
policy, a matching identity/prefix or a non-empty token. Admitted private HTTPS fetches can
also use the helper when GitHub challenges them.

The token can push to every repository the `michal-ciechan` account can push to, including
future repositories, organisation and collaborator repositories, and can edit workflow files.
The runner allow-list is the only gate on automated credential release; it is not a sandbox
against a hostile session. Every process running as uid 1654 in either container can read
the mounted file directly and can edit the non-secret policy on its writable tmpfs.
Protected branches and rulesets still apply.

Deploy creates only the empty directory and warns `GithubTokenAbsent` until the operator
provisions the file. After the directory exists, run
`scripts\antiphon.cmd refresh-server2-github-token` (`scripts/antiphon refresh-server2-github-token` from a POSIX shell) from the operator/ClaudeBot lane
with an unlocked vault relay (`BW_SESSION`, else `~/.bw-session`). Missing relay or an unreadable
vault item skips with exit 2 and leaves the prior file unchanged. The command writes a unique
sibling temporary file, sets owner/mode, then atomically replaces `token`; a write error before
replacement preserves the prior file. A lost SSH connection after replacement can leave the
result unconfirmed, so inspect metadata before retrying. Success prints only `1654:1654 400`
and `present=true`. Both directory mounts see rotation on their next git invocation: no
restart or rollout is required for rotation. The `github-push-token` skill updates the vault
item in place and re-logs desktop `gh`; unlocking Bitwarden is its manual step. The runner
image installs no `gh` and exports neither `GH_TOKEN` nor `GITHUB_TOKEN`.

Initial activation still requires the caller-owned rollout and
[CARD-0817 operator acceptance procedure](superpowers/plans/2026-10-05-card-0817-https-token-push-credential-plan.md#operator-provisioning-and-acceptance-procedure):
private fetch, dry-run with no created ref, outside-allow-list refusal, then a bounded
markdown-package task that pushes its branch. Code checkpoints use inert files only and do
not establish live acceptance.

### Linux server land credential (CARD-1776)

The Linux server pushes from its own process (`LandingGit`), in each project's
`LocalRepositoryPath`. The image bakes the runner's helper at
`/usr/local/bin/antiphon-github-credential`, the pinned `github_known_hosts`, and
`docker/server/gitconfig` (`credential.helper` for `https://github.com` only, no
SSH `pushInsteadOf`). No token is baked into the image or written into a compose
environment value. Custody of the PAT is unchanged: the same directory the runners
use, named by `RUNNER_GITHUB_TOKEN_DIR`, mounted read-only at
`/run/antiphon/github-token:ro`. The helper reads `token` only for an admitted
HTTPS request. The allow-list is a separate read-only mount,
`${SERVER_PUSH_ALLOW_LIST}` at `/run/antiphon/push-allow-list`, containing
repository URLs and nothing else. `docker-compose.server2-land-credential.yml`
names those mounts. CARD-1775 owns the production server compose and includes
this fragment; this card does not edit that compose file.

When `Git:PushCredentialTokenFile` and `Git:PushCredentialPolicyPath` are set, a
missing, empty, unreadable, or symlinked token or allow-list refuses the remote
git command with `push_credential_absent` before git starts. Both empty (the
desktop) skips the probe. The probe opens each file for read and checks that it
is non-empty. It does not read or cache the token bytes. Each remote command
stats the mounts, so the maximum staleness of a present-or-absent answer is zero.

The server's git identity is the same non-secret file the runner already mounts.
`RUNNER_GIT_IDENTITY_FILE` names that host file. The variable's value is not
written into the image or into a compose environment entry. The file holds
`user.name` and `user.email` and no secret. `deploy-parent` creates it only when
it is missing, mode `0644`, owned by the host user `mc`, so uid 1654 can read
the read-only mount. An existing file is never rewritten. The file stays out of
the image. `docker-compose.server2-land-credential.yml` mounts it at
`/run/antiphon/gitconfig:ro` and sets `GIT_CONFIG_GLOBAL` to that path. Compose
refuses to start when `RUNNER_GIT_IDENTITY_FILE` is unset. `Git:IdentityFile` is
the same path. When that setting is non-empty, a missing, empty, unreadable,
relative, symlinked, or incomplete file (no `user.name` and `user.email`)
refuses every git command with `git_identity_absent` before git starts. An empty
setting is the desktop and is not probed. A usable file is passed to the git
child as `GIT_CONFIG_GLOBAL`. Each command reads the identity file again and
does not cache it, so the maximum staleness is zero.

The identity file is mounted into the process that holds the push token, so it is
allow-listed (CARD-1787). It may hold only a `[user]` section with `name` and
`email`, plus blank and comment lines. Any other key or section refuses every git
command with `git_identity_invalid` before git starts. That covers `include`,
`includeIf`, `credential.*`, `core.*`, `alias.*`, `url.*`, any other `user`
key, a quoted (`[user "x"]`) or dotted (`[user.x]`) subsection, a key before the
first section, a key on a header line, a continuation line and a malformed header.
Refused content wins over a missing key. With a configured identity, each land git
child also loses the inherited variables that would outrank the file:
`GIT_CONFIG_COUNT` with every `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n`,
`GIT_CONFIG_PARAMETERS`, `GIT_AUTHOR_*` and `GIT_COMMITTER_*`. The fixed
`gc.auto`/`maintenance.auto` entries are appended afterwards. An empty setting (the
desktop) neither reads the file nor scrubs the environment.

Land checkouts live at `/work/repos/<name>` on the production work volume.
`scripts/antiphon server2-repository-mirrors --table-file <table>` (the C#
command that replaced `scripts/server2-repository-mirrors.ps1`) defaults to
`--what-if` and, with `--execute`, writes the allow-list and clones or fetches
those checkouts read-write. Cutover records every
`Project.LocalRepositoryPath` in a before column and rewrites it to the Linux
path. Rollback restores the before column. The Antiphon project's
`gitRepositoryUrl` is empty; its table remote is the desktop checkout's `origin`,
recorded by the operator before `--execute`. The command does not print the token
and does not rewrite the database.

Grok's OAuth store on the runner is provisioned once, interactively, inside the persistent container
(`docker exec -it -u 1654:1654 <container> grok login`). It is never copied from the desktop and
never baked (CARD-0575, CARD-0324). A runner-bound task checks only that runner's
`GROK_HOME/auth.json` (CARD-0647, CARD-2643). A future `expires_at` or `expiresAt` allows launch.
If access has expired, Grok can still start and try to refresh when the same credential object
has a property named `refresh_token`. The probe checks the exact name, skips its value and never
logs the store. Only Grok can determine whether refresh succeeds.

The default check refuses launch with 409 `provider_sign_in_required` if the file is missing,
unreadable, oversized or malformed, or if all expiries are at or before now and none has a
matching refresh marker. For `unreadable`, check file access and integrity before retrying.
Valid JSON with no expiry or an unparseable expiry still passes on file presence.

Claude Code on the runner (CARD-0628) signs in with a subscription credential, never an API key.
Names and locations only:

| Credential | Where it comes from | Where it lives | How the runner sees it |
|---|---|---|---|
| **Primary:** `CLAUDE_CODE_OAUTH_TOKEN`, a `claude setup-token` OAuth token for the operator's Max subscription | Generated once on the desktop with `claude setup-token`; stored in the vault item `antiphon/server2/claude-oauth-token` (login password) | The vault item, copied onto server2 only when a deploy asks. By default `deploy-parent` leaves `/home/mc/antiphon-server2/secrets/claude_oauth_token` unchanged and does not need `BW_SESSION`. `--refresh-claude-token` on `scripts/antiphon verify-docker-stack --case deploy-parent --manifest <path>` (`-RefreshClaudeToken` on its launcher `scripts/verify-docker-stack.ps1`; or manifest `refreshClaudeToken`: true, or `ANTIPHON_REFRESH_CLAUDE_TOKEN=1`) reads the relay session (`BW_SESSION` or `~/.bw-session`) and streams the item over SSH **stdin** to that file, 0600, owner `mc` | `docker-compose.server2-runner.yml` mounts that file read-only at `/run/antiphon/claude-oauth-token` (never an `environment:` entry, which `docker inspect` would print); `dind-entrypoint.sh` exports `CLAUDE_CODE_OAUTH_TOKEN` from it after dockerd starts and just before the runner, so the runner process and every pty child inherit it |
| **Fallback:** interactive login store | `docker exec -it -u 1654:1654 -e HOME=/home/app -e CLAUDE_CONFIG_DIR=/state/claude antiphon-runner-session-runner-1 claude auth login` on server2 | `/state/claude/.credentials.json` on the `runner-state` volume, owner uid 1654 (`init-state.sh` creates `/state/claude`) | `CLAUDE_CONFIG_DIR=/state/claude`, projected onto every runner-bound launch |

The token is never written to the repository, the image, an env file, a compose `environment:`
entry, a desktop file, an SSH argument, a card or a log, and it is never copied from the desktop's
own login. `deploy-parent` does not contact the vault unless a refresh was requested, so a deploy does not need `BW_SESSION`. The default prints `Claude token: keeping the existing server2 file (no vault refresh requested)` and leaves the server2 file untouched. The host lane still creates the file at 0600 when it is missing (an absent bind source would
become a directory) and records only whether it is non-empty in `claude-oauth-token-present.txt`. A missing or empty file warns that the runner will report `claudeAuth=logged-out` and names `-RefreshClaudeToken`. A requested refresh whose vault is locked, or whose item cannot be read, warns `refresh skipped, previous file unchanged` and does not replace the file. A launch env cannot carry it: the server refuses
`CLAUDE_CODE_OAUTH_TOKEN` (and `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` and the token-file
variables) on a runner-bound Claude launch with `phone_home_env_refused`, so the only source is the
container's own environment. `ANTHROPIC_API_KEY` is never a fallback (it would move every server2
turn onto metered billing): the runner's auth probe strips it and counts an API-key sign-in as
signed out. The probe (`GET /api/session-runners/{runnerId}/provider-auth/claude`) reports only
`loggedIn`, `authMethod` and `subscriptionType`. With neither credential present, a runner-bound
Claude task fails at dispatch with `AuthenticationRequired` before any worktree is cut, and the
runner itself refuses a Claude launch with 409 `provider_sign_in_required`.

## 6. Things that have gone wrong here before

- **Setting only `GROK_XAI_API_BASE_URL` and believing the CLI is redirected.** It redirects the
  credential lookup and nothing else; real turns still reach xAI and still cost money. The
  chat redirect is `GROK_CLI_CHAT_PROXY_BASE_URL`. `RealCliStubEnv.ForGrok` throws rather than let
  you build the unsafe overlay.
- **Setting `X_LLM_PROJECT` without a routing URL and expecting a child to use the proxy.** The
  marker selects a proxy project only after the child kind's own route is present:
  `ANTHROPIC_BASE_URL` for Claude, or `GROK_CLI_CHAT_PROXY_BASE_URL` / `GROK_BASE_URL` for Grok.
  Without one, creation warns and the child legitimately uses wrapper-managed credentials.
- **Putting a secret in a launch argument.** Refused, by design — see §3.
- **Assuming `Llm:Providers:*:ApiKey` powers agent sessions.** It does not. It powers Antiphon's
  own model calls.
- **Expecting `ANTIPHON_*` in an override to take effect.** It is refused 422 on the newer
  surfaces, and outranked everywhere else.
- **Echoing a value while debugging.** `bw-fill.ps1` and the key resolver both go out of their way
  never to print one; a bare `Write-Output $secret` or a `Format-List` undoes that.

## See also

- [agent-kinds.md](agent-kinds.md) — which variables each kind actually reads.
- [ai-agent-tui-configuration.md](ai-agent-tui-configuration.md) — the profiles UI, key-ring
  recovery, validation runs.
- [bootstrap.md](bootstrap.md) — where every secret this deployment needs comes from on a fresh
  machine.
