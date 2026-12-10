# CARD-2225 registered extension methods vs origin/master

Date: 2026-12-10. Compared read-only with `origin/master` `8682a5129e4af9c3f72847bf07b6458f398c0d34` (fetched; HEAD of this branch is that commit). Card `8a620bfc-89dc-493c-9274-eb7b06c42cad` is InProgress, High/Normal, external GitHub #103. #103 is still open, labeled `status:review`. No GitHub comment, label, or close was made.

Verdict: not fully met. The review-engine registry and its HTTP, MCP, and script backends, plus template, workflow, and approval callers, are on master in eight `#103` commits. Two proposal sentences are not true of this tree: identity mapping and code-owner intake do not call the registry, and script extensions are not sandboxed against network and ungranted files unless Linux `Isolation=sandbox` is set.

## Commits on master

| SHA | Subject |
|---|---|
| `9eec89bbf00f690028d046c25bd74d954f3c78bf` | HTTP workflow extensions |
| `df686aeacbcbe777cb7f2cd884c631694f7d0d65` | Named inputs and review context |
| `4517825cb3ad1194443c127feea398ef77ac8b92` | Cache, `onFailure: default`, authoring skill |
| `f45695858c79e8a9532b2c92358f7752abe80159` | JSON Schema subset |
| `5a0f9c964936f079f7253dffd0b72b009f7ffa39` | MCP tools |
| `3b1d9414f9027cea478ddb1689ee6c09bef70e0a` | Script child processes |
| `2a68054a7014f5dc9d7fb30dc6c45270b7105cba` | Templates, approval policy, test API, MCP bearer and cache |
| `ee1a20aef31b2b6954e3cc6d81ed4b293e0c6a39` | `path_check`, fix-verify resolver, OS isolation |

`2a68054a7014f5dc9d7fb30dc6c45270b7105cba` left "a shipped built-in operation, resolver integration and OS isolation" as follow-ups. `ee1a20aef31b2b6954e3cc6d81ed4b293e0c6a39` did those three as the bundled `path_check`, Fix Verify / reconcile / finish, and Windows job plus Linux bubblewrap. Its own note is that native Linux bubblewrap execution was not run from that Windows worktree.

## Acceptance points

### 1. Extension registry — met

Instance configuration under `Review:Extensions`, with a per-repository `Repositories` list. There is no admin write API. The proposal allows config or an admin API.

- List and enablement: `server/Infrastructure/Review/HttpReviewExtensionRegistry.cs:28-43` and repository admission at `:72-74`.
- HTTP kind, URL, GET/POST, bearer config key, timeout 1–30s, cache 0–3600s, output `json` or `text`, host allowlist, HTTPS default port, no userinfo: `:105-140`.
- MCP kind `server` + `tool`, opt-in `Review:McpExtensionsEnabled`: `src/Antiphon.Review.Extensions.Mcp/McpReviewExtensionBackend.cs:27-41`, registration `server/Composition/AntiphonComposition.cs:1506-1511`.
- Script kind, opt-in `Review:ScriptExtensionsEnabled`: `src/Antiphon.Review.Extensions.Scripts/ScriptReviewExtensionBackend.cs:13-25`, registration `AntiphonComposition.cs:1512-1517`.
- Shipped script shape is an allowlisted absolute executable and argument array (`ScriptReviewExtensionSettings.cs:11-16`), not a Roslyn or JavaScript `.csx` file.

### 2. Where extensions can be called

- Templates — met. `server/Application/Review/Execution/ReviewStateTemplate.cs:358-366` binds `ext.<name>(...)`, calls the registry, and audits. Arguments are one JSON object (`ReviewExtensionSteps.cs:50-78`). `$ref` accepts `pr.title`, `pr.author`, `pr.number`, and `run.round` (`:81-96`). A pipe such as `pr.title | regex "..."` does not parse.
- Workflow steps — met. `ReviewNodeKind.Extension` runs `ReviewExtensionSteps.RunAsync` (`server/Application/Review/Workflows/ReviewWorkflowSteps.cs:63`). `run: ext.<name>` is validated (`ReviewWorkflowValidator.cs:112-116`). Up to eight producer inputs (`ReviewExtensionSteps.cs:25`, `:115-121`). Typed `findings` / `decision` when `ResultContract` is `review` (`HttpReviewExtensionRegistry.cs:90-92` and `:201-224`).
- Policies — met. `Review:Policy:ApprovalExtensionCalls` (`server/Application/Settings/ReviewPolicySettings.cs:49`). Boolean `true` requires a human, `false` leaves other rules, `block` fails approval, `needs-human` requires a person (`ReviewDecideSteps.cs:333-380`).
- Resolvers named on the card — open. Identity mapping does not use `IReviewExtensionRegistry`. `ReviewIdentityMapper.Resolve` GETs `Review:Identity:ResolverUrl` (`server/Application/Review/ReviewIdentityMapper.cs:116-131`). Owners do not either: CODEOWNERS, then `catalog-info.yaml` `spec.owner`, then a fixed list (`server/Application/Settings/ReviewOwnerSettings.cs:4-20`, `server/Application/Review/ReviewCodeOwners.cs:11-27`). The resolver this series did ship is Fix Verify, including reconcile and finish, via `Review:Policy:FixVerify:Extension` (`ReviewFixVerifySteps.cs:45-47`, `ReviewService.cs:1805-1811`, arguments at `ReviewFixVerifier.cs:144-150`).

### 3. Contract — met

- Inputs are named arguments plus `ReviewExtensionContext` (repository key, pull request, base SHA, head SHA, round) (`IReviewExtensionRegistry.cs:14-18`). The context record has no secret field. Bearer values are read from a configuration key onto the request header (`HttpReviewExtensionRegistry.cs:133-139`, `McpReviewExtensionBackend.cs:49-55`).
- Output is size-capped at 16 KiB (`HttpReviewExtensionRegistry.cs:17`, `:166-173`) and checked against the configured schema subset (`:201-206`). Text output is a JSON string (`:175-177`).
- Timeout, HTTP, transport, invalid output, oversized body, and schema mismatch are statuses on the node output. `onFailure` is `continue`, `stop`, or `default` (`ReviewExtensionSteps.cs:123-130`). `default` keeps the original status and sets `UsedDefault`.
- Per-run cache is `ReviewExtensionCallCache`, keyed by name and argument hash, 64 entries (`ReviewExtensionSteps.cs:16-20`, `:147-157`). Cross-run HTTP cache is an in-process `MemoryCache` of 256 entries keyed by configuration, arguments, and full context (`HttpReviewExtensionRegistry.cs:24`, `:141-184`). MCP caches idempotent successes the same way when `CacheSeconds` is set (`McpReviewExtensionBackend.cs:58-62`).

### 4. Security

- HTTP host allowlist — met. `Review:ExtensionAllowedHosts` exact host (`HttpReviewExtensionRegistry.cs:110-112`). Redirects, cookies, and proxy are off (`AntiphonComposition.cs:1518-1524`). MCP has `Review:McpAllowedHosts` (`McpReviewExtensionBackend.cs:35-37`).
- Secrets by config key — met. HTTP `Auth:BearerSecret` and MCP `Review:McpBearerSecrets:<server>` name a configuration key. The value is not an extension argument.
- Script sandbox — open. Default `Isolation` is `none` (`ScriptReviewExtensionSettings.cs:15`), so the child runs as the server account with a scrubbed environment and a private working directory (`ScriptReviewExtensionBackend.cs:48-65`). `3b1d9414f9027cea478ddb1689ee6c09bef70e0a` states that process "uses the server account and requires trusted code." Linux `sandbox` runs bubblewrap `--unshare-all` with read-only binds of `SandboxReadOnlyPaths` plus the executable, and private `/tmp` and `/work` (`ScriptReviewExtensionBackend.cs:74-91`). That is the mode that drops the network and limits files to grants. Windows `sandbox` is a Job Object (512 MiB, one process, CPU budget, kill-on-close) plus a low-integrity token (`WindowsScriptProcess.cs:36-45`, `:65-68`, `:148-160`, integrity SID `S-1-16-4096`). That token does not remove the network. `docs/features/012-review-engine/http-extensions.md:104-109` says the Windows sandbox can still read service-account resources and use the network. `ee1a20aef31b2b6954e3cc6d81ed4b293e0c6a39` records that native Linux bubblewrap execution was not run.
- Audit — met. Node output stores extension name, SHA-256 of the canonical arguments, latency, and status (`ReviewExtensionSteps.cs:13-14`, `:158-159`). The walk warning repeats them (`:167-170`). Fix-verify reports the same fields and does not store the arguments (`ReviewFixVerifier.cs:57`, `:243-247`).

### 5. Discoverability — met

- `GET /api/review-extensions` and `POST /api/review-extensions/{name}/test` require instance-wide review access. Test is 403 unless `AllowTest` (`server/Api/Endpoints/ReviewRunEndpoints.cs:36-55`).
- Review Runs has an Extensions button (`client/src/features/review/runs/ReviewRunsPage.tsx:255`) and a "Run test call" control when the extension allows it (`client/src/features/review/runs/ReviewExtensionsModal.tsx:56-61`).
- Contract doc: `docs/features/012-review-engine/http-extensions.md`. Skill: `.claude/skills/antiphon-review-extensions/SKILL.md` (landed in `4517825cb3ad1194443c127feea398ef77ac8b92`, extended in `ee1a20aef31b2b6954e3cc6d81ed4b293e0c6a39`).

The earlier MCP paragraph in `http-extensions.md:89` says MCP has no response caching or bearer configuration. The later paragraph at `:187-192` matches the code: bearer keys and idempotent caching exist as of `2a68054a7014f5dc9d7fb30dc6c45270b7105cba`.

## Remaining gap

Identity mapping and owner intake cannot be pointed at a registered HTTP, MCP, or script extension. Script calls are unsandboxed unless the operator sets `Isolation`, and the Windows sandbox still has network and service-account reads.

Files for the resolver gap: `server/Application/Review/ReviewIdentityMapper.cs`, `server/Application/Settings/ReviewIdentitySettings.cs`, `server/Application/Review/ReviewCodeOwners.cs`, `server/Application/Settings/ReviewOwnerSettings.cs`. The existing caller to copy is `ReviewFixVerifySteps.cs:45-47` and `ReviewService.cs:1805-1811`. That does not require `ReviewService` `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, or `SyncThreadsAsync`.

Files for the sandbox gap: `src/Antiphon.Review.Extensions.Scripts/ScriptReviewExtensionBackend.cs`, `ScriptReviewExtensionSettings.cs`, `WindowsScriptProcess.cs`.

In-flight hot set: the resolver gap touches `ReviewIdentity*`. It does not touch `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions`. `ReviewFixVerifier` already calls extensions; it is not remaining work. The sandbox files are outside that hot set.

Recommended slice: a short plan that places an optional registered-extension step in the identity fallback order and the owner fallback order, reusing registry admission and `ReviewExtensionSteps` audit, and that either accepts the shipped script isolation or splits Windows network denial into its own card. Size: small for the two resolver call sites. Do not bundle a new Windows sandbox into that slice.

Not done, noted: optional extension names on identity resolution and owner fallback, reusing `IReviewExtensionRegistry`, with script isolation left as shipped unless a separate card denies Windows network.
