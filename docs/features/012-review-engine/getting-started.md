# Review engine: getting started

This guide is for anyone running their own Antiphon review instance: for one person's repos, a team
or a company. It covers what to install, which keys to set, how to deploy, what the gates do and how
to switch them, how to change the workflow, and where checks, prompts and models are configured.

[design.md](design.md) explains why the engine works as it does, and [api.md](api.md) is the HTTP
contract. This guide describes what the code does today. Anything that exists only in the design is
marked **not built yet**, and section 12 lists those items together.

## Choosing which repos and PRs are reviewed

From **Review runs**, open **Repos**. The **Seen** tab lists repositories that have sent events.
Enroll a repository you can write to, then open its **Repo rule** on the **Enrolled** tab to choose
when reviews start and when new commits get another round. Repositories enrolled through server
configuration are read-only in the UI.

Open **My review settings** to set a rule for your own PRs. Clearing a field restores inheritance.
**People display** on the same page sets how people show across the queue, the runs list and the run
page: avatars only, avatar and initials, full names where there is room, or Auto (by each place's room).
To check a specific PR, open **Decisions and explain** on its repository, enter the PR number and
select **Explain PR**. The result shows which rule supplied each effective setting.

## 1. What you get, and what is not built yet

Antiphon polls your GitHub repos. For each open PR it does the following:
- It picks the review checks that apply to the change.
- It runs AI reviewers in parallel, verifies their findings, and posts one PR review with inline comments.
- It reviews each new push incrementally.
- It approves a clean PR itself, or asks a person to when the change is risky.
- It keeps approved branches up to date with the base and merges them. Merging needs a person's
  confirmation unless the merge gate is switched off for the repo.

It reports progress through two commit statuses, `antiphon/review` and `antiphon/approval`. The UI's
run page shows each step, the findings, and the gates waiting on a person.

Read this table before you plan a rollout for more than one person:

| Area | What works today |
|---|---|
| Code hosts | GitHub: github.com, or GitHub Enterprise Server through `BaseUrl`. Not GitLab, Bitbucket or Azure DevOps. |
| Triggers | Polling only. There is no webhook receiver. |
| Users | Sign-in with GitHub or OIDC (section 7.1), **off by default**. With it off, everyone who opens the UI acts as one viewer (`Review:DefaultViewerLogin`), so keep the UI on a private network. Turn it on only on a server that runs the review engine alone. |
| Teams | Code owners come from CODEOWNERS, else configured fallbacks (section 7.6). The runs list reads GitHub team membership when the code host can (cached for six hours): a viewer's `Review:Viewers` teams answer first, and a team they do not list is asked of the host. When neither can answer, every owner team is shown. Assign at random lists an `@org/team` owner's members through the code host when it can read team membership; an empty list adds nobody from that team, and a refused or failed list keeps the handle and uses that team's `Review:Viewers`. A team owner without an org stays on `Review:Viewers` plus the org sync's effective memberships. |
| Workflow | One built-in workflow, compiled into the server. A deployment or a repo cannot supply its own yet. |
| Per-repo tuning | A repo can add its own checks (`.antiphon/review/checks/`). A repo `policy.yaml`, repo prompts and a repo workflow are designed but not read yet. |
| Policy | Server configuration (`Review:Policy`), shared by every repo, apart from two per-repo lists: gates switched off, and repos whose authors may decide their own gates. |
| Docker | `docker-compose.review.yml` runs a review-only stack: the server with the Claude Code CLI, and Postgres. The server clones the repos itself (section 6.3). No image is published; compose builds it. |

## 2. What you need

- **PostgreSQL 16.** The server creates the database if it is missing and runs its migrations at
  startup. The review engine shares the Antiphon database; it needs no database of its own.
- **The server:**
  - from source: the .NET 10 SDK, plus Node 22 for the UI;
  - or the Docker image, which serves the built UI.
- **git** on the server's `PATH`.
- **A GitHub App** installed on the repos (section 3), or a personal access token.
- **Something to answer the model calls** (section 5). The simplest is the Claude Code CLI, signed in
  on the server machine. The alternatives are:
  - an Anthropic API key;
  - a Jev key;
  - any OpenAI-compatible endpoint;
  - an Antiphon session runner, which runs reviewers as delegated agent tasks.

## 3. GitHub: create the App

Use a GitHub App rather than a personal access token. The App posts as `<app-slug>[bot]` and can
approve PRs that you opened. A token approves as you, and GitHub does not let you approve your own PR.

1. Go to GitHub, then Settings (your account's or the organisation's), Developer settings, GitHub
   Apps, **New GitHub App**.
2. Name it, for example `acme-review`. The homepage URL can be your Antiphon URL. Under Webhook,
   **untick Active**: Antiphon polls, so it needs no webhook.
3. Under **Repository permissions**, set:

   | Permission | Access | Used for |
   |---|---|---|
   | Pull requests | Read and write | Reading PRs, diffs and files; posting reviews and inline comments; replying to and resolving threads; approving; PR conversation comments and reactions |
   | Contents | Read and write | Reading files, trees and comparisons. Write is needed to update branches and to merge. If you keep the merge gate on and never update branches, Read is enough. |
   | Commit statuses | Read and write | The `antiphon/review` and `antiphon/approval` statuses |
   | Metadata | Read | Required by GitHub |

   Antiphon's own app also has Checks: write, but the engine does not use check runs yet. No Issues
   permission is needed: PR conversation comments and reactions work with the Pull requests
   permission.
4. Create the App. Note its **Client ID** (`Iv23…`) or its numeric **App ID**; either works as
   `AppId` below.
5. Under Private keys, **generate a private key**. GitHub downloads a `.pem` file. Store it in your
   secret store and delete the download.
6. **Install** the App on the repos you want reviewed. The installation id is the number at the end
   of the installation page's URL (`…/installations/<id>`). It is optional: when it is not set, the
   server looks it up for each repo.
7. Optional: in branch protection, require the `antiphon/approval` status.
8. Optional, for sign-in (section 7.1): in the App's settings, set **Callback URL** to
   `<your Antiphon URL>/api/review-auth/callback`, and under Client secrets, **generate a new client
   secret**. Sign-in needs no extra permission: it reads only the person's login, and it checks their
   repo access with the App's own token (Metadata: read).

**A token instead of an App:** create a fine-grained token with these permissions:
- Pull requests: read and write
- Commit statuses: read and write
- Contents: read
- Metadata: read

Set it as `Review:Secrets:GitHubToken` and leave the `App` keys out. The token can't approve PRs its
owner opened.

**GitHub Enterprise Server:** set `Review:CodeHosts:Hosts:github:BaseUrl` to
`https://<your-host>/api/v3`.

## 4. Configuration

### 4.1 How settings reach the server

Settings use standard ASP.NET Core configuration:
- `server/appsettings*.json`;
- environment variables, where `:` becomes `__` (for example `Review__Polling__Enabled=true`);
- the command line.

In the `Development` environment, the server also reads **user-secrets** with id `antiphon-server`.
The Docker image runs as `Production`, so there it reads environment variables only.

Keep secrets out of any file committed to git. Settings that need a secret don't take the secret
itself: they take the name of the configuration key that holds it (`ApiKeyConfigKey`,
`PrivateKeyConfigKey`, `TokenConfigKey`). The secret can then live in an environment variable,
user-secrets or your platform's secret store.

| Secret | Holds |
|---|---|
| `Review:Secrets:GitHubAppPrivateKey` | The App's PEM key. In a single-line environment variable, write line breaks as a literal `\n`. |
| `Review:Secrets:GitHubToken` | A personal access token, when you don't use an App |
| `Review:Secrets:AnthropicApiKey` | Anthropic API key, used by the `anthropic` completions provider |
| `Review:Secrets:JevApiKey` | Jev key (decisions). It is also the default key for the `litellm-chat` completions provider. |
| `Review:Secrets:GitHubOAuthClientSecret` | The App's client secret, for sign-in (section 7.1) |

### 4.2 A working starting point

This configuration is for a company on github.com, with the Claude Code CLI signed in on the server
machine. The standalone launcher has its own defaults (section 6.1).

```json
{
  "Review": {
    "PublicBaseUrl": "https://review.example.com",
    "DefaultViewerLogin": "your-github-login",
    "CodeHosts": {
      "Hosts": {
        "github": { "Kind": "GitHub", "App": { "AppId": "Iv23xxxxxxxxxxxxxxxx", "InstallationId": 12345678 } }
      }
    },
    "Agents": {
      "Transport": "cli",
      "Repos": [ { "Repo": "acme/widgets", "LocalPath": "/srv/antiphon/mirrors/widgets" } ]
    },
    "Decisions": {
      "Providers": { "haiku-cli": { "Dialect": "claude-cli", "Model": "haiku", "TimeoutSeconds": 120 } },
      "Chains": { "decisions-default": [ { "Provider": "haiku-cli", "Transport": "OneShot" } ] }
    },
    "Completions": {
      "Providers": { "haiku-cli": { "Dialect": "claude-cli", "Model": "haiku", "TimeoutSeconds": 240 } },
      "Chains": { "completions-cheap": [ { "Provider": "haiku-cli", "Transport": "OneShot" } ] }
    },
    "Polling": {
      "Enabled": true,
      "IntervalSeconds": 120,
      "Repos": [ { "Repo": "acme/widgets", "RequireLabel": "antiphon" } ]
    },
    "Policy": { "MergeMethod": "squash" }
  }
}
```

Then set the App's key through an environment variable or user-secrets:
`Review__Secrets__GitHubAppPrivateKey=<PEM>`.

A few notes on this configuration:
- **`Agents:Repos:LocalPath`** is a clone of the repo. For each reviewer, the server fetches the PR's
  head into that clone and checks it out as a detached worktree. Clone it once, for example
  `git clone https://github.com/acme/widgets /srv/antiphon/mirrors/widgets`.
- **`RequireLabel`** limits reviews to PRs that carry that label. Without it, the first poll starts a
  review for every open PR in the repo.
- **`IncludePaths`** limits reviews to PRs that touch those paths. Use it in a large monorepo where
  only some folders are yours, for example `"IncludePaths": ["tenants/team-a/**"]`. The globs use
  the syntax of a check's `triggers.globs`. Changed files that match `ExcludePaths` are ignored
  first. With `"PathMatch": "any"` (the default), one remaining file must match. With `"all"`,
  every remaining file must match. A PR whose only changes are excluded gets no review. The PR's
  files are listed once per head. `GET /api/review-polling` reports `pathSkipped` for each repo in
  the last pass. A `/antiphon review` comment, or a run started by hand, reviews the PR whatever
  the filter says.
- **The merge gate stays on.** A person confirms each merge. Section 7.4 shows how to switch it off.

### 4.3 Reference

Defaults are shown in parentheses. Lists are indexed (`Repos:0:Repo`) in environment variables and
user-secrets, and are JSON arrays in appsettings.

**`Review`**

| Key | Meaning |
|---|---|
| `PublicBaseUrl` (none) | The UI's address. Commit statuses, the review summary, inline comments and thread replies link to `{PublicBaseUrl}/reviews/{runId}` (one rule, `ReviewRunUrl`: trimmed, lower-case host, trailing slashes removed). Without it, or with a loopback, `localhost` or otherwise invalid address (such as `review-standalone`'s default `http://localhost:17263`), they carry no link. |
| `DefaultViewerLogin` (`admin`) | The GitHub login that the UI and API act as while sign-in is off (section 7.1) |
| `Viewers:<login>:DisplayName`, `Viewers:<login>:Teams:<n>` | A viewer's display name and teams |
| `AllowViewerHeader` (on in Development only) | Lets the `X-Review-Viewer` request header choose the viewer while sign-in is off. Only for tests, or behind a proxy that sets the header. |
| `InstanceChecksPath` (none) | A folder of checks for every repo (section 9) |
| `IncludeSeeds` (true) | Keep the seven built-in checks under instance and repo checks (section 9) |
| `WorkflowOverlayPath` (none) | A workflow overlay file applied to the default graph for new runs (section 10) |
| `ReviewerInstructionsPath` (none) | GitHub #72. An instance reviewer instructions file for rules that apply to every check: "do not flag" rules, the comment shape (location, impact, recommendation), severity wording and writing style. Every reviewer pack ends with a "Reviewer instructions" section: this file first, then the repo's `.antiphon/review/prompts/reviewer.md` at the base SHA when the code host can read files. Where they conflict, the repo layer wins. The packs step's summary and output record the section's hash and layers. |
| `RepoReviewerInstructions:<n>` (empty) | GitHub #119. Reviewer instructions kept on the instance for some repos: `{ name, repos[], path }`, where each of `repos` is `owner/name`, `owner/*` or `*` (case-insensitive) and `path` is a file on the server. A team's guidance is one entry listing the team's repos. See "Reviewer instructions: layers and precedence" in section 9. An entry without a path or repos refuses to start. |
| `TrustContext` (none) | GitHub #154. The trust context (threat model) reviewers apply, as text, for example "a private network with known users: treat read-side isolation findings as notes". It joins the reviewer instructions as their "Trust context (threat model)" layer. None by default: the reviewer brief states no threat model of its own, so reviewers judge the code on its own terms. |
| `RepoTrustContext:<n>` (empty) | GitHub #154. Trust context for some repos: `{ repos[], text }`, `repos` matched as in `RepoReviewerInstructions`. The most specific matching entry (the repo by name, then `owner/*`, then `*`; the last of equal breadth) replaces `TrustContext` for that repo, and an entry with empty `text` clears it. A repo can also state its own in `.antiphon/review/prompts/reviewer.md`, which comes later and wins on conflict. |
| `Sources:<n>` (empty) | GitHub #67, #68, #119. Pinned external sources `{ name, host, repo, path, sha, ref, mode, outputs }`; `mode` is `checks` (the default), `instructions` or `watch`, and any other value refuses to start, naming the key (`Review:Sources:<n>:Mode`). See section 9. |
| `SourceWatchMinutes` (0) | GitHub #68. How often to compare each watched source's pin with its ref; 0 checks only on request. |
| `SourceDraftChain` (none) | GitHub #119. The completion chain (`Review:Completions:Chains`) that drafts the conversion when a watched source with declared `outputs` moves. None: no draft, and the gate works on the diff alone. |
| `EvalSuitesPath` (none) | GitHub #94. The folder of regression eval suites, one subfolder per suite with one YAML case per file. See "Regression evals". |
| `ModelCache:Mode` (`off`) | GitHub #118. The model-call cache: `off`, `eval` (dry runs and eval runs only) or `always`; any other value refuses to start, naming the key. With `ModelCache:Epoch` (`1`), `TtlDays` (30), `MaxEntries` (20000), `MaxMegabytes` (512) and `PruneIntervalMinutes` (10). See "Model-call cache for replays and A/B evals". |
| `WorkflowEditors:<n>` (empty) | Logins allowed to save the workflow for all repositories (section 10). Empty: anyone with instance-wide access. Repository saves keep the repository grant rule. |
| `DemoSeedEnabled` (on in Development only) | Enables `POST /api/review-runs/demo`, which creates demo runs |
| `RunsList:ServiceAccounts` (unset) | GitHub #280. Login globs (`*` any run of characters) the review list query's `bot:true` matches; unset is GitHub apps (`*[bot]`). A blank entry refuses to start. See [queue-filters.md](queue-filters.md). |
| `Queue:IgnoreUntil` (`gate`) | GitHub #344. When a pull request a person ignored comes back to their sections: `gate` (a gate opening after the ignore), `push` (new commits) or `forever` (only Un-ignore); under `gate` and `push`, being assigned the open gate or named by its ask brings it back too. Applies at once (a database override is live); any other value refuses to start. See [queue-sections.md](queue-sections.md#ignoring-a-pull-request-github-344). |
| `Authors:Enabled` (on) | GitHub #346. Attributes a pull request a service account opened to the person behind it at intake, and again on each later read whose head or body changed until a person decides a gate (design 11.5). Off: the opening account stays the author. Live. |
| `Authors:ServiceAccounts` (unset) | GitHub #346. The login globs whose pull requests are resolved; unset is `RunsList:ServiceAccounts` (`*[bot]` by default). A blank entry refuses to start. Live. |
| `Authors:RequestedByPatterns` (a `Requested by:` / `On behalf of:` line) | GitHub #346. Regexes over the body; the first group is read from its start as a known display name or login, else an `@login`. A set list replaces the default. A blank entry, a bad regex or a pattern with no group refuses to start. Live. |
| `Authors:IgnoreIdentities` (AI tools and GitHub) | GitHub #346. Logins, emails and names (globs) that never count as the author: by default `*[bot]`, Claude (`noreply@anthropic.com`), Copilot, Cursor, Codex, `web-flow` and `noreply@github.com`. A set list replaces the default. Live. |
| `Authors:Chain` (`decisions-default`) | GitHub #346. The decision chain whose `choice` picks the author when the signals name more than one person; its pick and confidence are recorded. Blank: no model is asked and the first signal's person stands. Live. |
| `CodeHostCalls:ReadScopeSeconds` (30) | GitHub #324. Within one refresh, trigger event or reconcile of a pull request, a GET repeated within this many seconds gets the first answer again with no call. The pull request read under its `/repositories/{id}` and `/repos/{owner}/{name}` forms counts as one read. Any write through the code host forgets the remembered answers. Workflow reads never use them. 0 turns it off. Live. |
| `CodeHostCalls:RefreshBudget` (40) | GitHub #324. The GitHub calls one refresh, trigger event or reconcile may make. Reaching it is logged once, with the calls by route. Past it, a refresh of an open pull request leaves the review-thread sync to the next pass. 0: no budget. Live. |
| `CodeHostCalls:PersistResponses` (on) | GitHub #324. Keeps GitHub's answers that carry an ETag in the store (namespace `code-host`), so after a restart a read sends `If-None-Match` and usually gets a `304` instead of the whole body. Off: they are kept in memory only (512 answers). Live. |
| `CodeHostCalls:ProtectionUnreadableHours` (24) | GitHub #324. After branch protection answers 403 or 404 for a repository (a token that is not an admin's), or a branch is not protected, how many hours required checks skip that read and go to the branch summary and the rulesets. 0 asks every time. Live. |
| `CodeHostCalls:StatusRefusedHours` (24) | GitHub #356. GitHub answers a commit status write from an account with read access with 404 (or 403). After such a refusal the reviewer account's permission on the repository is read once; when it is read or triage, status writes to that repository are skipped for this many hours, and each round records one line ("statuses not posted: the reviewer account <login> has read access to <repo> ...", naming what is lost: no `antiphon/review` or `antiphon/approval` status, so a required status check on them cannot pass, and the bot's approval may not count toward required reviews) instead of a warning per write. Grant the account write access to post them. An unknown permission (a GitHub App's bot is not a collaborator) remembers nothing. With `Review:Policy:StatusesRequired` the step still fails. 0 writes every time. Live. The same memo covers thread resolution (GitHub #356 follow-up, #363): a refused `resolveReviewThread` reads the permission the same way, and while the account is remembered as below write, finding sync posts the reply ("Fixed.") and skips the resolve, recording a `NoAccess` note on the response ("Not resolved: the reviewer account <login> has read access ...") instead of a sync failure per finding. |
| `CodeHostCalls:PayloadSeconds` (120) | GitHub #324. A `pull_request` event produced at most this many seconds ago answers its own refresh's read of that pull request from the payload, with no call. An older event (a backlog) reads the pull request. 0 always reads. Live. |
| `CodeHostCalls:Reconcile:Enabled` (on) | GitHub #324. The daily reconcile: event-enrolled repositories are not polled, so once a day each tracked pull request is read again (mostly a `304`), compared with what events left, and repaired as a poll would: a missed push leaves the run behind, a missed close ends it. Off: no pass. Live. |
| `CodeHostCalls:Reconcile:IntervalHours` (24), `:FirstDelayMinutes` (10) | GitHub #324. Hours between passes, counted from the last pass's start (kept across restarts), at least 1. With no pass recorded, the first starts this many minutes after startup. Live. |
| `CodeHostCalls:Reconcile:PauseMs` (1000), `:MaxPullRequests` (500) | GitHub #324. The pause between two pull requests, so a pass never bursts, and the most one pass reads (at least 1); the rest wait for the next pass. Live. |
| `RunsList:FailedActiveDays` (7) | GitHub #116. How many days after its last update a failed run stays on the runs page's default view; after that it counts as finished, like `Merged` and `Closed`. 0: a failed run is finished at once. A negative value refuses to start, naming the key. |
| `DependencyGraph:DotnetPath` (none: `dotnet` on PATH) | GitHub #246. The dotnet host the dependency graph's sandboxed restore runs (an SDK's `dotnet`, such as a mounted SDK). With no SDK there, the graph says once that the restore is unavailable and shows declared versions; see "Dependency graph". |
| `DependencyGraph:FallbackSources:<n>` (none: nuget.org) | GitHub #251. The feeds (http(s) URLs or absolute folders) the restore uses when the repository's nuget.config names none, in place of nuget.org: list the internal feed a build agent normally supplies. An empty or relative entry refuses to start. |
| `DependencyGraph:NuGetOrgMirror` (none) | GitHub #251. A feed that stands in for nuget.org wherever the restore would use it, the repository's own nuget.config included, for a deployment with no route to nuget.org. |

**The runs page hides finished runs** (GitHub #116). By default `/reviews` lists only active runs: `Queued`,
`Running`, `AwaitingFixes`, `AwaitingChecks` (GitHub #282), `AtGate`, `Approved`, `AwaitingMerge`, and `Failed` within `RunsList:FailedActiveDays`.
`Merged` and `Closed` runs (closed dry runs included), and older failures, are left out on the server
(`GET /api/review-runs?active=true`), and the **Show finished** switch beside the status chips says how many
("42 finished hidden"). The choice is kept in this browser and in the address (`?finished=show` or `?finished=hide`),
so a copied link opens the same view. The KPI cards do not follow the switch: "In review" (queued, running, awaiting
fixes or at a gate) and "Waiting on humans" are about runs in progress, and "Avg rounds", "Cost today", "Per accepted
finding" and "Models in use" are over all runs, finished ones included, which their labels say.

The list is split by who must act (GitHub #226), over the runs the filters leave:

- **Waiting for me**: runs whose open gate you claimed or whose gate ask is addressed to you, and runs on your own PR
  waiting on you, the author. The count is in the page title (`(2) Reviews`) and on the **Sections** switch.
- **Waiting for <team>**: one section per team of yours (from `GET /api/review-me` `teams`: the sign-in groups or
  `Review:Viewers`) that owns the change (its resolved code owners), with runs waiting on a person. **Pick up** claims the
  gate (`POST /api/review-gates/{id}/assign` with your login): the run moves to your "Waiting for me", and the rest of the
  team sees it as "claimed by you". A run owned by two of your teams is in both sections. With no team membership known, every
  owner team gets a section.
- **Waiting for anyone**: runs waiting on a person that no team of yours owns.
- **Everything else**: runs waiting on the bot or another author, running, or finished, in the table or board, collapsed by
  default.

Each section shows its count and collapses; **Flat list** returns to the single grid. Both choices are kept per person in
this browser.

**`Review:Auth`** (sign-in, section 7.1)

| Key | Meaning |
|---|---|
| `Mode` (`None`) | `None`: no sign-in. `GitHub`: sign in with GitHub. Any other value, or `GitHub` without a client id and secret, stops the server at startup. |
| `ClientId` | The App's Client ID (`Iv23…`), or an OAuth App's client id |
| `ClientSecretConfigKey` (`Review:Secrets:GitHubOAuthClientSecret`) | The key that holds the client secret |
| `AllowedLogins:<n>` (none) | Logins that may sign in and decide gates on every repo |
| `RequiredRepoPermission` (`write`) | The least access to a reviewed repo that lets someone sign in and decide its gates: `read`, `triage`, `write`, `maintain` or `admin`, in that order (read from GitHub's `role_name`, so `maintain` refuses a writer; CARD-2196). `none` lets anyone with a GitHub account in. |
| `SessionHours` (168) | How long a session lasts after its last use |
| `KeyRingPath` (none) | A folder for the keys that protect the sign-in cookies. Absent: the server's own data-protection key ring (`DataProtection:KeyRingPath`), which in a Linux container makes no keys without a certificate. Set it in Docker; the review compose file does. |
| `WebBaseUrl` (`https://github.com`), `ApiBaseUrl` (derived) | For GitHub Enterprise Server: `https://<host>`; the API root then defaults to `https://<host>/api/v3` |

**`Review:CodeHosts`**

| Key | Meaning |
|---|---|
| `Hosts:<id>:Kind` (`GitHub`) | Host type. The ids `github` and `local` exist by default. |
| `Hosts:<id>:BaseUrl` (`https://api.github.com`) | API root; for Enterprise Server, `https://<host>/api/v3` |
| `Hosts:<id>:App:AppId`, `App:InstallationId`, `App:PrivateKeyConfigKey` (`Review:Secrets:GitHubAppPrivateKey`) | App sign-in, used when both an AppId and a key are present |
| `Hosts:<id>:TokenConfigKey` (`Review:Secrets:GitHubToken`) | Token sign-in, used when there is no App |
| `Hosts:<id>:UpdateMethod` (`rebase`) | How Antiphon brings a PR branch up to date: `rebase` or `merge` |
| `Hosts:<id>:TimeoutSeconds` (30) | Per-request timeout |
| `Repos:<n>:Repo`, `Host`, `LocalPath` | Maps a repo to a host id (default `github`) |

**`Review:Agents`** (the reviewers, section 5.1)

| Key | Meaning |
|---|---|
| `Transport` (`delegation`) | `cli`, `api` or `delegation`. Any other value stops the server at startup. |
| `GroupTransports:<group>`, `Repos:<n>:Transport`, `TierTransports:<tier>` | GitHub #173: the transport per reviewer group, repo or tier, over `Transport`. Precedence: the run's own (an eval variant's `reviewerTransport`), group, repo, tier, instance. |
| `Api:Dialect` (`anthropic-messages`), `Api:BaseUrl`, `Api:Model`, `Api:Models:<tier>`, `Api:ApiKeyConfigKey`, `Api:Provider` (`review-api`), `Api:MaxOutputTokens` (16000), `Api:Effort`, `Api:*PricePerMillionUsd`, `Api:MaxParallel` (4) | GitHub #173: the `api` transport: each reviewer group is a direct model API call (`anthropic-messages` or `openai-chat`, through the LLM proxy) with the same brief and pack. `anthropic-messages` puts `cache_control` breakpoints after the pack's shared section and after the group's checks, and `PrefixWarmup` lets the first group write the cache before the rest start. The key is read per call from a credential profile's `Providers:<Provider>` entry, else `ApiKeyConfigKey`. Usage keeps the split (uncached, cache write, cache read, output, thinking), the cost is the proxy's `x-litellm-response-cost` header, else the price table, and each call has its own record. |
| `Api:Tools` (false), `Api:MaxToolOutputChars` (20000) | GitHub #173: the Antiphon-run tool loop: the model may call `Read(path, start_line, end_line)` and `Grep(pattern, glob)`, run read-only in a checkout of the head (as `cli` reviewers get it; `..`, absolute paths, `.git` and links refused, output capped), under `Review:Reviewers:Limits`. `Tools: true` runs it on every call (the same as `ToolLoop: on`). |
| `Api:ToolLoop` (`plan`) | GitHub #173 follow-up: when an `api` reviewer call runs the tool loop. `plan`: single shot, unless the run's context plan (`Review:ContextPlan`, #172) says the pack is insufficient: a changed production file or a caller or consumer of the changed code is summarised, skipped or unreadable, or the caller search was cut short (`MaxRelatedFiles`, or no file listing at the head). With no plan (the plan off, per-check packs) the call is single shot, as before. `on`: every call; `off`: never. An eval variant's `reviewerToolLoop` wins for its runs. The packs node summary says `Pack coverage: sufficient` or `insufficient` with why; each reviewer's output keeps `toolLoop` (`on`, the mode and the reason), its output artifact has a `Tool loop:` line, and the fan-out's group records carry it with the reviewer's turns and tool calls. |
| `Repos:<n>:Repo`, `LocalPath`, `Project`, `ProjectId` | Where reviewers get a checkout: a clone for `cli`, or an Antiphon project for `delegation` |
| `MirrorRoot` (none) | `cli` only: a folder for the server's own clones. A GitHub repo with no `LocalPath` gets a bare mirror at `<MirrorRoot>/<owner>/<name>.git`, made on its first review. Without it, such a reviewer gets no checkout, only the diff. |
| `Cli:Command` (`claude`), `Cli:Models:deep` (`claude-opus-5-5`), `Cli:Models:standard` (`claude-sonnet-5-5`), `Cli:Models:cheap` (`claude-haiku-5-5`), `Cli:MaxParallel` (2) | The `cli` transport |
| `Tiers` (`cheap`, `standard`, `deep`) | GitHub #143: the named reviewer tiers, least capable first. A tier with no model or level row falls back to the next tier up the list that has one ([Choosing the reviewer model per check](#choosing-the-reviewer-model-per-check-github-143)). |
| `Cli:Profile` (`claude-code`), `Cli:GroupProfiles:<group>`, `Repos:<n>:CliProfile`, `Cli:Profiles:<name>:Command`, `Cli:Profiles:<name>:Models:<tier>`, `Cli:Profiles:<name>:DefaultModel` | GitHub #120: which agent CLI the `cli` transport runs (section 5.1, [CLI profiles](#cli-profiles)). An unknown profile, or one that cannot stay read-only, stops the server at startup. |
| `Kind` (ClaudeCode), `Levels`, `Runner`, `ExpectedMinutes` (20) | The `delegation` transport |
| `TimeoutMinutes` (90), `InlinePackMaxChars` (16000) | Both transports |
| `EstimatePricePerMillionUsd` (3) | GitHub #279: the rate that prices a stopped reviewer call's tokens when nothing else does. That means no price table priced them and no earlier priced call of the same model gives a rate. The rate is per million fresh input tokens. Cache writes cost 1.25 times it, cache reads a tenth of it, and output five times it. The cost is flagged `estimate`. It must be above 0, or the server stops at startup. |

**Superseded spend** (GitHub #279). A push (or a close) can supersede a round while its reviewer calls are still running. Each of those calls is stopped, and what it spent so far goes on its retired execution, into the run's `costUsd` and into `costSupersededUsd`.

- `cli`: the usage the stream reported.
- `api`: the turns the provider answered.
- `delegation`: what the retired task recorded.

When part of a call's usage is unknown, it is estimated and the call's `costSource` is `estimate`:

- No usage was reported yet. The prompt's length is used, at about four characters a token.
- A request was in flight. For `cli`, Claude Code had sent tool results back. For `api`, a turn was awaiting its answer. The previous turn's input counts as read again from the cache, and the new part (its output and the tool results) counts as fresh input.
- Tokens have no price. They take the rate of a recent priced call of the same model, else `EstimatePricePerMillionUsd`.

A call that never reached its model call spent nothing.

**`Review:Reviewers`** (GitHub #143: per-folder and per-category reviewer models, section 5.1)

| Key | Meaning |
|---|---|
| `Paths:<check-folder-glob>:Tier`, `:Chain`, `:Profile` | The model for checks whose folder matches the glob. Exactly one per row. |
| `Categories:<category>:Tier`, `:Chain`, `:Profile` | The model for a category's checks. Exactly one per row. A check's own `model:` front matter and a matching path win. |
| `Paths:...:Fallback`, `Categories:...:Fallback` | GitHub #153: with `Chain` only, the tier whose reviewer answers when the chain gives no usable answer. |
| `ChainFallback` | GitHub #153: that tier for every chain route that names none. Unset (default): the reviewer fails. |
| `PrefixWarmup` | In each run iteration, `auto` (default) selects one lead per CLI profile and model or per API provider, dialect and model. Before taking a slot, followers wait for the lead's first CLI output or API response, the lead's end without output, or their own timeout. `off` bypasses warm-up entirely. |
| `PrefixWarmupMaxWaitSeconds` | Each follower waits up to **120 seconds** by default to allow for large packs. Set `20` to restore the previous limit. Set `0` to proceed immediately while keeping lead measurements in `auto` mode. |
| `PrefixAsSystemPrompt` | GitHub #162 follow-up: `auto` (default) or `off`. With `auto` the shared prefix is its own cached block: appended system text for the `claude-code` CLI profile (`--append-system-prompt-file`, only the group's part on stdin), a second system block with a breakpoint for the `api` transport's `anthropic-messages` dialect. `off`: the whole brief is one user block, as before. |
| `CacheAffinity`, `CacheAffinityHeader` | GitHub #162 follow-up: the routing key every reviewer call carries so a load-balancing gateway keeps the reviewers that share a prefix on one backend (each backend has its own prompt cache): `pack` (default, a hash of the shared prefix), `run` (the run id) or `off` (no header), in the header `x-session-affinity` (a request header on the `api` transport, an `ANTHROPIC_CUSTOM_HEADERS` line for the `claude-code` CLI profile). The gateway must be set up to route on it; a gateway that ignores the header is unaffected. |
| `Session` (`per-group`), `FreshSessionForOwn` (`false`) | GitHub #270: `per-group` runs every reviewer group as its own one-shot CLI call, all at once. `shared` runs the groups on the same `claude-code` CLI profile and model one after the other as follow-up prompts in one resumed Claude Code session (`--session-id`, then `--resume`): bin-packed groups first, then `own` groups, then bypass groups. The first group sends the whole pack; each later one only its own checks after a short preface, with the same shared prefix as system text, so the pack, the files already read and the earlier turns are read from the prompt cache. Each follow-up still answers in `review-findings/1` for its own checks; the fan-out records each group's session (`session`: id, `resumed`, `after`, and a `note` when it had to start a new one) and its prompt cache read and write beside its cost, turns and tool calls. A follow-up's tokens and cost are its own: on a resume Claude Code reports `modelUsage` and `total_cost_usd` for the whole session so far, so the main model takes the result's own `usage` and the CLI's cost shrinks in the same proportion (GitHub #339). A group that cannot resume (the earlier group failed or was capped, the CLI refused the session, an answer did not parse) starts a new session with the whole pack. Groups on a completion chain, the `api` or `delegation` transport, another CLI profile, a shadow replica, and a chain of one keep their own call. Session calls are never served from or written to the model-call cache. `FreshSessionForOwn`: each `own` group gets a fresh context instead of following the session. GitHub #342: `fork` chains the same groups (the same eligibility, `FreshSessionForOwn` included), but no group follows another. A base call per chain (`--session-id`, a UUID fixed by run, iteration and chain) sends the shared prefix as system text, the whole pack included, and asks only for the word `ready`, so it is the one call that writes the pack to the prompt cache. Then every group of the chain runs at once, up to `Review:Agents:Cli:MaxParallel`, as a fork of it (`--resume <base> --fork-session`) with the same system text, tools and model and only its own part (its diff shard and checks) on stdin. So each fork reads the pack from the cache and sees the base and its own turns only, never another group's. The first fork of a chain runs the base call and the others wait for it to finish; a fork group skips the prefix warm-up (the base is the warm-up). Each fork records only its own tokens and cost. The base call's cost goes on the fan-out node (its `costUsd`), so the run's cost is still the sum of its nodes, the base plus the forks. A fork that cannot resume runs on its own with the whole pack, in a session of its own (its `session.note` starts `forking the chain's base session`); a resume that finds no conversation stops sharing for the run, as with `shared`. The fan-out's `forkChains`, the collate output's `forkChains` and `forkFallbacks`, and a `Fork sessions:` line in the collate summary report each chain's base session, its cache write and cost, and each fork's cache read, write and uncached input. A fork that wrote more cache than it read (it wrote the pack again: a cache miss) is flagged there and is a fan-out warning. An eval variant's `reviewerSession` overrides `Session` per run. Live: an override applies on the next fan-out pass. |
| `ForkMaxBaseAgeSeconds` (`240`) | GitHub #342: with `Session` `fork`, the oldest a chain's base session may be when a fork starts, kept under the provider's five-minute cache lifetime. An older base first gets one cheap throwaway fork (`Still there? Reply with the single word: ready`), which reads the pack back from the prompt cache and so keeps it there; its cost goes on the fan-out node like the base's. `0` never refreshes. Must not be negative. Live. |
| `SessionConfigDirectory` (empty) | For `shared` and `fork` sessions, set this to an absolute, writable Claude Code config directory. It takes precedence over `CLAUDE_CONFIG_DIR`. With neither set, the CLI uses `~/.claude`. If the server cannot write there or create it and no `.credentials.json` sign-in is present, reviewer sessions use `<work root>/claude-config`. The server warns once at startup about this private folder because it does not copy the default `settings.json`. Environment credentials still apply. If an override points to an unwritable folder, or a sign-in keeps the CLI in an unwritable default folder, startup warns that sessions cannot resume. If a resume reports `No conversation found`, that group and all groups yet to start run on their own, including on later passes. The fan-out records one warning and marks those groups with `session.storeUnusable: true` and a `note`. The fan-out and each eval case score record `sessionResumed` and `sessionFallbacks` (groups meant to share that started a new session or ran on their own). |
| `Limits:MaxTurns`, `Limits:MaxInputTokens`, `Limits:MaxCostUsd`, `Limits:MaxMinutes` | GitHub #164: per-call caps on one reviewer call. Defaults: 100 turns and 30 minutes, no token or cost cap (about 3x the p95 of normal calls, which take 8 to 32 turns and a few minutes, so they never touch one). 0 turns a cap off. Overrides, most specific first: `Limits:Groups:<group>` (the key, or its name before `@`), `Limits:Chains:<chain>`, `Limits:Models:<model>`, `Limits:Tiers:<tier>`. Claude Code gets `--max-turns` and `--max-budget-usd`; other caps stop the call on the stream's running totals (input tokens; cost when a `Review:Providers` price row prices the model; Codex tool calls as turns) or the clock, killing the process tree as the timeout does. A capped call is not a failure: the findings its partial output holds are kept, the reviewer node is `capped` with the reason and the call's totals (node panel, `ShowCost` footer, eval report), and the fan-out warns. A chain-routed group gets `MaxMinutes` only (a chain entry is one completion with no tools) and goes to its fallback tier when capped. Delegated reviewers are not capped. |

`Review:Policy:RoutedGrouping` (GitHub #153): `split` (default), `absorb` or `merge`; how routed checks are grouped (section 5.1).

`Review:Policy:BaseMovedScope` (GitHub #163 and #347) applies when the base tip changes, the author rewrites history or
the head takes in base commits. A merge counts even when both reviews saw the same base tip. Delta reports how many
base commits the head picked up when it can measure that count. The default, `interdiff`, compares the previous and
current PR patches file by file. It reviews new or changed patches, ignoring whitespace, hunk offsets and changes to
context lines. If either diff is unavailable, delta explains why it reviewed the whole change. Set `full` in any policy
layer, including a single repo, to review the whole change in all these cases. Fix-verify still checks open findings
against the author's own commits.

On ordinary pushes, delta keeps only paths in the current PR. It warns when GitHub omits a file list or returns a
possibly truncated comparison (300 files). An incomplete increment triggers a whole-change review unless the round
already calls for an interdiff. If the current comparison is incomplete, delta reads the paged PR file list. A pinned
range or a review without a PR cannot use that live list, so the step fails with `TooLarge`.

**`Review:Trace:Propagation`** (GitHub #129: reviewers join the run's trace)

| Key | Meaning |
|---|---|
| `Enabled` (false) | Launch each reviewer with `TRACEPARENT` = `00-<trace id>-<span id>-01`, where the trace id is the run id and the span is the reviewer's `invoke_agent` span, with the same ids as `GET /api/review-runs/{id}/trace` (GitHub #112). Off: the reviewer's command line and environment are exactly as before. A `cli` reviewer gets it in its process environment, whatever its CLI profile. A `delegation` reviewer gets it in its task's launch overlay (`LaunchEnvOverride`, next to `REVIEW_PACK_ACCESS`). Like any overlay, that makes the task start a fresh process instead of reusing a warm one. |
| `OtlpEndpoint` (none) | The OTLP/HTTP receiver (for example an OpenTelemetry Collector, `http://collector:4318`) for the CLI's own spans. It must be an absolute `http` or `https` URL with no user name or password, or the server stops at startup naming the key. No headers are sent, so use a receiver that needs no credential. |
| `CliTelemetry` (false) | Also turn on Claude Code's own beta trace export for Claude Code reviewers (a `cli` reviewer on the `claude-code` profile, or a `delegation` reviewer with `Kind` ClaudeCode): `CLAUDE_CODE_ENABLE_TELEMETRY=1`, `CLAUDE_CODE_ENHANCED_TELEMETRY_BETA=1`, `OTEL_TRACES_EXPORTER=otlp`, `OTEL_EXPORTER_OTLP_ENDPOINT` = `OtlpEndpoint` and `OTEL_EXPORTER_OTLP_PROTOCOL=http/json`. Only traces are exported: `OTEL_METRICS_EXPORTER` and `OTEL_LOGS_EXPORTER` are set to `none`, and inherited OTLP headers, per-signal endpoints and headers, and TLS client settings are cleared (`ReviewTracePropagation.InheritedOtlpSettings`), so the server's own collector settings and credentials do not reach this endpoint. `OtlpEndpoint` may not carry user information, a query or a fragment, and the startup error never repeats its value. Its spans (`claude_code.interaction`, `claude_code.llm_request`, `claude_code.tool`, ...) then nest under the reviewer's span. Requires `Enabled` and `OtlpEndpoint`; `CliTelemetry` without an endpoint stops startup. Codex reads its trace exporter only from an `[otel]` section in its `config.toml`, which Antiphon does not write, so a Codex reviewer gets `TRACEPARENT` alone. |
| `IncludeContent` (false) | With `CliTelemetry`, set `OTEL_LOG_USER_PROMPTS=1` and `OTEL_LOG_TOOL_DETAILS=1`, so prompts and tool details reach the endpoint. Off: both are cleared, including any inherited value. |

This section only points the reviewer CLI's own spans somewhere. Antiphon's own run spans go out through
`Review:Trace:Otlp` below (GitHub #125), or can be loaded by hand from `GET /api/review-runs/{id}/trace`. Either way the CLI's
spans hang off the reviewer span by id.

**`Review:Trace:Otlp`** (GitHub #125: the run's spans to an OTLP receiver, off by default)

| Key | Meaning |
|---|---|
| `Enabled` (false) | Export review run spans. Off: the exporter reads nothing and sends nothing. |
| `Endpoint` (none) | The OTLP/HTTP base URL, as for `OTEL_EXPORTER_OTLP_ENDPOINT`. The exporter adds `/v1/traces`. For example: `http://collector:4318` (an OpenTelemetry Collector or Jaeger), `http://phoenix:6006` (Phoenix, with `http/protobuf`), or `https://cloud.langfuse.com/api/public/otel` (Langfuse). It must be an absolute `http` or `https` URL with no user name, password, query or fragment. It is required with `Enabled`. A bad value stops the server at startup; the error names the key and never repeats the value. |
| `Protocol` (`http/json`) | `http/json`, or `http/protobuf` (binary protobuf, written without a protobuf package). `grpc` is not supported and stops startup. To reach a gRPC-only receiver, relay through a Collector. |
| `HeadersConfigKey` (none) | The configuration key that holds the request headers, in the `OTEL_EXPORTER_OTLP_HEADERS` form `name=value,name2=value2`, with percent-encoded values. For example, set it to `Review:Secrets:OtlpHeaders`, then put `Authorization=Basic%20<base64 of public:secret>` there for Langfuse, through user secrets or the environment (`Review__Secrets__OtlpHeaders`), never in `appsettings.json`. The value is read at startup and never logged. It is sent only to `Endpoint`, never to a reviewer. A key with no value, or a value that is not in that form, stops startup without repeating it. |
| `IncludeContent` (false) | Also export free text: node summaries (`antiphon.summary`), a failed node's status message, warning messages, and session tool arguments. Off: those are removed. Ids, names, kinds, times, outcomes, models, usage, cost and counts still go. |
| `IncludeSessions` (false) | Also export each delegated reviewer's session spans (`chat` and `execute_tool`, GitHub #127) under its `invoke_agent` span. |
| `ReconcileOnFinish` (false) | When a run finishes, send its whole trace again, not just the root and iterations. This repairs anything a failed export or a long outage lost. |
| `PollSeconds` (5), `StartupLookbackMinutes` (60) | How often to scan for new completions, and how far back the first scan after startup looks |
| `TimeoutSeconds` (10), `MaxAttempts` (5), `InitialBackoffMilliseconds` (500), `MaxBackoffSeconds` (30) | Per request. The exporter retries 408, 429, 502, 503 and 504 responses, transport errors and timeouts, doubling the delay up to the cap. It uses a `Retry-After` header instead when the header's wait fits under the cap. Any other status is not retried. After the last attempt the spans are dropped and counted. |
| `MaxSpansPerRequest` (512), `MaxNodesPerPass` (500) | Batch limits. A larger span set is sent in several requests, and the next scan picks up the remaining completions. |

How it works:

- **What is sent and when.** When a node execution completes, the exporter sends that execution's spans: the node span, its
  chain-call spans and, with `IncludeSessions`, its session spans. These are exactly what `ReviewTraceMapper` gives
  `GET /api/review-runs/{id}/trace`, with the same trace and span ids, so they line up with `TRACEPARENT` and with a manual
  export. A fan-out's items are their own executions and are sent when each one completes. The root and iteration spans are
  sent when the run finishes, because only then do they end. Until then a backend shows the node spans under a parent that
  has not arrived yet.
- **Durability, with no new table.** The exporter scans committed review state: node executions with a new `CompletedAt`, and
  runs with a new terminal status. So a span is never sent before its state change has committed. The scan position is kept
  in memory. After a restart the exporter looks back `StartupLookbackMinutes` and sends that window again with the same ids;
  backends that key spans by id (Langfuse, Phoenix) keep one copy. A completion older than that window when the server comes
  back is not sent unless `ReconcileOnFinish` sends the whole trace later. A finished run that is updated again, or a retried
  node, is sent again under the same ids. With several server replicas, each replica exports.
- **No effect on runs.** The exporter is its own background service. It only reads, never takes part in the executor's
  transaction, and treats every failure as something to log by type and count. A failure never changes, delays or fails a run.
- **Metrics** (meter `Antiphon.Review.Trace`):
  - `review.trace.otlp.spans.exported`
  - `review.trace.otlp.spans.dropped`, tagged with `reason`: `rejected` or `exhausted`
  - `review.trace.otlp.export.failures`, tagged with `reason`: `http_<status>`, `timeout`, `transport`, `error`, `map` or `pass`
  - `review.trace.otlp.export.lag`, a histogram in seconds from the completion to the receiver's acceptance, tagged with
    `kind`: `node` or `run`
- **Logs** carry the run id, span count, reason and attempt. They never carry the endpoint, headers or span content.
- **Relationship to `Review:Trace:Propagation:OtlpEndpoint`.** The two sections are separate. Both may name the same
  Collector; propagation's endpoint takes a base URL in the same form. The exporter never reads propagation's endpoint, and
  propagation never sends the exporter's headers to a reviewer.

**`Review:Trace`** (GitHub #124: the run page's Trace tab, [details](#the-runs-trace-the-trace-tab-github-124))

| Key | Meaning |
|---|---|
| `ViewerUrl` (none) | The external trace viewer, as a URL template such as `https://phoenix.example.com/projects/review/traces/{traceId}`. The trace (What happened, then Trace) replaces `{traceId}` with the run's trace id and shows an **Open in Phoenix/Langfuse** button. It must contain `{traceId}`, no other `{...}` placeholder, and be an absolute `http` or `https` URL with no user name or password; otherwise the server stops at startup naming the key. Every review viewer receives it, as `traceViewerUrl` on `GET /api/review-me`. |

**`Review:Decisions`** and **`Review:Completions`**: see section 5.

**Review trigger policy**

`Review:Triggers:Defaults` sets the instance rule. The built-in defaults are `start: auto`,
`updates: auto`, `updateDebounceSeconds: 120`, and `commandsOnUnenrolledRepos: true`.
`Review:Polling:Repos` enrolls the configured repositories and supplies their existing filters as
read-only repo rules. A database enrollment can turn polling off for a configured repository.
Rules inherit field by field from instance, org, team, repo, PR author and PR overrides.
Database values take precedence over configuration values at the same scope. `requireLabel`
sets `start: label` and the label to require. The default opt-in label is `antiphon:review`.

The layer team applies to every PR in its repository. Set it explicitly or let the server use the
team owner from the last `*` line in the active CODEOWNERS file on the default branch. The default
is cached for a day and refreshed when a default-branch push reports a CODEOWNERS change. A team
rule with `"appliesTo":"authors"` also applies when the PR author is an active member. Author teams
apply in slug order, then the layer team applies last. Explain reports conflicting fields and
which team won. The configured GitHub credential needs permission to read team memberships.
Membership results expire after six hours and membership or team webhooks invalidate cached results.

Use `"lockedFields":["allowSkipLabel"]` with `"allowSkipLabel":false` on an instance, org, team or
repository rule to require a reason for a skip. A more specific rule cannot change a locked value
unless it is the PR author's user rule with a non-empty `reason`. A plain `antiphon:skip` label still
works when allowed. With the skip label locked off, Antiphon asks for a reason and evaluates the
PR normally.

The PR author or a trusted commenter can use these commands.

| Command | Effect |
|---|---|
| `/antiphon skip <reason>` | Stops new reviews and rounds on this PR. An existing run keeps its current state and shows the skip reason. The command works with or without the skip label. |
| `/antiphon unskip` | Removes the skip override and re-evaluates the PR under its normal policy. |
| `/antiphon pause [reason]` | Pauses automatic updates for this PR. The reply names the actor, includes any reason (up to 500 characters) as inert text and explains how to resume. Pushes still update a tracked run and can mark it behind. |
| `/antiphon resume` | Removes the per-PR pause and restores the inherited updates setting. |

Antiphon acknowledges these commands in the PR conversation. Overrides record the affected rule
revision, fields, reason and actor. The rule's override history includes removed overrides.

CARD-2540 (GitHub #297): the run page pauses and resumes automatic rounds too. **Pause auto re-review** takes an optional
reason and comments on the PR with who paused it, why (as inert text: one line in a code span, no mentions), and how to resume. While a PR is paused, the run page shows a
"⏸ Auto re-review paused by …" banner with **Resume**, and the queue and runs list show a ⏸ badge. A push starts no
round, and the "behind" notice names the pause. It shows the short commit SHA and, when the code
host can count them, how many commits the current head adds since the last review. Later pushes
update that same PR comment on hosts that support edits. When the head has moved past the last review, **Review latest
changes** starts a round on the current head whether or not the PR is paused, and a paused PR stays paused.
Choose **Resume** on the run page to confirm and optionally explain why. The Resume decision
records the reason, and the PR comment shows it as inert text. Both actions allow up to 500 characters.
GitHub #297: the pause can also resume by itself (**Resume automatically**: in 1 or 4 hours, tomorrow or next Monday at
09:00); the banner, the badge and the PR comment say until when, and automatic rounds come back within a minute of it. While
paused, a new head's `antiphon/approval` status says "Automatic review paused by …", the banner and **Review latest changes**
say how many commits are new since the last review, and `paused:true` filters the queue and the runs list.

On your own PR or one you review, open **Automatic rounds** in the queue row and choose **Pause**
or **Resume**. The dialogs take the same optional reasons as the run page. After you confirm,
the row updates its pause badge and offers the other action. Dry runs, finished runs and runs
without a pull request have no such menu.

At a human review or approval gate, **Review latest changes** records **Another round** under your name
and starts one round on the latest head. This works from the run page, queue and runs table, including
after a push while automatic rounds are paused. The pause stays in effect. Hover a disabled button or timer
to see why you cannot decide. If the workflow omits **Another round**, open the gate to see its choices.
A push never closes the bot-round-limit gate.

**Sync from code host** (formerly Refresh) and completed checks follow the same automatic update policy as pushes.
While updates are paused or off, they leave new commits and base moves for later and keep failed runs
from retrying. Checks on the reviewed head can still finish. **Request review round** stays for a custom round with a steer.

In **Review repos**, follow a repository's layer team link to open the team's rule, its
repositories, and its **Overrides** history. **Rules by layer**, at the top of every rule page and in Explain, shows what the
instance, organization, team and repo each set and which value counts. The rule editor shows which upstream rule
locked a field. In **My review settings**, enter an override reason before saving a value
for a locked field. The team's history shows the affected fields, actor, reason, PR or
user scope, and when the override was recorded or removed.

Use the same review sign-in or header/default viewer as the other review endpoints.

| Endpoint | Request and result |
|---|---|
| `GET /api/review-triggers/repos?state=enrolled\|seen` | Lists enrolled or recorded unenrolled repositories. Event-based discovery arrives in Phase 1b. |
| `PUT /api/review-triggers/repos/{repositoryId}/enrollment` | Sets `{"enrolled":true}` or `{"enrolled":false}`. For a repo absent from the catalogue, include `"repo":"owner/name"`; the server verifies that name against the supplied identity. |
| `PUT /api/review-triggers/repos/{repositoryId}/layer-team` | Sets `{"team":"org/team"}` or restores the CODEOWNERS default with `{"team":null}`. |
| `GET /api/review-triggers/rules/{scope}/{key}/overrides` | Lists active and removed overrides in newest-first order. |
| `GET /api/review-triggers/rules/{scope}/{key}` | Reads the database rule or configuration rule at the requested scope. |
| `PUT /api/review-triggers/rules/{scope}/{key}` | Replaces the scope's database settings with the supplied fields, for example `{"start":"label","optInLabel":"review-me"}`. |
| `DELETE /api/review-triggers/rules/{scope}/{key}` | Removes the database settings at this scope and retains the revision history. |
| `GET /api/review-triggers/rules/{scope}/{key}/revisions` | Lists database revisions with actor and timestamp. |
| `POST /api/review-triggers/explain` | Evaluates `{"repo":"owner/name","pr":42}` or hypothetical `facts` with author login, draft flag, base ref, labels, head SHA and optional changed paths. Returns the decision, reason, effective values and field provenance. For an identified PR it also returns the latest 25 retained approval events. `requests` says what a team's review request, one made from CODEOWNERS and a mention would do (GitHub #397). |

Use `default` for the `instance` key, the owner for `org`, the URL-encoded `org/team` for `team`,
the code-host login for `user`, and the URL-encoded repository ID returned by the repos endpoint
for `repo`. Instance and org writes require an instance review operator. Team members and instance
operators can edit team rules. Repository writers, layer-team members and instance operators can
change enrollment and repo rules. Repository write access or instance review operator access can
assign the layer team. Users can write their own rule. Decisions are retained for 30 days.

**`Review:Polling`**

| Key | Meaning |
|---|---|
| `Enabled` (false), `IntervalSeconds` (120, minimum 30) | The poll timer. `POST /api/review-polling/poll` runs a pass even when the timer is off. |
| `CommandPrefix` (`/antiphon`) | The prefix for PR comment commands (section 7.5) |
| `Repos:<n>:Repo` | A repo to watch, as `owner/name` |
| `Repos:<n>:BaseBranches` (all), `IncludeDrafts` (false), `SkipLabels` (`antiphon:skip`), `RequireLabel` (none), `IncludePaths` (none), `ExcludePaths` (none), `PathMatch` (`any`) | Which PRs get a review (section 4.2) |
| `ChecksRefreshSeconds` (120, minimum 30, 0 off) | CARD-2535. Reads up to 10 runs waiting on checks again each interval, rotating through them, whether or not `Enabled` is on: green checks approve with no check event and a passed `ChecksTimeoutMinutes` deadline times out. About 3-4 code-host calls per run read. |
| `SyncThreads` (true) | GitHub #64. Each pass also reads the PR threads of open runs that have nothing to refresh: replies, resolved threads and other reviewers' comments. That is one thread read per run per pass. |
| `AcknowledgeSuccessWithComment` (false) | GitHub #234. An accepted `/antiphon review` or `/antiphon recheck` gets the 👀 reaction and the pending `antiphon/review` status only, with no conversation comment (the round summary shows any steer). `true` also posts the old reply, `Review started, round 1 queued.` or `Round 2 queued, steer: ...`. A refused or failed command always gets its reply and a 😕 (`confused`) reaction. |

#### Repository trigger policy, selectors and budgets

Enrolled repositories and repositories with tracked PRs can supply a `triggers` section in
`.antiphon/review/policy.yaml` on the default branch. This example requires an opt-in label on PRs targeting `main`.

```yaml
triggers:
  start: label
  optInLabel: antiphon:review
  includeDrafts: false
  baseBranches: [main]
  maxRunsPerDay: 20
```

To leave out PRs from service accounts, such as a dependency bot that adds no label, set
`skipAuthors` on an instance, organization, team or repository rule (or in this file), for example
`skipAuthors: ["dependency-bot", "*[bot]"]`. `*` and `?` are wildcards and case is ignored.
`onlyAuthors` does the reverse and reviews only the listed authors. Both read the author login from
the webhook payload, stop automatic starts only (a `/antiphon review` command still works), and the
decision names the rule that excluded the author.

To keep very large PRs from starting on their own, set `maxChangedFiles` and/or `maxChangedLines`
(additions plus deletions). An oversized PR then waits for `/antiphon review`, or, with
`sizeAction: label`, for the opt-in label.

The file applies after the database repository rule and before the author's user rule. Enrollment
and locks remain under Antiphon's control. Default-branch pushes that touch `.antiphon/` refresh
the file, and reconciliation checks it hourly. The repository rule page and PR explanation show the
file SHA, its parsed settings and any warnings. When parsing fails, the last valid settings stay
in effect and the parse error appears beside them.

Organization and team rules can filter repositories using a topic, a custom property, or both.
When both fields are set, the repository must match both. For example, the selector
`{ "topic": "service", "customProperty": { "name": "tier", "value": "critical" } }`
matches service repositories with a critical tier. Organization rules can also set
`enrollBySelector` to enroll matching repositories automatically. When a repository stops matching,
Antiphon removes enrollment owned by that selector. The repositories page shows the metadata and
which enrollments came from a selector.

A selector can also match on the layer team: `{ "layerTeam": "acme/payments" }` matches repositories
whose layer team (set on the repository, or the first owner on the CODEOWNERS `*` line) is that team.
With `enrollBySelector`, an organization rule then enrolls every repository a team leads, and a
CODEOWNERS change that hands the repository to another team removes that enrollment. Explain shows
which selector enrolled the repository.

Set `maxRunsPerDay` on an organization, team or repository rule to cap automatic starts each UTC
day. Every applicable scope must have capacity. A repository file can set a lower repository
limit. The rule editor shows today's usage. When a qualifying PR hits a limit, Antiphon records an
ignored decision and posts one comment on that PR. The author can still request a run with
`/antiphon review`. Existing runs and new rounds continue.

`maxUsdPerDay` caps the model cost recorded in the scope each UTC day, and `maxRoundsPerDay` caps
automatic rounds (a new run's first round counts). Past either, new PRs wait for `/antiphon review`
as above, and a push to a tracked PR updates its run without starting a round until
`/antiphon recheck`. Runs already working finish.

**Cap notices (GitHub #303).** Whoever runs the instance hears when a cap stops automatic reviews, and before it does:

- The first refusal of a scope's day opens a notice and publishes `review.cap.reached` (outbox, with Kafka review events on).
  Later refusals that day count on it (`blocked`); the event never repeats within the day, and a restart does not send it again.
- On an organization, team or repository rule, `notifyAtPercent: [80, 100]` publishes `review.cap.warning` once per UTC day when
  today's runs, rounds or spend reach each percentage of that scope's `maxRunsPerDay`, `maxRoundsPerDay` or `maxUsdPerDay`.
  `notifyAtUsd: 150` warns once per day when the scope's spend reaches $150.
- On the instance rule (`/api/review-triggers/rules/instance/default`, or configuration), `notifyAtPercent`, `notifyAtUsd`
  and `notify` are the defaults of every organization, team and repository scope, field by field, so a warning meant for every
  team is written once: a scope with a daily cap and no percentages (or no USD threshold) of its own takes the instance's, and a
  scope whose rules name no `notify` target sends its notices to the instance's. A stored instance rule overrides the configured
  one. User rules still refuse them.
- A credential profile takes `NotifyAtPercent` (of `SpendCapUsd`) and `NotifyAtUsd` the same way. `GET /api/review-runs/credential-profiles`
  shows each profile's `notifyAtPercent`, `notifyAtUsd` and `notify`. A refused or fallen-back step
  opens the profile's `review.cap.reached` (stored credentials too). The window is rolling, so a profile's notice holds until its
  spend drops back under the cap or threshold.
- When the day ends (or a profile's spend drops under its cap), a pass closes the reached notice with `review.cap.reset`, listing
  the PRs the budget skipped, so someone can run them.
- `notify: { channel: "slack:C0123", users: [alice] }` on the rule (`Notify` on the profile) also sends each notice to that chat
  channel and to the people's linked chat accounts, the way chasers do.
- The runs page and the rule editor show a banner while a cap is reached (red) or past a warning (yellow): the use against the
  cap, the reset time, the PRs skipped today, and **Run them now**, which reviews each through the normal create-run path and
  your permissions. `GET /api/review-triggers/caps` lists the open notices (skipped PRs limited to the repositories you can see);
  `POST /api/review-triggers/caps/{id}/run-skipped` runs them.
- A pass runs every minute: it opens due warnings, closes finished windows, and tells each new notice's `notify` targets.

Every event has `id`, `capKind` (`runs`, `rounds`, `usd` for a trigger budget, `credentialSpend` for a profile), `scope` (`Org`,
`Team`, `Repo`, `Profile`), `key`, `label`, `limit`, `used`, `window { kind: utcDay | rolling, day, start, end }`, `resetsAt` (the
next UTC midnight; null for a rolling window), `firstBlocked { repo, pr, runId }`, `blocked` and `at`. A warning adds `threshold`
(`80%` or `$150`). `review.cap.reset` has `reachedAt`, `blocked`, `skipped` (a count) and `skippedPrs [{ repo, pr, headSha, at }]`.
The partition key is `cap:<scope>:<key>`.

**`Review:Triggers:Kafka`** (GitHub #100): GitHub webhook events read from a Kafka topic, as an alternative to
polling. Antiphon needs no public endpoint and holds no webhook secret.

| Setting (default) | Meaning |
|---|---|
| `Enabled` (false), `BootstrapServers`, `Topic`, `GroupId` (`antiphon-review`) | The topic and consumer group. Each partition advances past a record only after its work and all earlier work in that partition have settled. |
| `SecurityProtocol` (`Plaintext`), `SaslMechanism`, `SaslUsernameConfigKey`, `SaslSecretConfigKey`, `SslCaLocation` | Connection security. Credentials are read through config keys, never inline. |
| `AutoOffsetReset` (`Latest`), `MaxMessageBytes` (16 MiB) | Where a new group starts, and the largest message fetched. |
| `Envelope:Kind` (`Raw`), `EventType` (`header:X-GitHub-Event`), `Payload` (`value`), `DeliveryId` (`header:X-GitHub-Delivery`), `Redacted` (`none`) | Where each part is. A location is `field:<dotted path>` in the value, `header:<name>`, `key`, `value` or `none`. With no event type found, the message key is used. A value that is a JSON string holding the envelope is unwrapped. For a wrapped envelope such as `{ eventType, payload, isRedacted }`: `Kind: Wrapped`, `EventType: field:eventType`, `Payload: field:payload`, `DeliveryId: none`, `Redacted: field:isRedacted`. |
| `PollingWhenHealthySeconds` (3600), `MaxLagSecondsBeforePollingFallback` (300) | While the consumer runs and is not lagging, polling slows to this reconciliation interval. When the consumer stops, fails or lags, polling returns to `IntervalSeconds`. |

The dispatcher checks enrollment and tracked PRs by immutable repository ID before calling GitHub.
An enrolled repo can start runs under its trigger rules. A tracked PR continues receiving updates even
after its repo is unenrolled, including base-branch pushes and a reopen within 30 days of a PR close.
Trusted PR commands also work on new PRs in unenrolled repos when `commandsOnUnenrolledRepos` is on
(the default). Other repositories are recorded as seen, with their last event and a rolling seven-day
PR-event count flushed in batches once a minute.

| Event | What Antiphon does |
|---|---|
| `pull_request` opened, reopened, ready_for_review, labeled, unlabeled, edited, synchronize | Evaluates that PR against its trigger rules and reads its current state when needed. Eligible PRs can start a run. |
| `pull_request` closed | Syncs the tracked run and closes or merges it from current PR state. |
| `pull_request` `review_requested` | A person with write access can request the posting login or a configured team. Antiphon reads the live head and handles the request as a command. Requests for other reviewers and `review_request_removed` are ignored. |
| `issue_comment` created on a PR | Commands share the poller's trust, claim and reply handling. Other comments reach tracked PRs. |
| `pull_request_review_comment`, `pull_request_review`, `pull_request_review_thread` | Syncs the tracked run's threads and replies. |
| `push` to a branch | Applies base-movement and update policy to tracked runs with that base. |
| `check_run` / `check_suite` completed, `status` not pending | Every open tracked PR in the repository at that commit reads its checks again. A check's named open PR also refreshes if its head has moved. Each worker checks eligibility again under the PR lock. Antiphon's own `antiphon/*` statuses are ignored. |
| Unused types, known irrelevant actions and redacted events | Ignored. |

With `updates: auto`, successive head pushes reset the per-PR `updateDebounceSeconds` window
(default 120 seconds) and start one round after the burst. With `updates: command` or `off`, the run
keeps its reviewed head and records the new head as behind. At a human gate the approval status and PR
notice point to the gate. Elsewhere they suggest `/antiphon recheck`. The next round clears the behind
state and edits the notice to show the round and head under review. Reconciliation uses the same update policy, and checks tracked PRs in unenrolled
repos individually.

#### Refresh workers: one PR's work at a time, many PRs at once (GitHub #322)

The consumer only decides what an event means: which tracked runs it touches, or which PR it may start. It hands each affected
PR's work to the refresh workers and reads the next message, so one slow refresh no longer holds every later event.

- **One lane per PR.** A PR's items run one at a time, in order. Lanes run in parallel up to `RefreshConcurrency`.
- **Locks.** An item takes its PR's lock, so the PRs of one repository refresh side by side. A command, a pause, a sync and a
  debounced round take the same PR lock. A polling pass still takes the whole repository: it waits for PR work under way, and
  new PR work waits for it.
- **Coalescing.** Each PR has at most one waiting background item. It keeps the latest base push and the latest check or
  status in order of first arrival. Both can require a live read because base policy and check refresh do different work.
  An arrival during a refresh joins the next item.
- **Priority.** A PR event (opened, a push, a re-request), a comment or command and a review go before base moves and checks,
  on the PR's lane and across lanes. Running work keeps its slot. A failed command keeps its place ahead of later commands.
- **Retries.** Only failed work retries after 5 s, then 30 s, up to `RefreshAttempts` tries. Ready checks can run
  while a base retry waits. A newer event of the same kind replaces that retry. After the last failure, polling reconciles
  the run.
- **Restart and reassignment.** Before dispatching the first record on each assigned partition, the consumer saves that
  record's offset as the restart position. If the save fails, the consumer reconnects before handing off any work.
  A duplicate delivery remembered by this process shares the original workers' completion. A restart rebuilds unfinished
  work from retained Kafka records and current tracking. Each refresh reads the live PR. Replay can repeat a completed
  operation if its offset had yet to advance. At 10,000 uncommitted events the consumer waits for the oldest.
- **Status.** `GET /api/review-triggers` keeps the consumer's `lag` (messages not yet read) apart from `refresh`: the limits,
  running and waiting items, the oldest waiting one, done, failed, retried and merged counts, p50 and p95 time per item, and
  utilisation. The runs page strip shows "N refreshes waiting" and turns amber when the oldest has waited longer than
  `RefreshBacklogWarnSeconds`.

| `Review:Triggers` setting (default) | Meaning |
|---|---|
| `RefreshConcurrency` (4) | PR lanes refreshing at once; at least 1. |
| `RefreshConcurrencyPerHost` (0) | At most this many against one code host; 0 leaves only `RefreshConcurrency`. |
| `RefreshAttempts` (3) | Tries per kind of work before it counts as failed; at least 1. |
| `RefreshBacklogWarnSeconds` (300) | The status warns once a refresh has waited this long. |
| `Mentions` (`review`) | GitHub #351: what a PR comment that mentions the bot does: `review` (a review request), `off`, or `reply` (no round yet; replies are GitHub #352). |
| `MentionLogins` (empty) | Handles that address the bot besides the posting login, for example an alias. |

These are read live, so a database override applies to the next item.

#### When triggers fall behind: an alert and timings (GitHub #321)

Thread sync reads the PR's review threads even when Antiphon has no findings of its own. In that case it skips conversation
comments, submitted review bodies and the extra PR lookup for the author's login. Otherwise it lists the PR's comments
(`issues/{n}/comments`) starting one second before Antiphon's oldest finding to include replies from that same second.
It also reads submitted reviews. For replies from anyone other than the posting bot, it checks the live PR author when
a participant lacks a trusted association or the author's dispute policy is `accept` or `hold`. If that lookup fails,
owners, members and collaborators can still answer findings, but no reply gets the author's dispute policy.

The fix check and layer evidence recovery also read comments per PR. The polling pass still reads repository-wide comments
to discover commands across PRs and recover pending acknowledgements.

The operator hears when triggers fall behind. Behind is any of: the consumer is not healthy, more than `LagMessages` messages
wait, the newest message consumed was produced over `NewestMessageMinutes` ago while messages wait, or a refresh has waited past
`RefreshBacklogWarnSeconds`. Once that holds for `ForMinutes`, one notice goes out: a `review.triggers.behind` event (with
Kafka events on) and a chat message to `Channel` and to each of `Users` (their personal chaser channel). When it clears, one
`review.triggers.recovered` event and message follow. Both events carry `behindSince`, `at`, `reasons` and `text`, with partition
key `triggers:health`.

| `Review:Triggers:Alert` setting (default) | Meaning |
|---|---|
| `Enabled` (true) | Watch at all, while Kafka triggers are on. |
| `LagMessages` (500), `NewestMessageMinutes` (10) | The lag and the age of the newest consumed message that count as behind. |
| `ForMinutes` (15) | How long it must stay behind before the notice. |
| `Channel`, `Users` | Where the notices go, as a cap notice's `notify` (GitHub #303). |

For each successfully applied event, the dispatcher measures routing, any ledger write and the handoff to refresh workers.
The timer stops at handoff, so it excludes worker execution. For direct calls it runs until inline work finishes.
The log includes the event type, repository and tracked-run count. Durations over one second log at Information, otherwise at Debug.
The `Antiphon.Review.Triggers` meter has `antiphon.review.triggers.handle_duration` (seconds, by `event`) and gauges for the
consumer's `lag` and the refresh workers' `refresh_waiting`, `refresh_running` and `refresh_oldest_waiting`.

#### The pending round: when it starts, a maximum wait, restarts (GitHub #308)

A debounced round is kept on the run, not only in the server's memory:

- **Where it shows.** While a push waits for its round, the run page header and each row of the review list's List view
  show a timer button with the time left ("3h 12m"). Its tooltip says how long the debounce is, when the round starts,
  how many updates came since the last review (reviewed head → latest head), who pushed last and when, and the maximum
  wait's time when one is set. The GitHub pending status says "New commits; the next review round starts at 15:20 UTC
  (in 3h 12m)" (another day adds the date). The run API carries
  `pendingRound: { latestHead, reviewedHead, dueAt, maxDueAt, debounceSeconds, updatesSinceReview, lastPushAt, lastPushBy, paused }`,
  on the runs list, the run and each queue item, so the queue needs no call per row. The queue and runs searches take
  `pending:true`. When automatic rounds are paused (#297) the timer shows "Paused": the round is refused when it falls
  due unless they resume first.
- **Review now.** Clicking the timer has the same effect as **Review latest changes**. At a human gate,
  you need permission to decide it and the gate must offer **Another round**. Starting a round clears
  the pending timer so it cannot fire again at the old time.
- **A push moves it.** Each new head moves the start to that push plus `updateDebounceSeconds`. The same head seen
  again (a redelivered event, a polling pass) leaves it where it is. A push of the head the run already took holds
  no round: when the event consumer lags (#321) and handles a push after the round on that head started, nothing is
  pending and no second round comes at the debounce time. A hold recorded that way before this fix shows no timer, and
  its time starts nothing (the late event, or its timer, clears it).
- **Maximum wait.** `updateDebounceMaxSeconds` (default unset: no maximum) caps the wait at that long after the first
  unreviewed push, however often pushes reset the debounce. With a 4-hour debounce, `updateDebounceMaxSeconds: 28800`
  and a push every hour, the round starts 8 hours after the first push. It is inherited field by field like the other
  rule fields (instance, org, team, repo, user, and `.antiphon/triggers.yml`), and explain shows its value and source.
  It is a PR-level field: path rules and code-owner team rules do not set it.
- **Restarts.** At start the poller re-arms every pending round from the database at its original due time. A round
  already due starts at once, exactly once; a polling pass or event inside the window keeps the original time rather
  than starting early. Shutdown clears nothing. A debounced round that falls due but does not start (updates paused,
  a budget reached, a failed read) clears the pending round, and the run shows as behind with advice for its current gate or a recheck notice.
- **Explain.** Explain for a tracked PR shows `pendingRound` (the head, the due time, the maximum and the debounce it
  was held with); the effective `updateDebounceSeconds` and `updateDebounceMaxSeconds` and the rules they came from
  are in the field table as before.

A delivery id, or otherwise a key derived from the event, repo, PR and head, comment or `updated_at`, is remembered so a
repeat is skipped. A failed action is counted and left to the polling fallback. `GET /api/review-triggers` shows the
state (`off`, `stopped`, `healthy` or `unhealthy`), the last message, the lag, the last error, decode failures, the
handled, ignored and failed counts by event type, and the polling interval in force. It also gives the lag per partition and the last catch-up. When a partition is assigned and its committed offset is older than the topic's oldest message, events were lost to retention while Antiphon was away, so it runs one full poll pass to catch up. The runs page strip shows the event state, the last event and how many are waiting, with the counts on hover.

#### Trigger rules by path and code owner

In **Review repos**, open an organization or repository rule, or follow the
layer team link to its team rule. Under **Files and owners**, add and reorder
entries and use **Test a path** with a file path and any known code owners.
Use **Applies to** on a team rule to include files the team owns, or turn on
**Also apply to files I own** in **My review settings** for files you own directly.
In a repository's **Decisions and explain** panel, **Explain PR** shows which
entries matched each file and which files decided the PR-level values.
**Approval history** shows up to 25 retained GitHub approval and dismissal events
for this PR across heads, newest first. Check the commit, result and recorded reason
to see whether a review decided the gate, was flagged or was ignored. This history
is independent of the repository's ten most recent decisions.

Set ordered `paths` on an org, team, or repository trigger rule. In
`.antiphon/review/policy.yaml`, put them under `triggers`:

```yaml
triggers:
  paths:
    - match: ["docs/**", "*.md"]
      start: off
    - match: ["services/payments/"]
      updates: auto
      updateDebounceSeconds: 30
    - match: ["services/payments/"]
      owners: ["@acme/payments"]
      start: auto
      updates: auto
      updateDebounceSeconds: 30
```

A rule with both `match` and `owners` requires both to match. Paths use CODEOWNERS
syntax. For example, `*.md` matches at any depth, `docs/*` matches files directly in
`docs/`, and `docs/**` includes descendants. The last matching entry in the list
supplies the file-specific settings. Entries can set `start`, `updates`,
`updateDebounceSeconds` and `baseMoved`. Draft, branch, label and path filters
still apply to the PR as a whole.

Use `{"appliesTo":["owners"],"start":"auto"}` on the `acme/payments` team rule to
request reviews of files owned by `@acme/payments`, including in repos with
another layer team. Use the same settings on the user rule for `alice` to apply
it to files she owns directly. The resolver reads CODEOWNERS at the PR base SHA
and uses the configured `Review:Owners` fallbacks for files without a match.
Both the old and new paths of a rename participate.

CODEOWNERS lines often list a primary owner first, then secondary approvers. Add
`"ownerPosition":"first"` to an owner rule (or to a path entry with `owners`) to
match only files where that team or user is listed first; the default, `any`,
matches anywhere on the line. Fallback owners have no order and never match
`first`. Explain's per-file table shows each file's primary owner and which
position matched.

The resolver combines file settings using the most active value and the
shortest debounce. A docs-only PR in the example stays off. A PR that also
changes an ordinary source file can start automatically. The PR author's own
rule and PR labels or commands apply after the combination, subject to the
existing locks and reasoned opt-outs.

The explain endpoint shows the first 200 path evaluations, their owners and
source, the zero-based index of the matched path rule, and the file deciding
each combined value. It reports when evaluation was cut short at 3,000 changed
files.

### Event coverage

An unrecognised event for a configured repository can trigger a fallback poll. The note records whether
the poll started or refreshed a run or handled a command. Timer, manual, catch-up and fallback polls
also report changes made after the Kafka consumer started for which no matching event was seen.
A matching event received during the grace period produces a late note. Otherwise the note records
a miss and the consumer state at observation time.

| `Review:Triggers:Kafka` setting | Default | Meaning |
|---|---|---|
| `FallbackCoalescingSeconds` | 60 | Minimum time between fallback poll starts per repository. |
| `MissGraceSeconds` | 300 | How long to wait for a matching event before reporting a miss. |

The runs page shows unrecognised, fallback poll, missed and late counts. With instance-wide review
access, query `GET /api/review-triggers/coverage?since=<ISO-8601>&kind=<kind>` for grouped counts,
first and last sightings, the fraction of fallback polls that changed something, and up to three samples.
The optional kind is `unrecognised`, `fallback_poll`, `missed` or `late`. Notes are kept for 30 days.

**`Review:Intake`** (the "New review" text box)

The text box reads a pull request link, `owner/repo#N` or a folder of a `Review:CodeHosts:Repos` repo
with no model. A link is recognised on the web root of each `Review:CodeHosts:Hosts` GitHub host,
which the server works out from its `BaseUrl`: `https://github.com` by default, and `https://<host>`
for `https://<host>/api/v3`. A repo on Enterprise Server also needs a `Repos` row naming that host.
For a folder, git runs only in a configured `LocalPath` or one of its worktrees, and the branch there
is compared with origin's default branch as last fetched.

| Key | Meaning |
|---|---|
| `Chain` (`completions-cheap`) | The model for everything else: the completion chain (section 5.2) that reads free text and writes the title of a change with no pull request title. Name a chain of your own here to give intake a different model. With no such chain, no model is called: free text is reported as not read, and a local change takes its head commit's subject as the title. |
| `TimeoutSeconds` (45) | How long one model call may take before the text is reported as not read |
| `RecentRuns` (30, at most 100) | How many of the latest runs (repo, PR number, title, head branch, author) the model is shown, beside the known hosts and repos |

**`Review:Executor`**: `Enabled` (true), `PollSeconds` (10), `LeaseSeconds` (300).

**`Review:Policy`**: see section 8.

**`Review:Files`** (GitHub #138: file classes)

Every changed file is one of six classes: `Production`, `Test`, `Config`, `Docs`, `Snapshot` (snapshots and
fixtures) or `Generated` (generated code and lockfiles). The diff window that categorise and select see
(`DiffWindowChars`, section 8) ranks and summarises by class, and the PR size exclusions of GitHub #137 (`Review:Policy:SizeExclude`, section 8)
read the same classes. Globs match the repo-relative path with `/` separators, case-sensitively, with `*` and `**`.
The first class that matches wins, in this order: `Production` (no globs by default, so it works as an override),
`Generated`, `Snapshot`, `Docs`, `Test`, `Config`. A path no glob matches is production.

| Key | Meaning |
|---|---|
| `Classes:<class>:Globs` (the defaults below) | Replaces the class's default globs. An empty list binds as unset and keeps the defaults; to take files out of a class, list them under `Production`. |
| `Classes:<class>:ExtraGlobs` (none) | Globs added to the class's globs, for example `["**/Approvals/**"]` under `Snapshot`. |
| `Classes:<class>:Summarise` (true for `Snapshot` and `Generated`, false otherwise) | When the diff does not fit `DiffWindowChars`, the class's files are shown as a count only ("218 snapshot/fixture files changed, +900 -400 lines; summarised, not shown"). Nothing is summarised when the whole diff fits, or when no other class changed. `Production` cannot be summarised. |
| `Classes:<class>:InPack` (`summary`) | GitHub #331: how a summarised class goes into the reviewer packs. `summary`: one count line, whether or not the whole diff fits `PackDiffTokenBudget`, so a large budget gives production, test and config files more room and does not put every snapshot whole into every group's prefix. `whole`: its files go whole into the packs when the whole diff fits, and are counted when it does not (as before #331). The packs node then says how much of the prefix they took ("Summarised classes sent whole: about 120000 tokens of the 131000-token prefix (91%)"). A change of summarised files alone is shown whole either way. Any other value stops startup. The decision window and the deck are not affected. |

Default globs:

| Class | Globs |
|---|---|
| `Generated` | `**/*.g.cs`, `**/*.g.i.cs`, `**/*.generated.*`, `**/*.Designer.cs`, `**/Migrations/*.Designer.cs`, `**/*ModelSnapshot.cs`, `**/generated/**`, `**/Generated/**`, `**/__generated__/**`, `**/dist/**`, `**/node_modules/**`, `**/obj/**`, `**/bin/**`, `**/vendor/**`, `**/*.min.js`, `**/*.min.css`, `**/*.map`, `**/package-lock.json`, `**/npm-shrinkwrap.json`, `**/pnpm-lock.yaml`, `**/packages.lock.json`, `**/go.sum`, `**/*.lock` |
| `Snapshot` | `**/*.verified.*`, `**/*.received.*`, `**/*.approved.*`, `**/__snapshots__/**`, `**/*.snap`, `**/fixtures/**`, `**/Fixtures/**`, `**/__fixtures__/**`, `**/testdata/**`, `**/TestData/**` |
| `Docs` | `**/*.md`, `**/*.mdx`, `**/*.rst`, `**/*.adoc`, `**/docs/**`, `**/Docs/**` |
| `Test` | `**/test/**`, `**/tests/**`, `**/Test/**`, `**/Tests/**`, `**/__tests__/**`, `**/spec/**`, `**/specs/**`, `**/testing/**`, `**/*.Tests/**`, `**/*.Test/**`, `**/*Tests.cs`, `**/*Test.cs`, `**/*Tests.java`, `**/*Test.java`, `**/*.test.*`, `**/*.spec.*`, `**/test_*.py`, `**/*_test.py`, `**/*_test.go` |
| `Config` | `**/*.json`, `**/*.yaml`, `**/*.yml`, `**/*.toml`, `**/*.ini`, `**/*.config`, `**/*.props`, `**/*.targets`, `**/*.csproj`, `**/*.sln`, `**/*.slnx`, `**/.editorconfig`, `**/.gitignore`, `**/.gitattributes` |

An unknown class name, `Production:Summarise: true`, or an empty glob, a glob with `\`, a leading `/` or a `..`
segment stops startup naming its key (for example `Review:Files:Classes:Snapshots is not a file class`).

```json
"Review": {
  "Files": {
    "Classes": {
      "Snapshot": { "ExtraGlobs": ["**/Approvals/**"] },
      "Production": { "Globs": ["tests/Shared/Contracts/**"] }
    }
  }
}
```

## 5. Models: who answers what

The engine makes three kinds of model call:

| Call | What it is | Used by | Settings | Options |
|---|---|---|---|---|
| Reviewers | Agents that can read the repo at the PR's head | The review step, one reviewer per group of checks | `Review:Agents` | `cli` or `delegation` |
| Decisions | Typed questions (yes/no, choice, score) with a probability per answer | Delta, categorise, select checks, base drift | `Review:Decisions` | Jev, `claude-cli`, `openai-chat`, `anthropic-messages` |
| Completions | One structured answer per question | Verifying findings | `Review:Completions` | `anthropic`, `openai-chat` (any OpenAI-compatible endpoint), `claude-cli`, `delegation` |

When nothing can answer, the default workflow carries on rather than stopping:
- **No decision provider:** categorise, select and base drift fail and continue. Every check whose
  triggers match is reviewed, and a base move counts as affecting the PR.
- **No completion provider:** verification is skipped.

So a minimal setup works, but the provider settings below decide how much it costs and how well it
picks checks.

### 5.1 Reviewers

- **`cli`** runs `claude -p` on the server machine, with the tools Read, Grep and Glob only (or another
  agent CLI, see [CLI profiles](#cli-profiles)). A group
  with a check of major severity or worse uses `Cli:Models:deep` (`claude-opus-5-5`); the rest use
  `Cli:Models:standard` (`claude-sonnet-5-5`), unless its checks chose another model
  ([per check](#choosing-the-reviewer-model-per-check-github-143)). At most `Cli:MaxParallel` reviewers run at once, live reviews first
  ([CARD-2524](#regression-evals-github-94)). Running reviews
  are held in memory, so a restart loses them; the Refresh button on the run page reruns them.
  GitHub #162: the reviewers of one iteration share one working folder (`antiphon-review-cli/<run>-<iteration>-own`), and the brief
  puts the reviewer group, attempt, assigned checks and pack hash after the context pack, so everything up to the end of the
  pack's shared prefix is the same bytes for every reviewer and can be read from the provider's prompt cache. Each
  reviewer node records its prompt-cache read, write and uncached input tokens; the node panel shows them under the tokens, and
  the `ShowCost` footer's run totals add `prompt cache: N read, N written, N uncached` once any call recorded them.
  GitHub #162 follow-up: the provider's prompt cache matches at cache breakpoints (the ends of content blocks), not at an arbitrary
  character prefix, and `claude -p` sends its whole stdin prompt as one user block with its breakpoint at the end. So with
  `Review:Reviewers:PrefixAsSystemPrompt` = `auto` (the default) the `claude-code` profile gets the shared prefix (the brief and
  the pack up to the group's own part) as appended system text, `--append-system-prompt-file <file>` (a file under the work root,
  outside the checkout, removed after the call), and only the group's part on stdin; the system prompt then ends with the shared
  prefix and its own breakpoint, which the next reviewer's lookup can match. The `api` transport (#173, `anthropic-messages`)
  sends the shared prefix as a second system block with a `cache_control` breakpoint. With `PrefixAsSystemPrompt=off`, the CLI
  keeps the whole brief on stdin and the API keeps the shared segment in the user message. Codex and `openai-chat`
  (prefix-cached providers) are unchanged.

  **Tuning prefix warm-up.** With `Review:Reviewers:PrefixWarmup=auto`, match the Information logs by run, iteration and
  `WarmupKey`. The lead reports `LeadFirstOutputSeconds` once, even if every follower has timed out. Timing starts when the
  lead joins at dispatch, including scheduling, slot wait and prompt preparation. CLI startup events do not count.
  The first API response counts even if it only requests a tool. `PrefixChars` measures the lead's shared brief and pack
  in characters, excluding group checks. `EstimatedPrefixTokens` rounds up at four characters per token.

  Each waiting follower logs its own `WaitSeconds`, the limit when it started waiting and the release reason. Only a
  first-output release includes the lead time. The size is unknown if the wait ends before the lead formats its prompt.
  Compare lead times and sizes with first-turn cache reads and writes before changing the 120-second limit.
  Waiting for output gives followers a chance to reuse the prefix. Provider routing can still cause a miss.

  **Gateway backend affinity.** Behind a load-balancing gateway (LiteLLM and similar) that spreads calls over several backend
  deployments, each deployment has its own prompt cache, so a reviewer routed to another deployment writes the prefix again even
  with the layout above (a probe of one gateway: 8 reads in 18 identical calls). Cross-reviewer cache reads need the gateway to
  route the calls that share a prefix to one deployment. `Review:Reviewers:CacheAffinity` is `pack` by default (`pack-` and a hash of
  the shared prefix, so reviewers and later runs with the same prefix share a key); `run` sends `run-` and the run id instead.
  Configure the gateway's sticky routing / session affinity on the header `Review:Reviewers:CacheAffinityHeader`
  (`x-session-affinity`). Every reviewer call carries it: the `api` transport as a request header, the `claude-code` profile as a
  `Name: Value` line in `ANTHROPIC_CUSTOM_HEADERS` (after any value the server or the credential profile already sets). A gateway
  that does not route on the header ignores it and is unaffected; set `off` to send no header.
  Each reviewer output records its first turn against the cache and the prefix hit (the part of the shared prefix that turn read,
  estimated at four characters a token), and each round bullet of the `ShowCost` footer adds `prefix hit: security 0/14.5k, data-loss 14.5k/14.5k`
  (GitHub #233). The inline slot `{{reviewers.prefixHits}}` keeps the long form with the first turn's read and write
  (`security 0 of 14.5k tokens (first turn 0 read, 36.8k written); data-loss 14.5k of 14.5k tokens (first turn 19k read,
  17.7k written)`). The first reviewer of an iteration always shows 0; a later one at 0 means its gateway or layout
  missed the cache.
- **`delegation`** runs each reviewer as a read-only Antiphon agent task on a session runner, with
  Claude Code, Codex or Grok. It needs two things:
  - an Antiphon project whose `GitRepositoryUrl` ends in `owner/name`, or a `Repos` row naming the
    project;
  - a local checkout path for that project.

  This is how the desktop AppHost runs reviews.

**Tokens:** both transports use the agent CLI's own sign-in on the machine that runs it (for
example `claude` logged in to a Claude subscription). There is no API key to set. If the server's
`PATH` doesn't include `claude`, set `Cli:Command` to its full path.

#### When a reviewer fails (GitHub #367)

Each reviewer group answers on its own, so one failed group does not throw away the others:

- **Started again once.** A reviewer call that fails (the CLI exits with an error, the provider
  refuses the call) is started again once, in a new session. Only that group is paid for again.
  The reviewer's summary says `started again once after it failed: <reason>`, and its output
  keeps the first reason as `failureRetry`. A call lost in a server restart is restarted as
  before (GitHub #247) and does not use up this retry. An answer that is not a valid
  `review-findings` document is asked again once, as before.
- **The review goes on without it.** When a group still fails, the review step waits for every
  other group and then succeeds with the groups that answered. Its summary names the failed
  groups, and each one is a run warning: `Reviewer <group> failed, so its checks (<ids>) were not
  run and a person decides: <reason>`. Only when every group (shadow groups aside) failed does the
  step fail, as it did before.
- **Its checks are unverified.** Collate lists the failed groups on `failedReviewers` (group,
  checks, reason), adds their checks to `unverifiedChecks`, and adds a line per group to its
  summary.
- **A person decides.** Needs-human-approval adds the reason `reviewer <group> failed, so its
  checks (<ids>) were not run: <reason>`, so the run goes to the approval gate and is never
  bot-approved. When every group answered, the approval rationale lists `every reviewer group
  answered` among the rules it evaluated.
- **One bad finding.** A reviewer answer is read in tolerant mode, which keeps the findings it can
  read. A finding with no `body` but a `title` takes the title as its body. A finding that still
  cannot be read (a required field missing, a bad severity) is dropped, and the check whose
  `checks` row named only dropped findings reads as `unverified`, with the reason. The reviewer's
  summary counts both (`1 findings had no body, so their title is the body`, `1 unreadable
  findings dropped (their checks unverified)`), and its warnings list `value-repaired (body)` and
  `dropped-finding (<id>)` ([block format 7.1](../../specs/block-format/v1.md)).

#### CLI profiles

GitHub #120. The `cli` transport, and the `claude-cli` decision and completion dialects, run one
**CLI profile**. Each profile has its own executable, argument template, output mode and parser. The
profiles are built in, and with none configured the transport runs `claude-code`, so its argument
list, environment and parsing are unchanged.

| Profile | Executable | Call | Output | Read-only reviewer contract |
|---|---|---|---|---|
| `claude-code` (default) | `claude` (`Cli:Command`) | `claude -p --model <m> --output-format json --tools Read,Grep,Glob --allowedTools Read,Grep,Glob --setting-sources "" --no-session-persistence --strict-mcp-config`, prompt on stdin | One JSON result | Enforced by the exact tool allowlist (no tools for a decision or completion). |
| `codex` | `codex` | `codex exec --json --skip-git-repo-check -c sandbox_mode="read-only" [-m <m>] -`, prompt on stdin | JSON lines: the last `agent_message` is the answer, `turn.completed` the usage | Enforced by Codex's read-only sandbox, which refuses every write. Codex has no tool list, so the reviewer reads with the shell commands that sandbox allows (for example `rg` and `cat`), not with named Read, Grep and Glob tools. |
| `grok` | `grok` | `grok --prompt-file <file> --output-format streaming-json --cwd <dir> --permission-mode dontAsk --no-subagents --disable-web-search [--model <m>] [--max-turns <n>]` | `streaming-json` lines: concatenated `text` data is the answer; `end.usage` is the token split. `total_cost_usd` is ignored | The only read-only enforcement is `--permission-mode dontAsk`. The launch passes no `--sandbox` and no `--tools`. |

The reviewer's answer must be the `review-findings/1` document in every profile. The brief asks for
it, and the engine parses it whatever CLI produced it.

**What each profile cannot do.**

- `codex` reports no cost and no model, so its cost is recorded as 0 and its model is the one
  requested (`unknown` when none is configured). No documented flag isolates the user's Codex
  configuration (`CODEX_HOME`) or keeps out the checkout's `AGENTS.md`. Its usage is recorded under
  provider `codex-cli`.
- `grok`: the only read-only enforcement is `--permission-mode dontAsk`. That mode denies actions
  that need approval and does not prompt. Read tools and Grok's built-in read-only shell commands
  still run. The launch passes no `--sandbox` and no `--tools`. `--no-subagents` and
  `--disable-web-search` are set; they are not a tool allowlist and not a sandbox. The prompt is a
  temporary file passed with `--prompt-file` (a prompt on the command line is bounded by the
  operating system's command-line length) and the file is deleted after the child returns. Nothing
  isolates `GROK_HOME` or the checkout's instructions. `ReportsCost` stays false, so a price row may
  use the token split and the CLI's own `total_cost_usd` is not the recorded cost.
- A profile's flags are fixed in code. A custom argument template from configuration is not
  supported, because Antiphon could not check that it keeps the call read-only.

**Choosing a profile.** The most specific choice wins:

1. **The run**: `cliProfile` on `POST /api/review-runs`, or `cliProfile` on a regression-eval case.
   Two cases on the same PR can then compare harnesses.
   Then the profile the group's checks chose with `model: { profile: ... }` or a `Review:Reviewers`
   row (GitHub #143, source `Model`).
2. **The reviewer group**: `Cli:GroupProfiles:<group key>`, for example `security: codex`. A
   numbered split such as `security-2` uses the `security` row when it has no row of its own.
3. **The repo**: `Repos:<n>:CliProfile`.
4. **The instance**: `Cli:Profile`.
5. Otherwise `claude-code`.

A profile's executable and models come from `Cli:Profiles:<name>` (`Command`, `Models:<tier>`,
`DefaultModel`). For `claude-code`, `Cli:Command`, `Cli:Models` and `Cli:DefaultModel` apply unless
its row sets them. Another profile with no model configured sends no model flag and uses the
CLI's own default. A decision or completion provider of dialect `claude-cli` picks its profile with
`CliProfile` and keeps its own `Model`. The profile settings apply to the `cli` transport only;
`delegation` reviewers ignore a run's `cliProfile`.

**The read-only refusal.** A profile that is unknown or cannot enforce read-only is refused:

- **At startup**: the server stops, and the message names each bad key, for example
  `Review:Agents:Cli:GroupProfiles:security: CLI profile 'gemini' is not a built-in profile: ...`.
- **When a run or eval starts**: a 422 on `cliProfile`. An eval checks every case before it creates
  any run.
- **When a reviewer starts**: the reviewer node fails with
  `Reviewer <group> was not started (<source> CLI profile): ...`. No checkout is made and no
  process is launched.

**Which CLI ran.** Each reviewer execution records the profile (`cliName`) and the version its
executable reported (`cliVersion`). The version is read once per executable with `--version`,
after its first answer. The node panel shows both under the model, and the run detail's
`nodes[]` returns them.

#### Choosing the reviewer model per check (GitHub #143)

By default a reviewer group's model follows severity: a group with a check of major severity or
worse gets the `deep` tier, the rest `standard`. A check, a check folder or a category can choose
another model instead, so a narrow style or convention check can run on a cheaper model without
lowering its severity (which also decides whether its findings block approval).

**In the check's front matter**, exactly one of:

```yaml
model: { tier: cheap }                # a named tier (Review:Agents:Tiers)
model: { chain: completions-cheap }   # a completion chain (Review:Completions:Chains)
model: { profile: codex }             # a CLI reviewer profile (claude-code, codex, or grok)
```

A `model` value that is not a mapping, names two choices, has another key, has an empty or
malformed name, or names an unknown CLI profile is a parse error: the file is skipped and listed with
the other skipped check files.

**In instance settings**, to route a whole set of checks without editing every file:

| Key | Matches | Example |
|---|---|---|
| `Review:Reviewers:Paths:<folder-glob>:Tier` (or `:Chain`, `:Profile`) | The check file's folder, relative to its checks root (`.antiphon/review/checks`, the instance folder, a source's `path`, or the seeds). `*` stays within one folder name, `**` crosses folders, `?` is one character, and a trailing `/**` also matches the folder itself. Case-sensitive. | `Review:Reviewers:Paths:imported/style/**:Tier = cheap` |
| `Review:Reviewers:Categories:<category>:Tier` (or `:Chain`, `:Profile`) | The check's category (case-insensitive). | `Review:Reviewers:Categories:style:Tier = cheap` |

Each row sets exactly one of `Tier`, `Chain` or `Profile`. A row with none or two, a tier not in
`Review:Agents:Tiers`, or a CLI profile that is unknown or cannot stay read-only stops the server at
startup, naming the key.

**Precedence**, most specific first: the check's front matter, then the most specific matching path
glob (the one with the most literal characters), then the category row, then the severity rule.

**Tiers.** `Review:Agents:Tiers` lists the tier names, least capable first; absent it is `cheap`,
`standard`, `deep`. A front-matter or settings tier must be one of them. Each tier maps to a model
like `deep` and `standard` always did:

- `cli` transport: `Review:Agents:Cli:Models:<tier>` for `claude-code` (defaults: `cheap` = `claude-haiku-5-5`,
  `standard` = `claude-sonnet-5-5`, `deep` = `claude-opus-5-5`), or `Review:Agents:Cli:Profiles:<profile>:Models:<tier>`.
  GitHub #392: the defaults are full model ids, not the aliases `haiku`, `sonnet` and `opus`. An alias resolves to whatever the
  installed Claude Code maps it to for the signed-in account, so bumping the CLI pin (2.1.327 to 2.1.354) moved one team's
  reviewers to the 5.6 models, and with them cost, quality and every cache key, with no setting changed; the same 2.1.354 kept
  another account on the 5.5 models. The defaults are the 5.5 models every instance reviewed with before; set the tiers to
  `claude-sonnet-5-6` and `claude-opus-5-6` for the 5.6 models. The ids change only in a deliberate commit with a release
  note. An alias still works; the effective configuration (`models.cliTierModels`) lists each tier's model with `pinned: false`
  for an alias. A call priced by the CLI's own figure for a model the provider's price table has no row for, while the table
  exists, carries the warning `unpriced-model: <model>, priced by the CLI's figure (no row in the price table)`. The run carries it
  once, and the table label (`claude-code 2.1.354 + unpriced <model>`) names it in the eval pricing block.
- `delegation` transport: `Review:Agents:Levels:<tier>` (defaults: `cheap` = `Low`, `standard` =
  `Medium`, `deep` = `High`).

When a profile or the delegation levels have no row for a tier, the nearest more capable tier that
has one is used (`cheap` falls back to `standard`, then `deep`), and the fallback is recorded on the
reviewer (`cheap -> standard`). With no row at or above the tier, the default model or level applies
as before.

**Chains and profiles.**
- A **chain** group is answered by that completion chain instead of an agent: one completion over
  the reviewer brief, with the pack inline and no checkout. The answer must be a `review-findings/1`
  document for the group's checks, or the chain tries its next entry. A chain that is not configured
  fails the group-checks step (or the reviewer, if the chain registry is not available) with the chain's name.
- A **profile** group runs on that CLI profile on the `cli` transport. It ranks after the run's own
  `cliProfile` and before `Cli:GroupProfiles`, the repo row and the instance profile. On the
  `delegation` transport it picks the agent kind (`claude-code` is Claude Code, `codex` Codex). The
  tier still comes from the severity rule.

**Grouping.** Checks with different resolved models never share a reviewer group. Each chosen model
is grouped apart, and its group keys carry the model after `@`: `style@cheap`,
`naming@chain-completions-cheap`, `security@profile-codex`. Groups on the severity rule keep their
usual keys, header and pack. `Cli:GroupProfiles` rows apply to a split group through its base key
(`security@cheap` uses the `security` row).

**Visible in the run.**
- The group-checks summary lists each chosen model with its source, for example
  `style@cheap (2, tier cheap from check+folder)`.
- The reviewer pack's group header names it, for example
  `# Reviewer group: style@cheap (cheap tier, from check)`. A severity group keeps `(deep tier)`.
- Each reviewer execution stores `model` in its output: kind, name, source, tier, the CLI model or
  delegation kind and level, and any fallback. A chosen model or a fallback is added to its summary,
  for example `; model: tier cheap from check (claude-code haiku)`.
- With `Review:Policy:ShowCost` set to `footer`, each round bullet of the footer adds
  `reviewer models: style@cheap claude-haiku (tier cheap from check), correctness claude-sonnet (tier standard from severity)`
  once any group's model was chosen or fell back (the groups whose latest call ran in that round). A run that uses only the
  severity rule leaves it out.

#### Routing without extra reviewers (GitHub #153)

Splitting every routed category combination into reviewers of its own can raise cost instead of
cutting it (in one A/B, routing tests, security and a few style checks to `cheap` took a PR from 2.0
to 3.0 reviewer calls). `Review:Policy:RoutedGrouping` (also per repo under `Review:Policy:Repos`)
chooses how routed checks are grouped:

| Value | Grouping |
|---|---|
| `split` (default) | As above: one partition per chosen model, keys carry `@<model>`. |
| `absorb` | A check routed to a **tier** stays in the group it would join without its route. The group runs on the most capable tier any of its checks needs, so a route can raise a group (a `deep` check lifts its group to `deep`) but never lower it below what its other checks need; a group whose checks were all routed `cheap` runs `cheap`. Keys stay the severity keys. Chain and profile routes still split. |
| `merge` | All checks routed to the same model share one reviewer per PR (`routed@cheap`, split only by `GroupTokenBudget` into `routed-2@cheap`), instead of one per category combination. |

Any other value stops startup. Each group records `routedFrom`, the categories a route moved into it;
the group-checks summary shows `routed from tests` and names a non-default grouping.

**Chain fallback.** A chain route can name a reviewer tier to fall back to when the chain gives no
usable answer (every entry failed, or answered with something that is not a `review-findings/1`
document for the group's checks): `model: { chain: completions-cheap, fallback: deep }` in front
matter, `Review:Reviewers:Categories:<category>:Fallback = deep` (or a `Paths` row) beside its
`Chain`, or `Review:Reviewers:ChainFallback = deep` for every chain route that names none. Without
one the reviewer fails as before. The fallback reviewer is the agent of that tier on the configured
transport; the chain's paid calls stay in the reviewer's cost. Each rejected chain answer records why
(GitHub #151's reason), and the reviewer output stores a GitHub #104 answer trace
(`decisionAnswers`) with each hand-off and its reason, so the run view and the cost line's escalation
count show it. A fallback is also on the reviewer's `model` (`chainFallback`, `chainFallbackReason`)
and summary (`chain fell back to tier deep (...)`). A `Fallback` without a `Chain`, or a fallback that
is not a configured tier, stops startup or fails group-checks, naming the key or check.

**Per-group record.** The fan-out stores one record per group: key, check count, `routedFrom`,
route, the resolved model, the model its usage recorded, its cost, its status and any chain fallback.
Eval scores (`GET /api/review-evals/runs/{evalId}`) carry these per case as `groups`, and
`reviewersPerCase` over the eval.

**Group plan before deploying.** `POST /api/review-routing/plan` (the **Reviewer routing** page,
`/reviews/routing`, linked from the runs list) projects the reviewer groups of the instance catalogue,
or of the `checkIds` or `categories` given, under each grouping, with each group's provider, model and
estimated cost from the GitHub #152 price table. The estimate is the shared prefix (default
`Review:Policy:PackDiffTokenBudget`) plus the group's check suffix in, and 2,000 tokens out, at the
price row's rates; a model with no price row (and any delegation reviewer) shows as unknown. It
never calls a model.

### 5.2 Decisions and completions

Each call goes to a **chain**: a list of providers tried in order. The chain advances when a provider
is unavailable, times out, refuses a question, or answers below its `ConfidenceThreshold`. A
provider rejection stops the chain. Chain entries
take a `Transport`:
- `Http` (the default) for API providers;
- `OneShot` for `claude-cli`;
- `Seat` for delegated providers.

The workflow uses the chains `decisions-default` and `completions-cheap`.

Before a restart, run `dotnet Antiphon.Server.dll --list-review-chains` from the candidate
server's content root with the same environment and configuration arguments as the service.
It prints the effective decision and completion chains, entry indexes, provider names,
transports and dialects, then exits before starting the server. If an existing `OneShot` entry
uses an HTTP provider dialect, the server warns at startup and keeps serving through that HTTP
adapter. Set the entry to `Transport: Http` to match the provider.

**Defaults.** With no decisions configured, the server adds `jev` (with no base URL) and three
placeholder seat providers, and none of these can answer yet. **Configuring any decisions provider
replaces that whole default set**, so list every provider you want. Completions work differently:
built-in providers are always present, and `completions-cheap` is built from whichever are ready
(have their URL and key) unless you configure that chain yourself.

| Provider (completions) | Ready when | Model |
|---|---|---|
| `anthropic` | `Review:Secrets:AnthropicApiKey` is set | `claude-haiku-5-5` |
| `litellm-chat` (`openai-chat`) | You set its `BaseUrl` and `Model`, and its key (`ApiKeyConfigKey`, default `Review:Secrets:JevApiKey`) | Yours |
| `haiku-delegate`, `luna-delegate` | A session runner is available. These are seats, so put them in a chain with `Transport: Seat`. | Claude Haiku, Codex Luna |

So the shortest path to verification without the CLI is to set `Review:Secrets:AnthropicApiKey`.

**HTTP decisions.** Set a provider under `Review:Decisions:Providers` to dialect `openai-chat`
or `anthropic-messages`. Set `Model` and `ApiKeyConfigKey`, then add its ID to your decision chain
with `Transport` set to `Http`. OpenAI-compatible endpoints require `BaseUrl`. Anthropic Messages
defaults to the Anthropic API. These dialects use the same typed JSON answer as `claude-cli`.
Confidence comes from the model's reported probability. For an OpenAI-compatible endpoint that
supports log probabilities, set `UseTokenLogprobs: true` on the decision provider. Each answer's
confidence is then capped by the probability of its own value tokens (exp of their summed log
probabilities; GitHub #388 follow-up), so the answers of a batched request each get their own cap. The
earlier single cap for the whole response gave every answer of a 10-question batch the same figure,
between about 0.4 and 0.8, so none reached a 0.8 bar. An answer whose value tokens cannot be placed,
or whose log probabilities are missing or unusable, keeps the model's reported confidence. The
reported answer probabilities still drive the review gates.

`ReasoningEffort` on an HTTP decision provider (GitHub #388 follow-up) is sent lower-cased as given
(`minimal`, `low`, `medium`, `high`, or whatever the endpoint accepts): as `reasoning_effort` on
`openai-chat` and as `output_config.effort` on `anthropic-messages`. Without it none is sent, and a
reasoning model thinks as long as it likes: DeepSeek V4.1 flash took 23-34 s (self-hosted) and 61-81 s
(hosted) per batch of 10 reply questions. An `openai-chat` completion provider takes `ReasoningEffort` too. When set, it is part of
the model-call cache key.

Set `QuestionConfidenceThresholds:<question-id>` on any decision provider to override its
`ConfidenceThreshold` for that question. The chain uses the effective threshold to decide whether
to ask the next provider and records it in the answer trace.

Decision and Completion executions also store every chain call they made (GitHub #128), in their
output as `decisionCalls` and in the run view's `decision.calls`: chain, entry, provider,
transport, model, outcome, the questions asked, tokens, cost, cost basis, latency and start time.
The list keeps the first 64 calls (`decisionCallsOmitted` counts the rest), at most 16 question
names per call, and text cut to 128 characters. Like a Prompt node's attempts, it holds no prompt,
input or response. The run trace export (`GET /api/review-runs/{id}/trace`) turns each stored call
into a `chat` span, so escalations show call by call.

For escalation dashboards, collect the `Antiphon.Review.Decisions` meter and divide the increase in
`review.decision.answers.escalated` by the increase in `review.decision.answers.evaluated` over the
same interval, grouped by `chain`, `question` and `provider`. Treat an absent escalation series as
zero when the corresponding evaluated series is present. The evaluated count includes refusals
and omitted answers from responding providers. The escalation count is attributed to the source
provider once the next provider responds, even if the chain ultimately keeps the original answer.

**Categorise settings.** Under `Review:Decisions:Categorise`, set `Preamble` to add repository
context for the instance or `SectionOrder` to reorder the state sections. The default order is
`title`, `description`, `scope`, `files`, `diff`. Any omitted sections follow in default order.
Set `Questions:<question-id>:Instructions` to replace a question's text and
`Questions:<question-id>:LevelDescriptions:<label>` to describe a level without renaming it.
For example, use `reversal_after_months` as the question ID and `Hard` as the label.

A repository can override these settings with `.antiphon/review/categorise.json` at the pinned
base revision. Omitted fields inherit the instance settings, including individual question fields
and level descriptions. For example, a GitOps repository could use:

```json
{
  "preamble": "This repository contains GitOps deployment values.",
  "sectionOrder": ["title", "diff", "description"],
  "questions": {
    "reversal_after_months": {
      "instructions": "After months in production, how hard is it to undo this design? Consider grown volumes, schemas, stored formats and retained topics.",
      "levelDescriptions": { "Hard": "Reversal requires data migration or replacement." }
    }
  }
}
```

When a categorise state template is active, the template supplies the state layout and context.
Repository question and score-reading overrides still apply.

Set `ScoreReading` to `round-mean` (default), `mode`, or `tail`. Mode takes the highest-probability
level, breaking ties toward higher risk. Tail takes the highest level whose probability of reaching
that level or higher meets `TailProbability` (default `0.5`). The level feeds the existing gate rules.
Set either option on an individual question to override the instance value. Answers without a
distribution keep the provider's selected level.

**Multi-sample answers for gate-driving questions (GitHub #156).** A single answer can flip between
runs on identical input (reversal 3 one run, 4 the next), and one answer decides the gate. A question
can take several samples and a conservative aggregate instead. Sampling is off by default: every
question is asked once, at today's cost. Set it per question under
`Review:Decisions:Categorise:Questions:<question-id>` (or under `questions` in `categorise.json`):

- `Samples`: how many answers decide the question, 1 to 9. The chain's own answer is the first; the
  others ask the same question again on the node's chain.
- `SampleProviders`: decision provider ids that answer the extra samples in turn, so the samples come
  from several models. Without `Samples`, the question takes one sample per listed provider after the
  chain's answer.
- `Aggregate`: `max` (default: the highest score; for change kind, a human-required category if any
  sample gave one) or `majority` (the most common answer; a tie goes to the higher score or to the
  human-required category).
- `VarianceThreshold`: when the samples spread by more than this, the answer counts as low confidence
  and goes to the chain's next entry after the one that answered (the fallback model), with the usual
  confidence gating; its answer is used. The spread is the levels between the highest and lowest
  sample on the 1-5 scale (yes/no questions read as `1 + round(4p)`), or for change kind the distinct
  answers less one. Unset: no escalation.
- `VarianceRoute` (follow-up): where a high-variance answer goes. `next-entry` (default) is the
  behaviour above; when the answer already came from the chain's last entry (the fallback), there is
  nowhere to escalate to, the aggregate stands and the summary says so. `human` gives the
  human-approval question a "needs a person" reason naming the disagreement; `chain:<name>` asks a
  named decision chain, whose answer is used.
- `SampleFirstEntry` (follow-up): take every sample from the entry that answered first (normally the
  cheap first entry) without its confidence escalation. The chain's first call keeps that entry's
  answer for the question whatever its confidence, and the extra samples ask that one provider, so
  sampling costs the cheap entry only; a disagreement (`VarianceThreshold`) or an answer near the
  cut-off (`CutoffMargin`) is what sends the question on. Default off: samples go through the whole
  chain, confidence escalation included.

The gate-driving questions are `reversal_after_months` and `external_contract` (the
`HumanRequired...AtLeast` rules), `change_kind` and `persistent_data` (they add the categories that
`HumanRequiredCategories` reads). For example:

```json
"Questions": {
  "reversal_after_months": { "Samples": 3, "Aggregate": "max", "VarianceThreshold": 1 },
  "external_contract": { "SampleProviders": ["haiku-seat", "luna-seat"], "Aggregate": "majority" }
}
```

Each extra sample carries its sample index in the model-call cache key, so samples are separate cache
entries: in a run each is a real call, and a replay of the same input repeats the same samples. The
first answer keeps its usual key. The categorise node records every sample, the aggregate and any
flip on the answer's trace (`decisionAnswers[].sampling`), and its summary names each flip and
escalation. The run page shows the samples under the answer. Eval scores list each case's flips
(below).

**Answers near the gate's cut-off (GitHub #156 follow-up).** Measured flips sit at the gate's
cut-off: external contract answered p 0.60 or 0.65 around the p 0.625 that reads as 4, and reversal
split between 3 and 4. Aggregation then only picks a side, at three times the cost. Instead, a
question can treat an answer within a margin of its cut-off as uncertain and route it explicitly:

- `CutoffMargin`: an answer whose probability is within this of the gate's cut-off is uncertain (0 to
  0.5; for example `0.05`). The cut-off is the human-approval rule the question drives:
  `external_contract` fires `HumanRequiredExternalContractAtLeast L` at `p >= (L - 1.5) / 4` (0.625
  for 4); a yes/no question whose category is in `HumanRequiredCategories` fires at p 0.5;
  `reversal_after_months` compares the probability mass at or above `HumanRequiredReversalAtLeast`
  with the tail probability (`ScoreReading: tail`) or 0.5; `change_kind` compares the mass of the
  human-required kinds with 0.5. With two cut-offs the nearer counts; an answer without
  probabilities has no margin.
- `UncertainRoute`: `human` (default) adds a "needs a person" reason to the human-approval question,
  for example `uncertain categorise answer: external_contract p 0.6 vs cut-off 0.625
  (HumanRequiredExternalContractAtLeast 4) is within 0.05 of the cut-off (CutoffMargin)`.
  `chain:<name>` asks a stronger decision chain and uses its answer; if that answer is still within
  the margin, or nothing answers, a person decides. `next-entry` does the same with the node chain's
  later entries.

Every gate-driving answer's distance from its cut-off is recorded on its trace
(`decisionAnswers[].margin`: gate, probability, cut-off, distance, margin, uncertain, and where an
uncertain answer went), with or without a `CutoffMargin`, and shown under the answer on the run
page. With no margin and no `human` route configured nothing is routed and the approval question is
unchanged. For example, cheap samples and a person for the boundary cases:

```json
"Questions": {
  "external_contract": { "CutoffMargin": 0.05 },
  "reversal_after_months": { "Samples": 3, "SampleFirstEntry": true, "Aggregate": "majority",
    "VarianceThreshold": 0, "VarianceRoute": "chain:decisions-strong", "CutoffMargin": 0.1,
    "UncertainRoute": "human" }
}
```

A `chain:<name>` route must name a chain under `Review:Decisions:Chains`; the server refuses to start
otherwise. In a repo's `categorise.json` an unknown chain is not refused, but nothing answers it, so
an uncertain answer goes to a person and a high-variance one keeps its aggregate.

**`claude-cli`** (decisions or completions) uses a `Model` (`haiku`, `sonnet`, or a full model id)
and the server machine's Claude Code sign-in. It ignores `BaseUrl` and `ApiKeyConfigKey`. For
proxy-backed decisions, use a Jev dialect such as `litellm-systemone` with `Transport: Http`.
Start and sign-in failures stop the chain and appear in the run's node summary. Other CLI errors
and timeouts allow fallback. Give decisions a `TimeoutSeconds` of 120 to cover cold `claude -p`
starts. Keep `ConfidenceThreshold` at 0 for its uncalibrated probabilities.

**What a `claude-cli` call costs (GitHub #76).** The CLI reports the list price of its tokens. Whether
that is billed depends on how the CLI signs in, and the server works it out from its own
environment, which the CLI inherits. With `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` or
`ANTHROPIC_BASE_URL` set (an API key, or a metered gateway), the cost is shown as actual. Otherwise the
CLI runs on a subscription sign-in, and the cost is shown as an estimate: seat API-equivalent, not
billed. Two settings override this: `CostBasis` (`actual` or `api-equivalent`) and `PriceMultiplier`
(scales the list price, for a gateway that bills at another rate). Set them on each `claude-cli`
provider under `Review:Decisions:Providers` and `Review:Completions:Providers`, and on
`Review:Agents:Cli` for the reviewers. Each step's calls show their basis in the node panel. Rows
recorded before this change keep the basis they were stored with.

**A price table for one-shot CLI calls (GitHub #152).** The CLI's own figure can be wrong: Claude Code
prices a model it does not know (a gateway id passed with `--model`) at its default rate, it prices a
Claude model it does know from its own built-in table, which differs between CLI versions and from
the gateway's (Claude Code 2.1.261 priced Opus at $5 / $0.50 / $6.25 / $25 per million input, cache
read, cache write and output, about 1.5x the gateway's $4 / $0.20 / $5 / $20), and Codex reports no
cost at all. A price row under `Review:Providers:<provider>:Prices:<model>` prices a call from its
recorded tokens instead, in USD per million tokens: each model of the CLI's `modelUsage` (uncached
input, cache read, cache write, output), Claude models included. This covers the one-shot reviewers
and the `claude-cli` decision and completion dialects. `<provider>` is the usage's provider
(`claude-cli` for Claude Code, `codex-cli` for Codex). The model is matched as the call recorded it,
then by its base id (without a `[1m]` variant, an `@` version or a `-YYYYMMDD` date, so
`claude-haiku-4-5` prices `claude-haiku-4-5-20251001`), then as it was requested (main model only),
then a `*` row. A model with no row keeps the CLI's figure. A cache rate left unset is priced at
`Input`. `PriceMultiplier` does not scale the table. A negative rate refuses to start.

```json
"Review": { "Providers": { "claude-cli": { "Name": "gateway 2026-12", "Prices": {
  "claude-opus-4-6": { "Input": 4, "Output": 20, "CacheRead": 0.2, "CacheWrite": 5 },
  "gateway-strong": { "Input": 3, "Output": 15, "CacheRead": 0.3, "CacheWrite": 3.75 } } },
  "codex-cli": { "Prices": { "*": { "Input": 1.25, "Output": 10, "CacheRead": 0.125 } } } } }
```

`Name` labels the table wherever it priced a call (default: the provider id). An instance without a
gateway table, whose CLI is billed at the list price its built-in table knows, either configures no
row or sets `Review:Providers:<provider>:TrustCliCost: true`, which keeps the CLI's own
`total_cost_usd` (scaled by `PriceMultiplier`) even where a row matches. A CLI that reports no cost
(Codex) is still priced from the rows.

Each execution records where its cost came from: `cli` (the CLI's figure), `price-table`, `mixed`
(some models each way) or `unpriced` (Codex with no row: the recorded $0 is not a real figure), and
which table priced it: the table's `Name`, or the CLI and version whose built-in table did
(`claude-code 2.1.261`), or both for a mixed call (`ReviewNodeExecutions.CostTable`, `costTable` on
the execution). The node panel shows both under the cost, each model call's record (`call-{id}`)
carries `costSource` and `costTable`, and once any call recorded its source the ShowCost footer's run totals add
`priced: 3 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261), 1 unpriced`. The eval score
carries the same per case (`pricing`, `pricedBy`) and summed over the eval, and the eval page shows
it. With no row configured, costs are recorded exactly as before.

GitHub #214: a run's cost is every execution's, the reviewer fan-out items included. The stored
`ReviewRuns.CostUsd` adds each reviewer call as it lands (before #214 it left them out), and the
eval case and eval `costUsd`, the eval list, the learn A/B estimate and the KPI total are summed
over the executions, so runs recorded before the fix read right too. They match the run API's
`costUsd` and the ShowCost footer, and an eval case's `pricing` rows sum to its `costUsd`: an
execution that cost something without recording a source (an API decision, say) is an
`unrecorded` row ("no recorded source" in `pricedBy`).

### Credential profiles (GitHub #157)

Every model call uses each provider's own configured key unless the run has a credential profile, so experiments, eval
suites, teams and trigger sources can spend on their own key and budget without changing the instance key or restarting.
Profiles are configuration (only whoever administers the configuration creates them); a run names one, never a key.

```json
"Review": {
  "Credentials": {
    "Profiles": {
      "ab-tests": {
        "ApiKeyConfigKey": "Review:Secrets:AbTestsKey",
        "Headers": { "x-litellm-tags": "ab-tests" },
        "MetadataHeader": "x-antiphon-metadata",
        "Providers": { "anthropic-haiku": { "ApiKeyConfigKey": "Review:Secrets:AbTestsAnthropicKey" },
                       "delegation": { "SecretRef": "anthropic-ab-tests" } },
        "AllowedRepos": [ "acme/*" ],
        "SpendCapUsd": 50, "SpendCapDays": 30, "FallbackToDefault": false
      }
    },
    "Triggers": { "comment": "ab-tests" }
  },
  "Policy": { "CredentialProfile": null, "Repos": { "acme/experiments": { "CredentialProfile": "ab-tests" } } }
}
```

- A profile names its key by key file (`ApiKeyFile`, GitHub #158), configuration key (`ApiKeyConfigKey`) or a stored API key's
  name (`SecretRef`, Settings, API keys, global scope), never inline. `BaseUrl` and `Headers` are optional; `Providers` sets them per decision or completion
  provider id, per CLI provider (`claude-cli`, `codex-cli`) or for delegated reviewers (`delegation`), because a chain that
  mixes vendors needs one key per vendor. Key values are never logged; logs name the profile only.
- Selection, most specific first: the run (`POST /api/review-runs` `credentialProfile`, also for dry runs), the eval start
  (`POST /api/review-evals/runs` `credentialProfile`, applied to every case), the trigger source (`Triggers`: `polling`,
  `kafka`, `comment`, `schedule`), the repo policy, the instance policy (`Review:Policy:CredentialProfile`), then `Default`
  (today's keys). A profile that is not configured, or whose `AllowedRepos` leave the run's repo out, is refused at intake.
- Applied to every model call of the run's steps: decision and completion HTTP providers (key, base URL, headers and the
  `MetadataHeader` carrying `run_id`, `profile` and `experiment_id`), one-shot CLI reviewers and the `claude-cli` dialects
  (`ANTHROPIC_API_KEY`, `ANTHROPIC_BASE_URL`, `ANTHROPIC_CUSTOM_HEADERS`; Codex `OPENAI_API_KEY`, `CODEX_API_KEY`,
  `OPENAI_BASE_URL`), and delegated reviewers and the `delegation` dialect (a `{{key:NAME}}` launch overlay from `SecretRef`;
  a profile without one is refused there rather than run on the seat's budget). The model-call cache key never includes
  the credential, so cached answers are shared across profiles.
- The run and every node execution record the profile (`credentialProfile`, null is `Default`);
  `GET /api/review-runs/credential-profiles` shows each profile's cost, its cost in the cap window and whether the cap is reached.
- Past `SpendCapUsd` (over `SpendCapDays`, or all time) no new model call is made under the profile: the step fails with the
  reason, or runs on `Default` with a warning when `FallbackToDefault` is true.
- GitHub #303: reaching the cap publishes one `review.cap.reached` (until the spend drops back under it, then `review.cap.reset`).
  `NotifyAtPercent` (`[80]`: 80% of `SpendCapUsd`) and `NotifyAtUsd` publish `review.cap.warning` once per crossing, and
  `Notify: { Channel, Users }` also tells a chat channel and people. See *Cap notices* under the trigger budgets.

#### Changing a key without a restart (GitHub #158)

Keys are read while the server runs, so a rotated key or a new profile needs no restart and no in-flight reviewer is killed.

```json
"Review": {
  "Credentials": {
    "KeyCacheSeconds": 10,
    "Profiles": {
      "Default": { "ApiKeyFile": "/var/run/secrets/antiphon/anthropic-key" },
      "ab-tests": { "ApiKeyFile": "/var/run/secrets/antiphon/ab-tests-key",
                    "Providers": { "litellm-chat": { "ApiKeyConfigKey": "Review:Secrets:AbTestsLiteLlmKey" } } }
    }
  }
}
```

- `ApiKeyFile` names a file whose content (trimmed) is the key, for example a Kubernetes secret volume, which is updated in
  place. The file is read again once its cached value is older than `KeyCacheSeconds` (default 10; 0 reads it on every call).
  `ApiKeyConfigKey` is read from the configuration as it currently stands, so a saved `appsettings*.json` (reloaded on change)
  reaches the next call. A decision or completion provider's own `ApiKeyConfigKey` is read the same way inside a run. An entry
  names its key once: one of `ApiKeyFile`, `ApiKeyConfigKey` and `SecretRef`. Stored keys (`SecretRef`) are read when each step
  starts, as before.
- Profiles are read through the configuration's reload too: a profile added or changed in configuration is used by the next
  step and accepted at intake without a restart.
- The key is read when each HTTP call starts and when each CLI process is launched; the child process gets the key in its own
  environment at launch, not from the server's. A call or process keeps the key it started with to the end; the next one uses
  the new key. To hot-reload the instance's default key for CLI reviewers too, configure a `Default` profile with
  `ApiKeyFile` (without one, a CLI inherits the server's environment as before).
- `POST /api/admin/credentials/reload` (instance administrator: instance-wide access, on `Review:WorkflowEditors` when that
  list is set, not a BYOA key) drops the cached files, reloads every configuration source and reads every key now.
  `GET /api/admin/credentials` and the `keys` of each entry in `GET /api/review-runs/credential-profiles` list each key's
  `profile`, `slot` (`profile`, `Providers:<id>`, or `own:<id>` for a provider's own configuration key), `source` (`file`,
  `config`, `stored`, `inline`), `fingerprint` (`...abcd sha256:1a2b3c4d`: the last 4 characters, shown for keys of 12 or more
  characters, and a SHA-256 prefix), `lastChangedAt` (when this server first read the current value), `readAt` and `problem`
  (a missing file, an unset configuration key). Never the value.
- When a key changes the server logs its old and new fingerprints (never the value). Each node execution records the
  fingerprints of the keys its calls and CLI launches used (`credentialFingerprint`, shown in the node panel), for audit.

#### Your own LLM credentials (GitHub #159)

People and teams add their own long-lived LLM keys through the UI (user menu, **LLM credentials**, `/credentials`) or
`/api/credentials`, without editing deployment secrets or restarting. Each stored credential is a credential profile named
`cred:<id>` (shown on the page with a copy button), selectable exactly like a configured profile: a run's or an eval start's
`credentialProfile`, `Review:Policy:Repos:<repo>:CredentialProfile`, or `Review:Credentials:Triggers:<source>`.

```json
"Review": {
  "Credentials": {
    "Store": {
      "Enabled": true,
      "KeyWrapper": "data-protection",
      "MasterKeyFile": null,
      "PreviousMasterKeyFiles": [],
      "TestCallsPerHour": 6,
      "TestProvider": "litellm-chat",
      "MaxPerOwner": 25
    }
  }
}
```

- **Encryption.** Each value is sealed with AES-256-GCM under its own random data key; the associated data is the record id and
  owner, so a row copied to another id or owner does not decrypt. The data key is wrapped by a master key held outside the
  database: `KeyWrapper: data-protection` (the default) uses the app's ASP.NET Data Protection key ring, the same ring, readiness
  check and folder as stored API keys and BYOA (#84); `KeyWrapper: file` uses a 256-bit key read from `MasterKeyFile` (base64,
  for example a mounted Kubernetes secret: `openssl rand -base64 32`). A Vault transit key is not built in.
- **Rotating the master key** never re-enters a secret: put the new key in place (file: the new file in `MasterKeyFile`, the old
  one in `PreviousMasterKeyFiles`; Data Protection rotates its own keys and keeps the old ones for reading), then call
  `POST /api/admin/credentials/rewrap` (instance administrator). Every active credential's data key is unwrapped and wrapped again
  under the current master key; the ciphertext is unchanged. The answer lists any record that could not be unwrapped. Switching
  `KeyWrapper` and re-wrapping moves every record to the other master key. Once nothing failed, the old file can be removed.
- **Ownership and scope.** A credential belongs to the person who added it, or to a team they are in (`ownerTeam`;
  `Review:Viewers:<login>:Teams`). It can be limited to repos (`allowedRepos`, `*` and `?` globs), provider ids its key may be sent
  to (`allowedProviders`: decision or completion provider ids, `claude-cli`, `codex-cli`), base URL prefixes (`allowedBaseUrls`;
  a CLI's own default endpoint is always allowed), an expiry (`expiresAt`) and a spend cap (`spendCapUsd` over `spendCapDays`, or
  all time). `ownerRunsOnly` keeps a person's own key to the runs that person starts (not triggers, policies or other people).
  A stored credential is never handed to a delegated reviewer: its value does not leave the server.
- **Who sees what.** Owners (and team members) list, rotate, re-scope, test and revoke theirs. Instance administrators (instance-wide
  access, on `Review:WorkflowEditors` when set) see every credential's metadata and may revoke any, but cannot rotate or read one.
  Nobody can read a value back: the API returns the fingerprint (last 4 characters and a SHA-256 prefix), provider, created, last
  used, last rotated, last tested, spend so far and status. A BYOA key may not use these routes.
- **Use.** At intake a stored credential must exist, be active, allow the run's repo, and be usable by whoever named it (its owner,
  a team member, or an administrator when it is not kept to its owner's runs); otherwise the answer is a 422 on
  `credentialProfile`. When each step starts it is read and decrypted again (missing, revoked, expired, past its cap, or a master
  key that is gone fail the step with the reason), and when each HTTP call starts or CLI process launches it is checked again, so
  a revoke, an expiry or a rotation reaches the next call; a call already sent keeps its key. Every node execution under it records
  `cred:<id>` as its credential profile, so its usage and cost (and its spend cap) are those executions'.
- **Test.** `POST /api/credentials/{id}/test` (the **Test** button) makes one short completion ("reply OK") through the configured
  HTTP completion provider (`provider` in the body, else the credential's first allowed one, else `TestProvider`, else the first
  configured), at most `TestCallsPerHour` per credential (429 with `Retry-After` past it).
- **Audit and safety.** Every create, rotate, scope change, test, revoke and re-wrap, and each run's first use, is recorded with
  who and when (`GET /api/credentials/{id}/events`, the **History** button), with fingerprints only. Values are never logged and
  never reach review events, model-call artifacts (the call's key is redacted there) or traces. Revoking erases the ciphertext and
  wrapped data key.
- **Back up the master key with the database.** Stored credentials are only as recoverable as the master key that wrapped their
  data keys: back up the Data Protection key ring folder (or the master key file) together with every database backup, and
  restore both together. A database restored without its master key cannot decrypt any stored credential: steps under one fail
  with "could not be decrypted", and each owner must revoke it and add the key again. The key ring is not in the database.
- Left for later: another server process sees a revoke, rotation or scope change made elsewhere when its next step starts (the
  call-time check covers changes made through the same process); no UI yet to pick a credential when starting a run (copy the
  `cred:<id>` profile into the request).

### 5.3 Jev

Jev ("Jev System One", from TypeSafe) is a typed-decision model. You send it a state and a list of
typed questions:
- `noul`: yes or no;
- `choice`: one of a list of values;
- `score`: one of a set of levels.

It returns each answer with a probability. The engine treats those probabilities as calibrated. That
is why Jev is the first provider in the design's decision chain, with escalation to other models
below a confidence threshold.

| Dialect | Endpoint |
|---|---|
| `typesafe-native` | `{BaseUrl or https://api.typesafe.ai}/v1/systemone` |
| `openrouter-systemone` | `{BaseUrl or https://openrouter.ai/api}/v1/systemone` |
| `litellm-systemone` | `{BaseUrl}/v1/systemone` (a LiteLLM proxy; `BaseUrl` is required) |
| `litellm-passthrough` | `{BaseUrl}/typesafe/v1/systemone` (`BaseUrl` is required) |

Jev sends named questions. For a `choice` question, `criteria` maps option names to descriptions or
JSON `null`. For a `score` question, `criteria` lists level descriptions from lowest to highest, using
the label for any level without a description. The client maps score indices to the original labels
and records the model the proxy reports, both token counts and the cost. An HTTP 400 records one
rejected call and stops the decision chain without fallback. The diagnostic uses fixed validation
reasons and recognized schema paths. If the body stalls or the diagnostic exceeds its read or
parsing limits, the chain still rejects the request and displays `Provider diagnostic omitted.` See
[review engine design 7.3–7.4](design.md#73-jev-dialects).

```json
"Decisions": {
  "Providers": {
    "jev": { "Dialect": "typesafe-native", "Model": "jev-latest", "ApiKeyConfigKey": "Review:Secrets:JevApiKey", "ConfidenceThreshold": 0.7 },
    "haiku-cli": { "Dialect": "claude-cli", "Model": "haiku", "TimeoutSeconds": 120 }
  },
  "Chains": {
    "decisions-default": [ { "Provider": "jev" }, { "Provider": "haiku-cli", "Transport": "OneShot" } ]
  }
}
```

Set the key as `Review__Secrets__JevApiKey`. `jev-latest` is an alias; pin a version with, for
example, `"Model": "jev-1.14.0"`. The run records the model that actually answered. Cost comes from
the proxy's `x-litellm-response-cost` header when there is one, otherwise from the provider's
`InputPricePerMillionUsd` (default $0.042). Jev's response field names are not final, so the client
reads them leniently.

Every HTTP model call (Jev, `openai-chat`, `anthropic-messages`) sends its own call id as the
`x-litellm-call-id` header, so the proxy's request and spend logs name the same call as the run's
trace span (`antiphon.call.id`) and its stored record (`GET /api/review-runs/{id}/executions/{executionId}/calls`,
GitHub #171). `openai-chat` also sends `metadata` with the call, run and execution ids (not to
api.openai.com); set a provider's `"ProxyMetadata": true` to send it on Jev or `anthropic-messages`
too (only through a proxy that strips it), or `false` to stop it.

## 6. Deploying

### 6.1 One machine, standalone (the quickest way to try it)

`scripts/antiphon review-standalone` starts the review-only server and its Vite UI directly.
The standalone UI launcher uses `cmd.exe`. Run the commands from the checkout root.
On Windows, use `scripts\antiphon.cmd` with the same command names and flags.

- Starts Postgres 16 on port 17290 in the `antiphon-review-standalone-pg` container with a dedicated volume.
- Clones the repo to `--mirror-path`, or fetches an existing mirror that has an `origin` remote.
- Reads the App from Bitwarden and configures the server through environment variables.
- Starts the server on 17262 and the Vite UI on 17263.

```powershell
.\scripts\antiphon.cmd review-standalone --repo acme/widgets --vault-item "GitHub App - acme-review" `
  --viewer-login your-github-login --mirror-path C:\mirrors\widgets --public-base-url https://review.example.com
.\scripts\antiphon.cmd review-standalone --stop
```

- Install Docker, Git, the .NET SDK, Node (`npx`) and the `bw` CLI. Unlock `bw` and sign in to `claude`.
- The Bitwarden item needs `Client ID` and `Installation ID` fields and the PEM key in its notes.
  To deploy without Bitwarden, configure the server directly using section 4.
- Logs go to `logs/review-standalone/`.
- The defaults point at Antiphon's own repo and vault item. Pass `--repo`, `--vault-item`,
  `--viewer-login` and `--mirror-path` for your deployment.
- Polling runs every 120 seconds for `--repo` and considers open PRs without requiring the `antiphon`
  label. Use `--no-polling` to turn it off or `--poll-seconds` to set the interval.
- The command switches off the merge gate for `--repo`, so Antiphon merges approved PRs using the
  server's default `rebase` merge method. Pass `--no-auto-merge` to keep the gate on. `--local-only`
  keeps it on too (CARD-2204).
- `--sign-in` enables GitHub sign-in (section 7.1) and allows `--viewer-login` to sign in. It
  requires `--public-base-url` and a `Client secret` field in the vault item.
- Other options include `--no-client`, `--port`, `--client-port` and `--postgres-port`.

**It is safe beside a running stack (GitHub #78).**
- The server is built from a `git archive` of `--source`, HEAD by default, extracted to
  `%TEMP%\antiphon-review-standalone\source-<sha>`. It never writes the checkout's `bin` or `obj`,
  which a running AppHost may serve from. Uncommitted changes are not included, so commit first or
  pass `--source <ref>`. A commit is extracted once and reused.
- It runs as the `ReviewStandalone` environment, not Development. The checkout's user-secrets
  aren't loaded, and there is no demo seed and no viewer header. Its log is in
  `logs/review-standalone/`.
- Its ports, database container and log folder are its own, and the canonical stack's ports are
  refused. The Vite UI still runs from the checkout's `client/`.
- The server is built first through the build slot (label `review-standalone`, with the host's
  `-maxcpucount`), then started with `dotnet run --no-build`. A failed build, or no slot (exit 4),
  starts nothing (CARD-2204).

**Replaying changes against candidate checks.** To replay commit ranges with no GitHub at all, use
`--local-only`. It reads no vault, gives the server no App key, and removes any
`Review__Secrets__GitHubToken` or `Review__Secrets__GitHubOAuthClientSecret` it would inherit. Polling and sign-in are off, the merge gate stays on,
and the mirror becomes a Local repo, so nothing can be posted to a pull request. The server starts
from an allow-listed environment (CARD-2204): it keeps the system and profile folders, temp, locale,
the .NET toolchain, proxies and CA bundles, `CLAUDE_CONFIG_DIR`, `ANTHROPIC_*` and
`CLAUDE_CODE_OAUTH_TOKEN` (the reviewers' CLI sign-in), `CLAUDE_CODE_GIT_BASH_PATH` (Windows) and
`Review__*` (your own review settings). Every other inherited variable is removed, so an agent shell's
tokens and the nested-session markers (`CLAUDECODE`, other `CLAUDE_CODE_*`) never reach the server or a
reviewer. Bedrock and Vertex sign-in (`CLAUDE_CODE_USE_BEDROCK`/`_VERTEX` with `AWS_*`/`GOOGLE_*`
credentials) is not kept; use an `ANTHROPIC_*` key or gateway, or a subscription token, instead. A mirror with no `origin` remote is used as it is, without a fetch. Start reviews from **New review** with the
mirror folder, or with `POST /api/review-runs`.
- `--reviewer-model`, `--decision-model` and `--completion-model` set the reviewers' model for every
  tier, the decision chain's model and the completion chain's model. The last two default to
  `haiku`. Match them to a deployed instance to compare like with like.
- Put candidate checks in the instance folder (`Review__InstanceChecksPath`) or the repo's
  `.antiphon/review/checks/`, and compare runs with **Export JSON** on the Findings tab (posted,
  below the bar and dropped).

```powershell
.\scripts\antiphon.cmd review-standalone --local-only --mirror-path C:\mirrors\widgets --source origin/main `
  --reviewer-model sonnet --decision-model haiku --no-client
```

### 6.2 Inside an existing Antiphon (AppHost)

`scripts/antiphon review-github-setup` writes the App and review settings into the server's
user-secrets (`antiphon-server` by default).

```powershell
.\scripts\antiphon.cmd review-github-setup --repo acme/widgets --project Widgets `
  --vault-item "GitHub App - acme-review" --viewer-login your-github-login `
  --public-base-url https://antiphon.example.com --dry-run
```

`--dry-run` previews the settings with the key redacted. Run again without that flag to write
the settings, then restart the AppHost. Reviewers use the `delegation` transport on the local
runner, so set the repository URL and local path on the Antiphon project named by `--project`.
The command sets verification to run on a Haiku seat, enables polling and allows authors to
decide their own gates.

Re-run the command after a setting it writes changes. User-secrets persist across restarts and new
builds.

### 6.3 Docker

`docker-compose.review.yml` runs the review engine and nothing else. It has three services:
- **`antiphon`:** the server and its built UI on port 8080, with a health check at `/health`. It runs
  as user 1654 in the `Production` environment, so user-secrets, demo runs and the viewer header are
  off. It has no session runner, Hangfire or message broker. The image is built with the Claude Code
  CLI.
- **`postgres`:** `postgres:16`, with its own volume.
- **`state-init`:** runs once before the server and makes the state volume writable for user 1654.

No image is published; compose builds it from the repo.

**Set it up:**
1. Copy the template and fill it in. `review.env` is ignored by git and left out of the Docker build.
   ```bash
   cp docker/review.env.example review.env
   ```
   It holds the App (id, installation id, and the key on one line with `\n` for each line break), the
   repos to watch, the Claude sign-in, the UI's address, the merge method and who is acting. Any other
   `Review__` setting from section 4.3 can go there too.
2. Start the stack:
   ```bash
   docker compose -f docker-compose.review.yml --env-file review.env up -d --build
   ```
3. Open `http://127.0.0.1:8080`. `REVIEW_BIND_ADDRESS` and `REVIEW_BIND_PORT` in `review.env` change
   where it listens. To let other people in, put a reverse proxy with TLS in front (section 6.4).

**Claude sign-in.** Reviewers, decisions and verification all run `claude -p` inside the server
container. Set one of these in `review.env`:
- `CLAUDE_CODE_OAUTH_TOKEN`, for a Claude subscription. Run `claude setup-token` on any machine and
  paste the token it prints.
- `ANTHROPIC_API_KEY`, for an API key billed per token.

The image holds no credential. Deep groups use `opus`, standard groups `sonnet`, and decisions and
verification `haiku`. `REVIEW_DEEP_MODEL`, `REVIEW_STANDARD_MODEL` and `REVIEW_CHEAP_MODEL` change
them, and `REVIEW_MAX_PARALLEL` (2) caps the reviewers that run at once.

**Clones.** You don't clone anything. `Review:Agents:MirrorRoot` is `/state/mirrors`. On a repo's first
review, the server creates a bare mirror there (`/state/mirrors/<owner>/<name>.git`). It fetches each
PR's head into the mirror with the App's token. The token reaches git only through the git process's
environment: it is not in its arguments and is never written to the mirror.

**Where things are kept.** The `review-state` volume holds the mirrors, the logs (`/state/logs`) and
the keys that protect sign-in cookies (`/state/review-signin-keys`). The `review-pgdata` volume holds the runs.
`docker compose -f docker-compose.review.yml down` keeps both volumes; adding `-v` deletes them.

**Which settings win.** `docker-compose.review.yml` sets the fixed review-only settings: the
transport, the mirror root, the model providers and the switches that turn the rest of Antiphon off.
For those keys it wins over `review.env`.

**Review-only mode.** `ReviewOnly__Enabled=true` (set by the compose file and by `review-standalone`)
tells the server it has no session runner and no channel broker. The server does not start the
services that poll a runner: the watchdog, host stats, supervision and capacity recovery, session
health and reconciliation, the orchestrator tick, the runner event pump, phone-home recovery, runner
alarms, seat occupancy, host-load history (the pump that reads `{runner}/host-stats/history`, and
the worker that folds it), the orchestrator instructions snapshot, the subscription usage monitor, the
away digest, the agent task dispatcher and the Needs me push. It never probes the desktop runner, and the runner
directory hands no poller a desktop client. Requests do not ask a runner either (GitHub #252): Attention leaves the
runner's session list out (its `runnerConsulted` is false), and Needs me (`/api/needs-me`, the
`/api/needs-me/count` a browser tab polls) answers from review data only, with an empty Fleet group, instead of
waiting about 8 seconds on the placeholder runner address. A startup test composes this host and fails on any
hosted service left that reads the session runner or the runner directory without a session or task
in hand. Messaging is off by default in this
mode: `AntiphonMessaging__Enabled=false` builds no Kafka producer or consumer, and the channel
delivery and bridge services do not start. The log has one line at startup for each switch, naming
what was not started. Reviews, `/health`, `/api/version`, the run list and dry runs are unaffected.
`Watchdog__Enabled`, `HostStats__Enabled`, `Supervision__Enabled` and `HostLoadHistory__Enabled` are also set to `false`, so an
older image without review-only mode stays quiet too. `AntiphonMessaging__Enabled` works on any
deployment; it defaults to `true`.

**Asks over chat in review-only mode (GitHub #225).** With `AntiphonMessaging__Enabled=true` a
review-only host sends asks to `channels.outbound` and reads ask traffic back from `channels.inbound`:
`/link <code>`, button presses and typed commands on an ask, and the gateway's delivery receipts. A small
consumer (`AskInboundHostedService`) passes each message to the asks and drops everything else, with no
agent channel bridge: the bridge, the agent outbound pump and the unconsumed-event consumer never start
in this mode. It uses its own consumer group (`AntiphonMessaging:ConsumerGroup` + `-asks`). The trust
rules are the asks' own: `Asks__Chat__Gateways__<id>__Secret` for a trusted, signed gateway. A full host
with `ChannelBridge__Enabled=false` runs the same consumer. `Asks__Chat__Inbound__Enabled=false` turns it
off. Where nobody can message the bot, an instance administrator links an account with
`POST /api/asks/links`.

**Metrics and logs.** Prometheus can scrape `GET /metrics` (the server's meters in Prometheus text;
`Observability__Metrics__Prometheus__Enabled=false` turns it off). The OpenTelemetry console span
exporter is off (`Observability__ConsoleExporter__Enabled`, default `false`), so stdout carries no
span dumps. A request to an unknown server route is one information line with its method and path
(GitHub #203).

**Code host calls.** Review operators can open **Review runs → Code host calls** at
`/reviews/stats/code-host` even with Prometheus and debug logging off. This server keeps
the last 8,192 GitHub measurements in memory. Restarting clears the history. The page shows
the retained count, the count since startup and the time range so you can spot rollover.
Both tables rank groups by total elapsed time, including body reads. They show counts,
median, nearest-rank p95, maximum and request and response body bytes.

Select an endpoint to see which callers contribute to its cost. Select a caller to narrow
both tables further. The history shows up to 50 matching calls per page with HTTP status
or `error`, duration, bytes, a run link and the webhook type and delivery ID when known.
**Older calls** uses the last row as a cursor. New traffic can evict older calls.
**Refresh report** reads the latest local measurements without contacting GitHub.

To find which review operations send the most GitHub requests, group the last hour of calls
by caller and normalized endpoint in Prometheus.

```promql
sum by (caller, method, route) (increase(review_code_host_http_calls_total[1h]))
```

The duration histogram and request and response byte counters under `review_code_host_http_`
use the same dimensions plus `status`. Each page and conditional request counts separately.
Nested reads use the innermost caller, so an intake's CODEOWNERS fetch appears under `owners`.
Other callers include `intake`, `thread-sync`, `fix-check`, `checks`, `poll`, `trigger`, `refresh`,
`reconcile` and `workflow`. Calls outside these operations use `other`.

**Fewer calls (GitHub #324).** A refresh, trigger event or reconcile reads each URL once: a second
GET of the same URL within `Review:CodeHostCalls:ReadScopeSeconds` gets the first answer, and any
write forgets them. A fresh `pull_request` event answers its own pull request read. Answers with an
ETag are kept in the store, so a restart revalidates them with a `304`. A repository whose branch
protection the token cannot read is remembered for a day. Each operation counts its calls against
`RefreshBudget` and logs once when it reaches it, naming its busiest routes.

**Daily reconcile.** Event-enrolled repositories are not polled. Once a day (10 minutes after the
first startup, then every `Reconcile:IntervalHours`), each tracked pull request is read again and
compared with the state events keep (namespace `pr-state`). What drifted (`state`, `head`, `base`,
`title`, `body`, `draft`, `labels`, `reviewers`, `run head`, `run state`) is repaired as a poll
would and listed under **Daily reconcile** on the Code host calls page. Pull requests with nothing
new are read but not listed. `POST /api/review-stats/reconcile` runs a pass now.

The `review_code_host_http_recent_duration_seconds` gauge reports seconds for the same
in-memory window by `method`, `route`, `caller` and `statistic` (`p50`, `p95`, `max`) across
statuses. Use the duration histogram for queries over a different time range.

For individual calls, set `Serilog:MinimumLevel:Override:Antiphon.Server.Infrastructure.Review.GitHubCodeHost`
to `Debug`. The server logs elapsed seconds and body bytes with the normalized route, caller and
status, plus the review run ID and webhook type and delivery UUID when available. The first
intake can precede run creation. Run and delivery IDs stay out of Prometheus labels.

**The image on its own.** `docker build -t antiphon-server .` builds the server without the CLI; add
`--build-arg INSTALL_CLAUDE_CODE=true` to include it. The default image has the .NET runtime only, so
the dependency graph's restore (see "Dependency graph") cannot run in it; add
`--build-arg RUNTIME_BASE=mcr.microsoft.com/dotnet/sdk:9.0` for an image that has the SDK (GitHub #246;
several hundred MB larger). `docker-compose.review.yml` builds on the SDK base by default; set
`RUNTIME_BASE=mcr.microsoft.com/dotnet/aspnet:9.0` for the smaller image. `docker-compose.yml` is the
full Antiphon stack with a session runner, and it has no review settings.

**One startup warning is expected.** The log shows `Data protection key ring ... is not ready`
once at startup. That is the server's own key ring, which protects stored agent API keys. A
review-only server stores none, so it needs no certificate. Sign-in uses its own key ring
(`/state/review-signin-keys`), and the warning says so. To use the server's own ring in a
container, see "Key ring in containers" in `docs/agent-credentials.md`.

**What has been tested.** On 2026-11-24 this compose file was built and started on a Linux host with
placeholder settings. These checks passed:
- `/health` and `/api/version` answer, the UI loads, and the review API answers;
- the server runs as user 1654 with a writable home, `claude --version` reports the pinned version,
  and `claude -p` without a sign-in says it is not logged in rather than failing;
- with sign-in on, the API answers 401 without a session, login redirects to GitHub, a forged
  callback is refused, and the sign-in key is written to the state volume;
- with sign-in off, the API answers as the default viewer.

Tests also cover the mirror against a local git origin.

**End to end, also on 2026-11-24.** The same compose file ran against a real GitHub App and a Claude
subscription token (`CLAUDE_CODE_OAUTH_TOKEN`), behind HTTPS, polling a small private demo repo with
three open PRs. In about two minutes all three ran from intake to their next wait:
- **A docs-only PR:** categorised `docs`, needed no reviewers, was approved by the App's bot with
  both `antiphon/*` statuses green, and waited at the merge gate.
- **A feature PR:** three Opus reviewer groups ran, verification passed, and the bot posted a review
  with an inline finding. The `antiphon/review` status linked to the run page.
- **A PR with two planted defects:** both were found as major findings. A status change that skipped
  the board's rules was caught by one of the repo's own checks (section 9). A date comparison with
  its operands swapped was caught by the built-in correctness check.

The server created the mirror itself, and a full GitHub sign-in in a browser worked: the UI was sent
to GitHub, came back signed in, and showed the login with a Sign out item.

**Probes and sizing for large PRs (GitHub #330).**
- Point a liveness probe (Kubernetes `livenessProbe`) at `GET /health/live`. It runs no check, so a slow
  or busy database never restarts the server. Keep `GET /health`, which includes the PostgreSQL check,
  for readiness and for the compose health check.
- A reviewer's answer is saved the moment the CLI returns it, before its transcripts and call records
  are written. A server restarted before the run took the answer reads it back and does not run, or
  pay for, that reviewer again. Reviewers still running at the restart do start again: their CLI
  processes ended with the server.
- Large budgets need memory. Each running reviewer holds its prompt, its CLI output and its transcript
  while it runs, and its call record is written from them once it answers. With a `PackDiffTokenBudget`
  above 100000 and 10 or more reviewer groups, give the container at least 4 GiB and 2 CPUs.
  `Review:Agents:Cli:MaxParallel` caps how many reviewers run at once; lower it on a small container.
  .NET's GC heap is limited to 75% of the container's memory by default, and a heap near that limit
  spends long pauses in full collections. One CPU leaves request handling no room while an answer is
  written. If a liveness probe still fails during a large round, allow a timeout of 30 seconds and
  5 failures.

### 6.4 Exposing the UI

- **Sign-in off (the default):** anyone who can reach the UI acts as `DefaultViewerLogin`. Put it
  behind a private network: a VPN, a tailnet, or a reverse proxy with its own authentication.
- **Sign-in on (section 7.1):** the API needs a GitHub session, so the UI can be reached from the
  internet. Serve it over HTTPS. The session cookie is marked Secure when `PublicBaseUrl` starts with
  `https://`. The UI's own files stay public, but they hold no data.

Either way, set `Review:PublicBaseUrl` to the address people use. The links in GitHub statuses use it,
and so does the sign-in callback.

Serve it over HTTPS even on a private network. Browsers set to always use secure connections refuse
a plain `http://` address with an error page; Chrome did so for a tailnet address in testing. If you
change from `http://` to `https://`, update the App's callback URL too (section 3), and redirect the
old address so the links already posted on PRs keep working.

## 7. People, gates and merging

### 7.1 Signing in, and who is acting

**With sign-in off (the default),** every UI and API request acts as `Review:DefaultViewerLogin`, or
as `admin` when that is not set. With `AllowViewerHeader` on, the `X-Review-Viewer` header can name a
different viewer. The UI does not send that header, so only a proxy or a test would.

**To turn on sign-in with GitHub:**
1. In the GitHub App's settings, set the callback URL and generate a client secret (section 3, step 8).
2. Set these, the secret through your secret store:
   ```
   Review__Auth__Mode=GitHub
   Review__Auth__ClientId=Iv23xxxxxxxxxxxxxxxx
   Review__Secrets__GitHubOAuthClientSecret=<the client secret>
   Review__PublicBaseUrl=https://review.example.com
   ```
3. Restart the server. Its log says `Review sign-in: GitHub (client …)`, and
   `GET /api/review-auth/status` answers `"mode": "GitHub"`.

What happens then:
- **Every `/api` and `/hubs` request needs a session**, apart from `/api/review-auth/*` and
  `/api/version`. Without one, the API answers 401 `sign_in_required`. The UI then sends the
  browser to GitHub, and back to the same page afterwards. `/health` stays open.
- **Who may sign in:**
  - a login in `Review:Auth:AllowedLogins`;
  - anyone with at least `RequiredRepoPermission` (default `write`) on one of the repos this
    instance reviews. These are the repos in `Review:Polling:Repos`, `Review:Agents:Repos` and
    `Review:CodeHosts:Repos`, plus every GitHub repo that has a review run.

  Antiphon asks GitHub with the App's own token (`GET /repos/{repo}/collaborators/{login}/permission`).
  Anyone else sees a "No access" page and gets no session.
- **Who acts:** the signed-in login. The header shows it, with a **Sign out** item. The
  `X-Review-Viewer` header is ignored.
- **Sessions:** a cookie, `antiphon.review.session` (HttpOnly, SameSite=Lax). It lasts `SessionHours`
  (a week by default) after its last use. Repo access is read once, at sign-in, so after someone's
  access changes they sign out and in again. The cookie's keys are in `Review:Auth:KeyRingPath` when
  it is set, else in the server's own key ring. Keep that folder across restarts, or everyone signs in
  again. In a Linux container, set it (the review compose file uses `/state/review-signin-keys`):
  there, the server's own key ring makes no keys without a certificate, and sign-in fails.
- **Turn it on only on a server that runs the review engine alone,** such as `review-standalone`
  or the review compose file. On a full Antiphon, the session runner and the scripts call the API
  without a session, so they would be locked out.

**To turn on OIDC sign-in (CARD-2188):** for a deployment with its own OpenID Connect provider
(Keycloak, Entra ID, Okta and the like) and no authenticating proxy.
1. Register a confidential client at the provider with the callback URL
   `{Review:PublicBaseUrl}/api/review-auth/callback` (without `PublicBaseUrl`, the request's own origin), the
   authorization-code flow with PKCE, and the scopes `openid profile`.
2. Set these, the secret through your secret store:
   ```
   Review__Auth__Mode=Oidc
   Review__Auth__Authority=https://idp.example.com/realms/review
   Review__Auth__ClientId=antiphon-review
   Review__Secrets__OidcClientSecret=<the client secret>
   Review__Auth__KeyRingPath=/state/review-signin-keys
   Review__Auth__OidcBindings__0__Issuer=https://idp.example.com/realms/review
   Review__Auth__OidcBindings__0__Subject=<the provider's subject for this person>
   Review__Auth__OidcBindings__0__Login=octocat
   Review__Auth__AllowedLogins__0=octocat
   Review__PublicBaseUrl=https://review.example.com
   ```
3. Restart the server; a running server never changes mode. Its log says `Review sign-in: OIDC (issuer …, client …)`
   with the binding count, and `GET /api/review-auth/status` answers `"mode": "Oidc"`.

**The server refuses to start** in OIDC mode, naming the problem, when:
- `Authority`, `ClientId`, the client secret (`Review:Secrets:OidcClientSecret`, or the key `OidcClientSecretConfigKey`
  names) or `KeyRingPath` is not set. The GitHub secret is never read in OIDC mode, so it never reaches the provider.
  Single-use sign-in attempts are recorded in `<KeyRingPath>/oidc-attempts`, so a replayed callback is refused after
  a restart too.
- an `OidcBindings` entry lacks its `Issuer`, `Subject` or `Login`;
- `RequiredRepoPermission` is not `none` and `AllowedLogins` is empty: OIDC sign-in reads no repo access, so either
  list the logins or set `RequiredRepoPermission=none`;
- the `Authority` is not https (http only on `localhost` or `127.0.0.1`), `Scopes` include `offline_access`, or
  `LoginClaim` is the e-mail claim.

What happens then:
- **Every `/api` and `/hubs` request needs a session**, as with GitHub sign-in. The `X-Review-Viewer` header
  never authenticates while OIDC sign-in is on: the header and OIDC never both name the viewer.
- **Who may sign in:** a person whose provider issuer and subject an `OidcBindings` entry links to a login, when
  that login is in `AllowedLogins` or `RequiredRepoPermission` is `none`. They then decide on every repo, subject
  to `HeaderViewerRequiredRepoPermission` per decision (below). E-mail never links an account. With
  `TrustLoginClaim` (off by default) an unbound subject signs in as its `LoginClaim` (`preferred_username`), mapped
  by `Review:Identity` (saved logins included), unless that login is bound to another subject. Anyone else sees a
  "No access" page and gets no session.
- **Pages** show a fixed sentence and a reason code only (`state-expired`, `cancelled`, `no-login`,
  `no-access`, `audience-mismatch` and so on), never the provider's error text, a claim or a token.
- **Who acts:** the linked login, `loginSource` `OIDC sign-in`. The viewer cannot save a different login.
- **Sign out** ends the Antiphon session only. Your session at the provider is unchanged, so the next sign-in may
  take one click.
- **BYOA keys** are bound to the authority: a key made with sign-in off or under GitHub sign-in stops working, and
  its owner makes a new one.
- A non-empty `PathBase` is not supported: the callback is always the origin plus `/api/review-auth/callback`.
- Actions outside the review engine still run as the seeded `admin`, as with GitHub sign-in.

In every mode:
- **PR comment commands** act as the GitHub user who wrote the comment.
- **The poller** acts as `antiphon`, and everything is posted on GitHub as the App's bot.

**Mapping an identity to a GitHub login (GitHub #97).** Behind a proxy or with a default viewer, the
viewer is known by an identity-provider name such as `first.last`. That rarely equals the GitHub
login, so the author check, the Mine queue and owners would not match. `Review:Identity` maps the
name. The steps run in order, and the first answer wins:
1. A login this viewer saved for the host, source `user`. It is read before the cache and before the
   later steps, and it is not cached, so clearing it shows the next step on the following request.
2. `Overrides:<identity>:github`, an alias table, for example `Overrides:first.last:github = flast-gh`.
3. `ResolverUrl`, called as `GET <url>?identity=first.last&host=github`, with `ResolverToken` as a
   bearer token when it is set. It answers `{ "login": "first-last" }`, or 404 for an unknown identity.
   A 200 with no `login` counts as no answer, like a 404. A failure (a 5xx, an error, or a timeout after
   `ResolverTimeoutSeconds` (2), capped at 5 because the viewer is resolved on the request) is logged,
   without the URL or the token, and the next step runs. When `ResolverExtension` names a registered
   extension that sets `AllowIdentityResolution: true`, that extension replaces the URL for a trusted
   proxy's header, and the URL is not called (CARD-2225). Its answer has source `extension`. A default
   viewer and sign-in names skip this step. See
   [Identity resolver](http-extensions.md#identity-resolver).
4. `Rule`, a declarative transform. It applies `Lowercase`, then `Replace` (for example `{ ".": "-" }`),
   then a `Pattern`/`Replacement` regex, then `Prefix` and `Suffix`.
5. Otherwise the identity is used unchanged.

Answers are cached for `CacheMinutes` (10), at most 4096 identities, and the cache is cleared when the
settings change. An answer reached because the resolver failed is never cached (CARD-2195): the last good
resolver answer for that identity is used instead when there is one, and otherwise the rule answers for
that request only. After a failure the resolver is not asked again for 30 seconds, so a dead resolver
does not slow every request. `GET /api/review-me` shows the `identity`, the mapped
`login` and its `loginSource` (`user`, `override`, `resolver`, `extension`, `rule`, `identity`, `code-host sign-in` when
GitHub sign-in already gives the login, `OIDC sign-in` when OIDC sign-in does, or `byoa key` when a BYOA key supplies
it), so a mismatch is visible.

Looking up a GitHub login returns every matching identity in source order: `user`, `override`, `rule`,
then `identity` when the login can also map to itself. Saved logins and overrides can be reversed.
A rule that only adds a prefix or suffix can also be reversed. Lowercase, replacements, and regex
rules yield an `unknown` rule result. The resolver only answers forward queries, so lookup skips it.
Lookup reads the catalog snapshot. A save is visible on the next lookup, and a failed reload keeps
the previous match. A review-gate ask records the matches and still addresses the GitHub logins.
The recorded identities grant no recipient status, decision, or permission.

A C# script rule and an admin view of the identities seen are planned for later slices.

**Behind an authenticating proxy (GitHub #96).** A gateway that signs people in, for example Envoy
doing OIDC against Keycloak, can name the viewer in a header:
- Set `Review:AllowViewerHeader` to `true`. `Review:ViewerHeaderName` (`X-Review-Viewer`) names the
  header. `ViewerDisplayNameHeader` and `ViewerEmailHeader` optionally name headers for the display
  name and e-mail. A `Viewers` entry's display name wins over the header.
- Map the identity to a GitHub login with `Review:Identity` (above), not a rewrite at the gateway.
- Set `Review:HeaderViewerRequiredRepoPermission` (for example `write`) to check repo access as GitHub
  sign-in does. A header or default viewer then decides a repo's gates only when the code host reports
  that permission for their mapped login (`Review:Identity`, below the proxy's own name). A login the
  viewer saved is trusted the way an override is. The check asks GitHub whether that login may decide;
  it does not check that this identity owns the login. The check
  uses the instance's GitHub token. Without it, any viewer may decide any gate. The check fails closed
  (CARD-2196):
  - The value must be `read`, `triage`, `write`, `maintain` or `admin`, which rank in that order, so
    `maintain` refuses a writer. Anything else, `none` included, stops the server at startup. If the value
    is changed at run time to something else, every decision is refused. To turn the check off, leave the
    setting unset.
  - The permission is read from GitHub's `role_name`, so `maintain` and `triage` are told apart from
    `write` and `read`. A custom role counts as its base permission.
  - A login GitHub does not know (404), and a permission that cannot be read, are refused.
  - A Local review has no code host to ask, so its gates cannot be decided while the setting is on.
  - The gate's `viewerCanDecide` and `viewerCannotDecideReason` carry the same check, so the UI does
    not offer a decision the server would refuse. That costs one GitHub call per repo per request
    while the setting is on.
  - GitHub sign-in (`Review:Auth:Mode` GitHub) skips this check: it checks repo access at sign-in. OIDC sign-in
    does not: it reads no repo access at sign-in, so with the setting on an OIDC viewer's linked login is checked per
    decision, like a header viewer's.
- The proxy must strip a client-sent copy of the header at the edge. Restrict the server's ingress to
  the proxy, because anyone who can reach the server directly can send the header. API clients go
  through the proxy with their bearer token like a browser does.
- An open browser tab whose gateway session expires sees a plain-text 401 (`OAuth flow failed.`) on
  each `/api` call, because the gateway answers before Antiphon can return `sign_in_required`.
  `GET /api/review-auth/status` reports the resolved mode as `gatewayMode`. While that is
  `header-identity` (`Byoa:Gateway:Mode`, or `auto` once this request carries the viewer header),
  the UI reloads the same path, query and hash once so the gateway can run its login redirect. If
  that reload does not help, it shows "Your session expired, sign in again" with a button. Any other
  mode keeps today's behaviour: a non-JSON 401 stays an error on the page (GitHub #223).

OIDC sign-in in Antiphon itself is the alternative to a proxy (above). A request the trusted-proxy header
authenticates records the mapped login on `ICurrentUser.UserName`. `UserId` stays the seeded admin.
The header grants no rights.

### 7.2 Who may decide a gate

Anyone may decide a gate, except the PR's author, compared case-insensitively. A repo listed in
`Review:Policy:AuthorMayDecideRepos` lets the author decide too. With GitHub sign-in on, a person also needs
`RequiredRepoPermission` on the PR's repo, while a login in `AllowedLogins` may decide on every repo. With OIDC sign-in
on, everyone who can sign in may decide on every repo, unless `HeaderViewerRequiredRepoPermission` is set (section 7.1).
There are no team checks for decisions made in Antiphon. An approval on GitHub counts only from an owning team's member
(section 7.3).

With sign-in off, the UI acts as one login. So set `DefaultViewerLogin` to your own login, and add
your repo to `AuthorMayDecideRepos` if you review your own PRs. Without that, you can't decide gates
on your own PRs.

### 7.3 The gates

| Gate | Opens when | Decisions | Can be switched off |
|---|---|---|---|
| `human-approve` | A clean round needs a person. The reasons include a human-required category, a large or risky change, an unverified high-severity finding, or conceded disputes (section 8). Once one round of a PR needs a person, every later round of that PR does too. | Approve, another round (with an optional steer), close | No |
| `human-review` | The bot-only round limit is reached (`HumanGateAfterBotOnlyRounds`, default 3), or a loop goes past its iteration limit | Approve, another round, close | No |
| `merge-gate` | After every approval, from the bot or a person | Merge, don't merge | Yes (`optional: true`) |
| Disputed findings | The dispute adjudicator escalates a disputed finding to a person (section 7.7) | Per finding, or for all at once: agree with the author (dismiss it), agree with the review (keep it open), or leave it undecided (close the gate; it stays disputed) | No; `Review:Policy:Disputes:Enabled: false` stops the adjudicator, and disputes then wait for a person |

What each decision does:
- **Approve** on `human-approve` or `human-review` sets `antiphon/approval` to success at the reviewed
  head.
- **Another round** reviews again, and passes any steer text to every reviewer.
- **Close** stops reviewing the PR.

**A gate approval as a GitHub review (GitHub #343).** A branch whose protection or ruleset requires an approving review
does not merge on `antiphon/approval` alone. `Review:Policy:GateApprovePostsReview` (also per repo, and in a layer or a
run's policy overrides) says what a person's **Approve** at `human-approve` or `human-review` posts besides the status:

| Value | What it posts |
|---|---|
| `none` (unset) | Nothing: the status only, as before. |
| `review` | An approving review by the bot account at the reviewed head: "Approved in Antiphon by X at the approval gate (link to the run)", then the reasons the gate asked a person. It follows the `bot-approve` rules: the reviewed head only (a head that moved posts nothing; branch protection's stale-review rule handles new pushes), and never a second approval of a head the bot already approved. An approval decided by a review on GitHub (#334) posts nothing more. The `human-approve` step's output records `gateReview`: `posted`, or why it was not. A code host refusal is noted there and logged; the gate's approval stands. |

Before the merge gate offers Merge, Antiphon reads whether the base branch still needs approving reviews: the PR's
`reviewDecision`, and the count from the branch's rulesets (`pull_request` rule) and its branch protection (readable
only with admin access; without it the rulesets' count stands). When they are not met, the gate's reasons and a run
warning say "GitHub still needs N approving review(s) from someone with write access (a code owner among them, when code
owners must approve) before it will merge (PR link)". Merge stays offered. A merge GitHub refuses with its 405
("approving review is required") fails the `merge` step with that reason, as a run warning and a PR comment
("**Antiphon review** · merge: GitHub needs an approving review before it merges ..."), and the run parks at
`await-merge` for a person.

The merge gate passes by itself when there is nothing for Antiphon to merge: no PR, or a code host
that cannot merge. A person can also merge on GitHub at any time, and that ends the run.

**A small push after an approval (GitHub #371).** By default any push after a person's approval asks a person again.
`Review:Policy:SmallPushLines` (also per repo, and in a layer or a run's policy overrides; 0 or unset is off, at most 500) keeps the
approval when the author's change since it is at most that many lines, added and removed together:

- The push still gets its own round. Findings that block go back to the author, as always. Only the question to the person is saved.
- The count starts at the head the person approved, so several small pushes add up. Commits brought in from the base do not count.
- It asks again, whatever the size, when there is a reason to ask a person that was not there at the approval, when part of the review failed,
  when someone asked for the review again, when the approver may no longer approve, and when the change cannot be counted in lines (a file
  mode, a rename, a binary file, a submodule, a commit that cannot be read).
- A kept approval is recorded on the new round's gate, posted on the PR, and set at the new head ("Approved by X (kept from abc1234)"), with the
  approving review when `GateApprovePostsReview` is `review`. It can be undone like any other. A withdrawn one is one of the gate's reasons.
- The run page says so beside **Approve** when the rule is on (`smallPushLines` on the run).
- Approvals by the bot, and approvals given on GitHub (below), follow their own rules.

**An approval on GitHub (GitHub #334).** A person who may decide the gate can approve the PR on GitHub instead of in
Antiphon. `Review:Policy:AcceptHostApproval` (also per repo, and in a run's policy overrides) says what happens:

| Value | What an approval of the reviewed head does at an open `human-approve` or `human-review` gate |
|---|---|
| `approve` | Decides the gate **Approve** as that person. The PR comment and `antiphon/approval` say "approved by X on GitHub (review N)". |
| `flag` (unset, GitHub #333) | Shows "already approved on GitHub by X" on the gate, in the queue, on the run page and in the team digest, and says so on the PR. The gate still waits for a decision. |
| `ignore` | Nothing. |

- **Who counts.** GitHub approvals from bots and the PR author never count. `AuthorMayDecideRepos` applies only
  to manual decisions. A named owner must match the approving login or GitHub must confirm active membership
  in an owning team. If membership is unreadable, another verified team or an individual owner can still qualify.
  Only a PR without named owners accepts repository owner, member or collaborator association alone.
- **At an open gate.** In the same trigger pass, Antiphon checks the submitted review ID, login and commit against
  the current GitHub approvals. A later request for changes replaces that person's approval. Missing, replaced
  or inconsistent reviews leave the gate unchanged. Only the gate's reviewed commit can pass. An eligible
  submission for a different commit is flagged with the number of commits since, when known.
- **When a gate opens.** Antiphon checks current approvals before asking, including on sticky rounds. It prefers
  the reviewed head. It can also use an ancestor if the comparison succeeds and the changes since that approval
  touch no file with an open finding. A base merge can qualify this way. In `approve` mode the gate can pass
  without a new request. In `flag` mode the waiting summary names the GitHub approver. `ignore` skips both checks.
- **Permission.** The workflow must offer Approve. When header authentication requires
  `Review:HeaderViewerRequiredRepoPermission`, the approving login must have that permission even at gate opening.
  Unknown or insufficient permission leaves a flag. The open gate also enforces the bot-round-limit moved-head check.
- **Dismissed.** When the approving review is dismissed on GitHub, the gate is marked and the PR is told. A decision
  it already made stands: ask for another round to review again.
- **Trigger decisions.** Each approval or dismissal event is its own row in the trigger decisions (event `Approval`),
  with its recorded outcome in **Explain PR**. Other updates on the same head do not hide the event.
- **Known limits.** GitHub can change after Antiphon reads a review. A gate save, a PR comment and the audit
  entry are separate writes. An interruption can leave the displays out of sync even if a later delivery succeeds.

### 7.4 Switching a gate off, and merging

`Review:Policy:GatesOff:<node-id>` lists the repos (`owner/name`, or `*` for every repo) where a gate
passes without a person. Only gates the workflow marks `optional: true` can be switched off, and
today that is only `merge-gate`.

```
Review__Policy__GatesOff__merge-gate__0=acme/widgets
```

Once the merge gate passes, Antiphon does the following:
1. It checks whether the base branch moved, and updates the branch if it did.
2. It merges with `Review:Policy:MergeMethod` (`rebase` by default, or `squash` or `merge`). The merge
   is pinned to the approved head, so GitHub refuses it if someone pushed in the meantime.
3. If GitHub refuses, the step is marked failed and the PR waits for a person to merge.

The run closes when GitHub reports the PR merged.

### 7.5 PR comment commands

Comments are acted on only when the author is an owner, member or collaborator of the repo:
- `/antiphon review [steer]` starts a review, or asks for another round, with an optional steer
  for the reviewers.
- `/antiphon recheck` does the same with no steer. At a human review or approval gate both commands
  reply with directions to the gate. A person must decide there, even after a push.
- `/antiphon check-fixes [steer]` checks the latest active run's findings against the current
  head, even without a push. For example, `/antiphon check-fixes focus on F29` steers the verifier.
  The command replies once with the result or the reason it could not run.

On GitHub, choose **Re-request review** beside the bot in **Reviewers** to review the latest
commits immediately. This cancels the pending update debounce, even during a four-hour window.
The usual pending status acknowledges the request. The round history and summary name the requester.
If the head is unchanged, the trigger rule's `reRequest` (`nothing` or `rerun`) controls whether the bot replies or
reruns, and the instance rule's `reviewRequestTeams` lists the teams whose requests count (`trigger-opt-in.md`).
To keep a repo out of a listed team's requests, set `reviewRequests: off` on its rule; to ignore only the requests GitHub
makes from CODEOWNERS when a PR opens or is marked ready, set `reviewRequestSource: manual` (GitHub #397). Ignored requests get no reply.
If the PR has no run, a request starts one under the same start rules as `/antiphon review`,
including `commandsOnUnenrolledRepos`. GitHub must confirm that the requester has repository write
access. The PR author's permissions do not qualify another person to request a review.

Addressing the bot by name in a PR comment is a request too (GitHub #351): `@review-bot can you approve this pr`,
where `review-bot` is the posting login (a GitHub App's `slug[bot]` is also addressed as `@slug`) or a handle in
`Review:Triggers:MentionLogins`. It acts as `/antiphon review` with the rest of the comment as the steer when the PR
has no run, and as **Re-request review** when it has one (a round on the live head, skipping the debounce; `reRequest`
on an unchanged head). It gets the 👀 reaction. Matching is case-insensitive and needs a whole handle
(`@review-bot-staging` does not match); a mention in a quoted line, a code span or a fenced block does not count, nor
does any comment by a bot. A trusted association (owner, member, collaborator) or repository write access is
required. `Review:Triggers:Mentions: off` turns this off.

A mention gets a short reply built from the run's state, never written by a model (GitHub #352). The comment's intent is read
by fixed rules:

| Comment (after the mention) | What happens |
|---|---|
| asks for a review, or anything else | starts the run or a round as above; the reply says which, with the run link |
| "can you approve" | starts a run if there is none or the head moved; otherwise no round. The reply says what approval waits on: open findings above the bar (with thread links), a human gate and who it waits on, failed or running checks, unreviewed commits, a pause. The bot never approves because it was asked. |
| "why haven't you approved", "what's blocking" | the same reasons, no round |
| "status", "where is the review" | stage, round, queue position and the run link, no round |
| names a finding (`F3`) | the finding's severity, place, title and text, and a link to its thread, no round |
| thanks or a short acknowledgement | nothing: no reply, no reaction |

| `Review:Replies:Mentions` setting (default) | Meaning |
|---|---|
| `Enabled` (true) | Off: a mention gets the reaction only and acts as a review request. |
| `MaxRepliesPerPrPerHour` (5) | Replies to mentions on one PR within an hour; later mentions get the reaction only. 0: no limit. |

The PR's author may also use these, and so may an owner, member or collaborator (GitHub #228):
- `/antiphon accept F1 <reason>` accepts finding F1 as it is: it is dismissed as an accepted risk,
  with the reason, and its thread is resolved. A blocker is cleared this way only by an owner, member
  or collaborator who is not the PR's author (NotABlocker, design 11.6).
- `/antiphon wontfix F1 <reason>` is the PR author's call on a non-blocker: it is dismissed as by
  design ("Won't fix: reason") and its thread is resolved.

Both need the finding's key and a reason; the reason is recorded for the learn loop.

- `/antiphon flow <name>` (GitHub #237) puts the PR on the named flow from `.antiphon/flows/`; with no name it replies
  with the PR's flow, why it was picked, and the flows the repo has. A `flow:<name>` label still wins over the command.
  The PR's author may use it too.

A command must begin the comment. An accepted `review` or `recheck` gets a 👀 reaction and the
pending commit status, and no reply (GitHub #234; `Review:Polling:AcknowledgeSuccessWithComment`
brings the "Round 2 queued." reply back). A refused or failed command gets a 😕 reaction and a reply
saying why. `accept`, `wontfix` and the trigger commands (`skip`, `unskip` and the rest) reply with
what they changed. The runs page also has **Check GitHub now**, which runs a poll pass
straight away.

### 7.7 Disputed findings: how a PR author accepts or disputes a finding (GitHub #228)

When you disagree with a finding or accept the risk it names, you have these options.
- **Dispute the scope.** Reply “Not due to this PR.” on the thread, or write “F6: not from this PR”
  in a PR comment or submitted review. Use a standalone statement. Antiphon checks the finding's
  original file and lines against the whole PR at the reviewed base and head. A proxy thread on a
  changed line does not put the finding in scope. Any overlap with a diff hunk, including context,
  counts as inside.

  With dispute settlement enabled, a confirmed miss dismisses that instance as **out of scope**
  (`out_of_scope`) without a model call, even after a hold. A blocker goes to a person instead.
  The defect may still exist. The dismissal records no acceptance of risk. If the location is
  inside or the evidence is incomplete, the usual dispute policy applies.
- **Reply on its thread.** Say why ("false positive: the value is validated in `Parse`", "by design:
  the producer and its consumers ship together"). Antiphon reads the reply as a dispute and settles
  it right after it syncs the thread. Its adjudicator reads the finding, the flagged code and the
  thread, and does one of three things:
  - It **concedes**: the finding is dismissed (false positive, by design, accepted risk or proven out of scope), the thread
    is resolved, and the concession is recorded for the learn loop.
  - It **holds**: the finding is open again, with a reply that says why.
  - It **escalates**: a person decides on the review's disputed findings gate. For each finding on it
    they **agree with the author** (the finding is dismissed), **agree with the review** (it stays open
    and is re-checked next round), or **leave it undecided** (the gate closes and the finding stays
    disputed). "Apply to all" picks one choice for every finding; each can then be changed, so two
    findings that lean opposite ways get opposite decisions (GitHub #336).

  The gate follows its findings (GitHub #336). A finding on it that is settled another way (dismissed
  or accepted on its page, its thread resolved, fixed, a PR command, the author policy) shows as
  settled there at once, with how and by whom ("Settled: dismissed by lee"). When the last one is
  settled, the gate closes by itself as "superseded: every disputed finding on it was settled".

  The adjudicator escalates instead of deciding when it is unsure (below
  `Review:Policy:Disputes:Threshold`), when it would concede a blocker (a person clears a blocker),
  and when you dispute a finding again after it was held. While a finding is disputed, the fix
  check does not reply "still present" on its thread; the dispute settles it.
- **Resolve the thread** on GitHub. Antiphon records who resolved it. For an open non-blocker
  Antiphon raised outside this PR, resolution dismisses the instance as out of scope even without
  a reply or with dispute settlement disabled. No bot reply follows. Other open non-blockers are
  accepted and reopen if the thread reopens. A blocker stays open until a round verifies a fix or
  a reviewer clears it.
- **Comment** `/antiphon accept F1 <reason>` or `/antiphon wontfix F1 <reason>` (section 7.5).
- **Dismiss it on the run page**, with a reason.

`Review:Policy:Disputes:AuthorAcceptsRisk` (per repo, `accept`, `adjudicate` or `hold`) decides what
your own reply does when it says a non-blocker is by design or an accepted risk:
- `accept` records the finding as accepted.
- `adjudicate` (the default) sends it to the adjudicator, like any other dispute.
- `hold` keeps it disputed until a person settles it.

Antiphon processes PR comments and submitted reviews together in timestamp order. If a collaborator disputes a
finding first, your by-design reply can still settle that dispute in the same sync. If a trusted reviewer has
already deferred the finding, your later reply is recorded and the finding stays deferred.

A blocker always goes to the adjudicator. The same policy applies to an answer in a PR comment as to a
thread reply.

**Agreeing, and deferring (GitHub #254).** A reply that agrees with a finding and moves the work out of
the pull request ("Agreed. Deferred to [TICKET-12](link)", "follow-up later") is read as deferred. From
the PR author or an OWNER, MEMBER or COLLABORATOR, it defers a non-blocker: the finding is Deferred, the
event records the reason FixLater and keeps the reply, with its ticket link. A blocker stays open (a
reviewer clears it). A reply that agrees and says nothing about a fix is read as accepted, and
`Review:Policy:Disputes:AcceptedReply` (per repo and in policy layers, `disputes.acceptedReply`) decides
what it does:
- `quiet` (the default) keeps the finding open, because it is still right and not fixed.
- `accept` settles a non-blocker like a resolved thread (Accepted). A learn proposal that changes it
  counts as lowering a gate.

When a trusted accepted or deferred reply leaves the finding open (a blocker, or `quiet`), the finding is
marked `acknowledged` and the fix check stops replying "Still present ... after the author's change": it
records the verdict as a note on the finding and in the round summary ("still present at `abc1234`
(dana agreed with it)"). A later trusted reply that says something else clears the mark.

A GitHub quote reply in a PR comment (`> **F4** ...`, a blank line, the answer) is one answer to the
quoted finding: the paragraphs after the quote stay with it until the next quote or `F8:` line, and a key
the answer mentions in passing ("together with F3") does not move it to that other finding.

A reply on the review body is read item by item (GitHub #336). A quote of the whole review supplies
context only. A general introduction like “The cache policy is by design” applies to no finding.
Each line, sentence or clause separated by a semicolon names its own findings. Antiphon checks for a
whole key first, then an exact title of at least 16 characters, then an exact `path:line`. In the answer
itself, a whole repository-relative path like `src/Imports.cs` also works if just one eligible finding
uses that file. A different line number or a longer path won't match by file alone.

“F2 and F3 are fixed” answers both. A label like `- **F7**:` keeps the item with F7 even if it mentions
F4. Consecutive items for the same finding stay together, including follow-up sentences that name
no finding. A general reply disputes nothing.

### 7.8 Reacting to a finding (GitHub #335)

To rate a finding without replying, put a GitHub reaction on the inline comment Antiphon posted for it:

- 👍 ❤️ 🚀 🎉 mean the finding was useful.
- 👎 😕 mean it is noise or a false positive.
- 👀 (Antiphon uses it to acknowledge commands) and 😄 are not counted.

A reaction is feedback only. It never closes, dismisses or disputes a finding: reply, resolve the thread
or use a `/antiphon` command for that.

GitHub sends no webhook for reactions, so Antiphon reads them whenever it syncs the PR's threads: on
each round, on **Sync from code host**, on each poll, and when the run is merged or closed. The thread
listing already carries each finding comment's reaction count. Antiphon reads who reacted only for a
comment whose count changed since the last read, at most `Reactions:MaxReadsPerSync` comments per sync.
Because only a changed count triggers a read, swapping a reaction Antiphon already recorded (👍 to 👎) between two syncs
is seen only at the next count change.
Antiphon's own reactions are not kept.

What Antiphon does with them:

- The finding on the run page shows each reaction's count; hover to see who left which.
- The check page shows the check's reactions over its window, and its reaction precision (positive
  reactions over positive and negative).
- The team stats page, and the team digest's hot spots line, list the checks that reactions call noisy:
  at least 2 negative reactions and a precision under 50%.
- Each counted reaction writes a learn signal (kind `reaction`): a positive one is `Accepted`, a
  negative one `FalsePositive`. The PR author's reaction counts `Reactions:AuthorWeight` (0.5 by
  default) toward a learn proposal's dismissals; anyone else's counts 1. When a person takes back
  every counted reaction on a finding, Antiphon writes a withdrawal (`Other`), which replaces their
  earlier signal.
- `review.finding.reacted` is published on the events topic when a reaction is seen or removed.

Not read: reactions on the review summary. GitHub's REST API has no reactions endpoint for review
bodies, and a summary covers many findings, so a reaction on it cannot be told apart per finding.
Findings placed in the summary have no comment of their own, so they get no reactions.

### 7.6 Code owners (GitHub #75)

Intake reads CODEOWNERS at the base commit: `.github/CODEOWNERS`, then `CODEOWNERS`, then
`docs/CODEOWNERS`. It matches each changed file as GitHub does (`docs/*` covers only the files directly
in `docs/`, while `docs/` and `docs/**` cover everything under it), and the last matching line wins. The run header
shows the owners and where they came from, for example `from CODEOWNERS (.github/CODEOWNERS)`. With
no owners it says why, for example `none: no CODEOWNERS and no fallback configured`.

When there is no CODEOWNERS, or it matches none of the changed files, `Review:Owners:Fallbacks` are
tried in order:
- `catalog`: the `spec.owner` of a service catalog file (`Review:Owners:CatalogPath`, default
  `catalog-info.yaml`). `group:payments` is the team `@payments`, and `user:jdoe` is a user.
- `fixed`: the owners listed in `Review:Owners:Repos:<owner/name>:Owners`.
- `extension:<name>`: the owners returned by a [registered resolver](http-extensions.md#owner-fallbacks)
  enabled for the verified repository. A refusal, failure or unusable owner list advances to the next fallback.

A repo can set its own order in `Review:Owners:Repos:<owner/name>:Fallbacks`. A new gate takes the
first owner team as its team. "Assign at random" picks from the user owners and from each owner team's
members. An `@org/team` is listed through the code host when it can read team membership: the returned list is
that team's pool (an empty list adds nobody from it; a synced team membership row is not used instead). When the
host cannot list, or the call is refused or fails (401/403, rate limit, transport, timeout), the stored handle stays
and the team contributes the `Review:Viewers` whose `Teams` include it. A team owner without an org (`@payments`)
has no org to ask and uses those viewers plus the org sync's effective memberships. The pick never takes the author
or anyone who passed, even when the host lists them; when nobody remains the call is a 409
`review_no_eligible_reviewer`.

## 8. Policy

These are the `Review:Policy` keys and their defaults. They apply to every repo, except where a `Repos` entry (below the table) sets an approval rule for one repo.

| Key | Default | Meaning |
|---|---|---|
| `HumanGateAfterBotOnlyRounds` | 3 | Bot-only rounds before `human-review` opens |
| `Post:<n>` (`Round`, `MinSeverity`, `MinConfidence`, `MaxNits`, `NitsInline`, `PlacementScore`, `FactsBlock`, `FactsBlockWorthAtLeast`) | Round 1: nit and above at 0.5, at most 5 nits, not inline. Round 2: minor at 0.65. Round 3: major at 0.8. `PlacementScore` `reviewer` in every row. | What each round posts. `PlacementScore` (GitHub #155) is the score `MinConfidence` is compared with: `reviewer` (the reviewer's own confidence), `facts` (the verifier's facts score; a finding it did not score is below the bar), `max` (the higher of the two) or `factsWhenVerified` (facts when the verifier scored the finding, else the reviewer's). The same score decides whether an open finding blocks the round and the `Approval` bar's `BlockMinConfidence`. Each finding records its facts score, which score decided (`placedBy`) and where it went (`placement`: inline, summary or below-bar); the run page shows both scores and marks the deciding one. Any other value stops startup naming the key. GitHub #200: rows (the instance's, or a risk tier's over them) that use different `PlacementScore` values log a startup warning, since a finding placed on one score could otherwise be compared with another in a later round. `FactsBlock` (GitHub #155 follow-up; unset is `placement`) decides whether a finding the row placed on the verifier's facts score may block, since facts answer "is it true", not "should it block": `placement` (the default, as before): it blocks like any finding that clears the bar; `worthFloor`: it blocks only when the verifier's worth score is at least `FactsBlockWorthAtLeast` (0 to 1, required with it); `minFactsWorth`: it blocks only when min(facts, worth) clears `MinConfidence` (and the `Approval` bar's `BlockMinConfidence`). A finding the rule holds back is still shown (inline or in the summary) as advice: the publish node summary, the review summary ("**Shown, not blocking** · F2 minor: placed on facts 0.90, but worth 0.50 is below the blocking floor 0.60 (FactsBlock worthFloor)"), route's summary, the carried list, the run page's placement reason and the bot approval's advice list and rationale all say why. Blockers, bypass findings, findings placed on the reviewer's confidence and findings with no stored worth score (stored before the worth score was kept) block as before. Example run override: `post: [{round: 1, minConfidence: 0.5, placementScore: factsWhenVerified, factsBlock: worthFloor, factsBlockWorthAtLeast: 0.6}]`. An unknown value, `worthFloor` without a floor, or a floor outside 0 to 1 stops startup (or refuses the layer) naming the key. |
| `Rounds:CarryForward` | `raisedRound` | GitHub #200. Which bar a still-open finding from an earlier round is held to. `raisedRound`: the `Post` row of the round that raised it, compared with the score that row placed it on (`placedBy`), until a person or the fix check changes its state (fixed, dismissed, deferred, outdated); a finding that publish placed below its round's bar (the nit cap) stays out. So a round-1 nit or major left open keeps blocking in round 2 and later, and a finding's blocking state no longer flips because the round number rose. `currentRound`: the current round's row and score, as before (a round-1 nit left open is below round 2's bar). Route, the antiphon/review status, the gate summary and bot approval all count by this rule, and each round's summaries list every carried finding with its fix verdict. A repo entry (`Repos:<repo>:Rounds`) or a policy layer (`rounds.carryForward`) can set it. Any other value stops startup naming the key. |
| `BypassCategories` | security, data-loss | Checks in these categories get their own reviewer and bypass the posting bar, subject to the outside scope rule below |
| `HumanRequiredCategories` | migration, auth, security, public-api, infra, session-runtime | A change in one of these needs a person to approve |
| `HumanRequiredExternalContractAtLeast`, `HumanRequiredReversalAtLeast` | 4, 4 | Blast-radius scores (1 to 5) that need a person. GitHub #355: when categorise failed (and the walk continued) and no later round categorised the PR, categories and blast radius are unknown, so approval needs a person ("categorise did not answer (...); categories and blast radius are unknown") and the category, contract and reversal rules are not listed as passed. |
| `LargeSizes` | L, XL | Change sizes that need a person. The gate reads the counted size (`SizeExclude`, next row), not the total. `["none"]`, alone, turns the size gate off; this is how a repo entry says "no size gate", because .NET configuration binds `[]` as unset. `none` listed with a bucket stops startup. |
| `SizeExclude` | `Classes`: Snapshot, Generated; `Globs`: none | GitHub #137. Files that do not count toward the PR size. `Classes` names file classes of `Review:Files` (section 4.3: `Test`, `Config`, `Docs`, `Snapshot`, `Generated`); the defaults leave out approval-test snapshots, fixtures, lockfiles, migration designers and other generated files. `["none"]` excludes no class. `Globs` adds repo-relative globs (`/` separators, case-sensitive) whose files do not count whatever their class. Example: `{ "Classes": ["Snapshot", "Generated", "Docs"], "Globs": ["src/Api/openapi.json"] }`. Size buckets are XS under 10 changed lines, S under 50, M under 250, L under 1000, else XL. Intake records both the counted size and the total, in its summary and its output (`size`), for example `222 files, +1007 -471, size M (170 counted lines; 1478 total, XL, incl. 218 snapshot/fixture files)`; delta's summary shows its scope the same way. `Production`, an unknown class, `none` with other classes, or a bad glob stops startup. A repo entry's `SizeExclude` replaces the members it sets and keeps the instance value of the others. Categorise and select still see the total in their file list. |
| `SizeCountDeletedFiles` | `none` | GitHub #338. How a file the PR deletes outright counts toward the counted size: `none` (not at all), `full` (every line, the size before #338) or `weighted:<0..1>` (that share of its lines, for example `weighted:0.1`). A removal PR is judged on what it adds and changes; the risk of removing code (what still depends on it) is the categoriser's and the checks', not the line count's. Lines a modified file loses still count, and a deleted file that `SizeExclude` leaves out stays excluded by its class. The size text says what deleted files counted, for example `size M (232 counted lines; 29932 total, XL; 29700 lines in 198 deleted files not counted)`, and so does the large-PR reason (`the PR is large (size XL, 3202 counted of 29932 changed lines; 29700 lines in 198 deleted files counted at 0.1: 2970 lines, LargeSizes)`). Any other value stops startup. Settable per repo (`Repos:<repo>:SizeCountDeletedFiles`) and in policy layers (`sizeCountDeletedFiles`); a layer that lowers the weight is a gate change. |
| `Ownership` (`UnresolvedTeam`, `UnresolvedAuthor`: each `Severity`, `BlocksApproval`, `ExcludeAuthors`) | both `major`, `BlocksApproval` false, no exclusions | GitHub #362. Run-level findings for a review nobody owns. `UnresolvedTeam`: no owner team resolved after CODEOWNERS and every `Review:Owners` fallback ("Could not resolve the owning team"; the body names the source intake recorded and suggests a CODEOWNERS line such as `/src/payments/ @org/team` or a fallback). `UnresolvedAuthor`: a service account opened the PR and author resolution (GitHub #346) ended at `unknown` ("Could not resolve the author"; the body suggests a `Requested by: @login` line, a `Co-authored-by:` trailer or a ticket). Both have no file: the round summary lists them against "the pull request", never inline and never as a proxy comment, and collate keeps one open copy across rounds. `Severity` is `nit`, `minor`, `major`, `blocker` or `off` (raises nothing and settles an open one). With `BlocksApproval` false the finding is advice: shown, never holding the approval bar or sending the run back for fixes; true, it counts like any finding. `ExcludeAuthors` (globs, `*` any run) skips the author finding for those openers, for example `renovate*`. The regex-checks step raises them each round and settles an open one as fixed, with a bot event saying why, once the team or author resolves; fix-verify, the simple-change open-findings rule and the deterministic normal-review reason ignore them. Any other severity, or a blank excluded author, stops startup. Settable per repo (`Repos:<repo>:Ownership`, the whole object) and in policy layers (`ownership`). |
| `HumanRequiredConcededDisputesAtLeast` | 2 | Conceded disputes that need a person |
| `HumanRequiredWhenUnverifiedHighSeverity` | true | A selected major or blocker check whose findings could not be verified needs a person |
| `HumanRequiredWhenProductionUnseen` | false | GitHub #295: a changed production file no reviewer saw (neither whole in a pack nor opened) needs a person. Off, the run is still flagged with a warning and the summary comment names the files |
| `Coverage` (`CarryOver`, `FallbackCheck`, `FallbackTier`) | true, `SEED-0001`, `cheap` | GitHub #389. What satisfies the #291 guard ("a reviewer that is not a shadow one reviewed the change") on a round that reviews little itself. `CarryOver`: an incremental round (or a moved-base interdiff) whose own change only removes lines (each file deleted, or losing lines and gaining none; a rename, binary or mode change, or submodule move counts as new content) keeps the coverage of the reviewed round it is relative to, so a deletion-only push after a bot approval is approved again with no person. `FallbackCheck`: when an incremental round still needs a review and select picked no check, this check is selected with no applies question and reviewed on `FallbackTier` (it must be an active check of the run; the seeds are loaded by default), so a cheap reviewer covers the round instead of a person; `none` turns it off. When a round is still not covered, the reason names the lines added since the last reviewed head ("lines added since bbbbbbb were not reviewed by a reviewer that is not a shadow one (at ddddddd): docs/guide.md lines 11-12"), and the approval output (`unreviewed`) and node summary link each hunk in the pull request's files view. Settable per repo (`Repos:<repo>:Coverage`, member by member) and in policy layers (`coverage`). |
| `SelectThreshold` | 0.5 | The probability needed to select a check |
| `FactsDropBelow` | Falls back to `VerifyDropBelow` (0.5 by default) | A facts score strictly below this threshold drops a finding, except for a bypass finding inside the diff |
| `WorthSummaryBelow` | 0.5 | Lower worth demotes ordinary in-diff minors and nits to the summary. Outside the diff it makes every severity nonblocking advice (see below) |
| `WorthAdviceBelow` | unset | GitHub #267, opt-in. A factually supported major (not a blocker, no bypass category) the verifier rates worth strictly below this is advice: placed as `WorthSummaryBelow` places a minor (the summary, or inline as advice with `WorthDemotedInline`), flagged `worth-advice`, never blocking bot approval or needing the human gate, and counted apart in the run's `openAdvice`. Use it when the verifier's worth reason is typically "the PR description states this as intended". Unset keeps GitHub #108's rule for majors inside the diff. The outside scope rule applies first. A repo can set its own value under `Repos`. |
| `OutOfDiffFindings` | `advice` | GitHub #381. What a finding outside the diff does when the verifier links it to the change: `advice`, `blockersGate` or `block`. See [below](#findings-outside-the-pr-diff-github-348). A repo can set its own value under `Repos`. |
| `OutOfDiffBlockAtLeast` | `blocker` | GitHub #381. The lowest severity that asks a person under `OutOfDiffFindings: blockersGate`: `blocker` or `major`. |
| `WorthDemotedInline` | false | GitHub #193. When true, a finding whose line is in the diff and that `WorthSummaryBelow` would list in the summary only is posted inline instead, as advice: its comment opens with "_Advice: the verifier rated it worth 0.40, below 0.50._" and the publish node summary counts these. Findings outside the diff that the worth rule demoted stay in the summary (no proxy thread). Blocking is unchanged: placement does not decide whether a finding blocks. A repo can set its own value under `Repos`. |
| `ShadowChecks` | true | GitHub #210. Whether checks with `status: shadow` run. A shadow check is selected and reviewed by reviewers of its own; its findings are recorded on the run (the run page's "Shadow checks" panel, `shadowFindings` on `GET /api/review-runs/{id}`) and in the trace, and are never verified, posted, or counted toward approval, blocking or a gate. `false` skips them, as before #210. Set it per repo under `Repos` or in any policy layer (`shadowChecks: false`). See [Shadow checks](#shadow-checks-github-210). |
| `GroupTokenBudget`, `PackDiffTokenBudget` | 6000, 24000 | The size of each reviewer's group of checks, and of the diff in its context. A diff over the pack budget is ranked by file class like `DiffWindowChars` (production, then tests, then config and docs; within a class by relevance to the selected checks' triggers), snapshots, fixtures and generated files become a count, and a file that does not fit is shown as its counts and every hunk header, which sit outside the budget (GitHub #161, #295). The packs node summary says what each class got, for example "Diff: 3 of 3 production files, 1 of 1 test file, 0 of 218 snapshot/fixture files (summarised)". GitHub #295: GitHub refuses a pull request's diff past 300 files; the run then reads `compare/{base}...{head}`, then the server's git mirror (`Review:Agents:MirrorRoot`, or the repo's `LocalPath`), and the packs summary names the source ("Diff source: from compare (GitHub refused the pull request diff as too large)"). GitHub #296: between compare and the mirror the run tries the changed files' patches (`pulls/{n}/files`); patches missing a very large file are used only when the mirror renders nothing. A refused diff, or one with no text for some changed files, adds a run warning naming them, and a finding on such a file is listed in the summary as "the code host gave no diff for" its file. Regex checks and file conventions read the same diff. GitHub #295: the files that do not fit are shared out among the groups (see `PackShardTokenBudget`), and collate reports the run's diff coverage (see `HumanRequiredWhenProductionUnseen`). |
| `PackShardTokenBudget` | 24000 | GitHub #295: each reviewer group's share of the files the pack budget cut to hunk headers. Every changed production file goes whole to one group (the one whose checks point at it most, else the one with the most room; a group runs over rather than leave one unseen), then tests, config and docs while room is left. The packs summary says it: "Diff shards: 253 of 253 files over the shared budget whole in 10 groups' packs (200 of 200 production)". A group's shard follows the shared section (its prompt span is `diff-shard`), so the shared prompt prefix, the CLI's system text and the API's cache breakpoint, ends before it, as before its package sources, review configuration baseline, check evidence and checks: every group sends the same shared bytes and reads them from the prompt cache (GitHub #340). 0 turns sharding off. Per repo under `Repos`, per layer and per run (`policyOverrides`) |
| `FullDiffTokens` | 0 | GitHub #295: a whole diff up to this many tokens goes to every group whole, past `PackDiffTokenBudget`; over it, the budget and the shards apply. 0 is off. Per repo under `Repos`, per layer and per run (`policyOverrides`) |
| `ReviewerContextTokens` | 200000 | GitHub #295: the reviewer models' context window. `FullDiffTokens` and `PackShardTokenBudget` over three quarters of it are refused |
| `PackTiers` | none | GitHub #327: pack budgets by the size of the change, so a large PR buys coverage without raising every run's budget. A list of `{ MinChangedTokens, PackDiffTokenBudget, PackShardTokenBudget, FullDiffTokens }`: the tier with the highest `MinChangedTokens` at or under the scope's diff (estimated at four characters a token) sets the fields it gives; the others keep their plain values. For example `[{ "MinChangedTokens": 40000, "PackDiffTokenBudget": 60000 }, { "MinChangedTokens": 150000, "PackDiffTokenBudget": 120000, "PackShardTokenBudget": 40000 }]`. Each `MinChangedTokens` is 0 or more and set once, a budget is above 0, and a tier's `FullDiffTokens` and `PackShardTokenBudget` stay within three quarters of `ReviewerContextTokens`. When a tier applied, each pack says so under "## Diff" ("Diff budget: 60000 tokens, the pack tier for changes of 40000 tokens or more (this change: about 140000 tokens)"). Per repo under `Repos` (a repo's list replaces the instance's whole), per layer and per run |
| `RegexMaxFiles` | 300 | GitHub #295: the regex-checks node matches the added lines of this many changed files, in diff order. The rest, like the files over `FileConventions:MaxFiles`, are listed in the run's diff coverage |
| `PackWholeFileMaxChars` | 0 | GitHub #71. Changed files up to this many characters are added whole to every reviewer pack, read at the head, within the diff budget and each recorded in the pack ledger. This is for reviewers without a checkout. 0 adds none. Every pack, and select's input, also carries the PR description, cut at 4000 characters and recorded in the ledger. |
| `DiffWindowChars` | 24000 | The diff that categorise, select and verify see, in characters. Files are classified (`Review:Files`, section 4.3) and ranked: production code first, then tests, then config and docs, then snapshots, fixtures and generated files; within a class, larger changes (more added and removed lines) come first, not path order. Each file gets a share. When the diff does not fit, snapshots, fixtures and generated files are shown as a count only (GitHub #138). Verify sees only the files its findings are in, whatever their class, plus each finding's hunk. The categorise and select summaries say which classes were seen, for example "Saw all 3 production files; 218 snapshot/fixture files summarised", and name the files left out. |
| `ProxyAnchor` | off | GitHub #93. How an eligible finding anchored outside the diff is posted (see the scope rule below). `off` puts it in the review summary, as before. `same-file` posts it as an inline thread on an innocent line of its own file in the diff: a blank line first, then a comment or closing bracket, never a line that already hosts one of the run's threads (this publish's, or an earlier round's inline or proxy thread; threads people opened on the PR are not read). `any-file` can also use a line of another changed file in the same folder, then any changed file. The comment starts with a note naming the real location, with a permalink at the reviewed head, and why it sits on this line: "This finding is about `path:line`, which is outside the diff; it is posted here because it is a closing bracket in the same file, unlikely to be read as the subject." `ProxyAnchorPicker` chooses who picks the line. The publish step's summary lists each proxied thread. The host line is stored on the finding (CARD-2184). When a later push puts the real line in the PR's diff, publish posts one reply on the proxy thread naming that line, with a permalink; the conversation stays on that thread, and the publish summary lists the noted findings. A thread the code host reports outdated on its host line does not confirm a person's `Fixed`: only the host line changed. The default stays `off`. A repo can set its own value under `Repos`. Nits stay in the summary. |
| `ProxyAnchorPicker` | rules | GitHub #93. Who picks a proxy thread's line when `ProxyAnchor` is on. `rules` uses the rules above, with no model. `model` sends one completion per publish on the default completion chain (the cheap tier). For each proxied finding it gives the title, the real location and an excerpt of the body, with candidate lines: its own file first, then (with `any-file`) the same folder, then any changed file, at most 40, never a line that already hosts a thread. The model picks the line where a reader best sees the connection, such as the call site of the out-of-diff code, the config key that feeds it, or the test that covers it. An answer is used only when it names one of that finding's candidates, still free, with a probability of at least 0.5 (the option's probability, held to the stated confidence). An invalid, refused or low answer, no configured chain, or a failed call falls back to the rules for that finding; publish never fails over it. The header gives the model's one-line reason. The host stored on the finding records `picker` (`model` or `rules`) and the model's `probability`, and the publish summary shows `(model, probability 0.8)`. The call's cost shows on the publish step. A repo can set its own value under `Repos`. |
| `SummaryOnlyDetails` | true | GitHub #92. A finding at minor or above that is listed only in the review summary (its line is outside the diff, or its file is not in the PR) is posted in full. It gets a folded block with the reason it is not inline, its body and its suggested change. The reason is the rule that placed it, the same one the run page names (GitHub #193): "the verifier rated it worth 0.40, below 0.50" (`WorthSummaryBelow`), "analyzer findings are listed in the summary" (`Sarif:Placement` summary), else "`path:line` is outside this PR's diff". The suggestion is fenced so it is shown as written. First-round nits stay one line. On by default since 2026-12-01 (before, a major outside the diff reached the PR as its title only); `false` restores the one-line summary. A repo can set its own value under `Repos`. With `ProxyAnchor` on, most such findings become threads instead. A finding that still has no inline thread can be answered in a PR comment as `F2: <answer>`; the summary's line above them names this run's summary-only keys and uses the first as the example (GitHub #261), and is left out when none is summary-only. |
| `SummaryShape` | unset | GitHub #278. `layout` posts the three comments in `SummaryLayout` (below). `compact` folds the default review summary, the bot approval body and the gate round summary into one `<details>` block. Its summary line is server-written only: a verdict emoji, an HTML link to the run (`<a href>`, since GitHub renders no Markdown inside `<summary>`; plain text without `Review:PublicBaseUrl`), the round, the verdict, the open counts by severity and, when `ShowCost` is `summary` or `footer`, the run's total cost, as in `⚠️ Antiphon review · round 2 · majors · 2 open (1 major, 1 minor) · $6.89`. The emoji follows this order: ❌ any open blocker (`blockers`), 👤 a person is required (the gate summary: `human approval required` or `human review required`), ⚠️ any open major (`majors`), 💬 only minors or nits (`minors only`), else ✅ (`no open findings` on the summary, `approved` on the approval, which always shows ✅ with its advice counted). The summary counts this round's posted findings and those still open from earlier rounds; the gate counts the open findings above the bar. The whole current body sits inside the block, and the `ShowCost` `footer` (its headline and its own Cost and cache details block) is nested as the last element, with the same 12,000-character trimming. An authored `summaryTemplate` keeps its own shape (its `{{defaultBody}}` is the plain body), and inline comments are unchanged. Unset or `default` posts every body byte for byte as before, and leaves the key out of the policy tree, so no policy hash moves. Any other value stops startup, and a policy layer with one is left out. A repo can set its own value under `Repos`, and a policy layer (org, team, graph, repo file or run override) can set `summaryShape`, so an org layer can turn it on for every repo. |
| `WaitForChecks` | `required` | GitHub #282. Bot approval waits for the PR's status checks at the default graph's `await-checks`: `required` (the base branch's protection and rulesets, plus `RequiredChecks`), `all` (every check on the head too) or `off`. A failed awaited check keeps the run parked (no approval, one PR comment naming it with its link) until a push or a passing re-run; still pending after `ChecksTimeoutMinutes` (120) the owning team's approval gate opens. `FailedChecksBlock` (true), `RequiredChecks` and `IgnoreChecks` (`*` globs) go with it; Antiphon's own `antiphon/*` statuses are never awaited. Each is overridable under `Repos` and in a layer. GitHub #337: `watch` approves a clean PR while its checks run and keeps reading them after the approval; `WatchOnFailure` (`comment`, `status` or `dismiss`) says what a later failure does, and the merge step still merges only once they passed. A check that counts approvals cannot be awaited before the bot approves: ignore it, or use `watch`. See [required-checks.md](required-checks.md). |
| `QueueFilters` | unset | GitHub #280. Named filter chips for the review list: each `Name` (unique, no commas), `Query` (the review list query syntax), `Default` (`on` or `off`) and optional `Icon`. The org and team layers add rows by name (`$delete: true` removes one, `$replace` starts over); a viewer gets the instance's, then their orgs' and teams'. A filter that does not read stops startup, and a layer row with one is skipped. [queue-filters.md](queue-filters.md) lists every qualifier. |
| `QueueSections` | unset | GitHub #281. Sections of the review list, defined by queries (shown as saved filters above it): each `Name` (unique, no commas), `Query` (the review list query syntax) or `BuiltIn` (`me`, `teams`, `other-teams`, `anyone`, `fixes`, `running`, `queued`, `failed`, `evals`, `rest`, `finished`; GitHub #285 added all but four: rename, reorder, fold or hide a built-in section), `Order` (-1000 to 1000, unset 60; the built-ins run from 10 to 110), `Collapsed`, `Hidden` and `Repeat` (a run in it also goes on to later sections; otherwise its first matching section takes it). The org and team layers add rows by name (`$delete: true` removes one, `$replace` starts over). Viewers fold, hide and add their own sections; the choices are kept for them and in the URL (`collapsed`, `hidden`). A section that does not work stops startup, and a layer row with one is skipped. See [queue-sections.md](queue-sections.md). |
| `Chasers` | unset (off) | GitHub #284. Scheduled review chasers: `Team` (each owning team's clean PRs waiting for an approval or a merge, to its chat `Channel` or `Channels` entry, `provider:conversationId`) and `Personal` (each author's PRs that wait on them, as a direct message to their linked chat accounts). Each has `Times` (HH:mm, 09:30), `Days` (Mon-Fri), `TimeZone` (UTC), `MinWaitHours` (4 for teams, 2 for authors), `ExcludeAuthors`, `ExcludeRepos`, `QuietWhenEmpty` (true), `MaxLines` (10), `RepeatAfterHours` (20) and `Enabled`; teams also `MentionOwners`. An org or team layer's `chasers.team` sets its team's digest key by key (`off: true` opts out), and its `chasers.personal` `enabled` / `off` switches its members' personal digest (GitHub #304 follow-up); a person opts out in their ask preferences. Every digest is also a `review.digest.ready` event. Preview: `GET /api/review-chasers/preview` (its `because` names the key that switched the digest). See [chasers.md](chasers.md). |
| `SummaryLayout` | unset | GitHub #278 (operator follow-up). The layout `SummaryShape` `layout` posts, for the review summary, the bot approval (`Approval`) and the gate round summary (`Gate`): `Collapsed` (fold the body under the title, default true), `Title` (one line: placeholders and `{{#if x}}...{{/if}}`), `Sections` (which show, in order; each comment's required block must stay), `Nested` (`Cost`, default true; `BelowBar`, default false) and `Emoji` (`Approved`, `Blockers`, `Major`, `HumanRequired`, `MinorOnly`; these also apply to the `{{verdict.emoji}}` template slot). Every policy layer overrides it key by key; a `Repos` entry replaces it whole. A title that names an unknown placeholder or block markup, an unknown or repeated section, a layout that drops the required block, or an emoji with markup stops startup, and a layer with one is left out. An authored `summaryTemplate` still wins. The run page's Details, Posted comment view previews a layout against a stored run; [summary-layouts.md](summary-layouts.md) lists every placeholder, section and default, with example layouts. |
| `Approval` | (none) | GitHub #91. The approval bar, separate from the posting bar `Post`. Example: `{ "BlockAtLeast": "major", "BlockMinConfidence": 0.6 }`. An open finding below it is still posted as advice, but it no longer keeps the round from being clean or stops bot approval. Actionable blockers and bypass-category findings block unless they are outside advice (#348) or covered by `"BlockAtLeast": "none"` (GitHub #249): no open finding blocks bot approval, blockers included. Findings are still raised, posted per the `Post` rows and fix-checked, and the human gates (`HumanRequiredCategories`, `LargeSizes`, the `HumanRequired*` thresholds, `requiresHuman`) still apply; the round summary and the approval review say that nothing blocked. A guard with `MaxSeverity` caps it (`none` ranks above `blocker`). The bot's approval review lists the advice findings it approved over. Unset, open findings above the posting bar block unless classified as advice. A repo can set its own value under `Repos`. |
| `Approval:RationaleDetail` | standard | GitHub #198. How much structured rationale a bot approval carries, folded in a details block after the first line and any configured rationale: `minimal` (none, the body as before #198), `standard` (counts and the notable items) or `full` (every check, gate rule and fact). See [Structured approval rationale](#structured-approval-rationale-github-198). Repo files and layers set it as `approval.rationaleDetail` |
| `CrossCheckDedupeLines` | 3 | GitHub #89. Collate merges findings from different checks that are in the same file, within this many lines of each other, and have similar titles: the shorter title shares at least `CrossCheckDedupeTitleOverlap` (default 0.5) of its words, stop words aside. It keeps the more severe (then more confident) finding; on a tie, the assigned check's finding over a check-less one, then the one on a line in the diff (GitHub #332). It combines the flags and ends the body with "Also raised by: <checks>". Each folded finding is recorded as dropped with the reason `merged into <check> at <file>:<line>`, so you can see which checks overlap. The semantic same-defect pass (GitHub #224) also asks only about pairs in one file; findings in different files are never folded, except a verifier's duplicate verdict, whose reason then says "another file". -1 turns it off. A repo can set its own value under `Repos`. Rules only, no model. |
| `ExternalTwin` | drop | GitHub #262. Other reviewers' open threads count as open findings from the first round on, before any thread sync has imported them. Collate reads the PR's open threads (not resolved, not outdated, on a file line, opened by someone other than Antiphon's posting identity, and not already held by a finding of the run). A candidate that repeats one, under the `CrossCheckDedupeLines` near rule or the semantic pass, is not posted. It is recorded in `findings/dropped` as `duplicate of an external thread <url> (raised by @login at path:line, ...)`, and the collate and publish summaries list it as also raised by that reviewer. `reply` also has publish reply once on that thread with Antiphon's evidence: the finding, its severity and check, and its suggested change. A failed reply is retried by the next publish. A host that cannot list threads, or a failed read, leaves only the run's own open findings to compare with. Eval runs read no threads: a replayed case does not depend on the PR's conversation today. Thread sync, the other way round: another reviewer's thread on a defect an open Antiphon finding already holds is linked to that finding, not imported as a second open finding. The finding gets an event naming the thread and the `also-raised` flag, and counts as found by others. A repo can set its own value under `Repos`. |
| `DryRun` | false | GitHub #88. Every new run is a dry run: it reads the PR and sends nothing to the code host. Set it per repo under `Repos` to shadow a repo before going live. See [Dry runs (review without posting)](#dry-runs-review-without-posting). |
| `ReplyToOthersThreads`, `OthersReplyAudience`, `ResolveOthersThreads`, `ThreadVerdictChain` | true, `bots`, false, `decisions-default` | GitHub #66. Reconcile gives each open thread another reviewer opened a verdict from this chain. A reply ("looks addressed", "still open", or "could not decide" for a mid-band answer) cites the thread's `file:line` when that line is in the file at the head. Replies are posted while `ReplyToOthersThreads` is on, to the authors `OthersReplyAudience` allows: `off` (no one), `bots` (a login ending in `[bot]`; the default) or `all`. A person's thread gets no reply until the audience is `all` (CARD-2154). Any other value refuses startup. An addressed thread is resolved only with `ResolveOthersThreads` and only when its line is in the file at the head. No answer, a refused answer or no decision chain posts nothing. These settings are instance-only. |
| `ResolveOthersOnAuthorApproval`, `AutoThreadVerdicts` | false, false | CARD-2154. `ResolveOthersOnAuthorApproval`: an addressed thread with its line in the file at the head is also resolved when its author has approved the PR since the thread was opened, even with `ResolveOthersThreads` off. `AutoThreadVerdicts`: other reviewers' threads are also judged when the PR is merged or closed, and by the `thread-verdicts` node on each reviewed push after the first (one batched decision; never on the first iteration or in a dry run). Off, only reconcile judges them, and the node skips with no decision call. A thread already outdated gets one "Outdated at" reply on any verdict pass, to the authors the audience allows, with no model call. CARD-2452: it is resolved without a file:line citation when `ResolveOthersThreads` is on, or when `ResolveOthersOnAuthorApproval` is on and its author approved the PR strictly after the thread; when the audience does not allow the author, that resolve posts no reply and still resolves the thread. This happens once per thread, and the thread sync stays quiet. Both flags stay off by default. Instance-only. |
| `Disputes` (`Enabled`, `AuthorAcceptsRisk`, `AcceptedReply`, `Chain`, `Threshold`, `MaxHolds`) | true, `adjudicate`, `quiet`, `decisions-default`, 0.8, 1 | GitHub #228. Settles disputed findings right after the thread sync that recorded the dispute (section 7.7). The adjudicator asks `Chain` per finding to concede, hold or escalate. It concedes by dismissing the finding with a bot event that resolves the thread, and records a `dispute-conceded` learn signal. It holds by reopening the finding with a reply that says why. It escalates by listing the finding on the run's DisputedFindings gate. An answer below `Threshold`, no answer, a blocker it would concede, and a dispute after `MaxHolds` holds all escalate. `AuthorAcceptsRisk` (`accept`, `adjudicate` or `hold`) is what the PR author's own by-design or accepted-risk reply does on a non-blocker, on a thread or in a PR comment. GitHub #254: `AcceptedReply` (`quiet` or `accept`) is what a trusted reply read as accepted does: `quiet` keeps the finding open and the fix check notes instead of replying; `accept` settles a non-blocker as Accepted. Every member can be set per repo under `Repos:<repo>:Disputes`, and in policy layers (`disputes.authorAcceptsRisk`, `disputes.acceptedReply`). A learn proposal that changes `authorAcceptsRisk` or `acceptedReply` counts as lowering a gate. `Enabled: false` stops the adjudicator, and disputes then wait for a person. |
| `PackageSources` (`IdPrefix`, `Repo`, `Host`, `TagPattern`, `Paths`) | none | GitHub #232. Maps first-party package ids to the repository they are built from, so the reviewers whose checks name a package or whose pack references it get a read-only checkout of its source at the resolved version (`.antiphon-packages/<id>@<version>/`), the newer versions' release notes and commits, and the verifier gets the package units a finding names. `TagPattern` defaults to `v{version}`. Lists merge by `IdPrefix`; set per repo under `Repos:<repo>:PackageSources`. See "First-party package sources" in section 8. |
| `ReplyIntent` (`Enabled`, `Chain`, `StandingThreshold`, `InstructionChain`, `FixedMinConfidence`, `AgentAccounts`, `IgnoreAccounts`, `Options`, `Outcomes`, `MinConfidence`, `MinConfidenceByOutcome`, `Judge`, `Question`, `StandingQuestion`) | true, `decisions-default`, 0.5, (none), (none), (none), (none), (built-in), (built-in), (none), (none), (none), (built-in), (built-in) | GitHub #190. What a person's reply on Antiphon's own finding thread means: fixed, will fix, requested, accepted, deferred, false positive, by design or accepted risk, wrong direction (the problem is real, the suggestion is wrong), standing instruction, question or other, plus whether it also gives a standing instruction (p(yes) at or above `StandingThreshold`) and where that applies (this PR, a path glob, the repo, the team). One batched call to `Chain` per thread sync. An unambiguous one-sentence "fixed" or "by design" keeps the regex reading with no call; a refused answer or a chain that is down falls back to the regexes, as does `Enabled: false`. The instruction text is the reply without quoted lines, or a rewrite by the completion chain `InstructionChain` when set. Each classification is stored on the finding event and as a learn signal (`review.learn.signal_recorded`); the run page shows it on the reply and takes a correction. GitHub #382: "fixed" counts as a fix only when the reply names a commit of the PR that changes the finding's file; otherwise it is a claim ("says fixed, not verified") the next fix check decides, at any confidence. `FixedMinConfidence` (0 to 1) also records a model's "fixed" below it as other when no commit backs it. GitHub #383: a reply that asks another account for the change ("@bot fix this"), or an agent saying it is working on it, is a request: nothing is fixed until a push is checked. `AgentAccounts` names the coding agents' logins (`*` is any run of characters); GitHub apps (`[bot]`) always count for that. GitHub #385: only the author, an agent account, or somebody with a commit in the PR can claim a fix; a reviewer's agreement and another bot's status table cannot. `IgnoreAccounts` names accounts whose replies are never read. GitHub #387: `Options` (`{ "fixed": "..." }`) replaces the description of an outcome the model chooses from, and an empty one is not offered; `Question` and `StandingQuestion` replace the two questions and must contain `{reply}`, the reply's number. GitHub #388: `Outcomes`, `MinConfidence`, `MinConfidenceByOutcome` and `Judge` set your own list of outcomes, and a second model for the replies the first is not sure of: see [Your own outcomes and a second reading](#your-own-outcomes-and-a-second-reading-github-388). Test a change on [reply-intent cases](#reply-intent-cases-github-387) first. Instance-wide, and in a stored policy layer. |
| `Reactions` (`Enabled`, `Positive`, `Negative`, `AuthorWeight`, `MaxReadsPerSync`) | true, `+1 heart rocket hooray`, `-1 confused`, 0.5, 20 | GitHub #335. What a person's reaction on Antiphon's inline finding comment means (section 7.8). Names are GitHub's REST names (`+1`, `-1`, `laugh`, `hooray`, `confused`, `heart`, `rocket`, `eyes`); a configured list replaces the default, a name may not be in both, and any other reaction is ignored. `AuthorWeight` (0 to 1) is how much the PR author's reaction counts toward a learn proposal. `MaxReadsPerSync` (0 to 200) caps the comments whose reactions one sync reads. `Enabled: false` stops reading them. Reactions never change a finding's status. Instance-wide. |
| `ShowCost` | off | GitHub #114. Run cost, tokens, models and duration on the PR, from the usage stored on the node executions, with no model call. `off` posts every body exactly as before, and the template usage slots render empty. `summary` renders the usage slots in a Publish summary template ("Configuring the PR review summary"). `footer` also adds a cost footer to the default summary (not to an authored template) and to the bot approval body. Because a clean run posts no summary, the approval is where its cost shows. GitHub #233: the footer is one visible headline, `Cost up to publish: $11.95 · 11 rounds · 70 model calls · work 44m27s · waited 23h25m (author 3h27m, people 19h58m) · [run](link)` (the cost is the total; actual and estimated are named apart in brackets when both are there), then a collapsed `<details><summary>Cost and cache details</summary>` block. Inside it is one bullet per round, newest first: `Round 2 · $0.30 · 3 model calls · prefix hit: security 0/15.1k, design 12.6k/15.1k · reviewers: 41 turns, 38 tool calls · work 3m12s`, with the round's capped calls, its notable reviewer models and its waited time, and each reviewer call to look at as a sub-bullet. Every reviewer group entry sits under its round, so none needs an iteration label. A last bullet holds the run totals: `Run totals · $0.42 actual · $0.10 estimated · 14 model calls · models: a, b · priced: ... · prompt cache: ... · 2 escalated decision answers, answered by c · reviewers: 3 calls, 41 turns, 38 tool calls (Read 22, Grep 14, Glob 2) · model time 1m04s · 1h27m since start`. The footer takes at most 12,000 characters: past that the oldest rounds are left out first, for one `N earlier rounds in the run page` bullet, so a long run's summary stays inside the code host's comment limit. The run page header shows the same headline and block (`costFooter` on `GET /api/review-runs/{id}`), whatever `ShowCost` is, with every round. The fix check's verdicts are a list of their own above the footer, one line per finding (`**Fix check**` then `- F8 not verified (leans fixed, p=0.70), still open`). When the model-call cache (GitHub #118) served every call, the count reads `served from the model cache (5 calls)` instead of `0 model calls`. Its time is labelled (GitHub #194): `work` is the engine's own step time; `waited` is the time in wait nodes and gates, shown only when the run waited, with each party's share in brackets when it waited on more than one; `model time` (in the totals, once model calls took a second) is the model calls inside the work; `since start` is the wall clock since the run started, waits included. The `duration.*` summary slots give each part. The escalation part (GitHub #132) counts the decision answers that a later chain entry gave (the GitHub #104 answer traces) and names the models that gave them; it is left out when none escalated. When those executions stored their chain calls (GitHub #128), it also gives the extra cost of the calls that re-asked escalated questions, as in `2 escalated decision answers (+$0.01), answered by c`. Executions recorded before GitHub #128, or with more calls than the stored cap, keep the totals without that figure. Either way the cost is already inside the actual and estimated totals. The approval footer says `Cost up to approval`, because it is written after route and decide. Any other value stops startup. A repo can set its own value under `Repos`. Editing the summary in place when the run finishes (`ShowCost:UpdateOnComplete`) is not built: the code host interface has no operation to edit a posted review body. |
| `CostTurnsWarnAt` | 20 | GitHub #201 (the issue's `ShowCost:TurnsWarnAt`). With `ShowCost` `footer`, the footer's run totals sum the one-shot (`cli`) and `api` reviewer calls' agent turns and tool calls (`reviewers: 3 calls, 41 turns, 38 tool calls (Read 22, Grep 14, Glob 2)`) and each round bullet has its own (`reviewers: 27 turns, 26 tool calls`), and every call of this many turns or more, and every capped call (GitHub #164), gets a sub-bullet under its round (GitHub #233): `- correctness took 27 turns and 38 tool calls, 22 file reads (14 of files not in the pack); capped: ... · [transcript](link)`. The reads, and those of files the pack did not hold, come from the context ledger (GitHub #172), so they show only when transcripts are retained; the link is the call's transcript page (GitHub #199) when `PublicBaseUrl` is set. 0 calls out capped calls only; a negative value stops startup. A repo can set its own under `Repos`, and a policy layer or run override as `costTurnsWarnAt`. Delegated and chain-routed reviewers count no turns. The run page header (Reviewers), the node panel, `GET /api/review-runs/{id}` (`reviewerActivity`, node `activity`) and the node events (`activity`, `reviewerReads`) carry the same numbers. |
| `CostCurrencySymbol`, `CostLayout` | `$`, compact | GitHub #114. The symbol in front of every amount (at most 8 characters, shown as literal text). `CostLayout` is `compact` (a list) or `table` (a Markdown table) for `{{cost.byStage}}` and `{{cost.byModel}}`. An empty or too-long symbol, or another layout, stops startup. A repo can set its own values under `Repos`. |
| `ShadowUntil` | (none) | GitHub #145. A date (midnight UTC) or a date and time (with an offset, or UTC without one). Every run started before it is a dry run, as with `DryRun`; runs started from then on are live, with no change to the configuration. Set it per repo under `Repos` so a newly polled repo starts silent and goes live on its own. `DryRun` true keeps every run dry whatever the date; `dryRun: true` on a request still makes that run dry after the date. See [Publishing dry runs](#publishing-dry-runs-github-145). |
| `FinishModelCheck`, `FinishComment` | false, false | GitHub #65. When a run ends on merge or close after an unreviewed push, findings the anchor rule kept open are asked `still_present` on the change, and a confident no fixes them. `FinishComment` posts the finish report as a PR comment. |
| `FixVerify` | `Enabled` true, `Threshold` 0.8, `Chain` `decisions-default`, `EscalationChain` `decisions-strong`, `MaxCommits` 30, `EvidenceChars` 6000, `EscalationEvidenceChars` 12000, `TrustAuthorFixed` false, `ReplyOnUnverified` true, `ReplyMinConfidence` 0.3, `OutdatedLeanAdvice` false | GitHub #115. The `fix-verify` node checks every still-open finding (Open, WillFix, Disputed), and every finding a person marked Fixed that nothing has confirmed yet (GitHub #146, "A person's Fixed" below), on every re-review, whatever delta's range, against the author's own commits since it was raised: commits a merge of the base brought in are left out, a merge keeps only what the base side did not change, and after a rebase commits are matched by patch id. One batched call through `Chain` asks per finding fixed, partly, not fixed or outdated, and which line shows it. At or above `Threshold`, fixed closes the finding with a bot Fixed event (commit and `file:line`) that resolves its thread, partly and not fixed reply and stay open, outdated sets `Outdated`. Below it, the finding is asked again through `EscalationChain` (configure it under `Review:Decisions:Chains`; unconfigured, the finding stays open with an "unverified" note). Packs and the round's PR summary carry the verdicts; reviewers may answer with an `outstanding` record. Reconcile and the finish check run it first, with the anchor rule as backup. On by default because the issue is a bug: fixed findings kept runs blocked. `Enabled: false` restores delta's `still_present` recheck. `TrustAuthorFixed` (instance-wide) resolves the thread as soon as a person marks a finding Fixed, with no recheck. GitHub #66: an answer still below `Threshold` but at or above `ReplyMinConfidence` is replied on the thread by the way it leaned ("Looks addressed, not confirmed (p=0.60, below the 0.80 bar): changed in `abc1234` at `src/A.cs:187`; the finding stays open, and a person may resolve this thread", "Probably not fixed (p=0.45, ...)"), and the finding keeps its state; a lower one is a note on the finding only, as is every unverified answer with `ReplyOnUnverified` false. When the flagged line moved or was rewritten (the thread shows as outdated), each reply adds "This thread's line has changed since it was posted; the code is now at" and a link to the new location at the head. A summary-only finding (no thread) gets the same verdict in the round summary's carried line (``F3 minor, not fixed (p=0.87): still present at `abc1234` at `src/A.cs:42` ``), and the round's summary is posted for it even with no new finding. `ReplyOnUnverified` and `ReplyMinConfidence` are set per repo under `Repos:<repo>:FixVerify`, and in a team layer, the repo's `policy.yaml` (`fixVerify.replyMinConfidence`) and a run's `policyOverrides`; the run's Policy tab shows the effective value and the layer that set it. GitHub #266 point 5, opt-in: with `OutdatedLeanAdvice` (instance or `Repos:<repo>:FixVerify`), an answer that leans outdated below `Threshold` (at or above `ReplyMinConfidence`) on a finding whose flagged line is gone at the head leaves it open but flagged `outdated-lean`: advice that no longer blocks bot approval, and the reply says "the finding stays open as advice and no longer blocks". A blocker, a bypass finding and a person's unconfirmed Fixed are never flagged; a later check that answers another way takes the flag back. Off keeps such a finding blocking until a person dismisses it. GitHub #326, the evidence: each finding's hunks are packed best first into `EvidenceChars` (its flagged line, near where it was raised, symbol tests, elsewhere in its file, other related files); a missing-tests finding (its check id or title) gets its test files first. When the flagged line is gone from its file, hunks of other files whose added lines carry it, the member it was in or an identifier of the title are shown as `moved`, and "Flagged line now" names where the change adds it; such a finding is never ruled outdated as deleted code. The state also shows numbered head lines around the flagged line, and, for a finding about the PR description (or with no file), the description at the head. Hunks that did not fit are listed on the verdict (`evidence.dropped`) and the node summary says "Evidence cut: F11 2 hunks left out of 6000 chars". A finding whose hunks were cut is escalated with `EscalationEvidenceChars` (the larger of the two applies), not the same state. `EvidenceChars` and `EscalationEvidenceChars` can be set per repo under `Repos:<repo>:FixVerify`. |
| `Sarif` | (none) | GitHub #80. Static analysis from SARIF that CI or a build already produced. `PathTemplate` is a local file per head (`{sha}`, and `{repo}` as owner_name). `RepoPath` is a SARIF file in the repo, read at the head. `CodeScanning` (false): when no file has SARIF, read the code host's code scanning analysis for the head (GitHub #80). `MaxFindings` (default 20, errors first) is the cap. `Placement` (`inline`) set to `summary` lists analyzer findings in the review summary only. `LevelSeverities` maps SARIF levels to severities (default error: major, warning: minor, note: nit). The `AnalyseSarif` step keeps only diagnostics on changed lines. Each one becomes a finding whose check is the rule id, and the packs list them so reviewers do not repeat them. A model finding on the same line folds into the analyzer's finding. Without a SARIF file the step notes "Not run". Rules reported only at `note` level are listed in the step's summary as configuration gaps, with the setting that raises them (for .NET, `dotnet_diagnostic.<rule>.severity = warning` in `.editorconfig`). It is not in the default graph: add it with an overlay (section 10). A repo can set its own value under `Repos`. |
| `FileConventions` | `Enabled` true, `Severity` `minor`, `RuleSeverities` (none), `Rules` (none), `Exclude` (none), `MaxFiles` 300, `MaxFileChars` 1000000, `InferenceSamples` 5, `LineEndingsSource` `auto`, `RepositorySamples` 20, `PreferExistingFileStyle` true, `FileStyleThreshold` 0.8, `FileStyleMinLines` 3 | GitHub #142. The deterministic `conventions` node: line endings, final newline, trailing whitespace and indentation of each eligible changed file against the repo's `.gitattributes`, `.editorconfig` and `.yamllint`, and against its own base. The node reports at most one finding per rule. See [File conventions](#file-conventions-github-142). `RuleSeverities:<rule>` (`line-endings`, `final-newline`, `trailing-whitespace`, `indent-style`, `indent-size`) overrides `Severity` for one rule. `Rules:<rule>:Enabled` (GitHub #195) turns one rule off (`indent-size` is off unless set to true) and `Rules:<rule>:Exclude` lists globs that rule skips; `Exclude` lists globs (such as `**/*.sln`) the whole node skips. `PreferExistingFileStyle`, `FileStyleThreshold` and `FileStyleMinLines` (GitHub #195) let an edited file's own style win over the config (see [An edited file's own style](#an-edited-files-own-style-over-the-config-github-195)). `LineEndingsSource` (GitHub #186) picks where the line-endings standard comes from: `auto`, `gitattributes`, `blobs`, `editorconfig` or `off` (see [Line endings: stored files over EditorConfig](#line-endings-stored-files-over-editorconfig-github-186)). An unknown severity, rule name or line-endings source, an empty glob, a `FileStyleThreshold` outside (0.5, 1] or a `FileStyleMinLines` under 1 stops startup. A repo can set its own value under `Repos`, which replaces the instance value whole. |
| `BaseDriftAffectedThreshold` | 0.35 | The probability above which a base move counts as affecting the PR |
| `KeepUpToDate` | true | Keep approved branches up to date with the base |
| `ContractGlobs` | proto, openapi, graphql, Migrations, sql files | Paths that count as an external contract |
| `OnFailure:<node-id>` | none | `continue` or `stop` for that step, overriding the workflow |
| `StatusesRequired` | false | When true, a commit status GitHub refuses fails the step |
| `AuthorMayDecideRepos:<n>` | none | Section 7.2 |
| `GatesOff:<node-id>:<n>` | none | Section 7.4 |
| `MergeMethod` | rebase | Section 7.4 |
| `Repos:<repo>:<rule>` | none | Per-repo approval rules; see below |

### Findings outside the PR diff (GitHub #348)

The original line decides scope. An unchanged line beyond a hunk is outside the diff even in a
changed file. A right-side context line in a hunk is inside. Outside the diff, the following
rules apply to every severity, including security and data-loss findings.

- Facts below the effective facts threshold drop the finding. See the dropped findings for the evidence.
- Low worth, a tie at the facts threshold or a missing score keeps the finding as nonblocking
  advice. A visible finding appears only in the summary with a reason. Below-bar findings stay
  stored. Neither proxy picker receives these findings, even with `WorthDemotedInline` enabled.
- At the defaults, facts 0.90 and worth 0.50 can still put a stale documentation finding on
  another file with `ProxyAnchor: any-file`. Facts 0.50 and worth 0.08 yield low-worth advice.
  Deterministic checks keep their normal blocking rules and get no proxy without a rating.

A finding with facts above the floor and enough worth is linked to the change: a new caller can make
untouched code wrong. `OutOfDiffFindings` (GitHub #381) says what it does:

| Mode | A linked finding outside the diff |
|---|---|
| `advice` (default) | Never blocks and opens no gate. The bot can approve over it, a blocker included. It still gets a thread when `ProxyAnchor` allows one, and the comment says it is advice. |
| `blockersGate` | At `OutOfDiffBlockAtLeast` or above it doesn't block. It opens the human gate with "a blocker outside the diff needs a person's decision", and the bot doesn't approve. Lower severities are advice. |
| `block` | Follows the round bar and the approval rules, like one in the diff. A blocker holds approval. |

Unrelated and unrated findings, such as code that a merge from the base brought in, are advice in every
mode. A changed file the code host gave no diff for is part of the PR, so its findings follow the normal
rules. The mode is applied when a finding is raised and stays with it. A layer or a run may choose a
stricter mode. A less strict one needs a review policy administrator.

Set thresholds per repo under `Review:Policy:Repos`. Raising `worthSummaryBelow` in a policy layer
requires a review policy administrator because it can allow approval. Independent human gates still apply.

### Dry runs (review without posting)

A dry run (GitHub #88) reviews a PR without writing to it. It reads the PR from the code host and runs the
workflow, but every write it would make is held on the run instead of sent. Use it to try a workflow, a
model or a check on a real PR, or to shadow a repo before going live.

Starting one:
- One run: tick **Dry run** in New review, or send `"dryRun": true` to `POST /api/review-runs`.
- Every run of a repo: set `Review:Policy:Repos:<repo>:DryRun` to true (or `Review:Policy:DryRun` for all repos).
- A BYOA key needs only `reviews.dryrun` to start one.

What it does:
- It stops at the first enabled gate or event wait, saying what it would have waited for, or before branch
  maintenance. It then ends as `Closed`, so there is nothing to close. `POST /api/review-runs/{id}/close`
  on it changes nothing. A dry run that fails ends `Failed`, like any run.
- Each held write is in `dryRunWrites` in the run detail (`GET /api/review-runs/{id}`): `at`, `kind`, `sha`,
  `summary`, `body` and, for a review, its inline `comments`. Kinds are `review`, `reply`, `resolve`,
  `status`, `approve`, `update-branch`, `merge`, `comment` and `reaction`. The run header shows a
  "dry run · N writes held" badge that lists them.
- A dry run is never the PR's open run, so it neither blocks nor replaces a live review, and a live
  review does not block it.
- Replies to an explicit PR comment command (`/antiphon review` or `/antiphon recheck`, section 7.5) are
  still posted, with the 👀 reaction, because they answer the person who asked.
- In the runs list (`GET /api/review-runs`) a dry run has `dryRun: true`. With `active=true` a finished
  dry run is left out, like any `Closed` run.

Publishing it: `POST /api/review-runs/{id}/publish-dry-run` posts the last recorded review as it was
recorded, without running a model again, and adds a `published` write. With `?approve=true` it also
posts the recorded approval (a `published-approval` write). It refuses while the run is Queued or
Running, when no review was recorded, when it is already published, and once the PR head has moved
past the recorded SHA (start a new dry run then). A BYOA key needs `reviews.write` for it, and
`reviews.approve` as well with `?approve=true` (GitHub #144).

Example:

```bash
# 1. Start a dry run.
curl -X POST -H "Content-Type: application/json" \
  -d '{"host":"GitHub","repo":"acme/shop","prNumber":42,"dryRun":true}' \
  $BASE/api/review-runs                     # 201 { "id": "<run>", "dryRun": true, ... }

# 2. When the run is Closed, read what it would have posted.
curl $BASE/api/review-runs/<run> | jq '.status, (.dryRunWrites[] | {kind, summary})'

# 3a. Post the recorded review (and approval) to the PR...
curl -X POST "$BASE/api/review-runs/<run>/publish-dry-run?approve=true"
# 3b. ...or do nothing: the dry run is already closed and nothing was sent.
```

### Check fixes on demand (GitHub #320)

Choose **Check fixes** on the run page or in the run's queue row, use
`POST /api/review-runs/{id}/fix-check` with an optional `steerPrompt`, or use the PR command in
section 7.5. The manual check runs just `fix-verify` on a live, open PR. When a verdict settles a dispute,
the check updates its disputed findings gate in the same save and closes it if that was the last dispute.
The round, workflow gates, last reviewed head and automatic review budgets stay unchanged. Wait for a queued or running review
to finish first. A change to the PR head or base during the check invalidates the result.

The verifier checks open findings and claims together. If the change since a finding was raised
has no relevant hunk, the verifier reads the code around the line at the head or the PR diff.
The usual threshold, escalation and thread reply rules apply. The result and usage appear in a
`fix-check` execution at iteration zero. The bot can post a **Fix check** comment with the verdicts.
An authored Publish template must include `{{fixCheck}}`, or a custom layout must include
`fixCheck`, for those details to appear. The PR command uses its acknowledgement for the summary.

If a summary is missing, repeat the authorized check on the same open run and PR head. Each check
tries every outstanding verdict once, oldest first, even if the last fix left no findings. Automatic
recovery stops for an individual delivery after five send attempts or six failed reconciliation reads.
An interrupted post counts as a send. On an unenrolled repository, redeliver the original webhook after
a restart to recover a pending command summary, even after a push. Without redelivery there is no polling fallback.
The warning names the affected delivery. Recovery reads the PR conversation under the delivery lock.
An existing marker prevents another post. Only the stored reply from the exact REST posting account
(including the app's `[bot]` suffix) can confirm a previous delivery. Ambiguous legacy commands remain pending.

The findings tab counts every finding as **Fixed**, **Partly fixed**, **Not fixed**, **Unconfirmed**
or **Not checked** by its latest fix-check verdict. A fixed or outdated verdict counts as fixed, and an
unverified one (below `FixVerify:Threshold` after escalation) as unconfirmed. Click a count to list only
those findings. A finding no fix check judged counts as fixed only when its status is `Fixed` or `Outdated`.

A finding whose latest verdict is unconfirmed shows what the check said, its probability against the bar,
the cited `file:line` and a short excerpt of the evidence, with two buttons
(`POST /api/review-findings/{id}/fix-verdict`):

- **Confirm fixed** sets `Fixed` with you recorded ("Confirmed fixed. The fix check at `<sha>` said ...").
  This is not a claim like a person's Fixed below, so no later fix check reopens it, and finding sync
  resolves the thread.
- **Still present** posts your reply on the thread ("Still present. ...") and reopens a `WillFix` finding
  or a person's unconfirmed Fixed. An `Accepted` or `Deferred` finding keeps its status.

Each verdict takes one answer. A person's answer counts over the verdict it answered.

### Fix claims on settled findings (GitHub #320)

An existing `Accepted` or `Deferred` finding still does not block a round. The next fix check also looks at
the PR author's replies recorded on it, including replies saved before this feature. A reply such as
“Fixed in abc1234. The flush now finishes first.” asks for verification even if the intent classifier
read it as agreement or deferral. The reply must say the fix is done and name a 7–40 digit hexadecimal
commit ID. Quoted text, comment IDs, other people's replies and findings from other reviewers do not qualify.
Agreement alone, a promise, “Not fixed in abc1234” and a bare “Fixed” leave the finding alone.
On-demand checks look for new claims in the PR's own conversation. If the listing fills ten pages,
the API returns HTTP 503 and a `check-fixes` command gets one refusal. Neither publishes a verdict.
Later commands can proceed. Ordinary sync still imports replies from those pages and submitted reviews,
and automatic verification can use the comments it read.

The usual fix check judges the evidence. A confirmed fix or removal records a bot `Fixed` event and
finding sync resolves the thread. A still-present or partial fix gets a reply once per verdict at that
head and keeps the original disposition. An inconclusive check keeps it too. `TrustAuthorFixed` only
applies to the explicit Fixed action below. No existing row needs conversion.

### A person's Fixed (GitHub #146)

When a person marks a finding **Fixed** in Antiphon, the finding's status is `Fixed` at once (it no longer blocks a round), but
the fix is a claim: Antiphon replies on the PR thread "*name* says this is fixed; the next push rechecks it." and leaves the
thread open. A finding counts as claimed while its status is `Fixed`, its latest Fixed response is a person's, and no bot Fixed
event has come since. On an open finding, a “fixed” reply moves it to `WillFix`. The separate rule above
covers replies on settled findings. These steps confirm or reject a person's Fixed action.

| When | What happens to a claimed finding |
|---|---|
| The next push (`fix-verify`, on every path, `simple` included, since the node runs before `simple-change`) | First a rule with no model call: if the finding's file is no longer in the PR's diff (a renamed file's old path still counts as in it), the file is gone at the head, or its flagged line is gone (ignoring spacing), the claim is confirmed. Otherwise the claim is judged like an open finding. Fixed or outdated confirms it. Partly or not fixed rejects it: the finding goes back to `Open` with a reply that names who claimed the fix. Untouched (no change to its files) or unverified leaves the claim as it is for the next check. |
| The round's reviewer (`outstanding` record) | A `fixed` row confirms the claim; a `still-present` row reopens the finding with a reply. When one group says `fixed` and another `still-present` in the same iteration, the finding is reopened with both rows quoted (GitHub #325). |
| Refresh or a thread sync, when the code host reports the thread outdated | The claim is confirmed: the code under the thread has changed. |
| Merge | The fix check runs first when the head moved. Then a claim whose file or flagged line is gone is confirmed. Any other claim is resolved too, with a reply saying the fix was not rechecked. |
| Close without merging | A claim whose file or flagged line is gone is confirmed. Any other claim gets one final reply, and its thread stays open. |
| Reconcile (a live PR) | A claim whose file or flagged line is gone is confirmed. Any other claim waits for the next push. |

A confirmed claim gets a bot Fixed event, and finding sync posts it and resolves the thread. With `FixVerify:Enabled` set to
false, the push recheck does not run, but the thread-sync, merge and close rules still apply. The rule applies only to claims, not
to still-open findings: for a finding nobody has marked Fixed, a gone line on a live PR may only have been reworded (CARD-2221),
so the model still judges it, and a file that is gone sets `Outdated` as before.

To trust the author instead, set `Review:Policy:FixVerify:TrustAuthorFixed` to `true`. It is instance-wide, off by default, and
works whether or not `FixVerify:Enabled` is on. Finding sync then replies "*name* marked this fixed." and resolves the thread
straight away, and no later check rechecks or reopens the finding:

```json
{ "Review": { "Policy": { "FixVerify": { "TrustAuthorFixed": true } } } }
```

### Per-repo approval rules

A deployment repo needs different gates from an application repo on the same instance: nearly
every one of its PRs is `infra`, so the instance `infra` gate would stop every bot approval there.
`Repos` sets the approval rules for one repo, or for every repo a glob matches, over the instance
values:

```json
"Review": {
  "Policy": {
    "HumanRequiredCategories": ["migration", "auth", "security", "public-api", "infra"],
    "Repos": {
      "owner/deployments": {
        "HumanRequiredCategories": ["security", "auth"],
        "LargeSizes": ["L", "XL"],
        "HumanRequiredExternalContractAtLeast": 4
      }
    }
  }
}
```

- The keys an entry can set are `HumanRequiredCategories`, `LargeSizes`, `SizeExclude` (GitHub #137), `SizeCountDeletedFiles` (GitHub #338), `Ownership` (GitHub #362),
  `HumanRequiredExternalContractAtLeast`, `HumanRequiredReversalAtLeast`,
  `HumanRequiredConcededDisputesAtLeast`, `HumanRequiredWhenUnverifiedHighSeverity`,
  `HumanRequiredWhenProductionUnseen`, `FullDiffTokens` and `PackShardTokenBudget` (GitHub #295),
  `PackDiffTokenBudget` and `PackTiers` (GitHub #327),
  `SimpleChange` (next section), `Facts` and `NoHuman` (approval rationale, GitHub #117), and
  `ShowCost`, `CostCurrencySymbol` and `CostLayout` (run cost on the PR, GitHub #114), and
  `DryRun` (GitHub #88) and `ShadowUntil` (GitHub #145) for shadowing a repo.
- An entry replaces each rule it sets. A list replaces the instance list rather than adding to it.
  Rules the entry leaves out keep the instance value. An entry cannot set an empty list: .NET
  configuration binding drops `[]`, so the repo keeps the instance list. To turn a list rule off for
  a repo, give it a value that never matches, such as `"HumanRequiredCategories": ["none"]`.
  `"LargeSizes": ["none"]` is the documented way to turn off the size gate for a repo (GitHub #137);
  prefer it to a bucket that never occurs. With size exclusions, a repo whose PRs are large only
  because of regenerated snapshots usually needs neither.
- The key is `owner/name`, matched without regard to case, or a glob with `*` and `?`. An exact
  key wins over a glob. Among globs, the one with the most literal characters wins.
- The `NeedsHumanApproval` step output records the policy that applied (`instance` or
  `Review:Policy:Repos:<key>`). Each reason names the rule that sent the PR to a person.

### Policy layers: team, workflow graph, repo file and run (GitHub #160)

The review policy is also data in layers, merged in this order (later wins, per key): built-in
defaults, the instance settings above (with their `Repos` entry), an **org** layer (the repo owner),
a **team** layer (the repo's layer team, as for trigger rules), **graph** layers (the workflow name,
then the workflow revision id), the **repo file** `.antiphon/review/policy.yaml` read at the base SHA
(its `policy:` section, then each `policyPaths:` entry whose globs match a changed file), and the
run's own `policyOverrides` (`POST /api/review-runs`, dry runs and eval starts). Org, team and graph
layers live in the database with revisions (`/api/review-policy/layers`); each write is the next
revision with who, when and why, and the next run uses it without a restart. Instance settings stay
restart-bound. The org and team bundles' `policy.yaml` (GitHub #174) sit after the stored org and
team layers, and language/framework **facet** bundles (GitHub #175, chosen from the diff) between
the team and the graph layers. With `Review:Layers:PolicyEdits` `pull-request` the org and team
layers are the bundles' `policy.yaml` and a write opens a pull request on the bundle (see "Org and
team policy in the bundle repo" under the layered configuration bundles).

Every layer has the shape of `Review:Policy` in camelCase JSON (YAML in the repo file):

```yaml
# .antiphon/review/policy.yaml (the triggers: section is read as before)
policy:
  post:
    - round: 1            # merges into round 1 only; rounds 2 and 3 keep their bars
      minConfidence: 0.6
  approval:
    blockAtLeast: major
policyPaths:
  - match: ["services/payments/**"]
    policy:
      humanRequiredCategories: { $merge: [payments] }
  - match: ["Example.Simulator/**", "Example.Simulator.Tests/**"]
    name: example-simulator (dev/non-prod only)   # optional (GitHub #197)
    reason: Majors and Minors are advice           # optional: why the entry exists
    ref: https://wiki.example.com/simulator        # optional: a doc or ticket
    policy:
      approval:
        blockAtLeast: blocker
```

- **Named path entries (GitHub #197).** A `policyPaths` entry, in the repo file or a bundle's
  `policy.yaml`, may carry `name`, `reason` and `ref` (a link to a doc or ticket). They change no
  value and no policy hash; they travel with the layer. The Policy tab and the effective config view
  show them on the layer and next to each value it set; when the entry applied, the run summary and
  the approval comment say so (`Path policy 'example-simulator (dev/non-prod only)' applied: Majors and
  Minors are advice`), the eval score lists it on the case (`pathPolicies`) and the exported trace's
  root span carries it (`antiphon.policy.paths`). Any other key in an entry is read past with a
  warning on the run's policy, so a file written for a newer build still loads.
- **`appliesWhen` (GitHub #196).** A `policyPaths` entry applies, by default (`appliesWhen: any`),
  when any changed file matches one of its globs, so it is safe only for raising a bar.
  `appliesWhen: all` applies it only when every changed production file matches (see "production
  files" below), which makes it usable for lowering one.

- **Merge by key.** Objects merge per property. `post` rows merge by `round`, `simpleChange` rules by
  `id`, `shippedSources` by `sourceRepo` (and any list whose rows all carry `id`); other lists
  replace. A list says otherwise with `{ $replace: [...] }`, `{ $merge: [...] }` (a union for plain
  lists) or `{ $mode: replace, items: [...] }`; a keyed row with `$delete: true` is dropped. The
  instance layer keeps the binder's behaviour (a configured `Post` replaces the default rounds) unless
  `Review:Policy:MergeLists` is true, which merges it by round too.
- **Stamped on the run.** Intake stamps the effective policy, its SHA-256 and every value's source
  layer on the run; `GET /api/review-runs/{id}/policy` and the run page's Policy tab show them, and
  `POST /api/review-policy/preview` shows them for a repo, team and graph before running, with the
  org, team and facet bundles' policy as a run would read it (GitHub #260). A run with
  any layer above the instance reads its stamp for its whole life; a run without one reads the
  instance policy exactly as before. `credentialProfile` is not layered (GitHub #157 chooses it), and a
  layer can make a run a dry run (`dryRun`, `shadowUntil`) but never a dry run live.
- **Guard rails.** `Review:Policy:Guards` bounds every layer above the instance. Each entry has a
  `Path` (`post[*].minConfidence`, `approval`, `humanRequiredCategories`) and `Locked`, `Min`, `Max`,
  `MinSeverity`, `MaxSeverity` (GitHub #196: a severity such as `approval.blockAtLeast`, nit < minor <
  major < blocker < none, GitHub #249), `RaiseOnly` (a larger number or severity, false to true, or only items added) or
  `LowerOnly`. An API write or
  run override outside a guard is a 400 naming the path and guard; a stored layer or repo file that
  breaks one is left out of the run with a warning on its policy. Lowering an approval or human gate
  (fewer human-required categories or size buckets, a higher threshold, an approval bar, simple-change
  rules, gates off) in run overrides or a team member's team layer needs a review policy
  administrator (instance-wide access, on `Review:WorkflowEditors` when set).

```json
"Review": {
  "Policy": {
    "Guards": [
      { "Path": "post[*].minConfidence", "Min": 0.4 },
      { "Path": "humanRequiredCategories", "RaiseOnly": true },
      { "Path": "approval", "Locked": true }
    ]
  }
}
```

#### Risk tiers per path (GitHub #196)

A repo (or the instance, a repo entry, an org or team layer) can declare the risk tier of parts of
its tree. The tier feeds the approval bar, the human gates and posting:

```yaml
# .antiphon/review/policy.yaml at the base commit (a bundle's policy.yaml takes the same key)
riskTiers:
  - match: ["Simulator/**", "Simulator.Tests/**"]
    tier: low                     # low, standard, high, or a tier the instance names
    name: simulator               # optional, as on a policyPaths entry
    reason: dev-only simulator, never deployed to production
    ref: https://wiki.example.com/simulator
```

- **"All files" semantics.** Each changed production file takes the riskiest tier of the
  declarations that match it (a file none matches is in the default tier, `standard`), and the
  change takes the riskiest tier of its files. A PR that only touches the simulator is `low`; a PR
  that also touches a production service is `standard` and keeps the normal bar. A repo cannot lower
  a file the instance or a team declared riskier. **Production files** are the changed files whose
  `Review:Files` class is not `Generated` or `Snapshot` (machine-made files follow their source);
  tests, docs and config count, so declare `Simulator.Tests/**` with `Simulator/**`. When every changed
  file is generated or a snapshot, all of them count.
- **Tier policy.** Each tier carries a policy block, applied as one layer after the repo file and
  before the run's overrides: `approval`, `post` rows, `humanRequiredCategories`, `largeSizes`, the
  `humanRequired*` thresholds and `humanGateAfterBotOnlyRounds`. Built in: `low` (rank 10,
  `approval.blockAtLeast: blocker`, so Majors and below are posted as advice), `standard` (rank 20,
  no change) and `high` (rank 30, no change until given a block). `Review:Policy:RiskTiers:Tiers`
  (or `riskTiers.tiers` in a layer, merged by `name`) changes them or adds one with its own `Rank`;
  `DefaultTier` names the tier of an undeclared file.
- **Aliases (GitHub #248).** A tier definition can list other names it answers to:

  ```yaml
  riskTiers:
    tiers:
      - name: tooling
        aliases: [cat-d, catd, scripts]
        rank: 5
        reason: "Cat D: scripts and tooling, never deployed to production"
        policy: { approval: { blockAtLeast: none } }   # GitHub #249: no finding blocks bot approval
  ```

  A path declaration's `tier`, a `LabelRules`/`FactRules` `Tier` and `DefaultTier` accept an alias
  (case-insensitively) and resolve it to the tier's name, so `tier: cat-d` and `tier: tooling` give
  the same tier. The run summary, the approval comment, the Policy tab and the trace show the name,
  then the alias used (`Risk tier 'tooling' (alias 'cat-d') applied: ...`;
  `antiphon.policy.risk_tier_alias`). Two tiers sharing an alias, or an alias that is another tier's
  name, is a configuration error.
- **Guards cap a declared tier.** The instance guards bind the tier's layer like any layer above the
  instance, unless the instance alone chose the tier (its definition and the declarations that put
  the change in it, in `Review:Policy:RiskTiers` or `Review:Policy:Repos:<repo>:RiskTiers`). A guard can
  bound a severity: `{ "Path": "approval.blockAtLeast", "MaxSeverity": "major" }` lets a repo-declared
  tier make Minors advice but not Majors (`max: major` in a `layer.yaml` guard).
- **Fact sources.** `Review:Policy:RiskTiers:LabelRules` (`{ Label, Tier }`, a PR label such as a
  risk-category label) and `FactRules` (`{ Fact, Value, Tier }`, a path fact from
  `Facts:PathPatterns` or a static `Facts:Apps` fact such as `app.riskCategory`) map to a tier. They
  only raise the tier unless `SourcesMayLower` is true. All three are the instance's: a layer that
  sets them is left out.
- **Visibility.** The run's Policy tab and the effective config view show the tier, its reason, the
  files that put the change in it, each tier of a mixed change and what its policy did; the values it
  set show the source `tier`. The run summary and the approval comment name it (`Risk tier 'low'
  applied: dev-only simulator, never deployed to production; Majors and below are advice. Files:
  ...`), the eval score and the trace carry it (`antiphon.policy.risk_tier`). The tier is stamped at
  intake: a later push that adds a file of a riskier tier sends the approval to a person.
- With no tier declared (no declaration, label or fact rule), a run is resolved exactly as before.

### Publishing dry runs (GitHub #145)

A dry run (`dryRun: true`, or `Review:Policy:DryRun` for a repo) holds every write it would have made
in `dryRunWrites`. GitHub #145 makes "review without posting, publish later" a whole flow.

**From the run page.** A settled dry run with something left to post shows **Publish dry run** in its
run header. The dialog lists what will be sent, exactly as recorded: the last recorded review (its
summary body and each inline comment with its `path:line`) and, when the run recorded one, the
approval. **Publish review** posts the review (`POST /api/review-runs/{id}/publish-dry-run`).
**Publish and approve** also posts the approval (`?approve=true`). Nothing is re-run. When the PR
head has moved since the dry run (409 `review_dry_run_stale`) the dialog says "PR moved since this
dry run: re-run live" and offers **Start a live review** on the PR. The button is gone once
everything recorded is published. With `approve=true` a clean dry run, which recorded an approval
but no review, can publish just its approval.

**Everything unposted at once.** **Publish dry runs** on the Review Runs page, or
`POST /api/review-runs/publish-dry-runs`, publishes every settled dry run that still has its
recorded review left to post (with **Also post each recorded approval** / `approve=true`, its
recorded approval too). Filters: repository (`repo`), age (`maxAgeDays`: started within that many
days) and outcome (`outcome=clean`: no open findings, or `findings`). Only the newest dry run of
each PR is published, and only when the PR is open, still at the recorded head, and has no open
live run. Eval runs are never published. **Preview** (`preview=true`) lists what would be posted
and posts nothing. The report gives each run's result: `published`, `skipped-stale` (PR moved
since this dry run), `skipped-closed`, `skipped-live`, `skipped-superseded` (a newer dry run of
the PR), `skipped-limit` (more than 100 in one call: call again) or `failed`, with the reason.
A BYOA key needs `reviews.read` to preview, `reviews.write` to publish, and `reviews.approve` as
well with `approve=true`.

Shadowing a new repo then looks like this: poll it with `Review:Policy:Repos:<repo>:DryRun` set
to true, read a week of dry runs, then preview and publish the open, current ones from **Publish
dry runs**, and set `DryRun` back to false. To have the switch happen on its own, set
`Review:Policy:Repos:<repo>:ShadowUntil` to a date instead (for example `"2026-12-11"`, midnight
UTC): runs started before it are dry runs, runs started after it are live. Every way of starting a
review can ask for a dry run on its own: the **Dry run** tick in New review, `"dryRun": true` on
`POST /api/review-runs` (a BYOA key needs only `reviews.dryrun`), and a ReviewRun schedule's
`dryRun` (`scripts/antiphon schedule ... --dry-run`). Polled PRs and PR comment commands follow
the repo's `DryRun` and `ShadowUntil`. PRs that already have a dry run keep it: they get a
live review on the next `/antiphon review` comment, a manual review or a promotion (below).

**Promoting a dry run to a live run.** **Promote to live** in the run header, or
`POST /api/review-runs/{id}/promote-dry-run`, turns a dry run into a live run on the same head
instead of leaving it `Closed` at the first gate. What it does, in order:

1. It checks, before posting anything, that the dry run is settled (`Closed`) and stopped where a
   live run would go on: its last step has the outcome `would-wait` (a gate or event wait) or
   `dry-run-complete` (before branch maintenance). A dry run that failed, hit a loop limit or found
   the PR merged or closed is refused (409 `review_dry_run_not_promotable`): start a live run. It
   also refuses while another run is the PR's open run (409 `review_open_run_exists`, with
   `openRunId`; one open run per PR, so close that run first), and when the dry run recorded an
   approval and `approve=true` was not sent (409 `review_dry_run_approval_required`: a live run
   that approved has posted its approval).
2. It posts what the dry run recorded and has not published, as `publish-dry-run` does: the
   review (and its comment-to-finding mapping) and, with `approve=true`, the approval. It refuses
   a closed PR (`review_dry_run_pr_closed`) or a moved head (`review_dry_run_stale`, "PR moved
   since this dry run: re-run live"). It then posts the last recorded commit status of each
   context at that head (`antiphon/review`, `antiphon/approval`), best effort unless
   `StatusesRequired`.
3. The run stops being a dry run (`dryRun: false`), becomes the PR's open run, and the step it
   stopped at is queued again. The executor runs that step live and carries on from there: a gate
   opens and waits for a person, `await-fixes` parks the run for a push, a merge gate waits to
   merge, branch maintenance updates and merges. Nothing before that step runs again and no model
   is called for it, so a promotion costs only what the live steps from there on cost.

`dryRunWrites` keeps the dry run's record, with `published` and `promoted` writes added, and the
run header shows "promoted from a dry run". Writes the dry run recorded besides the review,
approval and statuses (thread replies, resolutions, conversation comments such as a gate's round
summary) are not replayed; the live steps from the stopping point make their own. A BYOA key
needs `reviews.write`, and `reviews.approve` as well with `approve=true`.

### Simple changes

Some PRs are mechanical, like a release image tag bump or a resources change. A simple-change rule
lets such a PR skip the model review, or (GitHub #365) be reviewed by a few named checks only. The `simple-change` step runs after `delta`, `fix-verify` and
`conventions`. It reads each
changed file at the base and at the head, with no model call. A PR is simple when one rule explains
every changed file. Its run then skips categorise, select and review and goes straight to
`needs-human-approval`. The bot approves it unless an approval rule needs a person.

```json
"Review": {
  "Policy": {
    "Repos": {
      "owner/deployments": {
        "SimpleChange": [
          {
            "Id": "release-image-bump",
            "Files": ["tenants/**/values.yaml"],
            "AllowedKeys": ["image.tag", "**.image.tag"],
            "ValuePattern": "^\\d+(\\.\\d+){1,3}$"
          },
          {
            "Id": "resources-only",
            "Files": ["tenants/**/values.yaml"],
            "AllowedKeys": ["**.resources.requests.*", "**.resources.limits.*", "**.replicas"]
          }
        ]
      }
    }
  }
}
```

- `Files` are path globs. Every changed file must match one of them and be modified. An added,
  deleted or renamed file is never simple.
- `AllowedKeys` are dotted YAML paths. `*` is one segment and `**` is any number of segments,
  including none. Sequence items are numbered, as in `containers.0.image`. Every YAML value that
  differs between base and head must sit under an allowed key. A value whose YAML tag or quoting
  changes (`!Sub "x"` to `"x"`, `3` to `"3"`) has changed.
- The raw text must agree too (GitHub #141). Once the changed keys are allowed and their values pass
  `ValuePattern`, every raw line that differs between base and head, with line endings significant,
  must be a line of a changed allowed key: from the key's line to the last line of its value, so a
  block scalar's own lines count but a parent key's line does not. A line-ending, whitespace,
  comment, final-newline or reorder edit anywhere else makes the file not simple, with a reason such
  as `line endings changed LF -> CRLF; raw diff changes 38 lines but only 1 allowed key changed (head
  line 1 is not a line of a changed key)`. Line endings are named as `LF`, `CRLF`, `CR` or
  `mixed (n CRLF, m LF)`. A file with a Unicode line separator (U+0085, U+2028 or U+2029) is not
  simple. Before GitHub #141 only the parsed YAML was compared, so a whole-file LF to CRLF rewrite
  plus one tag bump was bot-approved as simple.
- `AllowFormattingChanges` (default `false`) skips the raw-text check for that rule and compares the
  parsed YAML only, as before GitHub #141: comment, whitespace, order and line-ending changes beside
  an allowed change stay simple. Set it only for a repository that wants that.
- A file is never simple when two of its values print as the same dotted path (a literal
  `"image.repository"` key beside a nested `image: {repository: ...}`), when a key changes from a
  mapping to a sequence or a value (or its container's tag changes), or when it nests deeper than 64
  levels or has more than 20,000 nodes (CARD-2200). Each document of a multi-document file is
  compared with the document at the same position.
- `ValuePattern`, when set, is a regular expression that every new value must match. Use it to
  keep pre-release tags, such as branch builds, `-rc`, `-beta` or SHA tags, on the normal path. A
  removed key never matches it. A pattern that is not a valid regular expression, or that takes more
  than a second on a value, sends the file to the normal path with that reason; a later rule can
  still explain it.
- `OnPatternMismatch` (GitHub #99) decides what a refused value does when every changed key is
  allowed. `review` (the default) leaves it to the normal review. `human` still runs the normal review
  for findings, and also makes a person approve the PR. The reason reads, for example,
  `simple-change release-image-bump: value '1.2.3-feature-x' of image.tag in <file> does not match <pattern>`,
  whatever the model scores or the selected checks say. Under `human`, a removed value, a pattern
  that times out on the PR's value and a pattern that is not a valid regular expression also need a
  person (CARD-2214), with reasons such as `the value of image.tag in <file> was removed`,
  `pattern <pattern> timed out on the value of image.tag in <file>` or
  `pattern <pattern> is invalid, so the value of image.tag in <file> was not checked`. A key outside
  the rule is the normal path either way.
- `KeyBounds` (GitHub #365) allows keys with a bound of their own, when one `ValuePattern` cannot
  fit every key. Each entry names a dotted `Key` (as in `AllowedKeys`) and any of `Pattern` (a
  regular expression), `Min` and `Max` (inclusive numbers), and `MaxFactor` (at least 1: how many
  times larger or smaller than the old value the new one may be, to catch a unit mistake such as
  seconds written as milliseconds). A changed key a bound matches is allowed, so it need not be in
  `AllowedKeys` too, and the first matching bound alone checks its value; `ValuePattern` checks
  the other keys. A bound with no part set allows its key with no value check. A value outside its
  bound follows `OnPatternMismatch`, with a reason such as
  `simple-change kafka-client-tuning: value '5000' of Kafka.Consumer.LingerMs in <file> is outside 0..1000`
  or `... went from '50' to '600': a factor of 12, more than MaxFactor 10`. A value that is not a
  number fails a range or factor. A new key, an old value of 0 or one that is not a number, and a
  change of sign have no factor, so they fail `MaxFactor`. A removed key fails any bound with a
  part set. A bound with `Min` above `Max`, `MaxFactor` below 1 or no `Key` stops startup with its
  key. JSON files work too, since JSON is YAML:

  ```json
  {
    "Id": "kafka-client-tuning",
    "Files": ["**/appsettings*.json"],
    "KeyBounds": [
      { "Key": "**.Kafka.**.FetchMaxBytes", "Pattern": "^[0-9]{6,10}$" },
      { "Key": "**.Kafka.**.LingerMs", "Min": 0, "Max": 1000, "MaxFactor": 10 }
    ],
    "OnPatternMismatch": "human"
  }
  ```
- One file must be explained by one rule. Different files may match different rules.
- `Checks` (GitHub #365) gives a rule a lane: check ids a PR the rule explains is still reviewed
  by, such as a cheap model check that the new values make sense. The step then answers `lane`, and
  its edge (`simple-change[lane] -> select`) skips categorise, so no category gate (such as `infra`)
  fires on categories nobody asked for. Select takes exactly the lane's active checks with no
  selector question (`the simple-change lane (kafka-client-tuning) selected 1 with no question:
  kafka-values`), except a check whose severity cannot clear the round's bar; every other check is
  left out. Group, packs, review, collate, verify, publish and route run as usual, so a finding at
  or above the approval bar waits for a fix and blocks the bot approval, a lane check with
  `requiresHuman` needs a person, and a clean round goes to `needs-human-approval` and the bot
  approval like any other. An open finding from an earlier round, or a regex finding, keeps the lane
  when its check is a lane check, and takes the normal path otherwise. A lane check that is not an
  active check in the catalogue, or a workflow with no `simple-change[lane]` edge (an older or
  edited one), takes the normal review with that reason. When several matched rules name checks,
  the lane is all of them. A blank entry stops startup with its key.

  ```json
  {
    "Id": "kafka-client-tuning",
    "Files": ["**/appsettings*.json"],
    "KeyBounds": [{ "Key": "**.Kafka.**.LingerMs", "Min": 0, "Max": 1000, "MaxFactor": 10 }],
    "Checks": ["kafka-values"]
  }
  ```
- The step answers `simple`, `lane` or `normal`. Its summary names the rules that matched (and a
  lane's checks) or, for `normal`, the file and key or value that broke each rule. Open findings
  from an earlier round, a file-convention finding from the `conventions` node (GitHub #142), or a
  file the code host cannot read, always take the normal path, except as `Checks` says.
- `SimpleChange` can also be set at the instance level (`Review:Policy:SimpleChange`). It is usually
  set per repo.
- The rule itself is deterministic. A model's confirmation, the optional part of GitHub #86, is a
  lane (`Checks`) that names a model check.

### File conventions (GitHub #142)

Line endings, a final newline and trailing whitespace are usually invisible in the diff a model
reviewer sees. The `conventions` node checks them in code, with no model call. It sits between
`fix-verify` and `simple-change`, so it runs on every path, including a simple change.

**Which files count.** The node considers non-deleted destinations in ordinal path order.
Whole-file `Exclude` globs take priority. The summary counts the first matching glob for each
excluded file. It counts snapshot and generated exclusions separately, once per file.

- The effective `Review:Files:Classes` classifier skips Snapshot and Generated files, including
  fixtures and generated lockfiles. Production overrides and custom globs apply. Pack and size
  settings have no effect here.
- The node also skips files under directories named `golden`, `Golden`, `snapshots`,
  `Snapshots`, `contract-snapshots` or `ContractSnapshots`, and names matching `*.golden`,
  `*.golden.*`, `*.snapshot` or `*.snapshot.*` at any depth. These matches are case-sensitive.
  For example, `contracts/api.snapshot.json` is excluded and `contracts/api.json` stays eligible.
- In the base root `.gitattributes`, `linguist-generated` or `linguist-generated=true`
  excludes the destination even with line endings off. The last assignment wins.
  `-linguist-generated`, `!linguist-generated`, `linguist-generated=false` and other values
  clear that marker only. A text-only line leaves it unchanged.

The first `MaxFiles` eligible destinations (default 300) consume the budget. Binary, missing,
oversized and NUL-containing heads and files with individual rule exclusions still use a slot.
The summary and diff coverage count only eligible paths beyond the cap. The node lists the
first 50 of those paths without reading their heads or looking up folder settings for them.

**What it reads.** The node resolves these declarations at the base.

| Source | Read at | Used for |
|---|---|---|
| `.gitattributes` (the root file) | Base | `text`, `text=auto` or `eol=...` means git stores the file with LF, so the file at the head must use LF whatever the checkout's `eol`. `-text` leaves line endings to the next sources. `binary` skips the file. The last matching line wins, per attribute. |
| `.editorconfig` in the file's folder and every folder above it | Base | `end_of_line`, `insert_final_newline`, `trim_trailing_whitespace`, `indent_style`, `indent_size` (a number; GitHub #195). A nearer file and a later section win; `root = true` ignores the files above it. Section globs support `*`, `**`, `?`, `[...]`, `{a,b}` and `{1..9}`. |
| `.yamllint`, `.yamllint.yaml` or `.yamllint.yml` (the root file) | Base | For the YAML files it lints (`yaml-files`, less `ignore`): `new-lines` (`type: unix` is LF, `dos` is CRLF), `trailing-spaces`, `new-line-at-end-of-file`, after `extends: default` or `relaxed`. These win over `.editorconfig` for those files. |

The config files are read at the base, so a PR cannot relax its own standard. When no config
declares a rule for a file, up to `InferenceSamples` sibling files in the same folder (same
extension first) are read at the base, and the rule follows the style that more than half of at least
two of them share. Sibling and repository samples skip the same excluded paths and declared
binaries. A rename or copy into an eligible path still uses the previous path at the base for
comparison, even if that name would be excluded. The finding names the source, for example
`inferred from 4 of 5 files in deploy/web`.

**What it reports.** Each rule with a violation on an anchorable file produces one finding
per node execution. It points to the first affected path in ordinal order and anchors on
the first violation or a nearby nonblank line. Blank-only files contribute no findings.
For one file, the title and body describe that specific violation.

For multiple files, the body gives the total and shows the first five examples in path order.
Each example gives the path, violation line and diagnosis with its source when available.
Paths and diagnoses are each limited to 512 characters, including an ellipsis when shortened.
The comment gives the exact number of remaining files if any. The full ordered list is a JSON
array of paths in the matching `Checks[].Detail` string of the stored `conventions` node output.
The summary counts findings, distinct affected files and checked files separately, so two
rules can produce two findings across three files.

| Rule (check id `file-conventions/<rule>`) | Reported when |
|---|---|
| `line-endings` | A terminated line does not use the standard's ending. **Also always** when the file's line endings flipped from its base (LF to CRLF or back), even with no standard declared: `Line endings changed LF -> CRLF`. |
| `final-newline` | The standard asks for a final newline (or for none) and the file differs; with no standard, when the base ended with a newline and the head does not. |
| `trailing-whitespace` | The standard trims trailing whitespace and a line this PR added or changed ends with a space or tab. Lines the PR did not touch are not reported. |
| `indent-style` | The standard is `space` and an added or changed line indents with a tab, or it is `tab` and one indents with spaces. |
| `indent-size` | Off unless `Rules:indent-size:Enabled` is true (GitHub #195). The standard (EditorConfig `indent_size`, a number) is set, the indentation is not tabs, and an added or changed line indents with a number of spaces that is not a multiple of it. |

A file `.gitattributes` declares binary is skipped before it is read. A head larger than `MaxFileChars`, one with a
NUL character, or one the host cannot read is skipped and counted in the summary. The host checks the size before it
buffers a changed file (CARD-2308). On GitHub the read is still conditional, so re-reading an unchanged file costs a
`304`, which does not count against the rate limit. A modified, renamed or copied file whose base version is missing or refused is not
treated as added. The checks that need only the head still run, and the file is reported as unverified. The step adds one
warning naming the file and the reason. The summary never says `No file-convention findings` while a file is unverified.

#### Line endings: stored files over EditorConfig (GitHub #186)

EditorConfig's `end_of_line` describes the working tree, not what git stores. A Windows team with
`core.autocrlf=true` and no `.gitattributes` can have `[*] end_of_line = crlf` while every blob is
LF, because git converts CRLF to LF on commit; the server cannot see the client setting. So with
`LineEndingsSource` `auto` (the default) the line-endings standard for a file is, in order:

1. `.gitattributes` `text`, `text=auto` or `eol=...`: LF (git normalises on commit).
2. `.yamllint` `new-lines`, for the YAML files it lints.
3. The files stored at the base: the line ending more than half of at least two of them use, first
   among up to `InferenceSamples` files in the changed file's folder, else among up to
   `RepositorySamples` files with the same extension spread across the repository. The finding cites
   it, for example `3 of 3 files stored at the base in the repository (*.cs files) use LF; .editorconfig [*] end_of_line = crlf describes the working tree`.
   When the stored files agree with EditorConfig, EditorConfig stays the cited source.
4. EditorConfig `end_of_line`, when the stored files show no majority.

When EditorConfig's `end_of_line` disagrees with the majority of the stored files sampled across the
repository, the node reports it once as a repository note on the step (in the run view, not as a
finding per file), for example `Repository note: EditorConfig says CRLF (.editorconfig [*] end_of_line = crlf) but all 20 stored files sampled at the base (*.cs) use LF; git client normalisation (core.autocrlf) is likely, ...`.

`LineEndingsSource` (instance or a `Repos` entry) picks another source:

| Value | Line-endings standard |
|---|---|
| `auto` | The order above (default). |
| `gitattributes` | Only `.gitattributes` `text`/`eol` (LF); other files have none, and no stored files are read for one. |
| `blobs` | Only the files stored at the base (folder, then repository), whatever `.gitattributes`, `.yamllint` or EditorConfig say. |
| `editorconfig` | The behaviour before #186: `.gitattributes`, then `.yamllint`, then EditorConfig taken as the stored standard; stored files only when none declares one. |
| `off` | No `line-endings` finding at all, not even a flip; the other rules still run. |

A file's own base version still counts: an ending already present at the base is never reported.

#### An edited file's own style over the config (GitHub #195)

`.editorconfig` (and `.gitattributes`) describe the style a project wants, but an existing file can
follow another one: Visual Studio writes `.sln` files with tabs whatever `[*] indent_style = space`
says. With `PreferExistingFileStyle` true (the default), for a modified, renamed or copied file the
node reads the file's own style at the base, per rule, and when it is dominant (at least
`FileStyleThreshold`, default 0.8, of at least `FileStyleMinLines`, default 3, lines) and disagrees
with the config or inferred value, the file's style is the standard for that file:

| Rule | The file's own style |
|---|---|
| `indent-style` | Tabs or spaces, over the indented lines at the base (a tab first, or two or more spaces and no tab). |
| `indent-size` | The widest step (8, 4, 3 or 2) that the space-indented lines at the base are multiples of, when the config's `indent_size` does not divide it. |
| `line-endings` | LF, CRLF or CR, over the terminated lines at the base. Only with `LineEndingsSource` `auto` or `blobs`: the file's own blob is the most specific stored file, above `.gitattributes`, `.yamllint`, the folder and repository samples, and EditorConfig. `gitattributes` and `editorconfig` keep their one source. |
| `final-newline` | Whether the base ends with a newline. |
| `trailing-whitespace` | Not trimmed, when the non-empty lines at the base end with spaces or tabs, over a `trim_trailing_whitespace = true`. |

The finding and the node summary record the source, for example
`the file indents with tabs (file's own style, 337 of 337 indented lines at base; overrides .editorconfig [*] indent_style = space)`
in the finding, and
`File's own style over the config (PreferExistingFileStyle): app.sln indent-style: tabs (file's own style, ...)`
on the node (at most 10 files listed). A file style that agrees with the config leaves the config as the cited source.

It does not apply to new files, to files with no dominant style, or to a rule no config or inference
sets (it never adds a rule). It also does not apply when the head follows the config's value on
every line: a PR that converts a whole file to the `.editorconfig` style is not held to the old one.
`PreferExistingFileStyle` false restores the behaviour before #195.

**Per-rule switches and excludes.** One false-positive family does not have to turn the node off:

```json
"FileConventions": {
  "Exclude": [ "vendor/**" ],
  "Rules": {
    "indent-style": { "Exclude": [ "**/*.sln" ] },
    "trailing-whitespace": { "Enabled": false },
    "indent-size": { "Enabled": true }
  }
}
```

`Exclude` globs (EditorConfig syntax against the repository path; a glob with no `/` matches the
name at any depth) skip a file before it is read, and the summary counts it
(`1 excluded by Exclude (**/*.sln)`). `Rules:<rule>:Enabled` false turns one rule off and
`Rules:<rule>:Exclude` turns one rule off for the paths it matches; the other rules still run. The
summary lists the rules turned off (`Rules off: trailing-whitespace`).

**How the findings flow.** Collate receives one group with at most five findings, one for
each rule. Verify keeps deterministic candidates without a verifier question. Each finding
uses `Severity` (default `minor`) or its `RuleSeverities` override. Normal deduplication,
thread and placement rules still apply, so a finding may be suppressed or appear in the
summary. Any convention finding makes `simple-change` answer
`normal` with a reason such as
`1 file-convention findings (tenants/web/values.yaml: Line endings changed LF -> CRLF): the normal review`.
Set `Review:Policy:FileConventions:Enabled` to `false` (or in a
`Repos` entry) to turn the node off.

A check of `kind: regex` is a .NET regular expression over the raw added lines of the diff, evaluated in code by the `regex-checks` step. There is no model call. `pattern` is required. YAML single quotes keep the backslash, so `pattern: '\r$'` matches a CR at the end of an added line. An invalid pattern (a backreference or lookaround) is omitted when the catalogue loads, and the problem names the check file. One finding per active check per file is anchored to the first matching added line, and its body counts the rest. A regex finding makes the change not simple, the same way a file-convention finding does. Tags alone cannot scope a regex check, because tags are known only after categorise. `pattern` on a model check, and `model:` together with `kind: regex`, are errors.

`lines` (GitHub #365) picks which changed lines a regex check matches: `added` (the default), `removed` or `both`. A removed line is anchored on the new-file line where it was removed (the hunk's last line when the removal ends the hunk), and the finding's body names its base line and quotes it, for example `1 removed lines match; anchored where the first was removed (base line 4)`. With `both`, the first match in diff order is the anchor and the body counts each side. A deleted file has no new-file line, so its removed lines are not matched. The added and removed lines of a file are capped at 2,000 each. `lines` on a model check is an error, and a value other than `added`, `removed` or `both` is too. Use `removed` to notice a setting someone took out, such as `security.protocol: SSL`.

`requiresHuman: true` on a regex check (GitHub #365) asks for a person, not a fix. When it fires, needs-human-approval names it (`check <id> requires a human`), and its finding carries the `human-gate` flag and never blocks, whatever its severity: the run goes to the human gate instead of waiting in await-fixes. The finding is still placed as usual (inline, or in the summary), and its body and placement reason say that a person decides it. Before GitHub #365 such a finding at or above the bar parked the run in await-fixes first.

### Approval rationale and facts (GitHub #117)

When `needs-human-approval` answers `no`, it can record why in business terms, built from facts
about the change. Facts can also make a bot approval conditional.

```json
"Review": {
  "Policy": {
    "Repos": {
      "owner/deployments": {
        "Facts": {
          "PathPatterns": ["tenants/<team>/<cluster>_<env>/apps/<app>/"],
          "Apps": {
            "ledger":   { "riskCategory": "C", "owner": "team-ledger", "criticality": "low" },
            "payments": { "riskCategory": "A", "owner": "team-payments" }
          },
          "ChangeTicketPattern": "(?<ticket>CHG\\d+)"
        },
        "SimpleChange": [
          {
            "Id": "release-image-bump",
            "Files": ["tenants/**/values.yaml"],
            "AllowedKeys": ["image.tag", "**.image.tag"],
            "ValuePattern": "^\\d+(\\.\\d+){1,3}$",
            "Rationale": "Simple {{env}} image bump of a risk category {{app.riskCategory}} application ({{app.name}} {{old}} -> {{new}}). Policy {{policy.ref}}: category {{app.riskCategory}} release bumps need no reviewer approval.",
            "PolicyRef": "CP-7 3.2",
            "RequireFacts": { "app.riskCategory": ["C"] }
          }
        ],
        "NoHuman": {
          "Rationale": "Round clean on {{repo}}; no approval rule applies under {{policy.ref}}.",
          "PolicyRef": "CP-7 1.1",
          "RequireFacts": { "env": ["dev", "test"] }
        }
      }
    }
  }
}
```

**Facts.**
- `Facts:PathPatterns` turns each changed path into facts. `<name>` captures text within one path
  segment (`<cluster>_<env>` splits `eu1_production` at the first `_`), `*` is any text in a
  segment and `**` crosses segments. A pattern ending in `/` matches the folder and everything under
  it. Each file takes the first pattern it matches. The capture `app` is also the fact `app.name`.
- `Facts:Apps` is the built-in facts source: static facts keyed by app name. Each key is read as
  `app.<key>` (`app.riskCategory`, `app.owner`, `app.criticality` or any other) for every app the
  change touches.
- `Facts:ChangeTicketPattern` is an optional regular expression over the PR title, description and
  head branch. Each match (its `ticket` group when there is one) is the fact `change.ticket`. A
  ticket's risk class comes only from a facts source.
- A PR touching two apps has two values for a fact, for example `app.riskCategory` `C, A`. A slot
  shows both; `RequireFacts` needs every value to be allowed.
- Other sources plug in as `IReviewFactsSource` services (the seam for a GitHub #103 extension or a
  catalog, CMDB or change-system resolver). They run after the path and ticket facts in registration
  order, and the first source to answer a key wins. A source that fails is logged and noted on the
  run; its facts are missing.
- Facts are resolved once per run and head and stored on the `needs-human-approval` execution. The
  run page's decide section shows each fact with its values and source.

**RequireFacts.** On a simple-change rule it applies when that rule matched; under `NoHuman` it
applies to every PR. Each entry lists the allowed values (compared without regard to case). A
missing fact, or any value outside the list, makes a person approve, with a reason such as
`simple-change release-image-bump: fact app.riskCategory is A (from static), not one RequireFacts allows (C)`
or `NoHuman: required fact env is missing (RequireFacts allows dev, test)`. It fails closed.

**Rationale.** A matched rule's `Rationale` is rendered for a `no`; one line per matched rule that
has one. Without one, `NoHuman:Rationale` is used. Slots: every fact by key (`env`, `app.*`,
`change.ticket`, the path captures), `old` and `new` (the changed values, from the simple-change
step), `policy.ref` (the rule's `PolicyRef`, else `NoHuman:PolicyRef`), `rule.id` and `repo`. A slot
with no value renders visibly as `{{name?}}`, and rendering never fails.
- The rationale is stored on the `needs-human-approval` and `bot-approve` executions (the run's
  `nodes[].approval`), shown in the decide section, and added after the first line of the approval
  review body. Without a rationale the first line `Approved by Antiphon: round N is clean and no rule
  needs a human.` is followed directly by the structured rationale (GitHub #198, below), or stands
  alone with `Approval:RationaleDetail` set to `minimal`.
- `{{approval.rationale}}` places the rationale in an authored bot approval body: the bot-approve
  node's `summaryTemplate` (GitHub #135, "Gate round summary and approval body"). Kafka events
  (#106) are built. That rationale is absent from `review.needs_human.decided`, which carries
  `needed`, and for a workflow decision also `nodeId`, `iteration`, `reasons` and `policySource`.
- A template with an unclosed `{{`, a slot name other than letters, digits, `.`, `_` and `-`, an
  empty template, a path pattern without a capture, a change-ticket pattern that is not a valid
  regular expression, or a `RequireFacts` entry with no allowed value stops startup with its
  configuration key.
- `Facts` and `NoHuman` can be set at the instance level too; a repo entry replaces each whole.

### Structured approval rationale (GitHub #198)

Every bot approval also says why it was safe to approve, from data the run already has, in a folded
`<details>` block placed after the first line and any configured rationale (#117). Its summary line
reads like `Why Antiphon approved: bugfix · 8 of 8 checks passed · no human-gate rule fired`; inside:

- **Change:** the change kind, categories and blast-radius scores (reach, contract, data, rollback,
  reversal, exposure), or the simple-change rules that explained the change.
- **Checks:** how many selected checks ran, passed, were not applicable, raised findings that do not
  block or were unverified, plus the notable ones (major and blocker checks, at most five).
- **Human-gate rules:** the policy that applied and each rule the approval question evaluated and why
  it did not fire, for example `contract 2 < 4; no human-required category; size M not in LargeSizes`.
  The rules are stored on the `needs-human-approval` execution (`evaluated`).
- **Path policy:** the risk tier (#196) and each named `policyPaths` entry (#197) that applied, with
  name and reason.
- **Advice:** the open findings below the approval bar it approved over (listed in the body since #91).
- **Verify:** what the verifier checked, kept and dropped, nothing to verify, or why it did not run.

`Review:Policy:Approval:RationaleDetail` (repo files and layers: `approval.rationaleDetail`) picks
`standard` (the default), `full` (every check with its status, every rule, what was not checked and
the facts) or `minimal`, which leaves the approval body exactly as it was before #198. An unknown
value stops startup with its key, and a layer that sets one is refused. The cost footer is unchanged,
and the bot-approve node's `{{defaultBody}}` carries the block too.

### Shipped changes (GitHub #95)

A deployment PR that bumps an image tag shows one changed line, but the risk is the code that the
new tag ships. `ShippedSources` tells the engine where a version points:

```json
"Review": {
  "Policy": {
    "Repos": {
      "owner/deployments": {
        "ShippedSources": [
          { "Files": ["tenants/orders/**/values.yaml"], "Keys": ["**.image.tag"], "SourceRepo": "owner/orders", "RefTemplate": "v{version}" }
        ]
      }
    }
  }
}
```

Detection runs at delta: the delta step reads the bumps over the whole pull request and its summary
says `Shipped bumps detected: 1.` (nothing when there are none or the file list cannot be read).
Resolving a bump, the compare and the diff in `SourceRepo`, stays with the later step that needs it.

When building packs, the engine reads each changed file that matches `Files` at the base and at the
head. A value under one of the `Keys` that changed is a bump. `RefTemplate` turns the old and new
values into refs in `SourceRepo`, and the code host compares those refs. Every reviewer's pack then
gets a "Shipped changes" section with:
- the range and its commit count;
- the subjects of its commits, newest 40, from the source repo (merge commits are counted, not listed);
- its files, with migrations and schema files first;
- its diff within `DiffWindowChars`;
- an instruction to anchor findings on the bumped line, with the real location in the body.

The packs step's summary says `reviewed bump 1.2.100 -> 1.2.150 = owner/orders v1.2.100..v1.2.150
(12 commits, 40 files)`. When the refs can't be found, it says `source range not resolved`. At most
five bumps per PR are resolved (each costs two code-host calls and adds its files and diff to every
pack); the rest are listed by name under "Not resolved: over the cap", and the summary counts them.
A change that keeps the value's text (only its quoting or tag) is not a bump. A resolved migration
or schema path takes the normal review, and that range's paths enter check selection. An unresolved
range does not: a missing compare and a bump past the cap add no paths and leave a matching
simple-change rule simple. The packs summary line is unchanged. A
`https://github.com/{owner}/{repo}/compare/{from}...{to}` link in the PR body (the first five) is
also a bump, never requested. A submodule gitlink at a path that matches `Files` is a bump between
the two commits its GitHub patch names (`Subproject commit {40 hex}`, removed and added); `Keys`
and `RefTemplate` do not apply, and an added or removed submodule, or a host that sends no patch,
gives none.

A Helm `Chart.yaml` or a kustomization names several artefacts in one list, so one `SourceRepo`
cannot describe it. `ShippedNamedSources` maps each entry by name:

```json
"ShippedNamedSources": [
  { "Files": ["charts/*/Chart.yaml"], "Repos": { "redis": { "SourceRepo": "owner/redis", "RefTemplate": "v{version}" } } },
  { "Files": ["deploy/**/kustomization.yaml"], "Sequence": "images", "VersionField": "newTag", "PairField": "newName",
    "Repos": { "ghcr.io/owner/orders": { "SourceRepo": "owner/orders", "RefTemplate": "v{version}" } } }
]
```

`Sequence` (default `dependencies`), `NameField` (default `name`) and `VersionField` (default
`version`) name the top-level list and the fields of each entry. An entry is keyed by `PairField`
when that value is set, otherwise by `NameField`. An entry whose key is in `Repos` and whose version
text changed between the base and the head is a bump, whatever its position in the list. An added
or removed entry, a key listed twice, a quoting-only change, a version that is not 1 to 128 letters,
digits, `.`, `_`, `-` or `+`, and a key absent from `Repos` give none. Nothing in the file, a
chart's `repository:` URL included, is requested; the bump resolves through the same compare. A key
that contains `:` (a registry port) cannot be written as a configuration key.

When the tag is a build number rather than a ref, `Workflow` on a `ShippedSources` entry names the
CI workflow that builds it, as its file name (`release.yml`) or numeric id:

```json
{ "Files": ["tenants/**/values.yaml"], "Keys": ["**.image.tag"], "SourceRepo": "owner/orders", "RefTemplate": "v{version}", "Workflow": "release.yml" }
```

Each version then maps to the commit that workflow built it from: one read of its newest 30 runs on
the source repo's code host (its token and timeout), and the first run whose title or name is the
version, or whose branch is the `RefTemplate` ref, gives its head SHA. The range compares those two
SHAs, and the section names the workflow and both SHAs. A version with no such run, or a lookup that
fails, leaves the range unresolved (`no workflow run named 1.2.150 in release.yml`); the
`RefTemplate` refs are not compared instead. No artifact or log is downloaded, and a host other than
GitHub has no workflow runs, so every range of such an entry stays unresolved there.

When the image carries the commit it was built from as its `org.opencontainers.image.revision`
label, `ImageRegistry` and `ImageRepository` on a `ShippedSources` entry name where to read it:

```json
{ "Files": ["tenants/**/values.yaml"], "Keys": ["**.image.tag"], "SourceRepo": "owner/orders", "RefTemplate": "v{version}",
  "ImageRegistry": "https://ghcr.io", "ImageRepository": "owner/orders" }
```

and the server allows that registry, with its pull token kept in user secrets or the environment:

```json
"Review": { "Oci": { "AllowHosts": ["ghcr.io"], "Registries": { "ghcr.io": { "Token": "<pull token>" } } } }
```

Each version is read as a tag of that image: the
manifest, and its config blob when the manifest carries no revision annotation. No layer is read.
Two labels that are full commit SHAs are the compared range, and the section names both. A tag
with no such label falls back to the `RefTemplate` refs, and so does a registry that is not an
`https` URI whose host is in `AllowHosts` (it is never requested). A read that fails (no answer
within 10 seconds, a non-success status, a redirect off the registry host, a body over 1 MiB, a
config blob that does not match its digest) leaves the range unresolved, and the `RefTemplate` refs
are not compared instead. The registry written in the values file is never called. The token is sent
only to its own host; a `401` whose bearer realm is on that host is exchanged once for a pull token,
and a realm elsewhere is a failure. A failure names its kind or HTTP status, never the token or the
request. `Workflow` wins over the image when both are set.

Each resolved range also carries deployment notes, after its range line (and commit subjects):

- `Rollback: {path} is in the range; a rollback has to undo that migration.` for the first path
  in the range with a `/migrations/` segment. Nothing parses the migration's `Down`.
- `Config keys added: ...` and `Config keys removed: ...`: keys of the deployment file set on one
  side only (at most 20 each). These are the deployment file's keys, not the source repo's.
- `Same build {version} also changes ...`: the other bumps in the PR to the same version.
- `Deployment: {key}={value}.` for each changed `**.strategy.type`, `**.maxUnavailable` or
  `**.replicas` key of the deployment file (at most 5), or `Deployment strategy: not named in {file}.`
- Soak, when `SoakEnvironment` on a `ShippedSources` entry names a lower GitHub deployment
  environment (`"SoakEnvironment": "staging"`): one read of that environment's newest 20 deployments
  on the source repo, with the code host's token and timeout, says whether the range's head commit
  was deployed there successfully. A read that fails names its kind and HTTP status, not the request,
  and keeps the range resolved. A code host with no deployments API (a non-GitHub source) keeps it
  resolved too and says `Soak: {environment} was not read (the host has no deployments API).`, which
  is not the empty-list line `Soak: {environment} has no successful deployment of {sha}.` Empty (the
  default) requests nothing and says `Soak: no lower environment is configured.`

The notes are pack lines for the reviewers. They do not change which checks run, and they do not
make a simple change take the normal review; only a migration or schema path does that.

### Dependency graph (GitHub #222)

A pull request that bumps a package is otherwise one line of the project file. The packs step reads
the changed dependency manifests (a .NET project and `packages.lock.json`, `package-lock.json`,
`poetry.lock`, `requirements.txt`, `go.mod`, and the declared ranges in `package.json` or
`Directory.Packages.props` when that is all the tree has). When a .NET project has no lock file, the
engine restores that project in a private directory: its own package cache, a nuget.config that
clears every inherited source, and a 45 second timeout that kills the process tree. Remote feeds are
the sources the repository's nuget.config names, or nuget.org when it names none. The restore never
runs in a test that turns remote feeds off and points at a local folder.

Every pack then gets a "Dependency graph" section, and the verifier gets the same text as a
`dependency-graph` input. For each project and target framework it lists:

- resolved version changes, with major-version jumps called out;
- every shared dependency, the range each package declares for it, and the version that was resolved;
- a diamond split when two of those lower bounds need different major versions, with the note that
  the assemblies load at start-up even if the diff calls only part of the old package;
- a package whose restored compile asset does not cover the target framework (`_._`, or a package
  that only ships a `net4x` lib to a `net5+` project);
- the dependency group of every direct package, bumped and unbumped.

The packs summary counts projects, major jumps, diamond splits and framework gaps. A project the
graph could not resolve is named in the section and the review continues on the diff. At most eight
projects and four restores are read; the rest are counted.

**The restore needs a .NET SDK** (GitHub #246). The server runs `dotnet restore` with the `dotnet` on
its PATH, or the one `Review:DependencyGraph:DotnetPath` names (for example a mounted SDK). The server
checks once whether that host has an SDK (`dotnet --list-sdks`, checked again after ten minutes when it
had none). With no SDK, or none that matches the repository's `global.json`, the section says once
"Restore unavailable: ..." at the top, every .NET project without a lock file shows its declared
versions, the summary ends with "restore unavailable", and no restore is attempted or counted against the
cap. The SDK runs restores for the frameworks it supports: `sdk:9.0` restores projects up to `net9.0`.

**Read-only root filesystems and private feeds** (GitHub #251). The restore runs with `HOME`,
`DOTNET_CLI_HOME`, the XDG directories and every NuGet cache inside its private directory, so it works
with `readOnlyRootFilesystem: true` as long as the temp directory is writable. Only the restore process
gets that environment; the server's own `HOME`, which the CLI reviewers and git use, is unchanged. Its
feeds are the repository's nuget.config sources, else `Review:DependencyGraph:FallbackSources`, else
nuget.org, and `Review:DependencyGraph:NuGetOrgMirror` replaces nuget.org in all of them. Two more cases
are stated once at the top as "Restore unavailable" instead of per project: a dotnet CLI that dies before
it restores anything (named by its exception, and believed for ten minutes like a missing SDK), and a
restore that times out, which usually means a feed this host cannot reach (named, with the settings
that choose the feeds); the rest of that change is not restored.
A repository with `packages.lock.json` needs no restore. A pull request that changes no dependency
manifest gets no section, so its packs stay as they were. Not in this cut: sandboxed `npm`, `pip`
and `go mod graph` restores when those ecosystems have no lock file, and `pnpm-lock.yaml`,
`yarn.lock` and `Pipfile.lock` parsers. A change to one of those locks is named as unread.

### First-party package sources (GitHub #232)

A change often relies on what a shared library does: a package built in another repository of
your organisation and consumed from your feed. The reviewer worktree is a checkout of the reviewed
repository only, so without this a reviewer can only guess what the package does, and the verifier
drops a finding that rests on the guess as speculation. `PackageSources` maps package ids to the
repository they are built from:

```json
{
  "Review": {
    "Policy": {
      "PackageSources": [
        { "IdPrefix": "Acme.Identity", "Repo": "acme/identity", "TagPattern": "v{version}", "Paths": ["src"] },
        { "IdPrefix": "Acme.", "Repo": "acme/platform", "TagPattern": "{id}/{version}" }
      ]
    }
  }
}
```

| Field | Meaning |
|---|---|
| `IdPrefix` | A package id prefix (case-insensitive). When several match, the longest wins. |
| `Repo` | `owner/name` of the repository the packages are built from. The credential of the host it is read on (see `Host`) must be able to read it. |
| `Host` | GitHub #253. The code host id (`Review:CodeHosts:Hosts`) `Repo` is read on. Empty: the host `Review:CodeHosts:Repos` names for `Repo`, else the reviewed repo's host, or `github` when the reviewed repo is on a local host (an eval case's pinned commit pair), so Local eval cases get the same package source as live runs. An id that is not configured is named on the package ("could not be read: Code host 'x' ... is not configured"). |
| `TagPattern` | The tag a version maps to: `{version}` and `{id}` are replaced. Default `v{version}`. |
| `Paths` | The folders of `Repo` that hold the package source (a monorepo). Empty: the whole repository. |

The list merges by `IdPrefix` across layers, so a team layer can add its own packages, and a repo
entry under `Repos` replaces the list for that repo.

What happens in a run:

1. **Versions.** The packs step reads the projects nearest to the changed files at the head: a
   `packages.lock.json` when there is one, otherwise the declared versions (the project file and
   `Directory.Packages.props`), or `package-lock.json` (else `package.json`) for npm. At most
   eight projects and six packages per change. It reads the base too, so a version the pull
   request changes is marked as a bump. A floating or range version (`1.*`, `[1.5,2.0)`) has no
   exact version to check out; the section says so, and a lock file fixes it.
2. **Source.** Each package whose id matches maps to its repository and tag, and the tag to its
   commit, read on the package repository's own code host (`Host`), not necessarily the reviewed one's. With no such tag the section says so and names the nearest lower tag. Newer tagged
   versions are listed with their release notes, and the commit subjects between the resolved tag
   (or the nearest lower one) and the newest, so a reviewer can see that a later version changed
   the behaviour.
3. **Who gets it.** A package goes to the reviewer groups whose checks name it (its id, or the
   first two segments of its id as a namespace, such as `Acme.Identity.`) or whose pack references
   it. A package the pull request bumps goes to every group. Those groups' packs get a "First-party
   package sources" section after the shared prefix and any check evidence. If the group also gets
   a diff shard, the saved prompt marks the package section as `package-sources` and the later
   shard as `diff-shard` (GitHub #309, #340). The shared prefix and other groups' packs stay unchanged.
4. **Read access.** For the `cli` reviewers, and the `api` reviewers whose tool loop is on, each
   offered package whose tag resolved is checked out read-only into the reviewer's working folder
   at `.antiphon-packages/<id>@<version>/`. It is cut from the package repo's mirror under
   `Review:Agents:MirrorRoot` (or its `LocalPath` under `Review:Agents:Repos`), fetched by the tag's
   commit, and removed with the folder. A package that cannot be checked out is logged and left out,
   and the reviewer still runs; its pack tells it to use the listed notes and commits instead. The
   `delegation` transport and chain reviewers (which answer from the pack with no checkout) get the
   section only.
5. **Verify.** A finding that names a package gets that package's code as `package-source.<id>`
   context: the units, at the tag, that hold the code identifiers the finding names (such as
   `OnTokenValidated`), from up to three of the package's source files (test files are left out).
   The verifier is told that this is the package's own code at the resolved version, so a finding
   it confirms rests on checked facts. Every verify that has a finding naming a package also gets
   the section as a `package-sources` input. A run with no `PackageSources`, or none that matched,
   keeps its packs and verify prompts byte-identical.

The packs-step summary has a `Package sources:` line: each package, its repository and tag (or why
it was not checked out), how many groups it was offered to, and the newest version.

## 9. Tuning the review: checks and prompts

A **check** is one thing reviewers look for, written as a Markdown file with YAML front matter. The
server reads checks from four places:
1. **The instance:** a folder named by `Review:InstanceChecksPath`, laid out as
   `<category>/<id>.md`. These apply to every repo. The folder is read again for every review, so
   an edit applies without a restart. In a container, mount a ConfigMap (or Secret) holding the
   check files at that folder. A whole-ConfigMap mount works and refreshes in place, because files
   and folders whose names start with `..` (Kubernetes' `..data` and timestamped folders) are
   skipped. A ConfigMap is flat, so put each check's category in its front matter rather than in a
   folder. Don't use `subPath` mounts: they never refresh.
2. **The repo:** `.antiphon/review/checks/**/*.md` in the repo itself, read at the PR's base commit.
   A repo check with the same `id` replaces the instance's.
3. **Built-in seeds:** seven checks compiled into the server, one each for correctness, security,
   data, concurrency, errors, tests and contracts. They are a base layer (GitHub #73). Instance and repo
   checks add to them, and a check with the same `id` replaces one. Set `Review:IncludeSeeds` to
   `false` to use the seeds only when there are no instance and no repo checks. The select step's
   summary shows each selected check's layer, for example `SEED-0001 (seed), ACME-0001 (instance)`.
4. **Pinned external sources** (GitHub #67): `Review:Sources` entries
   `{ name, host, repo, path, sha, ref, mode }`, read through the code host. A `sha` pins the source, so every
   run reads exactly that commit and moving it is an explicit config change. A `ref` alone floats: it is
   resolved to a commit for each run and labelled `(floating <ref>)`. With `mode: checks`, every `*.md` under
   `path` is a check file, in a layer between the seeds and the instance checks (instance and repo checks with
   the same `id` replace it). With `mode: instructions`, the file at `path` goes into the reviewer
   instructions layer, before the instance file. The select step's summary names each source with its SHA,
   for example `1 from source prompts@c0ffee00c0ff` and `EXT-0001 (source prompts@c0ffee00c0ff)`.

   **Watching a source upstream** (GitHub #68): give a pinned source a `ref` as well as its `sha` and it is watched.
   Every `Review:SourceWatchMinutes` (0, the default, checks only on request) the server compares the pin with the
   ref's tip. `GET /api/review-sources` lists each source's state: `current`, `moved`, `not-watched` or `error`. For
   a moved source it gives the upstream commit, the files changed under the source's path and their diff. `POST
   /api/review-sources/check` checks now. A move is logged once per upstream commit. By default, to take
   the change, a person reads the diff and accepts the commit (`POST /api/review-sources/<name>/accept { toSha, note }`):
   the source's effective pin moves there while its configured `sha` is unchanged, and new runs read it. Rejecting the
   commit (`.../reject`) shows it as `rejected` until a newer one arrives. `GET .../history` is the audit trail: who
   decided, when, from which commit to which, the changed paths and the note. Editing the configured `sha` starts
   afresh.

   **Modes** (GitHub #119). A source's `mode` is one of these; any other value refuses to start with an error naming
   the key, for example `Review:Sources:2:Mode 'wach' (source 'skill') is not one of checks, instructions, watch.`

   | Mode | What reaches a review | Use it for |
   |---|---|---|
   | `checks` (default) | Every `*.md` under `path`, as check files | A repo of checks already in Antiphon's format |
   | `instructions` | The file at `path`, as a reviewer instructions layer | A short file of rules that every reviewer should read as it is |
   | `watch` | Nothing | An upstream prompt or skill the instance has converted into its own checks and instructions. Only the pin is tracked, and upstream moves are reported. A `watch` source needs both `sha` and `ref`, or the server refuses to start. |

   **Converted outputs and provenance** (GitHub #119). A source can declare what was converted from it:
   `outputs: { checks: [ "ACME-0001", ... ], instructions: [ "review/reviewer.md", ... ] }`. The check ids are
   matched case-insensitively against the catalogue, in whichever layer the check lives. Instruction files are names
   for people and the drafting agent: a path on the server is read, and any other path is shown as it is. Each declared
   check carries its provenance: the select step's decision field `derivedFrom` (`skill@c0ffee00c0ff`, with `; upstream
   moved to <sha12>` while the source has moved), its summary (`SEED-0001 (seed, from skill@c0ffee00c0ff)`), and the
   Workflow tab's selected checks list. When the source moves, its status `flagged` lists exactly its declared outputs,
   and checks from other sources are not flagged.

   **The conversion gate** (GitHub #119). A `moved` source is an open gate. The person reads `diff` (the upstream
   change since the pin under the source's path) and `flagged` in `GET /api/review-sources`. Optionally, an agent
   drafts the matching changes to the converted checks and instructions: set `Review:SourceDraftChain` to a completion
   chain and call `POST /api/review-sources/<name>/draft`. With `SourceWatchMinutes` above 0, the watcher also drafts
   once per upstream commit for every moved source with declared outputs. The draft follows the conversion rules in
   "Importing an external review prompt or skill" below. It is given the upstream diff, the instance check files of the
   declared ids (found under `InstanceChecksPath`) and the declared instruction files the server can read. The draft
   is text on the source's status (`draft`), kept in memory: a restart drops it, and it can be drafted again. Then the
   person takes one of three actions:
   - **Accept**: `POST .../accept { toSha }`. The agent's draft is recorded as `proposed`.
   - **Edit**: `POST .../accept { toSha, draft }` with the edited text. It is recorded as `edited`, or as `manual` when
     there was no agent draft.
   - **Reject**: `POST .../reject { toSha }`. The pin stays, and the source shows as `rejected`.

   A person accepting moves the effective pin and records the flagged outputs and draft. Apply any accepted edits in
   the place that owns the converted files. An agent draft can include confidence and a rationale for each declared
   output. Plain text proposals remain available for a person's decision.

   The scheduled watcher can accept a structured draft when `Review:SourceDraftAutoAccept` is enabled (default
   false). `Review:SourceDraftMinConfidence` defaults to 0.8 and applies to the overall score and every changed output.
   `Review:SourceDraftMaxDiffLines` defaults to 200 added plus removed lines (0 removes the size limit). An unavailable
   or truncated diff, a conflicting draft, or a file guard keeps the decision with a person.

   `Review:SourceDraftDelivery` defaults to `draft`, which records the proposal and advances the pin. Set it to `files`
   to also write the declared outputs on automatic acceptance. Checks go under `Review:InstanceChecksPath` with
   `status: shadow` and cannot lower `requiresHuman`. Instructions must target an already configured reviewer
   instructions path. The destination folders must already exist. Only automatic acceptance in `files` mode writes
   these files. Drafting itself requires a configured `Review:SourceDraftChain`.

A check usually shares a reviewer with checks of related categories, up to `GroupTokenBudget`. To
give a check a reviewer of its own, for example a duplication or retirement pass, put `group: own`
in its front matter or list its id in `Review:Policy:OwnGroupChecks`. Unlike `BypassCategories`, this
doesn't change when the check's findings are posted or verified. A check in a bypass category stays in
its bypass group.

```markdown
---
id: ACME-0001
title: Untrusted input reaches a query, command, path or secret
severity: blocker            # nit | minor | major | blocker
status: active               # candidate | shadow | active | retired; active runs, shadow runs but never posts (GitHub #210)
requiresHuman: false         # true: a PR this check applies to needs a person to approve
flags: [security]            # a flag in BypassCategories: own reviewer, posted every round
triggers: { tags: [external-contract, auth, security], globs: ["**/*.cs", "**/*.ts"] }
model: { tier: deep }        # optional (GitHub #143): tier, chain or profile; see "Choosing the reviewer model"
---
# @model: Selector
Does this change handle input from users, requests or files, or touch credentials?
# @model: Prompt
Look for untrusted data that reaches an interpreter without validation or parameterisation ...
# @model: Examples
Bad: `cmd.CommandText = "SELECT * FROM t WHERE id = " + id;`
# @humans: Why this check exists
Injection and leaked secrets are the most common severe defects in reviewed code.
```

How the fields are used:
- **`triggers`** decides which changes a check is a candidate for:
  - `globs` match file paths;
  - `languages` match file languages;
  - `tags` match the categories the categorise step gives the change;
  - `symbols` match text in the diff.

  A check with no triggers is a candidate for every change.
- **`@model: Selector`** is the yes/no question that decides whether the check applies.
- **The other `@model` sections** go to the reviewer.
- **The first `@humans` section** is shown next to the check's findings.
- **`category`** comes from the check's folder unless the front matter sets one.
- **`model`** (optional) chooses the reviewer model for this check: exactly one of `tier`, `chain`
  or `profile`. See [Choosing the reviewer model per check](#choosing-the-reviewer-model-per-check-github-143).
- **`kind`** is `model` (the default, including a check that names no kind) or `regex`. A regex check is matched in code over the raw added lines and is not sent to a model.
- **`pattern`** is the .NET regular expression for a `kind: regex` check. It is required there and an error on a model check. YAML single quotes keep the backslash, so `pattern: '\r$'` matches a CR at the end of an added line.

**Prompts.** The prompts around the checks are part of the server's code, not files you can edit
today:

| Prompt | File |
|---|---|
| The reviewer's brief | `server/Application/Review/DelegationReviewAgentRunner.cs`. The `cli` transport uses the same brief. |
| The reviewer's answer format | `server/Application/Review/Abf/AbfTemplates.cs` (see [the Block Format spec](../../specs/block-format/v1.md)) |
| Verification | `server/Application/Review/Execution/ReviewReviewSteps.cs` |
| Categorise questions | `server/Application/Review/ReviewCategorisation.cs` |
| Base-drift question | `server/Application/Review/Execution/ReviewBranchSteps.cs` |
| The decision prompt for `claude-cli` | `server/Infrastructure/Review/ClaudeCliModels.cs` |

So you tune a review through checks: what to look for (`@model` sections) and when it applies
(`triggers` and the selector). GitHub #176: the reviewer's brief is built from named sections a layer bundle can patch
(see "Anchored prompt patches"). A repo `prompts/` folder, `groups/` and `policy.yaml` are in the design
(section 3.6) but are **not built yet**.

### Reviewer instructions: layers and precedence (GitHub #72, #119, #154)

Every reviewer pack ends with one "Reviewer instructions" section. It is built from these layers, in this order. Where
two layers conflict, the later one wins:

1. **Pinned sources** in `instructions` mode (`Review:Sources`), in configuration order.
2. **Trust context** (GitHub #154): the `Review:RepoTrustContext` entry that matches the repo most specifically, else
   `Review:TrustContext`. None by default: the reviewer brief has no built-in threat model, so a repo is reviewed in
   the trust model its operator states here or in its own reviewer instructions, never in Antiphon's.
3. **Instance-wide**: the file at `Review:ReviewerInstructionsPath`.
4. **Instance per-repo**: the `Review:RepoReviewerInstructions` entries whose `repos` match the reviewed repo. The
   broadest come first: `*`, then `owner/*`, then the repo by name, and entries of the same breadth keep their
   configuration order. Each entry is its own layer, titled `Instance, for <name>`. Use one entry per team, listing
   that team's repos, for guidance scoped to a team.
5. **Layer bundles** (GitHub #174): each org, team and facet bundle's `prompts/reviewer.md`, in layer order, titled
   `Layer <kind> <name>@<sha12>` (see "Layered configuration bundles" below). None unless `Review:Layers` is set.
6. **The repo's own** `.antiphon/review/prompts/reviewer.md` at the base SHA, when the code host can read files.
7. **The path bundle** (CARD-2337): that run's `.antiphon/review/paths/<name>/prompts/reviewer.md`, after the repo file.

```json
"Review": {
  "RepoTrustContext": [
    { "repos": [ "acme/antiphon" ], "text": "Apply the threat model in docs/project-context.md: a high-trust private environment, so treat read-side isolation findings between signed-in users as notes, not blockers; data loss, integrity, availability, credentials and unauthenticated access remain blockers." }
  ],
  "ReviewerInstructionsPath": "/etc/antiphon/review/reviewer.md",
  "RepoReviewerInstructions": [
    { "name": "payments team", "repos": [ "acme/payments", "acme/ledger" ], "path": "/etc/antiphon/review/payments.md" },
    { "name": "acme", "repos": [ "acme/*" ], "path": "/etc/antiphon/review/acme.md" }
  ]
}
```

The packs step's summary lists the layers (`instance + instance for acme + instance for payments team + repo`), and
records the section's hash.

### Layered configuration bundles (GitHub #174)

A team can customise the review engine as a **bundle** instead of a fork: one folder in a team repo, or one folder of a
shared prompts repo, holding its prompts, checks, workflow overlay, model routing and policy. Antiphon reads the bundles
that apply to a run, layers them, and stamps exactly what it read on the run. Nothing is configured by default, and then
every run is configured exactly as before.

**Layers, lowest first.** System defaults; the org/instance layer (today's instance settings and files, then the
`Org` bundle); the run's **team** from `Teams` (see "Teams and facets per run" below: the run's choice, the repo-to-team
map, else the repo's layer team, the team policy layers and trigger rules use); language/framework **facets** whose
selectors match the PR's production files (GitHub #175); the repo's own `.antiphon/review/` at the base SHA (D-8: never
the head's), with its `policyPaths`; then one path bundle, the `.antiphon/review/paths/<name>/` folder the repo's
`layer.yaml` `paths:` list selects by glob; then the run's own and an eval variant's overrides.

**One layout for every bundle:**

```
<bundle>/
  layer.yaml          # name, parent, selectors (globs, languages), guards (GitHub #179), pins of the parent
  policy.yaml         # the repo file's shape: policy: {...} and policyPaths: [...]
  workflow.yaml       # an overlay (extends + ops), never a full copy
  models.yaml         # tier aliases and reviewer routing: tiers, categories, paths, chainFallback
  checks/             # new checks, or checks that replace one below by id
  checks.patch.yaml   # disable inherited checks, or change some of their fields
  prompts/            # reviewer.md (appended to the reviewer instructions), <name>.tpl state templates,
                      # *.patch.md anchored patches (GitHub #176)
  facets/<name>/      # optional nested facet bundles
  sources.lock        # written by Antiphon (the re-merge proposal; the repo root's is a run export), never by hand
```

**Sources** are settings. A `Sha` pins a bundle (a run reads exactly that commit); a `Ref` alone floats and is resolved
to a commit at intake. A team's own entry (by `org/team` or by the team's name) wins over `default`, whose path takes
`{team}` (the team's name) and `{org}`; the facet path takes `{facet}`. A bundle is read through the code host's file
reads, so the code host must be able to read files.

```json
"Review": {
  "Layers": {
    "Org":    { "repo": "acme/review-config", "path": "company", "sha": "<pinned commit>" },
    "Teams": {
      "default":  { "repo": "acme/review-config", "path": "teams/{team}", "ref": "main" },
      "payments": { "repo": "acme/payments-review", "path": ".", "sha": "<pinned commit>", "mergeChain": "completions-deep",
                    "mergeMinConfidence": 0.9, "mergeMaxDiffLines": 200 }
    },
    "Facets": { "repo": "acme/review-config", "path": "facets/{facet}", "ref": "main" },
    "MergeChain": "completions-deep",
    "MergeMinConfidence": 0.8,
    "MergeMaxDiffLines": 0,
    "MergeDelivery": "draft",
    "MergeLabels": [ "antiphon:layer-merge" ],
    "MergeReviewChecksFolder": null,
    "MergeReviewCheckIds": [],
    "EvidenceSuite": "golden",
    "MergeEvidence": false
  }
}
```

The `Merge*` keys drive the agent re-merge of a layer whose upstream moved (below): the chain (a bundle's own `mergeChain`
wins for that layer), the gate's confidence bar and largest diff (0, the default: no limit; a bundle's own
`mergeMinConfidence` / `mergeMaxDiffLines`, or its `layer.yaml` `merge:`, wins for that layer), how the proposal is delivered (`draft`, the
default, or `pull-request`), the pull request's labels, and the check set Antiphon reviews a re-merge pull request with.
`EvidenceSuite` (default `golden`, the golden set) is the suite a layer candidate is compared on against the current pin,
and `MergeEvidence: true` attaches that comparison to every re-merge pull request (GitHub #165 follow-up, below).

`RepoBundle: true` reads the repo's own bundle files (`workflow.yaml`, `models.yaml`, `checks.patch.yaml`, `layer.yaml`
under `.antiphon/review/`) when no other bundle is configured; with any bundle configured they are read anyway. The
repo's `checks/`, `prompts/reviewer.md` and `policy.yaml` are read as before.

**Teams and facets per run (GitHub #175).** A team owns one bundle (its own repo, or a folder of the shared repo through
the `default` template) and Antiphon picks the team for each run, first match wins:

1. the run's own choice (`POST /api/review-runs` `"layerSelection": { "team": "acme/payments" }`, or an eval variant's
   `layerSelection.team`; the request's wins over the variant's);
2. the explicit repo-to-team map `Review:Layers:RepoTeams`: the most specific entry for the repo (`owner/name`, then
   `owner/*`, then `*`; the last of equal breadth). An entry's `Paths` give a monorepo a team per path: each changed file
   belongs to the longest glob it matches (else to the entry's `Team`), and the team owning most changed files wins;
3. the repo's layer team (GitHub #100, #160): stored for the repo, else the owner of the CODEOWNERS catch-all `*` rule.

The stored team policy layer (#160) of the run is the same team. Facets are every folder of the `Facets` source (one
folder per facet, `{facet}` a whole folder name) and every org or team bundle's `facets/<name>/`. A facet declares what
it applies to in its `layer.yaml`; a facet that declares nothing and is named after a known language (`csharp`,
`typescript`, `javascript`, `python`, `go`, `java`, `kotlin`, `rust`, `ruby`, `php`, `swift`, `cpp`, `sql`, `shell`,
`powershell`, `terraform`, `docker`, `k8s`, `helm`, `fsharp`) selects that language. A language matches its source files
and its project files (`csharp`: `*.cs` and `*.csproj`, `*.sln`, `Directory.Build.props`; `go`: `*.go` and `go.mod`;
`javascript`: `*.js` and `package.json`; `k8s`: kustomization files).

```yaml
# facets/k8s/layer.yaml
name: k8s
selectors:
  globs: ["**/kustomization.yaml", "**/kustomization.yml"]
  languages: []            # e.g. [csharp]; C# and cs are read as csharp, kubernetes as k8s
```

A facet applies when at least one of the PR's **production files** matches: the files `Review:Files` classes as
production or config (code and its project, build and deploy files; not tests, docs, snapshots or generated files), or
every changed file but generated ones when no production file changed. Several apply in the declared `facetOrder`: an
org or team bundle's `layer.yaml` `facetOrder: [csharp, k8s]` (the team's over the org's), else
`Review:Layers:FacetOrder`, then by name; later wins. A chosen facet applies from every bundle that holds it, lowest
first: the facets source's folder, then the org's `facets/<name>/`, then the team's. The run (or eval variant) can force
facets (`"layerSelection": { "facets": ["k8s"] }`) or leave them out (`"excludeFacets": ["csharp"]`). Choosing the team
or excluding a facet on a run request needs policy admin rights (it can narrow the review); forcing a facet does not.

```json
"Review": {
  "Layers": {
    "Teams":  { "default": { "repo": "acme/review-config", "path": "teams/{team}", "ref": "main" } },
    "Facets": { "repo": "acme/review-config", "path": "facets/{facet}", "ref": "main" },
    "FacetOrder": [ "csharp", "k8s" ],
    "RepoTeams": [
      { "Repos": [ "acme/widgets", "acme/billing" ], "Team": "acme/payments" },
      { "Repos": [ "acme/mono" ], "Team": "acme/platform", "Paths": { "services/payments/**": "acme/payments" } }
    ]
  }
}
```

**One path bundle per run (CARD-2337).** The reviewed repo's `.antiphon/review/layer.yaml` may name path bundles. Each
entry is a `name` and `match` (repo-relative globs). Antiphon reads at most one folder, `.antiphon/review/paths/<name>/`,
at the base SHA, using the ordinary bundle layout, and applies it after the repo root. A changed path belongs to the
longest glob that matches it. The entry that owns the most changed paths wins; a tie takes the earlier entry. A change
that matches nothing adds no path bundle.

```yaml
# .antiphon/review/layer.yaml
paths:
  - name: services
    match: ["services/**"]
  - name: payments
    match: ["services/payments/**"]
```

**Moving `Review:RepoReviewerInstructions` into team bundles.** Today's instance files and settings stay the org level
unchanged. An entry's text moves to the team bundle's `prompts/reviewer.md`, and its `Repos` list moves as it is into a
`RepoTeams` entry for that team (both list `owner/name`, `owner/*` or `*`); then delete the entry. The team's prompt
reaches that team's repos only, after the instance's layers.

**How each kind resolves:**

- **Policy**: each bundle's `policy.yaml` is a policy layer (GitHub #160): the org bundle after the stored org layer, the
  team bundle after the stored team layer, facets after the team, before the graph layers and the repo file. A path
  bundle's `policy.yaml` is a repo-scoped layer after the repo file's `policyPaths` and before the risk tier. A layer
  that breaks an instance guard or the schema is left out with a warning, like a stored layer.
  With `PolicyEdits: pull-request` (below) the bundle's `policy.yaml` is the org or team layer and the stored layer is not read.

**Viewer and team keys from bundles (GitHub #302).** `queueFilters`, `queueSections` and `chasers` are read per viewer or per
team, not per run, so they come from the org bundle's and the team bundles' top-level `policy` (after each stored layer, as a run
reads them), kept for `Review:Layers:PolicyCacheSeconds` (default 300; 0 reads the bundle repo every time). See queue-filters.md,
queue-sections.md and chasers.md.

**Org and team policy in the bundle repo (GitHub #160 follow-up).** `Review:Layers:PolicyEdits` says where the org and team
policy layers live. `database` (the default, today's behaviour): stored layers (`/api/review-policy/layers`), each applied
before its bundle's `policy.yaml`. `pull-request`: the org bundle's and each team bundle's `policy.yaml` is that layer, read
at the bundle's pinned commit (or the commit its ref resolves to at intake), so its history and ownership are the bundle
repo's (`teams/<team>/` of a shared repo, or a team's own repo). The database is then the policy editor:
`PUT /api/review-policy/layers/{org|team}/{key}` for a layer whose bundle is configured is checked exactly as before (schema,
instance guards, the org bundle's policy and guards for a team, who may lower a gate), then opens a pull request on the
bundle repo that sets the `policy:` section of its `policy.yaml` (read at the tip of the bundle's `Ref`, else at its `Sha`;
`policyPaths`, `riskTiers`, `triggers` and comments are kept) on a branch from the bundle's `Ref`. The pull request lists
each changed value; the stored revision keeps who, when and why with the pull request's link, and runs do not read it. A
pinned bundle reads the change once its `Sha` moves to the merged commit. A team with no bundle keeps its stored layer as
before, and graph layers stay in the database. `GET /api/review-policy/layers` names the bundle file of each such layer.

```json
"Review": {
  "Layers": {
    "Org":   { "repo": "acme/review-config", "path": "company", "ref": "main" },
    "Teams": { "default": { "repo": "acme/review-config", "path": "teams/{team}", "ref": "main" } },
    "PolicyEdits": "pull-request"
  }
}
```

Guards follow the same files: an org or team bundle's `layer.yaml` `guards:` (GitHub #179, below) holds the layers below it
(facets, graph, the repo file, run overrides) to its policy bounds and to its locked checks, workflow nodes, minimum model
tiers and prompt anchors; a lower layer can only add guards, never drop or loosen a parent's.
- **Checks**: seeds, pinned sources and instance checks, then each bundle in layer order (its `checks/` add or replace by
  id, then its `checks.patch.yaml` patches everything below it), then the repo's checks and the repo bundle's patch,
  then the path bundle's checks, `checks.patch.yaml` and check prompt patches. A
  patched check records the layer (`changed by team acme/payments@<sha12>`); a disabled one has status `disabled` and is
  never a candidate. An id no lower layer defines is reported in the select summary, never ignored.

  ```yaml
  disable: [ SEED-0006 ]
  change:
    SEED-0001: { severity: minor, requiresHuman: true, status: shadow, model: { tier: deep }, triggers: { globs: ["src/**"] } }
  ```
- **Prompts**: each bundle's `prompts/reviewer.md` joins the reviewer instructions after the instance's layers and
  before the repo's own file. The path bundle's `prompts/reviewer.md` joins after the repo file. A bundle's `prompts/<name>.tpl` replaces the state template below it whole, and its
  `prompts/*.patch.md` change one named section of a prompt below it: see "Anchored prompt patches" below.
- **Models**: each bundle's `models.yaml` lies over `Review:Reviewers` by key, in layer order, under a run's or eval
  variant's own routes. The `tiers` map gives names to tiers already configured in `Review:Agents:Tiers`. An alias
  uses its backing tier's rank and model. A layer can use the aliases it declares and those it inherits. Each minimum-tier
  guard resolves its alias using the layers up to and including the one that declared the guard. The effective configuration
  view lists the alias, backing tier and declaring layer.

  ```yaml
  tiers: { audit: deep }
  categories: { security: { tier: audit } }
  paths: { "style/**": cheap }
  chainFallback: audit
  ```

  Alias names are case-insensitive and must be unique inside the file. An alias cannot use a configured tier's name
  or point to another alias. Later layers can repeat a mapping to the same backing tier. An invalid alias, a changed
  inherited mapping, or an invalid route leaves that file's aliases and routes out with a warning.
- **Workflow**: each bundle's `workflow.yaml` is an overlay, stacked in layer order on the effective default (the
  upstream graph with the instance overlay). Besides the instance overlay's operations it takes `set`, `skip`, `replace`
  and a sub-path `insert` (see "An instance overlay" in section 10). A layer whose overlay conflicts is left out with the
  layers after it; the run uses the graph of the layers before it and says so. A saved revision, or a run started on a
  named revision, still wins: the overlays are then not applied, and the stamp says so. The last layer of the stack is
  the run's own (GitHub #81 follow-up): `POST /api/review-runs` with `workflowOverlay` (the overlay's YAML text) applies
  it after the repo layer, under every layer's guards, as layer `run`. It needs policy admin rights, cannot be combined
  with `workflowRevisionId`, and an overlay that does not apply is a 422 naming its conflicts. Every node an applied
  overlay skipped (the instance overlay's, a bundle's or the run's) is recorded on the run in
  `configBundles.skippedNodes` (`node`, `layer`, `next`: where its incoming edges now go), listed on the intake step
  (`Skipped nodes: conventions (by team acme/payments@b1b1b1b1b1b1; edges go to regex-checks).`) and shown as skipped,
  with its layer, in the run's effective configuration.

**On the run.** `GET /api/review-runs/{id}` returns `configBundles`: each bundle read (kind, name, repo, folder, commit,
pinned or the floating ref, content hash, file count, why it applies, whether it is an eval candidate), the team and
why (`teamReason`), the facets chosen (`facets`) and the facets considered that do not apply (`skippedFacets`), each with
its reason and file counts (`files` of `of` production files matched), what was left out, the overlays' outcome, and one
hash over them all. The intake step's summary says the same in one line (`Layers: team acme/payments (...); facet csharp
(3 of 3 production files match languages csharp); not k8s (0 of 3 production files match globs ...)`). The run's later steps read its
bundles again at the stamped commits (the repo bundle at the iteration's base SHA), so a run is reproducible. Checks
from a bundle show their layer in the select summary (`1 from org org@<sha12>`).

**Anchored prompt patches (GitHub #176).** A layer changes part of an upstream prompt with a small patch instead of a
full copy, so the rest keeps following upstream. Upstream prompts carry named **anchors**: a line
`<!-- @section: do-not-flag -->` in markdown, or `{{!-- @section: do-not-flag --}}` in a state template. A section runs to
the next anchor or to `<!-- @end -->`. Anchors are ids, not headings, so they survive rewording, and they are never
rendered: a prompt with anchors and no patch reads exactly as the same text without them. The prompts you can patch:

| Prompt (`patches:`) | Anchors |
|---|---|
| `reviewer-brief` | The built-in reviewer brief: `task` (locked), `read-only`, `how-to-review`, `do-not-flag` and `severity-rubric` (empty: places to add your own), `answer-format` (locked) |
| `reviewer` (or `reviewer-instructions`) | The anchors in the reviewer instructions' layers (the instance file, `RepoReviewerInstructions` files, the bundles' `prompts/reviewer.md`, the repo's): the latest layer that defines the anchor |
| `check:<id>` | A check's `# @model: Prompt` style headings (`prompt`, `selector`, `examples`, ...: the name in lower case, words joined by `-`) and any anchor lines in it |
| `template:<name>` | The anchors in the state template (`packs`, `select`, `verify`, ...) as the layers below resolved it |

A patch is a file in any layer's `prompts/` folder ending `.patch.md` (the repo's `.antiphon/review/prompts/` too):

```markdown
---
patches: reviewer        # or reviewer-brief, check:<id>, template:<name>
---
@append do-not-flag
- Generated client code under `**/Generated/**`.

@replace severity-rubric
Blocker only for data loss or a security boundary crossed.

@remove legacy-hints
```

`append`, `prepend` and `replace` take the text below them; `remove` takes none. For a prompt without anchors,
`extends: <prompt>` (in place of `patches:`) adds the file's whole body at the end. Patches apply in layer order (org,
team, facets, repo), each after its own layer's text; a whole copy still replaces what is below it (a layer's
`prompts/<name>.tpl` template, or a check with the same id), and patches above it then no longer apply to it.

A patch applies whole or not at all. An anchor that is missing (the upstream removed or renamed it) is a **conflict**,
never ignored: the prompt stays as it was resolved before that patch (the last good prompt), later patches of the same
prompt are not applied, and the run is flagged: its stamp lists the conflict in `promptConflicts`, and the packs step's
summary says `Prompt patch conflicts (the run uses the last good prompt): ...`. A patch file that does not read (no front
matter, an unknown prompt, `@remove` with text) is reported the same way.

**Guards.** A layer can lock anchors in its `layer.yaml` (`guards: { lockAnchors: [severity-rubric,
"reviewer-brief#do-not-flag"] }`): the layers below it may append or prepend to a locked anchor but not replace or remove
it. Since GitHub #179 a guard refuses only that one operation (outcome `refused`, with the guard and the layer that set
it); the patch's other operations and later patches still apply, and the prompt is not flagged as a conflict.
`Review:Layers:LockAnchors` locks anchors for every bundle; the brief's `task` and `answer-format` are always locked.
Guards for every other kind are below ("Guards for every kind and layer").

**Provenance and drift.** The run's stamp (`GET /api/review-runs/{id}` `configBundles.prompts`) records, for each patched
prompt, every anchored or patched section with the layer that wrote it and the layers that patched it (`append by team
acme/payments@<sha12>`), and every patch operation: its anchor, the layer that wrote the anchored section, the hash of
that section as written (`anchorHash`) and the outcome (`applied`, `conflict`, `skipped`, `invalid`). In the pack
artifact's spans the reviewer instructions' anchored sections are named the same way (`policy#do-not-flag org
org@<sha12>; append by team acme/payments@<sha12>`). When Antiphon re-merges a layer onto a moved parent, it writes the
hash of each anchor the layer's patches name into the layer's `sources.lock` (`anchors: { "reviewer#do-not-flag":
<sha256> }`); a run compares it with the section it patched (`lockedHash`, `drifted`), so the upstream rewording another
section is not drift for the patch, while a change to the patched section is (`drifted: true`) and a removed anchor is a
conflict. Drift states and what a run does about drift are below (GitHub #177).

**Per-item lock and drift states (GitHub #177).** Antiphon records, for every override in a bundle, exactly which upstream
it was written against, so an upstream change is classed per item and a re-merge only touches what changed. The bundle's
`sources.lock` (written by Antiphon, never by hand) holds:

```yaml
parents:
  org:    { repo: acme/review-config, path: "company", ref: main, sha: <commit> }
  system: { version: <antiphon commit> }
items:
  prompts/reviewer.patch.md:
    patches: reviewer
    base: { layer: org, hash: <h>, anchors: { do-not-flag: <h>, severity-rubric: <h> } }
    resolvedHash: <h>
  workflow.yaml:
    base: { layer: org, graphHash: <h>, nodes: { verify: <h> } }
    resolvedHash: <h>
  checks.patch.yaml:
    base: { layer: org, hash: <h>, checks: { SEED-0001: <h> } }
  policy.yaml:
    base: { layer: org, hash: <h>, keys: { approval.blockMinConfidence: <h>, "\"skip.paths\"": absent } }
    resolvedHash: <h>
  models.yaml:
    base: { layer: org, hash: <h>, keys: { reviewerCounts.deep: <h>, tiers.audit: absent, "paths.\"src/**\"": <h> } }
    resolvedHash: <h>
  checks/sql.md:
    base: { layer: org, hash: <h>, copies: { SEC-0001: <h> } }
    resolvedHash: <h>
merges:
  - { parent: org, from: <sha>, to: <sha>, method: agent, model: "...", confidence: 0.92, approvedBy: "auto" }
texts:
  <h>: "the touched section or node as last merged"
```

A prompt patch's `anchors` are its anchors' section hashes and `hash` the upstream document it patches; a workflow
overlay's `nodes` are the nodes it removes, skips, replaces, overrides, `set`s a field of or inserts next to, and
`graphHash` the graph below it; a checks patch has one hash per check over the fields it sets (`severity`, `status` for a
disable, ...). `texts` keeps the touched sections and node definitions as last merged.

CARD-2338: `policy.yaml` and `models.yaml` are locked per key and a whole copy of a parent check or template by its whole
content. A keyed file has one part per key the layer sets: in `policy.yaml` each leaf (a scalar, a sequence or an empty
mapping), in `models.yaml` each entry of `tiers`, `reviewerCounts`, `categories` and `paths`, and `chainFallback`. A part
id joins the keys with dots and writes a key that is not a plain name as a JSON string, so a literal `"a.b"` key or a
glob never shares an id with a nested key. Values compare as canonical JSON (key order, line endings, `1.0` for `1`, a
route mapping's field order and the case of an alias, tier or category name do not matter; a sequence or a route is one
value). `hash` is the parent file's digest, `keys` the parent's value for each part and `texts` that value as
canonical JSON. A part the parent did not have is recorded `absent`, so a parent that adds it later is `drifted-touched`;
a part the parent removes is a `conflict`. A whole copy (`checks/*.md`, `prompts/*.md` or `.tpl` that is not a patch or a
deck prompt) is identified by what it replaces: a check by its id, wherever the parent keeps that check, and a template
by its path; `copies` records that id or path with the counterpart's hash, and a copy whose locked counterpart is gone
is a `conflict`. A file that replaces nothing upstream is the layer's own and is no item.

The recorded lock is the authority for what an override was written against. The re-merge fills a part the lock does
not record from the parent at the commit the layer was written on, never from the parent now, and a part neither
supplies keeps the re-merge with a person. The layers report has no historical parent, so a missing, empty or short
lock reads `unlocked`, never `current`. A `policy.yaml` or `models.yaml` that does not read, in the bundle or its
parent, is a problem on the bundle: the report proposes no lock for it and the re-merge holds the proposal for a person. The agent re-merge writes the
whole lock against the new parent, and `GET /api/review-layers` proposes one (`proposedLock`) for a bundle that has none
or whose upstream only changed parts it does not touch: commit it to the bundle repo.

**The repo root's lock (CARD-2338).** Antiphon writes the reviewed repo's own `.antiphon/review/sources.lock` too, from
a run, as a download: `GET /api/review-runs/{id}/config/repo-lock`. It is read only. Nothing is registered with the
watcher, no product repo is polled and nothing is written to the code host. The run fixes the repo, its exact base
commit and the org, team and facet bundles it read, in order. The export reads those bundles again at their stamped
commits and checks each against its stamped hash. It reads the repo root at the run's base. It composes the parent from
the layers below the root, each kind by lower-layer precedence: the workflow graph with every lower overlay staged in
order, the checks with each layer's checks and checks patch in order, a prompt, template or copied check from the nearest
layer holding it, and `policy.yaml` and `models.yaml` overlaid key by key. The repo's path layers, the run's own
overrides and candidate files never supply the parent. To use it:

1. Pick a run of the repo at the base you mean to commit on, with the team and facets you want the lock for.
2. Download the lock: `curl -o sources.lock https://<antiphon>/api/review-runs/<run-id>/config/repo-lock`.
3. Save the bytes unchanged as `.antiphon/review/sources.lock` and commit them through the repo's usual review.

The file names the base it was built at and its context (the response also carries both as `X-Antiphon-Repo-Lock-Base`
and `X-Antiphon-Repo-Lock-Context`). The base is metadata, never an upstream pin. Each parent records its full commit, and
`system` records the Antiphon version used:

```yaml
# Written by Antiphon (GitHub #174, #177); do not edit by hand.
# Generated for acme/widgets at base <sha>: save it as .antiphon/review/sources.lock and commit it through the repo's usual review.
generated: { repo: acme/widgets, base: <sha> }
context: <h>
parents:
  facet/csharp: { repo: acme/review-config, path: "facets/csharp", ref: main, sha: <commit> }
  facet/k8s:    { repo: acme/review-config, path: "facets/k8s", ref: main, sha: <commit> }
  org:          { repo: acme/review-config, path: "company", ref: main, sha: <commit> }
  system:       { version: <antiphon commit> }
  team:         { repo: acme/payments-review, path: "", sha: <commit> }
items:
  policy.yaml:
    base: { layer: facet, hash: <h>, keys: { approval.blockMinConfidence: <h> } }
    resolvedHash: <h>
```

`context` is the identity of the ordered layers below the root (each one's kind, name, host, repo and folder), not their
commits. A commit advance keeps it. Another team, another facet or a reordering changes it. A run whose context differs
reads the committed lock as no lock: its items are `unlocked` and the lock supplies no history. Such a run can get its own
export. A repo lock without `context` (written before CARD-2338) is still read.

The export refuses with a 409 and a `code` naming why. A run with no layer stamp, no full base or a host that reads no
files gets `review_repo_lock_unavailable`. An eval candidate (a candidate bundle or candidate files) gets
`review_repo_lock_candidate`, or `review_repo_lock_inputs` when the stamp marks a layer as a candidate. A layer or the repo
root that reads differently from the stamp, or a stamped pin that is not a full commit, gets `review_repo_lock_inputs`. A
`policy.yaml` or `models.yaml` that does not read gets `review_repo_lock_incomplete`. An override that drifted under a part
it touches, or is in conflict, gets `review_repo_lock_drifted`. A re-merge, not a new lock, settles that. A committed lock
that is still current gets `review_repo_lock_current`. A repo root that overrides nothing upstream gets
`review_repo_lock_nothing`. Both mean no eligible change.

Each item is in one **drift state**, by hash comparison only:

| State | Means | The run |
|---|---|---|
| `current` | The upstream is what the lock records | Applies the override |
| `drifted-clean` | The upstream changed only parts the override does not touch | Applies the override to the new upstream |
| `drifted-touched` | The upstream changed an anchor, node or check field the override changes | Keeps the last merged result (the patch applies to the section as last merged, the overlay to the node as last merged; a checks patch keeps its fields' values) until a merge is accepted, flags the run and asks for the re-merge |
| `conflict` | An anchor, node or check the override names is gone | Uses the last good result (the prompt or graph without the override; the checks without the gone one) and flags the run |
| `unlocked` | No lock records the override (not merged by Antiphon yet) | Applies the override; only a gone part can be told |

The run checks the workflow overlays at intake, the checks patches when it layers the catalogue and the prompt patches
when it resolves each prompt, and stamps every item it used in `configBundles.items` (bundle, file, prompt, state, each
touched part with its locked and current hash, what the run did, and `reMerge`: the watched upstream
`layer-<kind>-<name>-from-<parent>` whose re-merge a flagged org or team item asks the watcher for). Flagged items are in
`configBundles.drift`, the step summaries (`Layer drift: ...` on intake and packs) and the step warnings. The stamp also
carries one hash per kind of configuration (`kinds`: `prompts`, `checks`, `workflow`, `models`, `policy`, `layers`) and
`configHash` over them; the model-call cache keys (GitHub #118) take `config.prompts` (a reviewer key takes each assigned
check's prompt hash in place of `config.checks`, GitHub #390), so a layer change to a prompt misses while a workflow-only change
still hits. A run with no bundle stamps nothing new and
keeps its keys. The built-in brief is rendered per request, so a drifted brief patch applies to the new upstream (it has
no last merged text).

**`GET /api/review-layers`** lists every configured bundle (the org, each team with its own `Teams` entry, each facet of
the facets source) as the source watcher's last pass found it (checked now when it has not run; `POST
/api/review-layers/check` checks the sources and the layers again): where it was read, `locked`, its `pins` (each parent's
locked commit, the upstream commit now, the watched source, its state, its re-merge proposal gate and whether drift asked
for a re-merge), its `items` and drift states against the upstream now (the org bundle against the system defaults, a team
or facet against the org bundle now), the worst state, and `proposedLock`. On the watcher's schedule
(`Review:SourceWatchMinutes`) the same check runs, logs each newly flagged item once and asks for its re-merge; `GET
/api/review-sources` shows a layer upstream's flagged items (`layerDrift`) and open request (`reMergeRequest`) next to its
re-merge proposal.

**Upstream moves and the agent re-merge.** A team (or org) bundle records the parent it overrides and the commit it was
written against: `sources.lock` `parents: { org: { repo, path, ref, sha } }`, else `layer.yaml` `pins`. With
`Review:SourceWatchMinutes` set, the source watcher (GitHub #68) watches each such parent as the source
`layer-<kind>-<name>-from-<parent>`, listed by `GET /api/review-sources` with mode `layer`. When the parent's ref moves,
an agent does a three-way re-merge (base: the parent at the old commit; theirs: the parent at the new one; ours: the
layer's files) through the completion chain `Review:Layers:MergeChain` (by default `completions-deep`: name your top-tier
chain so). The proposal is the source's draft (as #119 conversion drafts are): the layer's changed files plus a
`sources.lock` with the new parent pin and the merge recorded, its confidence and conflicts. With no conflict and at
least `MergeMinConfidence` it is approved without a person: an accepted decision by `antiphon:agent-remerge` keeps the
proposal in the source's history (`GET /api/review-sources/{name}/history`). Otherwise the gate stays open: accept or
reject it with `POST /api/review-sources/{name}/accept` or `reject`, or ask again with `POST .../draft`.

**Drift-triggered re-merge of overrides (GitHub #68).** The re-merge works per item, against the bundle's lock:

- **Trigger.** Every override is classed against the lock (an override the lock does not record is classed against the
  parent at the commit the layer was written on). Only `drifted-touched` and `conflict` items go to the agent;
  `drifted-clean` and `current` items need no merge. When none needs one, only `sources.lock` moves to the new upstream
  commit (merge method `lock-refresh`, no model call) and the gate passes. Besides prompt patches, workflow overlays and
  checks patches, a whole copy of a parent check (by id) or template (by path) is touched when its counterpart changed
  upstream, and `policy.yaml` or `models.yaml` when the parent's value for a key the layer sets differs from the one the
  lock records (CARD-2338).
- **Input.** Per item, three versions of each touched part (the upstream text at the locked hash, from the lock's
  `texts` when it kept one; the new upstream text; the override), the anchor map (each part's locked and new hash), the
  guards the layer is under (the built-in locked anchors, the instance's and the parent bundle's `guards`) and the
  upstream commit messages of the range, plus the three file sets as before.
- **Model.** `Review:Layers:MergeChain` (by default `completions-deep`, the top tier), or the bundle's own `mergeChain`
  (`Review:Layers:Teams:<team>:MergeChain`, `Review:Layers:Org:MergeChain`).
- **Output.** The changed override files (patches where possible: a proposed file that is a resolved copy of a parent
  file it did not copy before is a conflict), the new `sources.lock` (`merges` records the method, model, confidence and
  `approvedBy`), a rationale per item and a confidence.
- **Gate.** Approved without a person when every item is current or drifted-clean (rule `lock-refresh`), or when there is
  no conflict, the confidence is at least `MergeMinConfidence`, the diff is at most `MergeMaxDiffLines` changed lines and no
  guarded part is touched (rule `confident-merge`; a guarded part is a locked anchor, a locked or raise-only check, a locked
  node, or `models.yaml` / `policy.yaml` while a minimum model tier or policy guard holds). The draft lists the reasons
  otherwise. The re-merge is self-learning by default (owner steer, 2026-12-08): `MergeMaxDiffLines` defaults to 0, no
  limit, so a confident, guard-clean merge of any size goes through without a person; set a limit to hold bigger ones.
- **Per-layer gate.** `MergeMinConfidence` and `MergeMaxDiffLines` can be set per layer; for a layer's re-merge the
  narrowest layer that sets a value wins: `Review:Layers:*`, then (for a team under the org) `Review:Layers:Org:*` and the
  org's `layer.yaml` `merge:` at the new upstream commit, then the layer's own bundle entry
  (`Review:Layers:Teams:<team>:MergeMinConfidence` / `MergeMaxDiffLines`, or `Review:Layers:Org:*` for the org) and its own
  `layer.yaml`:

  ```yaml
  # layer.yaml
  merge:
    minConfidence: 0.9   # 0..1
    maxDiffLines: 50     # 0: no limit
  ```

  Bundle settings out of range are refused at startup; a `layer.yaml` value out of range is reported when the file is read
  and left out (in a re-merge it is a conflict, so that re-merge goes to a person). The draft's `mergeGate` gives the
  effective bar and limit and the key or `layer.yaml` that set each.
- **Justification.** The draft (and so the pull request body and the audit row's draft), the pull request's commits and the
  merge commit in the bundle repo carry the re-merge's justification, readable without Antiphon: a summary line first
  (`Auto-approved (rule confident-merge): ...` or `Held for a person (...)`), then the upstream repo, ref and full from/to
  commits, the layer and its commit, the approval and its rule, the method, chain, model and merge prompt version
  (`layer-merge@<hash>`), the confidence and the bar, the changed lines and the limit (each with the layer that set it), the
  guards checked and whether any was touched, the conflicts, the layer's old and new hash, each item's drift state and
  rationale, and the upstream commit messages of the range. The merge commit adds the eval evidence (when gathered) and who
  approved it (`antiphon:agent-remerge` and the rule, or the person who accepted it). The audit row's note repeats the rule,
  bar, limit, model, prompt version and upstream range.
- **Delivery.** With `MergeDelivery: pull-request`, the proposal is one pull request per bundle per upstream move on the
  bundle's repo (the team repo, or the shared repo with the files under the bundle's folder), labelled `MergeLabels`
  (default `antiphon:layer-merge`), with the proposal as its body. A second proposal for the same move (`POST .../draft`, a
  restart) finds the open one by its title and leaves it to a person instead of opening another. An
  approved re-merge merges it (squash); one left for a person is reviewed by Antiphon with the check set
  `MergeReviewChecksFolder` and/or `MergeReviewCheckIds` (as an eval variant's check set; neither set: no review run), and
  is approved by merging it, or by `POST /api/review-sources/{name}/accept`, which merges it. A pull request that cannot be
  opened or merged leaves the gate with a person and says why (`delivery`). With the default `draft`, take the proposed
  files from the draft as before.
- **Evidence (GitHub #165 follow-up).** With `MergeEvidence: true` (and `MergeDelivery: pull-request`), opening the
  pull request starts its evidence: a variant pointing the layer at the pull request's head (its branch and commit,
  `"bundles": [ { "layer": "team", "name": "acme/payments", "ref": "<branch>", "sha": "<head>" } ]`) and the suite
  `EvidenceSuite` (default `golden`) replayed twice, at the current pin and with that variant (as
  `POST /api/review-evals/layer-candidates` does). Each watcher pass (and `POST /api/review-sources/check`) reads the two
  evals; once both are scored the comparison (a row per side, a row per case with what regressed or improved) is posted
  on the pull request as a comment and kept on the draft as `evidence` (`state`, `suite`, `variant`, both eval ids,
  `decision`, `reasons`, `summary`, `posted`). An approved re-merge waits for it (`evidence.holdsMerge`): it is merged and
  accepted when no must-find or must-not-post that held at the current pin fails with the candidate, and goes to a person
  with the regression as the reason otherwise (also when the evidence cannot start or be read). A re-merge left for a
  person gets the comparison as evidence only. Without `MergeEvidence` (the default) no eval is started and the body
  names the variant to run by hand. With evidence on, Antiphon records the proposal, evaluated head and both eval IDs
  in PostgreSQL. A restart resumes the original pair. Automatic approval still requires the original gate to have
  passed, the watched source and pin to match, and the pull request to remain open at the evaluated head. A changed
  head, an older pull request with no evidence record, an interrupted start without a complete pair, or a merge
  without a confirmed receipt requires a person. Antiphon records a confirmed merge and its accepted pin together.
- **Audit.** Every merge is in the lock's `merges`, and every decision row (`GET /api/review-sources/{name}/history`)
  carries `mergeMethod`, `mergeModel`, `mergeConfidence`, `oldHash` and `newHash` (the layer's files before and after, with
  the new lock) and `pullRequestUrl`, with the approver as `actor`. A pull request merged on the code host by hand records
  no decision row (the upstream reads as current once the bundle is read at the merged commit); accept it in Antiphon
  instead to record who approved.

**Evals of a layer change.** An eval variant (GitHub #165) can point a layer at a candidate:
`"bundles": [ { "layer": "team", "ref": "feature/stricter-money" } ]` (also `sha`, `repo`, `path`; `name` limits a team
candidate to that team and names a facet). Run the suite with that variant and with one without it, and compare the two
as any variants. The case runs' stamps mark the candidate bundle. To compare a bundle pull request with the current pin
on the golden set before it merges, in one call: `POST /api/review-evals/layer-candidates`
`{ "layer": "team", "name": "acme/payments", "ref": "feature/stricter-money" }` (also `sha`, `repo`, `path`; `suite`
defaults to `Review:Layers:EvidenceSuite`, `golden`) stores the variant (`layer-team-acme-payments-feature-stricter-money`
unless `variant` names one) and starts the suite at the current pin and with the candidate (`modelCache` `use` by
default, so unchanged inputs are served from the cache). `GET /api/review-evals/layer-candidates/{candidateEvalId}?baseline=`
gives the verdict once both are scored: `decision` `regressed` (a must-find or must-not-post that held at the pin fails
with the candidate, or a case was not scored) or `no-regression`, the reasons, a row per side and per case, and the
table as `markdown`; `GET /api/review-evals/compare` has the full N-way table. A variant's `layerSelection` (`team`, `facets`,
`excludeFacets`, GitHub #175) runs the cases as another team or with facets forced or left out.

`reviewerCounts: { deep: 2 }` in `models.yaml` sets passes per tier-routed group, with one by default, a maximum of three, and the highest count winning across layers.

**Repo-layer lock and per-item locks (CARD-2338):** built. The repo root's lock is exported from a reviewed run
(`GET /api/review-runs/{id}/config/repo-lock`, see above; repos are still not watched, so Antiphon never writes it to the
repo), and `models.yaml`, `policy.yaml` and whole `checks/` or `.tpl` copies are locked per item. Nothing in this area
remains unbuilt.

#### Effective configuration: what set each value (GitHub #178)

With org, team, facet and repo layers, the run page's **Effective config** tab (it replaces the Policy tab; `?tab=policy`
still opens its Policy section) shows every kind the run used, each row with the layer that set it and its commit:

- **Layers**: system (built-in defaults), instance, each bundle the run read (repo, folder, commit with a link, why it
  applies, a candidate marked), the repo layer at the base SHA and the run's own overrides; the hash of each kind and the
  config hash; the lock state (#177) of every override and what the run did about it.
- **Checks**: each resolved check as `default`, `added`, `replaced` (and what it replaced), `patched` or `disabled`, the
  layer whose definition the run reads with its file and link, and each field (severity, status, requiresHuman, model,
  triggers, prompt) with the layer that set it: a `checks.patch.yaml` field shows the patching layer.
- **Prompts**: the reviewer brief (with a neutral run identity; the final prompt a reviewer received is #181), the reviewer
  instructions, every check prompt and the state templates, full text coloured by the layer that set each section: an
  anchored patch shows its layer over the section it patched (`setBy`), the writer and the patch records on hover.
- **Workflow**: every node as `default`, `added`, `inserted`, `replaced`, `overridden`, `set`, `skipped` or `removed`, with
  the layer that did it.
- **Models**: per check the tier, chain or profile and the rule that chose it (front matter, a `paths` glob, a
  `categories` row or the severity rule) with the layer that set the rule; the run's reviewer groups.
- **Policy**: GitHub #160's view, each value with its source layer.
- **Diff**: this run against another run, or against a preview of the repo now (optionally with a candidate team bundle
  commit), kind by kind and value by value, with the layer that set each side.

The same data is `GET /api/review-runs/{id}/config`, read from the run's stamp (the bundles at the stamped commits), so
it does not move when the layers do. `POST /api/review-config/preview` with `{ repo, baseSha, changedPaths, team?,
facets?, bundles? }` resolves what a run would get now without running: its `recordedConfigHash` is the config hash a run
of the same repo, base and paths records, and its `hashes` match that run's view kind by kind. `POST
/api/review-config/diff` compares two runs, two previews or one of each. The run header shows the recorded config hash and
one hash per kind (with the graph and policy hashes) and links to the tab.

#### Final prompts and change by prompt (GitHub #181)

The Effective config tab's Prompts section has a second view, **Final prompts as sent**: every node that called a model, down to
the text sent. `GET /api/review-runs/{id}/prompts` reads each execution's first stored call (#171: its exact request body) and
cuts it into its parts (the api reviewer's `system` text, the `shared-prefix` and `group-tail` blocks that carry the cache
breakpoints of #162 and #173, the `user-message`, and a tool loop's `turns`), each with its token estimate. Each part is cut into
sections that join to the stored request's text byte for byte (`matchesRequest`), each labelled with its source: `built-in`,
`instance`, `org`, `team`, `facet` or `repo` (the layer that wrote it), `patch` (an anchored patch, #176, with the patch file),
`template-variable` (built-in text with the run's values: the brief's task line, the group footer, a rendered state template) or
`generated` (the PR, the diff, the context plan, labelled by the stored prompt spans), with the file and commit it came from (the
#178 layer stack) and the guard that locks it. A transport that keeps no call record shows its stored prompt; a reviewer with
neither is rebuilt from its stored pack as its transport builds it. `POST /api/review-config/prompts` renders what a run would
send now (the run's groups with `runId`), with the text a run generates as one placeholder, and `POST
/api/review-config/prompts/diff` compares two of either (a run against the repo now, or the current layers against a candidate
bundle), section by section and line by line.

An execution answered from the model cache (#118) made no call of its own. The view shows the prompt of the call that first made
the answer: the cache entry names its origin run, execution and (for a decision or completion) call, and that call's stored request
is read and labelled as usual (`source: cache-hit`, with `cacheOrigin`). When it cannot be read (the entry was pruned, the origin
run is out of your scope, or it kept no call record), the execution is still listed as a cache hit with what is known, and a
reviewer's prompt is rebuilt from its own stored pack. A decision call is labelled by its parts too: a System One body (the
litellm and Jev dialects) is decoded field by field (`state`, then each question's `question` instructions and `criteria`, with no
JSON escapes), and the one-shot CLI and chat transports' typed-question prompt is cut into its header, state, question blocks and
answer format. The state is labelled with the state template the step rendered (its layer and `.tpl` file), and each question
with its source: a check's selector (the select step) with the check's layer, or a categorise question from the built-in set,
`Review:Decisions:Categorise` or the repo's `.antiphon/review/categorise.json`.

**Request a change.** Click a section and describe the change in words ("tell the security reviewer to ignore test-only secrets in
fixtures"). `POST /api/review-prompt-changes` asks the change agent (`Review:Layers:PromptChangeChain`, by default
`completions-deep`, the top tier) to pick the layer the change belongs in among those you may write (the repo's `.antiphon/review`
with repo write access, the team bundle as a team member, the org bundle as a review policy administrator) and to write the
smallest change there: an anchored patch, `prompts/request-<id>.patch.md`. The patch is applied to a preview of the layers as if
merged, so the guards of #179 decide: a replace or remove of a locked section is recorded as `refused`, naming the guard. A
proposal shows the final prompt before and after; **Open the pull request** (`POST /api/review-prompt-changes/{id}/confirm`) opens
it against the repo that owns the layer through the code host, with the request, the layer and why, the patch and the final prompt
diff in its body, and for a team or org change optionally an eval variant (#165) reading that layer from the pull request's branch,
started on a suite. Requests, proposals and pull requests are recorded and listed on the prompts view. Change requests write layer
patches, which a run reads only with `Review:Layers` configured (`RepoBundle: true` is enough for the repo layer).

#### Learn proposals (GitHub #191)

What people say on Antiphon's findings (the learn signals of #190) becomes proposed check and prompt changes. A learn pass runs
on request (`POST /api/review-learn/runs` with a `findingId`, a `repo`, or neither as a review policy administrator) and on a
schedule every `Review:Learn:IntervalMinutes` (60 by default since GitHub #204; 0 turns the schedule off). It groups the new signals by check, path and repo (a standing instruction on
its own, or `Review:Learn:MinDismissals` false positives), asks the learn agent (`Review:Learn:Chain`, by default
`completions-deep`) for the smallest change, and writes it on the narrowest layer: `prompts/learn-<id>.patch.md` in the repo's
`.antiphon/review` (or the team bundle for a team-scoped instruction) appending a do-not-flag line, an example or a context note to
the check, a `checks.patch.yaml` severity, or a new `shadow` check. Each file carries its provenance (threads, classifier answers,
model, prompt version). A change that would weaken a locked or `requiresHuman` check is refused and queued as a **Learn proposal**
gate on the run. The same change in two repos of a team (two teams) is proposed again on the team (org) layer. New proposals are
opened as one pull request per layer and wait there for the eval gate (#192, `awaiting-eval`, below); `GET /api/review-learn/proposals`
lists them. Like change requests, learn proposals need `Review:Layers` configured.

| Setting (`Review:Learn:`) | Default | Meaning |
|---|---|---|
| `IntervalMinutes` | `60` | How often the scheduled pass runs; 0 only on request (GitHub #204: was 0) |
| `Chain` | `completions-deep` | The completion chain the learn agent uses |
| `LookbackDays` | `90` | Signals older than this are not read |
| `MinDismissals` | `2` | Dismissals on one check, path and repo before a change is proposed |
| `PromoteRepos` / `PromoteTeams` | `2` / `2` | Repos of a team (teams) with the same change before it is proposed one layer up |
| `MaxGroups` | `20` | Signal groups sent to the model per pass |
| `OpenPullRequests` | `true` | Open one pull request per layer for the new proposals |
| `TargetLayer` | `narrowest` | GitHub #204: `team` or `org` writes every proposal into that layer's bundle (a config repo), its scope in the file |
| `TargetBundle` | none | GitHub #204: `{ Layer, Repo, Path, Branch }`: the named bundle proposals go to (the one runs read for `Layer`) and the branch their pull requests target |
| `RepoTargets` | `[]` | GitHub #204: `{ Repos, TargetLayer, TargetBundle, EvalEnabled, AutoMerge, BeforePullRequest, OpenPullRequests }` per repo (`owner/name`, `owner/*`, `*`; most specific wins); an entry with only switches leaves the target alone |
| `Eval:Enabled` | `true` | GitHub #192: the A/B eval gate (below); off, proposals stay `awaiting-eval`. GitHub #204: on by default; skipped (as if off) without `Review:EvalSuitesPath` |
| `Eval:CaseSuite` / `Eval:GoldenSuite` | `learn` / `golden` | Suite folders under `Review:EvalSuitesPath`: the learn cases, and the golden set every A/B replays |
| `Eval:ReplyIntentSuite` | `reply-intent` | GitHub #387: the suite folder where the learn pass writes a `replyIntent` case for each reply whose reading a person corrected; empty writes none |
| `Eval:MaxProposalUsd` / `Eval:MaxDailyUsd` | `5` / `25` | Cost caps; an A/B estimated above either is refused and the proposal gated |
| `Eval:CaseRunUsd` | `0.5` | The estimate for a case run with no earlier cost |
| `Eval:MinConfidence` | `0.7` | A signal read below this (or by a regex) gates the proposal whatever the A/B says |
| `Eval:AutoMerge` / `Eval:MergeMethod` | `true` / `squash` | Merge a passing proposal's pull request without a person (GitHub #204, owner steer 2026-12-08: on by default; never for a proposal that touches a locked or `requiresHuman` check) |
| `Eval:BeforePullRequest` | `true` | GitHub #204: A/B test proposals in place first; open the pull request only after a passing A/B or a person's approval |

#### The A/B eval gate (GitHub #192)

With `Review:Learn:Eval:Enabled` and `Review:EvalSuitesPath` set, each learn pass writes an eval case per PR from the signals it reads
(a wrong direction: a must-find naming the expected `direction` plus a `mustNotSuggest` on the rejected suggestion), and each proposal
in an open pull request is A/B tested (`POST /api/review-learn/proposals/{id}/eval`, or the scheduled pass): the golden set plus its
cases, without and with the patch (a named variant `learn-<id8>` whose runs read the patch in its layer). The table is posted on the
pull request; when nothing regresses and the new case passes, the pull request is merged without a person, otherwise the proposal
waits at a **Learn proposal** gate that a review policy administrator approves (merge) or closes (reject).

#### Defaults and how to turn it off (GitHub #204)

The learn loop is self-learning by default (owner steer 2026-12-08: "I want the system to be self learning by default, without human
intervention, just want the PR / commit reasoning to have enough info in it to justify in future"). With nothing set:

- **Scheduled pass** every 60 minutes (`Review:Learn:IntervalMinutes`; `0` turns it off).
- **A/B gate on, before the pull request** (`Review:Learn:Eval:Enabled`, `Eval:BeforePullRequest`): a new proposal is A/B tested in
  place; its pull request opens only after a passing A/B (or a person's approval at its gate), carrying the A/B table.
- **Auto-merge when the A/B shows no regression** (`Review:Learn:Eval:AutoMerge`): no existing must-find, must-not-post,
  must-not-suggest or direction regressed, the proposal's new cases pass, and every signal was read at `Eval:MinConfidence` or more.
  The merge is rule `learn-ab-pass`, made by `antiphon:learn-ab`.
- **Still a person** for a proposal that touches a locked or `requiresHuman` check, directly or indirectly (`autoMergeBlock`); a
  regression or a low classifier confidence (a **Learn proposal** gate with the diff); an A/B over `Eval:MaxProposalUsd` or the day's
  `Eval:MaxDailyUsd` (refused and gated); and a proposal whose auto-merge is switched off.

**Missing prerequisites skip, never fail.** The scheduled pass runs only when what it needs is there: `Review:Layers` configured; with the
A/B gate on, `Review:EvalSuitesPath` and its golden suite folder (`<path>/<Eval:GoldenSuite>`); with pull requests on, a configured
code host that can open them. Otherwise the server logs once, at startup, which prerequisite is missing (again only when that changes)
and skips the pass. On request a pass still runs: without `Review:EvalSuitesPath` the A/B gate is skipped as if off (pull requests open
at once and wait for a person), and a missing golden folder replays only the proposal's own cases.

**Every switch is overridable per instance, layer and repo.** The narrowest setting wins, and the setting key that decided each switch
is named in the pull request and merge commit:

| Where | Keys |
|---|---|
| Instance | `Review:Learn:Eval:Enabled`, `Eval:AutoMerge`, `Eval:BeforePullRequest`, `Review:Learn:OpenPullRequests`, `IntervalMinutes` |
| Layer (the layer a proposal is written on: the org's entry, then the team's for a team or repo layer) | `Review:Layers:Org` / `Teams:<team>`: `LearnEval`, `LearnAutoMerge`, `LearnBeforePullRequest`, `LearnOpenPullRequests` |
| Repo (the proposal's signals' repo; broadest entry first, most specific last) | `Review:Learn:RepoTargets:<n>`: `Repos` plus `EvalEnabled`, `AutoMerge`, `BeforePullRequest`, `OpenPullRequests` |

```jsonc
"Review": {
  "Learn": {
    "IntervalMinutes": 0,                                     // no scheduled pass
    "Eval": { "AutoMerge": false },                           // a person merges every passing proposal
    "RepoTargets": [ { "Repos": [ "acme/payments" ], "EvalEnabled": false, "OpenPullRequests": false } ]
  },
  "Layers": { "Teams": { "platform": { "Repo": "acme/review-config", "Path": "teams/platform", "Ref": "main", "LearnAutoMerge": false } } }
}
```

**Justification in the pull request and the merge commit.** Both start with a summary line (the change, the layer, the signals and
repos, the A/B result and, in the commit title, the decision), then per proposal: the kind and rationale, the layer and scope it is
written to, how it is merged (rule `learn-ab-pass` and the switch that allowed it, or why a person decides), the evidence threads with
the quoted replies, the classifier's answers (outcome, confidence, model, chain), the proposing model and prompt version, the cost (the
proposal, the A/B estimate and spend, and the caps), the patch, and the A/B table (baseline against candidate per variant, and per case
what regressed or improved). The merge commit (GitHub `commit_title` / `commit_message`, through `ICodeHost.MergeAsync` with a
`CodeHostMergeCommit`, as the layer re-merge of GitHub #68) adds the decision: the auto-merge rule, or the person who approved the gate
and why a person was needed. The decision is also kept in the proposal's provenance (`merge`).

**Setting it up on a shared instance** (without pull requests in product repositories):

1. **Layers.** Configure the bundle the proposals go to: a dedicated config repository read as the org or team layer, for example
   `Review:Layers:Org = { Repo: acme/review-config, Path: org, Ref: main }` (or `Teams:default` with `Path: teams/{team}`).
2. **Target.** `Review:Learn:TargetLayer: org` (or `team`), or `Review:Learn:TargetBundle = { Layer: org, Repo: acme/review-config,
   Path: org, Branch: main }` to also name the branch pull requests target. The bundle must be the one runs read for that layer, or the
   proposal fails naming both. A proposal from one repo's replies is written there with `scope: { repos: [acme/widgets], paths: [...] }`
   in its front matter, so only runs of that repo read it; a severity change (one `checks.patch.yaml` per layer) cannot be scoped and
   fails, naming why. `RepoTargets` keeps some repos on their own `.antiphon/review` (`TargetLayer: narrowest`).
3. **Merging without a person.** On by default (`Review:Learn:Eval:AutoMerge`, owner steer 2026-12-08, which reverses this issue's
   first "off by default"). Set it to `false` (or `LearnAutoMerge: false` on a layer, `AutoMerge: false` on a repo entry) to have a
   passing proposal wait at a **Learn proposal** gate, where only an approval merges it. Even with it on, a proposal that touches a
   locked or `requiresHuman` check, directly or indirectly (a reviewer-brief change while such a check exists, or a merge that changes
   how one reads), is never merged without a person (`autoMergeBlock`).
4. **A/B before any pull request.** On by default (`Review:Learn:Eval:Enabled` with `Review:Learn:Eval:BeforePullRequest`): new
   proposals stay `proposed`, the A/B evaluates the candidate layer in place (an eval variant with the proposal's file), the table is
   kept on the proposal (`GET /api/review-learn/proposals/{id}`, `evalTable`), and the pull request is opened on the config repository
   only after a passing A/B or a person's approval. `Review:Learn:OpenPullRequests: false` never opens one: the A/B still runs in place
   and the result stays in Antiphon.
5. **Eval suites.** `Review:EvalSuitesPath` points at a folder the server can write: the learn cases go to
   `<path>/<Eval:CaseSuite>` (default `learn`), one per PR, and every A/B replays the golden set in `<path>/<Eval:GoldenSuite>` (default
   `golden`). The golden set is yours: import finished runs as cases (`POST /api/review-evals/imports`, GitHub #94) or write them by
   hand. The scheduled pass waits for the golden folder (without it an A/B cannot show that nothing regressed); on request a missing
   golden folder replays only the proposal's own cases. Keep `Eval:MaxProposalUsd` and `Eval:MaxDailyUsd` low while trying it.
6. **Credentials.** The code-host token (the GitHub App installation or PAT the host uses for the config repository) needs write access
   to the target bundle's repository (contents and pull requests) to open proposal pull requests, and merge rights there (auto-merge is
   on by default). It needs no write access to product repositories: with a target bundle nothing is written to them.
7. **Old replies.** `POST /api/review-learn/backfill { repo?, since? }` (a review policy administrator) classifies replies recorded
   before GitHub #190 that have no learn signal yet, at most 200 per call (call again while `remaining` is above 0); it is idempotent.
   Then run a pass (`POST /api/review-learn/runs`) or wait for the scheduled one.

#### Guards for every kind and layer (GitHub #179)

A layer holds the layers below it to a floor with `guards:` in its `layer.yaml` (the instance with `Review:Layers:Guards`,
`Review:Layers:LockAnchors` and `Review:Policy:Guards`). A guard binds every layer after the one that set it (org, then team,
facets, the repo's `.antiphon/review` and a run's own overrides, eval variants included); a lower layer can add guards
(tighten) but never drops a parent's, and of two minimum tiers the higher holds. With no guard configured every run is
configured as before (only the brief's `task` and `answer-format` stay locked).

```yaml
guards:
  lockChecks: [ "SEC-*" ]               # not disabled, replaced by id, lowered in severity or status, retriggered; sections append-only
  requiresHumanRaiseOnly: [ "*" ]        # requiresHuman may go to true, never back to false (a locked check is raise-only too)
  lockNodes: [ verify, human-approve, merge-gate ]   # an overlay may not remove, skip, replace, override, set or cut edges of them
  minModelTier: { categories: { security: deep }, checks: { "PAY-*": standard }, paths: { "security/**": deep } }
  lockAnchors: [ do-not-flag, "reviewer-brief#severity-rubric" ]
  policy: [ { path: approval.blockMinConfidence, max: 0.8 }, { path: humanRequiredCategories, raiseOnly: true } ]
```

`minModelTier: { security: deep }` reads as categories; `paths` are check folder globs, as `Review:Reviewers:Paths`. Tiers
rank as `Review:Agents:Tiers` lists them (least capable first); a chain named `...-<tier>` ranks as that tier, a CLI profile
as the top tier, any other chain lowest. Policy guard bounds are measured from the policy as the guarding layer left it.

**What a violation does.** It refuses that one change, never the whole layer: the run uses the guarded value and the layer's
other changes, and records a guard decision naming the guard, the layer that set it and the layer that tried:

| Kind | Refused | The run |
|---|---|---|
| Checks | a patch disabling a locked check, lowering its severity, setting it to a non-active status or changing its triggers; turning `requiresHuman` off; a lower layer's check (bundle `checks/` or the repo's `.antiphon/review/checks/`) replacing a locked id; a run's (eval variant's) `checkIds` leaving a locked check out | keeps the check as the layers above set it (a left-out locked check is reviewed anyway) |
| Workflow | an overlay's `remove`, `skip`, `replace`, `override` or `set` of a locked node, or a `removeEdges` into or out of one | keeps the node (the rest of the overlay applies); a repository's saved revision that drops a locked node is not used (the run takes the effective default with the layers) |
| Models | a route (a `models.yaml` row, a run's routes, front matter or the severity rule) below the minimum tier | runs the check on the minimum tier (outcome `raised`) |
| Prompts | `@replace`/`@remove` of a locked anchor, or of any section of a locked check | keeps the section; the patch's appends and other operations apply |
| Policy | a value outside a guard (locked, min, max, raise-only, lower-only) | uses the value as it was before the layer; the layer's other values apply |

The decisions are on the run's stamp (`configBundles.guards`; a run with no bundle gets a stamp that carries only them), in
the step summaries (`Guards: ...` on intake, select, group and packs) and warnings, on the policy stamp (`guards`), and in
the effective configuration view: a **Guards** section lists every guard with the layer that set it and every decision with
the layer that tried, check and node rows carry a `guarded` badge, and a raised model row says what it replaced.

**API writes are refused with 400** naming the guard and the layer that set it: a stored team or graph policy layer
(`PUT /api/review-policy/layers/...`, checked against the instance guards and the org bundle's policy and guards),
`policyOverrides` on a run or an eval, a run started on a named workflow revision that drops a locked node
(`review_guard_rejected`), a repository or next-round workflow save that drops one (`review_guard_rejected`), and an eval
variant whose category route is below the instance's minimum tier.

**Pull requests that change review configuration.** A pull request's own run reads its `.antiphon/review` at the base SHA,
so it cannot weaken its own review. When it changes `.antiphon/review/**` (or a configured org, team or facet bundle folder
in the bundle repo), intake also checks the head against the guards of the layers above it and flags each change a guard
would refuse once merged (outcome `flagged`, layer `repo@<head> (this pull request)`), and a guard the head's `layer.yaml`
drops. With layers or guards configured, the catalogue also carries the built-in layer review checks (`LAYER-0001` policy
and guard changes, `LAYER-0002` prompt changes, `LAYER-0003` disabled checks, skipped gates and weaker model routes,
category `review-config`), candidates only when a pull request changes a bundle file.

On a later push the reviewer's diff is the change since the last reviewed push, so on its own it would let a review-config check
call a change between two pushes of the same pull request a loosening (GitHub #268). The packs of groups that run a
review-config check therefore also get **Review configuration against the base**: each review configuration file the pull
request changes, diffed against the base, labelled as the change against the configuration in effect (the base branch's; a
value that existed only on an earlier push never took effect). `LAYER-0001` names the base value as the old value. The packs node
summary lists the files and groups. Findings the author deferred are listed in every pack under **Deferred findings**, and
collate drops a candidate that repeats one (the same anchor, or a similar title within the cross-check window, any check):
`duplicate of deferred finding F3 (the author deferred it)`.

### Review prompt templates (GitHub #102)

Set `Review:Decisions:StateTemplates:<name>` on the instance or commit
`.antiphon/review/prompts/<name>.tpl` to the repository's base branch. The file at the
iteration's recorded base revision takes precedence. The supported names are `categorise`,
`select`, `packs`, `verify`, and `publish`. With neither override, the existing builder
supplies the content.

- `categorise` and `select` replace the decision state. Decision questions and check triggers
  keep their existing configuration.
- `packs` replaces the shared context prefix. Shipped changes, the dependency graph, analyzer
  findings, group checks, and reviewer instructions are still appended. The default prefix's file
  inclusion ledger applies only when the default prefix is used.
- `verify` replaces the evidence context supplied alongside the candidate findings. The
  findings and ABF response contract are still supplied by the verifier.
- `publish` overrides the workflow's `summaryTemplate`. It uses the same Markdown slots and
  requires a visible `{{findings}}` or `{{defaultBody}}` section. Invalid or oversized summaries
  use the bounded default.

Set `Review:ContextSelection:Verify:Mode` to `Units` to rank structural context at the
reviewed head for each finding when using the default verify builder. `Diff` is the
default. `Review:ContextSelection:Verify:Scorers` is an empty list by default. Empty
means the heuristic and no decision call, on verify and on `units.ranked`. A list with
no decision-model entry does the same. Set a decision-model entry, chain
`context-relevance` unless you name another, to ask that chain. Unit mode keeps each
finding's hunk and uses a diff window when it cannot select an anchor or rank the context.

YAML and JSON contribute mapping keys and list items. Large collections are split into
their children before remaining oversized units are sliced at
`Review:ContextSelection:Splitters:MaxUnitTokens` (1,500 by default, estimated at four
characters per token). Kubernetes documents with `apiVersion`, `kind`, and `metadata.name`
use `Kind/name` as the unit name or as the prefix for nested units. Files the structured
parser rejects use paragraph units.

SQL files contribute semicolon-delimited statements, including the final statement
when it has no terminator. Semicolons inside comments, quoted values and identifiers,
and PostgreSQL dollar-quoted bodies stay inside their statement. Unterminated quotes
and block comments fall back to paragraphs.

Set `Review:ContextSelection:Splitters:TreeSitterEnabled` to `true` to enable
the bundled Tree-sitter grammars for Python, C, and C++. The backend is off by
default and applies to both verify units and structural template calls. Python
structural units are this tree-sitter grammar when the flag is true, and paragraphs
when it is false. There is no Python `ast` splitter and no per-language splitter
setting. It keeps
Python decorators and C++ template prefixes with their declarations. Class and
struct headers are separate from their members, and functions and methods retain
their bodies. Top-level code such as macro definitions is available as statement
units. `.h` files use the C++ grammar. Unavailable parsers, files with syntax
errors, and files over 1,000,000 characters use paragraph units. TypeScript and JavaScript
also use paragraph units.

The `ChangedAndRelated` verify pool adds paths declared by the finding's checks
at the pinned base and discovers links from the finding's file at the pinned head.
For check-based lookups, discovery starts from changed files that match the check's
path, language or symbol triggers, or from changed files for checks without those triggers.
Declared paths also seed discovery. Case-sensitive `*` and `**` patterns expand in
ordinal path order. Literal declarations work when the host cannot list files.

Discovery uses C# using directives and namespaces, Python imports and C/C++ includes
(including paths relative to the including file),
with lexical fallback when parsing is unavailable. It also matches test/source names
across directories such as `src`, `test`, `tests` and `*.Tests`, and looks for shared
references to declared symbols. Results cap at 100 paths, with declarations first.
Each lookup examines up to 24 seed paths, an 8,000-path source catalog, and up to
64 nearby checkout candidates plus 24 import or test-pair matches for symbol scanning.
The review walk caches discoveries and up to 192 parsed head files per iteration.
Ranking and discovery skip binary files and files over 256,000 characters.

Reviewer packs default to `Review:ContextSelection:Packs:Mode: Diff`. For the
per-check experiment, set the mode to `UnitsPerCheck` and optionally set
`Review:ContextSelection:Packs:BudgetTokens` (4,000 by default). Each selected check
gets its own reviewer and an evidence section with ranked head units, related files
and a scoped diff excerpt. Up to three quarters of the evidence budget goes to units.
PR metadata, reviewer instructions, shipped ranges and analyzer output still accompany
each pack. The experimental mode builds the evidence directly and replaces the
`packs` template for that run. It records the mode and ranked unit metadata in the
BuildPacks output. Run the same eval suite under each setting and compare the cases'
`packMode`, recall, noise and cost, using the same model-cache policy for both runs.

The first four templates use plain text with named placeholders and a fixed list of
literal-argument calls.

```text
Assess the change using the following inputs.
Title: {{ pr.title }}
Changed files: {{ files.changed() }}
Patch for the current review scope: {{ diff.scope() }}
```

- PR and run metadata: `pr.title`, `pr.description`, `pr.author`, `pr.base`, `pr.head`,
  `pr.draft`, `run.round`, `run.iteration`, `run.categories`, and `run.steer`.
- Current review scope: `files.changed()`, `diff.scope()`, `diff.summary()` (per-file counts),
  `diff.stat()` (aggregate counts), and `diff.renames()`. `pr.size` gives aggregate counts
  for the whole pinned change. Use `diff.base()` for the patch across the iteration's
  pinned base and head. `diff.since_last_review()` uses patch-ID matching after a
  rewrite when the host can still read both histories within the comparison limit.
  Otherwise it uses the review delta and includes the whole-change fallback explanation
  when applicable. `diff.since("sha")` compares the full hexadecimal commit SHA to the
  pinned head using the host's three-dot comparison.
- `pr.commits()` supplies SHA and message pairs from the pinned comparison.
  `diff.commit("sha")` supplies the patch against the first parent of a commit in that
  comparison. `diff.commits()` supplies patches for its first ten commits in host order.
  A root commit has no first-parent patch.
- Files at the recorded base revision: `repo.readme()`, `repo.agents_md()`,
  `repo.claude_md()`, `repo.contributing()`, and `repo.review_guide()` (`PR_REVIEW.md`).
  `repo.codeowners()` checks `.github/CODEOWNERS`, `CODEOWNERS`, then `docs/CODEOWNERS`.
- Files by repository-relative path: `file.base("src/Lease.cs")` and
  `file.head("src/Lease.cs")` read from the pinned revisions. Use
  `file.around("src/Lease.cs", 42, 3)` for head lines around one-based line 42.
  `files.matching("src/**/*.cs")` lists up to 100 matching paths at the pinned head,
  in ordinal order with case-sensitive glob matching. Arguments use JSON literals.
  The context radius ranges from 0 to 100.
- Structural context at the pinned head: `file.units("src/Lease.cs")` lists up to
  100 units with names, line ranges, IDs and estimated tokens.
  `file.unit("src/Lease.cs", "Lease.Release")` reads the content of units with that
  exact name, including parts of oversized units, subject to the template budget.
  `files.related("lease")` lists declared and discovered related paths for the named check.
  `units.ranked("lease", 4000, {"top":12,"path":"src/**/*.cs","kind":"member","tests":false,"pool":"changed+related"})`
  returns scored whole units with content from the current scope at the pinned head.
  Use a candidate ID such as `"C1"` after collate to rank for a finding and prioritize
  its anchor. The optional token budget is 32–5,000 (default 4,000). The optional
  object accepts `top` (1–100, default 100), a case-sensitive `path` glob, a splitter
  `kind`, a `tests` boolean, and `pool` (`changed+related` by default, or `changed-files`).
  Ranking considers matching identifiers and check triggers, changed head lines,
  change size, additions paired with deletions as a churn signal, related links, and
  file type, favoring production code. Equal ranks use ordinal path and source order.
  The token budget includes JSON quoting, and the template's per-input cap can lower it.
  A collated finding asks `Review:ContextSelection:Verify:Scorers` through the verify
  scorer when that list contains a decision-model entry, and records `decision-model:`
  plus the entry's chain once a unit is scored. A check id with no collated finding
  stays on the template heuristic and does not ask the chain. An empty list, a
  heuristic entry, or a chain that scores nothing keeps `template-heuristic`, and an
  abandoned chain records why on the finding context.
- Review threads: `pr.threads.resolved()` and `pr.threads.unresolved()` include the
  location, author and comment text returned by the code host. `pr.threads.by("author")`
  selects threads opened by the PR opener. Use `"antiphon"` for the host's posting
  account, `"others"` for everyone else, or a literal login. The account-based
  Antiphon and others filters are unavailable when the host cannot identify its posting login.
- Review evidence: `run.findings.open()`, `run.findings.fixed()` and
  `run.findings.disputed()` list findings in the corresponding recorded status.
  `run.findings.dropped()` reads the current iteration's recorded collate and verify drops.
  `checks.candidates()` and `checks.selected()` use the latest recorded selection
  output in the current iteration and are unavailable before that output exists.
  `owners()` lists the recorded owner users and teams. Use `blast_radius.reach`,
  `blast_radius.external_contract`, `blast_radius.data`, `blast_radius.rollback_at_release`,
  `blast_radius.reversal_after_months`, and `blast_radius.exposure` for recorded scores.

Referenced inputs are resolved once per render. Diffs, commit listings, head paths, PR
metadata, threads, posting identity and bounded file reads also use the walk's caches.
Text inputs are labeled and JSON-quoted. For these
inputs, set `Review:Decisions:StateTemplateTokenBudgets:<input>` to lower the default cap.

A render has `Review:Decisions:StateTemplateRenderDeadlineSeconds` (default 10) to finish. Past it, the render is retried with
double the deadline, up to `StateTemplateRenderAttempts` (default 2) attempts in all, before the step fails with "exceeded its
render deadline" (GitHub #355).

Diff calls accept a final JSON options object. For example,
`{{ diff.base({"context":1,"hunks_only":true,"exclude":["**/*.lock"],"order":"risk","max_tokens":2000}) }}`
shows a filtered excerpt of the pinned provider patch. Use `files` and `exclude` for exact-case
repository globs, `renames:false` to omit renamed sections, and `ignore_whitespace:true` to
omit adjacent whitespace-only replacements. Context can only be reduced to the requested
radius from the context supplied by the provider. Hunk coordinates still describe the original
patch. Risk ordering uses the review diff window's production, test and generated file ranks.
`files.related("src/Lease.cs")` looks for nearby files, source/test pairs, imports and matching
symbol definitions or references at the pinned head. Existing check IDs still select the
check's configured related paths and discovered context.

Optional host inputs include `repo.languages()`, `repo.default_branch()`, `pr.labels`,
`pr.linked_issues()`, `pr.checks()`, `pr.reviews()`, `pr.files_viewed` and
`pr.comments.since("full-commit-sha")`. The comment cutoff is the commit's committer timestamp.
These provider reads are bounded to the first page and missing host evidence renders as
unavailable. `run.previous()` reads earlier categorisation and outcomes for the same review
subject. `repo.history.findings("src/Lease.cs")` returns up to 50 earlier findings and their
last recorded disposition for that path in the same provider repository. Dry runs are excluded.

Policy evidence includes `policy.select_threshold`, `policy.verify_drop_below`,
`policy.human_required_categories` and `policy.human_gate_after_bot_only_rounds`. The
`bump.detected()` and `bump.source_range()` inputs use the shipped-source policy and
its existing bounded code-host resolution.

Use `Review:Decisions:StateTemplateTruncationPriority` to list exact placeholder names in
removal order when the overall render limit is reached. The renderer preserves literal template
text and keeps the 256,000-character hard ceiling. Templates with no applicable priority
entries still fail when they exceed that ceiling.

Instance-wide reviewers can submit proposed text for an existing run to
`POST /api/review-runs/{id}/template-preview` with `template`, `text`, and an optional
`iteration`. The preview supports categorise, select, packs, verify and publish with read-only
evidence. Publish uses the pinned workflow's summary renderer and the selected
iteration's stored Publish placements. Before Publish has run, the findings
section is empty. The preview returns rendered text and section character counts
without posting a review or recording a render artifact.
When review artifact storage is enabled and PR text retention is permitted,
`GET /api/review-runs/{id}/executions/{executionId}/template-render` shows the recorded override
render, its SHA-256, section character counts and the inputs shortened by the renderer. This
endpoint requires instance-wide review access and follows artifact retention.

The first template read pins all five template overrides and their render budget settings in
the run. Later rounds and executor restarts use that snapshot.

To qualify a proposed override, submit a normal eval run with `template` and `templateText` in
the request. Every case receives the candidate in its dry-run snapshot. Once all cases pass and
at least one successful node has rendered that candidate, configure
`Review:Decisions:StateTemplateActivationEvals:<name>` with the eval ID to require that proof
for the named template. The gate verifies the candidate text's SHA-256 before a live run pins
it. Without an eval ID for a template name, the existing direct configuration path remains available.

For literal-argument calls, use the function name without parentheses or arguments as the
budget key, for example `file.around`. The estimate
uses four rendered characters per token and includes JSON escaping and the truncation marker.
Text retains its beginning and diff windows retain the existing file priority. Invalid or
oversized model templates fail the node under its existing failure policy. A successful
override records its source, SHA-256 and input sizes in the node summary.

### Importing an external review prompt or skill (GitHub #70)

A team often has review guidance already: a prompt, a coding-agent skill, or a checklist. Antiphon
does not run that text as it is. Turn it into check files. Each item a reviewer should look for
becomes one check, and the rules that apply to all of them become the reviewer instructions layer.

1. **Split it.** Read the source and sort each item into one of three kinds:
   - **One defect class** (for example "user input reaches SQL unescaped"): one check.
   - **A rule for every check** (for example "do not flag missing XML docs", "write in plain English",
     "say where, the impact, then the fix"): the reviewer instructions layer, so the instance file
     `Review:ReviewerInstructionsPath` or the repo's `.antiphon/review/prompts/reviewer.md` (GitHub #72).
     Do not copy it into every check.
   - **Process** (how to run `git`, which files to open, how to post comments): drop it. Antiphon
     builds the pack, anchors the findings and posts them itself.
2. **Write each check.** Use the format in this section:
   - `id`: a stable prefix for the source, such as `EXT-0001`. Ids never move between checks.
   - `title`: the defect, said as a problem.
   - `severity`: map the source's wording. Must fix, or security: `blocker` or `major`. Should fix:
     `minor`. Style or nice to have: `nit`. When unsure, go one level lower. The posting bar and
     `Review:Policy:Approval` decide what blocks, not the source's tone.
   - `# @model: Selector`: one yes/no question about the change. It decides whether the check is
     reviewed at all, so make it about the change, not the defect.
   - `# @model: Prompt`: what to look for, and what not to report. Put the source's "do not flag"
     items for this check here.
   - `# @model: Examples`: one short bad example and one good one, if the source has them.
   - `# @humans: Why this check exists`: one or two lines for the author who sees the finding.
3. **Set triggers that can match.** `tags` match only the categories the categorise step emits. Those
   are the change kind (`feature`, `bugfix`, `refactor`, `test`, `docs`, `infra`, `dependency`) plus
   `external-contract` and `persistent-data`. A tag such as `auth` or `security` never matches. Prefer
   `globs` (paths), `languages` and `symbols` (text in the diff). Language names come from file
   extensions: `csharp`, `typescript`, `javascript`, `python`, `go`, `java`, `kotlin`, `rust`, `ruby`,
   `sql`, `powershell`, `shell`, `yaml`, `markdown`. Any one trigger that matches makes the check a
   candidate, and then the selector question decides. With no triggers, the selector
   question alone decides.
4. **Record where it came from.** Add an `# @maintainers: Source` section with the source repo, path
   and commit SHA (or URL and date), and whether you changed the wording. When the source is in a
   repo the code host can read, also pin it as a `Review:Sources` entry with `mode: watch`, a `sha`
   and a `ref`, and list the check ids and instruction files you made from it under `outputs`
   (GitHub #119). Each of those checks then shows the source and pin, and an upstream move flags
   them and opens the conversion gate (see "The conversion gate" above). The rules for every check
   can go to the instance-wide file, to an instance per-repo entry (`Review:RepoReviewerInstructions`)
   or to the repo's own file. See "Reviewer instructions: layers and precedence".
5. **Start in shadow.** Give new checks `status: shadow`. Run a few PRs, or a regression eval suite
   (see "Regression evals" below), then set `status: active`. A shadow check runs on every PR it
   applies to but never posts (see "Shadow checks" below); to try one on a single PR, start a dry run
   with `"enableChecks": ["<id>"]`.
6. **Mind the seeds.** The seven built-in seed checks stay on as a base layer while
   `Review:IncludeSeeds` is true (the default). If you set it to `false`, the seeds run **only** when
   there are no instance and no repo checks, so your first imported check turns them all off. Import
   the source's general correctness and tests items, or keep the seeds on.

Put instance checks under `Review:InstanceChecksPath/<category>/<id>.md`, or a repo's under
`.antiphon/review/checks/`. A run's select step summary then shows each check with its layer.

#### Shadow checks (GitHub #210)

A check with `status: shadow` runs on live traffic without anyone seeing it on the PR. Learned
checks (`checks/learn/<id>.md`) start in shadow, so the learn loop measures them by default.

- **Selection.** A shadow check is a candidate like an active one (the same round bar and
  triggers), but its `applies` questions go in a call of their own, so the real selection request
  and its answers do not change. The select summary lists shadow checks on a `Shadow:` line. They
  are never in the run's selected checks, so they never make a PR need a person
  (`requiresHuman`), never appear in the approval rationale and never affect the real packs.
- **Grouping and cost.** Shadow checks are grouped among themselves by the same rules (routes,
  bypass categories, `GroupTokenBudget`, `RoutedGrouping`, per-check packs), never mixed into a
  real group, and each group is keyed `shadow-<group>`. A run whose PR one or more shadow checks
  apply to therefore costs one extra `applies` call and usually one extra reviewer call per
  shadow model tier. There is no verifier call: shadow findings are not verified. A run that
  selects no shadow check costs nothing extra. A failed shadow reviewer is a warning, never a
  failed review.
- **Results.** Collate keeps the shadow reviewers' findings and check rows apart (`shadow` and
  `shadowChecks` on the collate output, which is the trace). They are never findings of the run.
  They are not posted, verified, carried forward, counted by `Approval`, the facts block or any
  gate, and their `outstanding` rows never confirm a fix. The run page shows them in a "Shadow
  checks" panel under the findings, and `GET /api/review-runs/{id}` returns them as
  `shadowFindings` and `shadowChecks`. Reviewer spans in the trace carry `antiphon.review.shadow`.
- **Switch.** `Review:Policy:ShadowChecks` (default `true`) turns this off for the instance, a
  repo (`Repos`) or any policy layer (`shadowChecks: false`).
- **One PR.** `POST /api/review-runs` with `"dryRun": true, "enableChecks": ["<id>"]` makes the
  named checks `active` for that dry run only, whatever their status, without editing any layer.
  This replaces the facet workaround (`checks.patch.yaml` `change: { <id>: { status: active } }`).
  The checks are reviewed with the real review and their findings are the run's own.

**Worked example.** This is an illustrative review skill of the kind teams publish for coding agents.
It is not a specific project's text:

```text
When reviewing a pull request:
- Run `gh pr diff` and read every changed file.
- Flag any SQL built by string concatenation. This is critical.
- Flag new public methods without unit tests.
- Do not comment on formatting; the linter handles it.
- Keep comments short: what is wrong, why it matters, how to fix it.
```

It converts to:

- `gh pr diff` and "read every changed file": process. Drop it.
- "Do not comment on formatting" and "keep comments short": reviewer instructions layer.
- SQL concatenation: one check, `blocker`.
- Untested public methods: one check, `minor`.

```markdown
---
id: EXT-0001
title: SQL is built by string concatenation
severity: blocker
status: shadow
flags: [security]
triggers: { languages: [csharp, typescript, python], symbols: ["SELECT ", "INSERT ", "UPDATE ", "DELETE "] }
---
# @model: Selector
Does this change build or modify a SQL statement?
# @model: Prompt
Look for SQL text joined with values that come from parameters, requests or other variables,
instead of a parameterised command or an ORM query. Report the line that joins the value. Do not
report constant SQL or identifiers chosen from a fixed list.
# @model: Examples
Bad: `cmd.CommandText = "SELECT * FROM users WHERE id = " + id;`
Good: `cmd.CommandText = "SELECT * FROM users WHERE id = @id"; cmd.Parameters.AddWithValue("@id", id);`
# @humans: Why this check exists
Concatenated SQL is the usual source of injection.
# @maintainers: Source
Imported from an example agent review skill (illustrative, GitHub #70); wording changed.
```

```markdown
---
id: EXT-0002
title: A new public method has no unit test
severity: minor
status: shadow
triggers: { tags: [feature, bugfix] }
---
# @model: Selector
Does this change add a public method or function?
# @model: Prompt
For each new public method in the diff, look for a test in the change that calls it. Report the
method's declaration line when no test covers it. Do not report private helpers, generated code,
or methods whose only caller is a test.
# @humans: Why this check exists
Untested public behaviour is where regressions return.
# @maintainers: Source
Imported from an example agent review skill (illustrative, GitHub #70).
```

And the reviewer instructions file:

```markdown
Do not comment on formatting or whitespace; the linter handles it.
Keep each finding short: what is wrong, why it matters, how to fix it.
```

The agent skill `.claude/skills/antiphon-review-checks` walks an agent through these steps.


### Model call artifacts (GitHub #110)

The default `Review:Artifacts:Store` is `File`. Set `Review:Artifacts:Path` to a directory writable
by the server, on local disk or a mounted share, to enable file capture.
The reviewer stores its submitted prompt, CLI stdout and stderr, extracted answer, and call
metadata by attempt. Open **Show raw input and output** on the reviewer execution to read them.
The scoped API lists the same parts at
`GET /api/review-runs/{id}/nodes/{executionId}/artifacts`.
Select **Download artifacts** in the run header to save the run as a ZIP. Each download opens a
picker: choose any of inputs, outputs, transcripts, the OTLP trace, and decisions and logic. The
browser remembers the choice. The same picker is on:

- each workflow section, collapsed or expanded, for every execution of its steps;
- the workflow toolbar (**Download it3**), for the iteration shown;
- a step's window, for that step: one agent when all its executions share an item, else the fan-out group;
- each execution under **Raw input and output**;
- each iteration card and the selected bar on the **Timeline** tab;
- the transcript page, for that execution.

The same download is available at `GET /api/review-runs/{id}/artifacts.zip`, with `execution`,
`node`, `iteration`, `item` and `include` selecting what goes in. Each execution has a folder
`it{iteration}/{step}[/{item}]` with the raw parts by attempt, the stored output and summary,
its trace, and with decisions the execution record and the step's definition and routes.
`manifest.json` lists every folder and the parts the retention policy did not keep. Kafka node
events for agent, decision, completion and prompt steps include the relative `artifactsUrl` for
the scoped listing. The listing reports which parts are available at the time of the request.
Completed and failed node events also include `transcripts` when the artifact store lists
retained transcript attempts at publish time. Each entry supplies an `attempt` and a relative
`url` for the same scoped API. Replay checks current availability, so expired transcripts can
disappear from replayed events. An unavailable store leaves the listing link usable when the
store recovers and lets Kafka publication continue.

While a workflow node runs, its decision and completion chains retain each submitted HTTP body
or CLI prompt, the HTTP response body or CLI streams when available, and the parsed result or
error. Delegated completion calls retain the submitted brief and the returned report. Calls are
numbered within the execution, including fallback and rate-limit retries. Cache hits have no
provider exchange to retain. Request headers are excluded, and configured HTTP credentials
are removed if echoed in a payload. The node panel uses the same artifact reader as the ZIP.

With artifact capture enabled, one-shot reviewer, decision, and completion calls using the
Claude or Codex CLI retain redacted JSONL transcript snapshots. A snapshot is available
after the first event and updates every two seconds while new events arrive. The final snapshot
records the call status, capture time, event offset, and CLI session ID when emitted. Open
**Transcript** for the corresponding attempt. Streamed decision and completion stdout is
stored in that transcript part, with stderr and the parsed result or failure in the output part.

New gzip files are stored under `yyyy/MM/dd/repo/pr/runId/iteration/node-item-executionId`.
The date is the run's UTC start date, so a retry after midnight can still find its earlier parts.
Repository, node and item labels are shortened and made filesystem-safe. Local runs use `local`
in the PR segment. The server also reads legacy files at the execution's recorded start date.
`Review:Artifacts:MaxBytes` caps the UTF-8 bytes per part before compression and defaults to 1 MiB.
`Review:Artifacts:RetentionDays` defaults to 30 and controls availability from each part's last
write. Set `Review:Artifacts:SweepEnabled` to `true` for physical expiry at startup and hourly
afterward. Leave it off when the share or bucket has its own lifecycle policy. When sharing a
filesystem root, use the same sweep setting across writers so file replacement and deletion
coordinate through the directory lock. The sweep expires single parts by their write time and does
not check whether the run is still open. The pruner described next removes whole finished runs.

#### Pruning stored artifacts (GitHub #134)

`RetentionDays` alone only hides old parts. The server's pruner deletes them. It runs at startup and
then every `Review:Artifacts:Prune:Interval` (default `01:00:00`, between one minute and seven days).
It is on by default when `Review:Artifacts:Path` is set. Set `Review:Artifacts:Prune:Enabled` to
`false` to turn it off, or to `true` to prune an S3 or Postgres store. Because the pruner runs inside
the server, it works on a ReadWriteOnce volume that only the server pod can mount.

The pruner deletes all the artifacts of a run at once, and only for finished runs. A run is finished
when it is merged or closed, or when it has been failed for longer than
`Review:RunsList:FailedActiveDays`. Its finish time is its last update. An open run is never pruned,
however old its artifacts are. A run with no row in the database is dated by the newest dated
folder, or the newest write if that is later. It is pruned only when that date is older than the
cutoff. Two rules pick runs:

- Retention: runs that finished more than `Review:Artifacts:RetentionDays` (default 30) ago.
- Size cap: when `Review:Artifacts:MaxTotalBytes` is above 0 (the default 0 means no cap) and the
  store is larger, the oldest finished runs go first until the store is under the cap. Runs that
  finished in the last hour are skipped, so a late write never races a delete.

Every pass logs the runs, files and bytes it freed, the open runs it kept and any failures. A failed
run is logged and the pass carries on. For the file store the pruner works only inside the
configured root. It resolves each path in full and requires it to be strictly under the root. It
never follows or deletes a symbolic link, junction or mount point. It deletes only run folders in the
dated layout (`yyyy/MM/dd/<run>` or `yyyy/MM/dd/repo/pr/<run>`, where the run is a 32-digit hex ID),
and only the files in their `iteration/execution` folders, one exact path at a time. It removes
empty folders up to the root but never the root itself. Anything else in a run folder is kept, and so
is the folder. The Postgres store deletes a run's rows by `RunId`. The S3 store deletes only the
run's keys in the dated layout under its prefix, using the same conditional delete as the sweep.

`GET /api/review-artifacts/status` reports the store's size, file count, oldest dated folder and the
last prune. For the file store it also reports the volume's free and total bytes. `lowSpace` is
`true` when free space is below `Review:Artifacts:LowSpaceFreeBytes` (default 1 GiB). After each
prune the server also logs a warning when space is low. `POST /api/review-artifacts/prune` previews
the next pass and deletes nothing. Add `?dryRun=false` to prune now. Both routes need instance-wide
review access. The meter `Antiphon.Review.Artifacts` publishes `review.artifacts.pruned.runs`,
`review.artifacts.pruned.bytes`, `review.artifacts.prune.failures`, and the gauges
`review.artifacts.bytes`, `review.artifacts.files` and `review.artifacts.free_bytes`.

To use an S3-compatible bucket, set `Review:Artifacts:Store` to `S3`. Under
`Review:Artifacts:S3`, set `Bucket` and optionally `Prefix` (default `review-artifacts`) and
`Region` (default `us-east-1`). For a compatible endpoint set `ServiceUrl` and enable
`ForcePathStyle` if required by the endpoint. The AWS credential chain is used by default.
For explicit credentials, supply `AccessKeyId` and `SecretAccessKey` through the application's
secret configuration, with `SessionToken` for temporary credentials. Set `ServerSideEncryption`
to `AES256` or `aws:kms` to request encryption on upload. Objects use the same dated gzip
layout beneath the configured prefix. Use a prefix dedicated to Antiphon review artifacts.
The S3 sweeper requires conditional delete support on the endpoint. On a versioned bucket,
configure lifecycle rules for noncurrent object versions.

Set `Review:Artifacts:Store` to `Postgres` to keep small artifacts in the server's application
database. The store caps each part at the smaller of `Review:Artifacts:MaxBytes` and 256 KiB
before gzip compression. It uses the same run, execution, iteration, attempt and part identity
as the file store. The store selection applies to new writes and reads. Switching stores does
not copy existing artifacts.

Artifacts are opt-in because prompts can include PR text and repository content. The server applies
best-effort token redaction before writing. Restrict access to the storage directory.

Reviewer and verifier attempts can include an `input-spans` JSON file beside `input`. Each
span identifies its source and gives UTF-16 offsets into the retained prompt after normalization,
redaction and truncation. Delegated reviewers that fetch a context pack retain a separate
`pack` and `pack-spans` pair. The files are available through the node artifact listing and
run ZIP when the maps fit the store's size cap.

Set `Review:Artifacts:ExcludePullRequestText` to `true` to omit PR title and description spans
and opaque context that may contain PR prose, such as custom templates, model-generated
findings, analyzer output and unclassified decision state. Attributable code evidence such
as a diff or whole file is retained. Raw responses, stderr and transcripts can echo their
inputs, so this mode keeps only call metadata from those captures. Reviewers and verifiers
still receive their full prompts. The artifact API and ZIP omit legacy parts without a
matching exclusion map and skip raw delegated task history in this mode. This setting does
not delete existing data or change the session runner's own transcript retention.
The default is `false`. Artifact capture itself is opt-in.

Eval runs also retain a versioned snapshot of the grading evidence when the workflow stops
or parks. Download it with `GET /api/review-evals/runs/{evalId}/artifacts` and submit that JSON to
`POST /api/review-evals/replay`. The replay reads the configured suite and grades the saved
findings, selections, verifier decisions and usage. It requires no review run database,
checkout, code host, or model provider. Raw calls for comparison are available in each
case run's artifact ZIP. With PR-text exclusion enabled, the export omits titles and finding
bodies that could echo PR text. The same report schema is returned, but checks that require
that text can produce different results.

### The run's trace: the Trace tab (GitHub #124)

The run page has a **Trace** tab (`/reviews/<run id>?tab=trace`). It reads the run's trace export,
`GET /api/review-runs/{id}/trace?format=jsonl` (GitHub #112), and draws it as a waterfall:

- One row per span, nested by parent span id: the run, each iteration, each node execution (a fan-out
  item under its fan-out), and under a node its model calls (a Prompt node's chain calls, and the stored
  Decision and Completion calls, GitHub #128).
- Each bar is placed by the span's start and end, relative to the start of the run. Its colour is the
  span status: green for ok, red for error, grey for unset, and blue for a step still running.
- Each row shows latency, input and output tokens, and cost, from the span attributes
  (`gen_ai.usage.*`; the run row shows the `antiphon.*` totals). Hover a bar for its times, model and exact cost.
- Collapse or expand any span with children, or use **Collapse all** and **Expand all**. A large trace
  draws 300 rows at first; **Show more** adds 300 at a time.
- **Include sessions** adds `sessions=true`: each delegated reviewer's session transcript as `chat` and
  `execute_tool` spans under its reviewer (GitHub #127). On a long run this export is slower.
- The **OTLP/JSON** and **JSONL** links download the same trace, for loading into Phoenix, Langfuse or
  another OpenTelemetry backend.

A delegated reviewer's row (`invoke_agent <group>`) has a session button. The button takes the
reviewer task id from the span's `antiphon.agent_task` event (the latest attempt), reads the task
(`GET /api/agent-tasks/{id}`), and opens its session (`agentSessionId`) in the app's session transcript
view, in a side drawer. The drawer also links to the task on the Delegations board. A one-shot `cli`
reviewer has no task, so it has no button; its transcript is the execution's **Transcript** artifact
(above). Reading the task needs access to the agent tasks API, which a repository-only sign-in does
not have.

Set `Review:Trace:ViewerUrl` to add an **Open in Phoenix/Langfuse** button to the tab. The value is a
URL template, and `{traceId}` is replaced with the run's trace id (the run id as 32 hex characters).
The ids are the ones the export uses, so the button finds the run once its spans are in that backend.

```json
{ "Review": { "Trace": { "ViewerUrl": "https://phoenix.example.com/projects/review/traces/{traceId}" } } }
```

For Langfuse the template is `https://langfuse.example.com/project/<project id>/traces/{traceId}`. The
server checks the template at startup. It must contain `{traceId}` and no other `{...}` placeholder.
With the placeholder filled, it must be an absolute `http` or `https` URL with no user name or password,
because every review viewer receives it. Otherwise the server stops and names the key, without
repeating the value. The template reaches the client as `traceViewerUrl` on `GET /api/review-me`.
Unset (the default), the tab shows no viewer button.

### Regression evals (GitHub #94)

Before you change checks, policy, the workflow, models or the Antiphon version, replay a standing set of PRs and score the
result. That way a change that helps one kind of PR does not quietly make others worse.

Set `Review:EvalSuitesPath` to a folder. Each subfolder is a suite, and each `.yaml` file in it is one case, named after the
file. A case names a review request (a GitHub PR, or a Local commit pair) and what a good review does:

```yaml
host: GitHub
repo: acme/widgets
prNumber: 412
expect:
  mustFind:                  # recall: each must match a finding
    - file: src/Sync.cs      # suffix match
      lines: [38, 45]        # optional line window
      phrases: [aborts]      # every phrase in the title or body
      minSeverity: major     # nit, minor, major or blocker; anything else refuses the suite (422 naming the field)
      posted: true           # default true; false accepts a below-bar or dropped finding
      placement: inline      # optional (GitHub #155): inline, summary, posted (either) or below-bar; scored as its own check
  mustNotPost:               # known false positives
    - file: src/Sync.cs
      phrases: [naming]
  verify:
    - file: src/Sync.cs      # file suffix and title substring identify the candidate
      title: aborts the loop
      outcome: summary-only # kept, dropped, summary-only, or unverified
  categories: [reliability]  # categorise must assign these
  selectIncludes: [SEED-0001]
  selectExcludes: [SEED-0006]
  maxPosted: 4
  maxCostUsd: 0.50
  maxLatencySeconds: 30      # optional; the case fails when the reviewers' wall time exceeds it
```

A case may set `maxLatencySeconds` on `expect` or `softExpect`. Over that many seconds the case fails, and so does a run
that recorded no timestamps. Absent, latency is recorded and not checked.

`Review:Evals:MaxConcurrent` (default 1, allowed 1 through 8) is how many cases of one eval an executor pass claims before
it walks them. `Review:Evals:MaxSuiteUsd` (default none) is that eval's spend ceiling in USD. At or over the ceiling a
still-queued case is left unclaimed (`skipped-budget`) and is not walked. One, and no ceiling, keep today's one-at-a-time pass.

CARD-2524 (GitHub #293): eval runs share the instance with live reviews, so live work comes first. The executor claims live
runs before eval and other dry runs in every pass (each kind oldest update first). On the `cli` and `api` transports a free
reviewer slot (`Cli:MaxParallel`, `Api:MaxParallel`) goes to a waiting live reviewer before any eval or dry-run reviewer, and
eval reviewers hold at most `Review:Evals:MaxParallel` slots at once (default 1, at least 1, counted inside the transport's
limit), so an eval batch never takes every slot. A slot is never taken back from a reviewer that holds it. The `delegation`
transport's reviewers are delegate tasks under the dispatcher's own limits. The runs list tells eval runs apart with
`kind:eval` (and hides them with `-kind:eval,dry-run`).

GitHub #293: each queued run carries its place in that order (`queue`: `position`, `ahead`, `liveAhead` and `waiting`, which
says what it waits for: the runs ahead, that live reviews go before eval and dry runs, and, past 20 runs, that it waits for a
later executor pass). The position counts every queued run on the instance, whatever the viewer may see. The runs table, the
"Queued" section (in queue order, with the reason) and the run header show it as "#N in queue".

GitHub #207 adds fields for labels that are worded many ways, anchor in more than one place, or are about the gate and the
outcome rather than a finding:

```yaml
expect:
  mustFind:
    - locations:             # any of these places (file suffix, optional line window)
        - { file: src/Sync.cs, lines: [38, 45] }
        - { file: src/Retry.cs, lines: [10, 20] }
      phrases: [loop]        # all of these (as before)
      anyPhrases: [aborts, stops, bails]  # at least minPhrases (default 1) of these
      minPhrases: 1
      pattern: "abort(s|ed)?|bail"        # a case-insensitive .NET regular expression on the title or body
    - file: src/Cache.cs
      phrases: [eviction]
      soft: true             # a stretch goal: scored and reported, not counted
  categoriesExclude: [security]
  changeKindIn: [refactor, test]
  externalContractAtMost: 3  # bounds on categorise's 1-5 scores: reach, externalContract, data,
  reachAtLeast: 2            # rollbackAtRelease, reversalAfterMonths, exposure (AtLeast / AtMost)
  candidatesInclude: [SEED-0003]  # select considered it, picked or not
  needsHuman: false          # the human-approval question's answer
  humanReasonsInclude: [LargeSizes]   # substrings (or /pattern/) of its reasons, such as a rule name
  humanReasonsExclude: [HumanRequiredExternalContractAtLeast]
  botApproves: true
  statusIn: [approved]       # the run's final status (approved, atGate, awaitingFixes, ...)
softExpect:                  # any expectation, all soft (for fields with no item to mark)
  needsHuman: true
```

#### Your own outcomes and a second reading (GitHub #388)

With none of these keys set, replies are read as before and the stored rows are the same.

```json
"ReplyIntent": {
  "Outcomes": [
    { "Name": "fixed" },
    { "Name": "fixed_elsewhere", "Description": "The change is in another pull request.", "Action": "WillFix" },
    { "Name": "by_design" },
    { "Name": "question" },
    { "Name": "other" }
  ],
  "MinConfidence": 0.8,
  "MinConfidenceByOutcome": { "fixed": 0.85 },
  "Judge": { "Chain": "decisions-strong", "EvidenceChars": 24000 }
}
```

**Outcomes.** The list replaces the built-in one, for the first model and the judge. It has 2 to 20 outcomes and must keep `other`. A name is
lower-case letters, digits and `_`. A built-in name may leave out `Description` and `Action` and keeps its own. Any other name needs both.
`Action` says what a reply with that outcome is recorded as:

| `Action` | What happens |
|---|---|
| `Fixed` | Fixed when the reply names a commit of the PR that changes the finding's file, else a claim |
| `FixClaim` | Always a claim: the next fix check decides |
| `WillFix` | The finding stays open as will fix |
| `Accepted` | The reply agrees |
| `Defer` | Deferred to a follow-up |
| `Dispute` | Disputed as by design |
| `Question` | A question |
| `Reply` | Nothing changes; `other` always has this one |

`Outcomes` and `Options` cannot both be set. A list that cannot work is refused when the layer is saved, with the reason. The rules that need no
model (a one-sentence "fixed", a request to a bot) still answer with a built-in outcome, also when your list leaves it out.

**The bar and the judge.** `MinConfidence` is the score the first model's answer needs; `MinConfidenceByOutcome` sets it for single outcomes.
A bar needs `Judge`. An answer below the bar goes to the judge, and so does one with no score or not from the chain's first model. At or above the
bar no second call is made. The judge is a decision chain (an entry can be a CLI model), asked once per reply. It chooses from the same
outcomes and is not told the first answer. It is shown the finding, the reply and, within `EvidenceChars` (2,000 to 200,000):

- the thread;
- the PR's commits after the finding;
- the commits the reply cites, with their diff and whether each is in this PR;
- the state of up to three other pull requests the reply names.

The judge's answer counts, and a "fixed" from it still needs a commit of this PR. When it fails or refuses, the first answer stands and the
event says why. The finding keeps both readings and which one won.

**Who may change it.** A repository or team without policy administration may raise a bar, but may not lower it, turn the classifier off, or
change the judge's chain while a bar is set.

**Setting the bar.** `GET /api/review-stats/replies` counts, per first model and list of outcomes, how often the judge was asked, how often it
agreed, and how often it turned a "fixed" into something else ([stats-digests.md](stats-digests.md#how-replies-were-read-github-388)). The
shipped suite `reply-intent` holds 66 real replies to try a setting on ([evals](evals/README.md#reply-intent)).

#### Reply-intent cases (GitHub #387)

A case with a `replyIntent` block tests how replies on finding threads are read (`Review:Policy:ReplyIntent`), not a review. It may stand
in a suite next to review cases:

```yaml
repo: acme/widgets           # optional: whose policy applies
replyIntent:
  finding:                   # what the replies are about; a reply may have its own
    key: F1
    check: SEED-0001
    file: src/Lease.cs
    line: 12
    title: Released before the save
    body: The lease is released early.
  replies:                   # 1 to 50, asked ten per call as in a live thread sync
    - author: dana
      role: author           # author, agent, reviewBot or reviewer; optional
      body: Sure, that will be in the next push.
      outcomeIn: [will_fix]  # any of these is right
      standing: false        # optional
      scopeIn: [repo]        # optional: pr, path, repo or team
    - body: done
      textJudgeable: false   # the text alone does not say what happened: asked and shown, not scored
```

The outcomes are `fixed`, `partly_fixed`, `will_fix`, `requested`, `accepted`, `deferred`, `false_positive`, `by_design`,
`wrong_direction`, `standing_instruction`, `question` and `other`. A case has `replyIntent` or `expect`, not both.

Such a case starts no review run and reads nothing from a code host. A worker on the server (while `Review:Executor:Enabled`) gives its
replies to the same classifier code as a live reply, rules included, with the policy, chain and cache directive the eval started with. What
the code decides after that from the pull request (whether a "fixed" names a real commit) is not tested. A judge (GitHub #388) is asked as
in a live sync, but sees no commits or other pull requests. An own outcome is scored as the built-in one its `Action` stands for, and a
fix claim as `fixed`. `MaxConcurrent` and `MaxSuiteUsd`
apply, its cost counts toward the credential profile's caps, and the model-call cache works as for other cases (`?preview=true` does not
estimate it). The policy is the instance's with the case's `repo` entry, the stored org layer and the overrides; the repository's own
policy file and its team are left out, because they are read from the code host.

Each reply is one check (`reply 1 (dana) means will_fix`), plus one each for `standing` and `scopeIn`. When the chain gives no answer the
case fails; the regexes' reading is shown but not scored. The score and the comparison carry `replyIntent`:

- `accuracy`: right answers of the judged replies.
- `wrongCloses`: replies read as closing a finding that must stay open, the mistake that loses a finding. `Review:Evals:ReplyIntentCloses`
  says which outcomes close one (default `fixed`).
- `calibration`: the chance that a right answer has a higher confidence than a wrong one. 1 is best; 0.5 means the confidence says nothing.
- `confusion`: what was expected and what was answered, with counts.
- `costPerCallUsd` and `latencySeconds`: per call the cache did not serve.

To compare a wording, store it as a variant and run the suite twice:

```json
{ "name": "fixed-needs-a-commit",
  "policyOverrides": { "replyIntent": { "options": { "fixed": "the change is in a commit already, not promised for later" } } } }
```

Then `GET /api/review-evals/compare?evals=<baseline>,<variant>`. A variant's `decisionChain` replaces the classifier's chain, for a model
comparison. Its checks, layer files, reviewers and workflow do not touch these cases.

**Gate.** With `Review:ActivationEval:Enabled` and reply cases in its suite, a stored policy change that alters `ReplyIntent` waits for
the eval like any other, and is refused when a reply that was read right is now read wrong. `Review:Policy` in the instance's settings file is
not gated; run the comparison yourself.

**Cases from corrections.** When somebody corrects a reading on the run page, the next learn pass writes
`<EvalSuitesPath>/<Eval:ReplyIntentSuite>/<repo>-<pr>-<event>.yaml`. A later correction of the same reply updates what it means and leaves
the rest of the file. Read these before relying on them, and set `textJudgeable: false` where the text alone could not have told.

- `GET /api/review-evals/suites` lists the suites and their cases.
- `GET /api/review-evals/suites/{suite}/validate` (GitHub #207) checks a suite before you spend on a run: every case file's
  parse error and field errors (what a start would refuse), and as warnings the fields a run would ignore (a misspelt
  `anyPhrase`) and cases with no expectations.
- `POST /api/review-evals/runs { suite, modelCache? }` starts one dry run (#88) per case (`modelCache`: see the model-call cache below) and returns the eval id and the run ids. Nothing
  is sent to the code host. A dry run is never the PR's open run, so it neither blocks nor replaces a live review. To post what a dry run recorded, `POST /api/review-runs/{id}/publish-dry-run` (GitHub #88); it refuses once the PR head has moved.
  `cases: [names]` (GitHub #207) runs only those cases, and `caseRepeats: { name: n }` repeats one case more than the others.
  Each repeat past the first is its own model-call cache entry (GitHub #294), so repeats under the default `use` are real samples
  and a re-run of the eval replays them; shared-session reviewer calls are never cached and run again each time.
  `modelCacheRefresh: [node ids]` (GitHub #294, at most 20) runs those workflow nodes' model calls with `refresh` in every case
  run while every other node keeps `modelCache`: `{ "suite": "s", "modelCache": "use", "modelCacheRefresh": ["reviewer"] }`
  samples the reviewers again and replays categorise, select and verify. A fan-out's item node counts (`reviewer` refreshes the
  calls the `review` fan-out makes); a node id the workflow lacks matches nothing, so check the preview's `nodes`.
  `?preview=true` (GitHub #294) checks the start as it would and makes no run: `200 { suite, variant, runs: [{ case, repeat }],
  cache }`. `cache` estimates the model steps from each case and repeat's latest earlier run of the suite (the same variant's
  when there is one): `steps`, `expectedHits` (cache on for eval runs, directive `use`, and the answer that run used still
  stored: same epoch and schema, not expired), `expectedMisses`, `estimatedUsd` (what the missed steps cost then, their call
  price even when that run was served from the cache), `expectedSavedUsd`, `runsWithoutHistory` (runs with no earlier run, not
  estimated) and `nodes` (per node: its directive, steps, hits, misses and cost). A step whose input the start changes (a
  variant's threshold, model or check set) misses although the estimate counts it as a hit. GitHub #390: the start's own layer
  files and candidate bundles (a variant's `files` and `bundles`) are compared with each earlier run's, and a step that reads one
  the start changes is counted as a miss (`stepsByLayerChange`, `layerChangeUsd`): a prompts file or other bundles changes every
  model step; a check file changes the reviewer steps that rated that check, and an edit to only its `@maintainers` or `@humans`
  sections changes nothing. A file that replaces a check the earlier run read from a bundle (a variant copying an org check) has
  no earlier file to compare with, so it is compared with the prompt hash that run's reviewer was keyed on (the `check.<id>` part
  of its key manifest): the same hash is no change. A reviewer step from before that manifest counts such a file as a change. A check only the start's files hold has no earlier calls to price: `addedChecks` names those
  checks and `addedChecksUpToUsd` is an upper bound (one reviewer call per check and run, at that run's mean reviewer-call
  cost, as if every case selected every added check in a group of its own). Three kinds of step are not counted: the select
  step of a case where a changed or added check is a candidate, the later steps of the cases that select it, and steps that
  read a changed workflow, models, policy or layers file (`warning` says so). With `Review:Evals:MaxSuiteUsd` set
  (`maxSuiteUsd`), `warning` also says when the estimate, or the estimate plus the upper bound, is over the ceiling. Case runs
  past the ceiling are skipped as before. The 202 of a real start
  carries the same `cache`.
  Each run records the review engine build that made it (`engineVersion`: 12 hex digits of a hash of the review engine
  assembly's code, strings, signatures and embedded templates, leaving out the assembly attributes a deployed build stamps its
  commit into, so it changes when the engine changes, not on every deploy). A step of an earlier run
  made by another build, or before builds were recorded, is counted as a miss (GitHub #294 follow-up: right after an upgrade the
  preview estimated 261 hits and $0, and the run missed 152 calls for $34.02, because a new pack layout and request text change
  every reviewer key). `cache` then carries `engineVersion` (this server's), `runsByOtherEngine`, `stepsByOtherEngine`,
  `otherEngineUsd` (what those steps add to `estimatedUsd`; the run costs that much less if the change left the request text
  alone) and a `warning` sentence naming the builds.
- A soft expectation (GitHub #207: `soft: true` on a `mustFind`, `mustNotPost`, `mustNotSuggest` or `verify` item, or any
  field under `softExpect`) is scored and listed with its check labelled `soft: `, but it does not fail the case and does
  not count in recall, placement accuracy or the learn and layer-candidate A/B gates; each case counts `softFailed`.
- `POST /api/review-evals/suites/{suite}/import { runId, case }` writes a case from a past run: findings the author fixed or accepted, and other reviewers' findings, become `mustFind`; dismissed ones become `mustNotPost`. Review the file before relying on it. A case may also set `workflowRevisionId` to run on a saved workflow revision, and `cliProfile` (`claude-code`, `codex`, or `grok`) to run its reviewers on that CLI profile (GitHub #120, [CLI profiles](#cli-profiles)).
- A GitHub case can pin `baseSha` and `headSha` (GitHub #212), as a Local case does. Its runs review that range instead of the
  pull request's current head, so the case keeps its meaning after the author pushes a fix (and after the PR merges); the intake
  step says the range was pinned and names the PR's head when it has moved. The changed files and the reviewers' diff are those of
  `baseSha...headSha` too (GitHub #259: read by comparing the two SHAs, not from the PR's own files and diff, which show its current
  head), so the pack matches the checkout. Without `headSha` the run reviews the PR's head as
  before. Each pin is a commit SHA (7 to 64 hex digits), and `baseSha` needs `headSha` (anything else refuses the suite). Imported
  and learn cases are pinned at the head the run reviewed. The score shows each case's `reviewedHeadSha`, the PR's
  `pullRequestHeadSha` when the run started and `headMoved`, and a `reviews the pinned head` check that fails with "head moved
  since the case was written" when a run reviewed another head.
  GitHub #368: after a force-push or rebase the pinned head is no longer on `refs/pull/<n>/head`. The reviewers' checkout (the `cli`
  mirror or repo path, the `delegation` project checkout) then fetches it by its SHA, which GitHub and GitHub Enterprise serve for a
  commit the repository still holds. When the PR's head has moved, the run asks the reviewers' transport for the pinned head at the
  start of `delta`, before categorise and select spend anything. A head the host no longer serves either way fails the run there:
  `The pinned head <sha> is no longer fetchable, so no reviewer could check it out: <why>. Pin another head (the case's headSha), or
  use a Local commit pair.` The `api` transport checks out only for a tool loop, so it is not asked here, and its reviewers still
  fetch by SHA when they check out.
- `GET /api/review-evals/runs/{evalId}?baseline=<evalId>` scores each case. Each expectation passes or fails, and each case
  gets its recall on `mustFind`, its noise (posted findings that match no `mustFind`), and its cost. A case whose run is still
  going is `pending`. With `baseline`, the result also lists per case the expectations that regressed (passed in the
  baseline, fail now) and those that improved.
- Every eval run is a dry run, and a Local commit pair's host takes no reviews, so nothing is actually posted. "Posted"
  (GitHub #206) is scored from publish's placement decision instead: inline or summary would post, below the bar would not.
  That holds for `mustFind` with the default `posted: true`, `mustNotPost`, `mustNotSuggest`, `maxPosted` and noise, so a Local
  case can calibrate posting. Each case's `postedBasis` says which was used (`placement`, or `posted` for a run whose findings
  recorded no placement).
- Each case run keeps its case file's text and hash as the eval started (GitHub #206), and the eval is scored against that
  snapshot, so correcting a case later never changes a past eval or a baseline comparison. A case whose file changed (or was
  removed) since shows `caseChanged`, and the eval counts them in `casesChanged`; `?expectations=current` re-scores against the
  files now (the web page's "Re-score against the current files" switch). Evals started before GitHub #206 kept no snapshot
  and score the current files as before.
- A `mustFind` with `placement` (GitHub #155) matches the finding whether or not it was posted, and adds a
  `place <expectation> <placement>` check on publish's placement decision. The check's detail names the score that decided it
  and both scores (`F1 below-bar by reviewer (facts 0.86, reviewer 0.40)`). Each case's `placement` and the eval's `placement`
  and `placementAccuracy` count the stated placements, the correct ones, and how many the verifier's facts score placed. Any
  other `placement` value, or one on a `mustNotPost`, refuses the suite.
- Each case's `flips` (GitHub #156) lists the sampled decision answers whose samples disagreed in its run
  (`categorise reversal_after_months: 3, 4, 4 → 4 (max)`), and the eval's `flips` counts them. A case that samples
  nothing has none.
- `GET /api/review-evals/runs/{evalId}/trace-diff?baseline=<evalId>` (GitHub #130) compares each case's run with the
  baseline eval's run node by node, aligned by (iteration, node id, item key): outcome, status, model, provider, tokens,
  cost and duration, with deltas, plus the nodes that ran in only one of them. The web page
  `/reviews/evals/{evalId}?baseline=<evalId>` shows the score with this diff beside each case.

The eval is stored as the runs' first-iteration trigger (`eval:<id>:<suite>/<case>`), so a suite and case name together
are at most 46 characters. Instance-wide review access is required. The list page does not start or import a suite.
Labelled import is built (`POST /api/review-evals/suites/{suite}/import`). By default, a passing eval is not required before activation.

Enable `Review:ActivationEval:Enabled` to hold a no-bundle policy write or delete, a non-layer `check:` source accept through the decision API, or an instance workflow overlay persist until a dry-run comparison finishes without regression. `Review:ActivationEval:Suite` defaults to the layer evidence suite (normally `golden`). The held request returns HTTP 202 with both reserved eval IDs. The executor starts the comparison from the stored proposal and applies it only while the live and candidate hashes still match. Read the hold and its reason at `GET /api/review-evals/activation`. A hand edit of the instance checks folder and a bundle policy pull request are not gated. `MergeEvidence` stays the upstream-merge gate.

#### Calibrating verifier thresholds (GitHub #108)

Use Local eval cases with pinned base and head commits, labelled with `expect.verify`. Include
unsupported findings, supported findings with low worth at both minor and major severity, and
supported findings that should remain eligible for inline posting. Local cases can use
`mustFind` with `posted: false`. Use a posting-capable dry run to check final placement
and `mustNotPost` expectations.

Keep the workflow and verifier model fixed while comparing thresholds. Set `FactsDropBelow` and
`WorthSummaryBelow` independently under `Review:Policy:Repos` on the eval instance, using the
repository named by the case as the entry key.
Both accept values from 0 to 1 inclusive. Each unset threshold inherits the instance value using
the existing exact-key and glob selection rules. The facts threshold continues to fall back to
`VerifyDropBelow` if it is unset at both levels.

Run the same suite at each setting and compare the results against the baseline eval. Check the
stored facts and worth scores and reasons when a decision changes. Start with the existing 0.5
defaults and use labelled replay evidence to justify any change.

### Compare shared and per-check reviewer packs (GitHub #107)

Put the labelled cases under `Review:EvalSuitesPath/<suite>`. Pin each case's base, head
and workflow revision. Use `expect.mustFind` for the expected findings and label them
exhaustively if you want precision to estimate false positives. Enable eval artifact
retention before running the suite. Phrase-based expectations need the retained finding
text, so use `Review:Artifacts:ExcludePullRequestText: false` on the eval instance when
those expectations are present.

Run the same suite on the eval instance in `Diff` and `UnitsPerCheck`, configured via
`Review:ContextSelection:Packs:Mode`. Keep the review configuration, input suite and model
versions fixed between runs. Start each run with `POST /api/review-evals/runs` and body
`{"suite":"<suite>","modelCache":"bypass"}` to measure uncached usage and cost. Once both
evals finish, export each bundle with `GET /api/review-evals/runs/{evalId}/artifacts` and
save them as `shared.json` and `units-per-check.json`. Use bundles captured by a version
that records pack sizes and token usage. The comparison rejects incomplete suites, wrong
modes and pairs with different pinned code or workflow inputs.

With an instance-wide review credential in `$headers` and the Antiphon base URL in
`$baseUrl`, replay both bundles and write the report with one PowerShell command.

```powershell
Invoke-RestMethod -Method Post -Uri "$baseUrl/api/review-evals/compare-packs" -Headers $headers -ContentType 'application/json' -Body ('{"shared":' + (Get-Content shared.json -Raw) + ',"unitsPerCheck":' + (Get-Content units-per-check.json -Raw) + '}') | ConvertTo-Json -Depth 30 | Set-Content pack-comparison.json
```

Each case shows both eval scores, the retained findings and their expected matches.
A null finding key marks a miss. Recall divides matched expectations by all
`mustFind` expectations. Precision divides distinct matched findings by all retained
findings, including unposted ones. As in ordinary eval scoring, each expectation credits
its first eligible match, so additional duplicates count against precision. Undefined
ratios are null, and overall ratios use pooled counts. Input and output tokens are recorded
execution usage. Pack sizes are estimates at four characters per token and appear per
pack and in total. Cost reports spend and cache savings separately.

For node-level changes, use the report's IDs with
`GET /api/review-evals/runs/{unitsPerCheckEvalId}/trace-diff?baseline={sharedEvalId}`
on the instance retaining both runs. The comparison itself replays the exported
evidence without code-host or model calls.

### Context plan: what each reviewer pack holds besides the diff (GitHub #172)

The `context-plan` node (between `select` and `group`) decides per file what the shared reviewer pack holds besides the
diff: the whole file (`full`), the units that name the changed code (`snippet`), one line (`summary`) or nothing (`skip`),
and records why. It is off by default, so packs (and their prompt cache) stay as they were.

```yaml
Review:
  ContextPlan:
    Mode: off                  # off (default) | rules | model
    SharedTokenBudget: 40000   # the most the shared section's full files and snippets take, filled in priority order
    RunTokenBudget: 80000      # the most the shared section may add to a run across its reviewer groups; 0: SharedTokenBudget alone
    FullFileMaxChars: 60000    # a changed file larger than this holds its changed units instead
    SnippetMaxUnits: 4
    MaxRelatedFiles: 24        # tests, callers and consumers from the related-file discovery verify uses
    HistoryMaxFiles: 20        # files from the repository's context map (GitHub #274): repo-wide, this PR's own, or pinned
    ProducerMaxFiles: 4        # GitHub #211: files writing a key a changed reader parses; 0 turns the search off
    ProducerScanFiles: 200     # GitHub #211: source files at the head the producer search reads, nearest to the readers first
    Chain: null                # the model mode's decision chain; null uses the node's (decisions-default)
    Prefetch:                  # GitHub #275: each reviewer group's own files, with the plan on or off
      Mode: off                # off (default) | rules | model
      GroupTokenBudget: 12000  # the most a group's prefetched files take (its tail, plus the shared ones it picked)
      MinPullRequests: 2       # pull requests in which a group opened a file before the rules prefetch it for that group
      Placement: auto          # auto | group (always the tails) | shared (always the shared section)
      Evidence: opened         # GitHub #275 follow-up: opened (opens in MinPullRequests PRs) | used (a cited open, or opens in MinPullRequests numbered PRs)
      SharedGroupShare: 0.6    # auto: a file picked for at least this share of the groups (and two) goes in the shared section once
      MaxItemsPerGroup: 8
      ModelCandidates: 30      # model mode: the weaker candidates the one decision call sees; 0 asks nothing
      Chain: null              # model mode's decision chain; null: ContextPlan:Chain, then the node's
```

- **Candidates.** The changed files with their class (#161) and size; the tests, callers and consumers of the changed
  production files (the `ChangedAndRelated` discovery: imports, test pairs, symbol references); the selected checks'
  `relatedFiles`; and the files of the repository's context map (GitHub #274, below): files reviewers opened (`Read` / `Grep`
  in their retained transcripts) in earlier runs or rounds that are repo-wide (looked up in `MinPullRequests` pull requests)
  or were looked up in this pull request's own earlier runs, held by their pack or not, plus every pinned file; excluded
  files never. Ranked pinned first, then by the map's score. Before #274 the history was the newest 5,000 rows of files the
  pack did not hold, by run count, so one pull request reviewed many times led the list and a file the plan held, which a
  reviewer then opened, dropped out of it the next run.
- **Producers of parsed data (GitHub #211).** A reader and the code that writes the data it parses often share no symbol,
  only a key as a string literal, so the discovery above never links them. For each changed production unit whose parse
  calls read a key (`TryGetProperty("key", ...)`, `GetProperty`, `GetValue<T>("key")`, through a same-file string constant
  or `nameof`, and `["key"]` / `.get("key")` in a file that parses JSON or YAML), the plan reads up to `ProducerScanFiles`
  source files at the head (not tests, nearest to the reader first) for writes of the same key: `Utf8JsonWriter` writes
  (`WriteNull("key")`, `WriteString`, `WriteNumber`, `WritePropertyName`...), `[JsonPropertyName("key")]` and other JSON-name
  attributes or tags, `["key"] =`, `.Add("key", ...)`, `"key":` literals, and DTO properties named after the key in a file
  that serializes. The `ProducerMaxFiles` files writing the most keys are `producer` candidates holding their writing units
  (`rule:producer`, the callers-and-consumers priority). The node summary has a `Producers of parsed data:` line and the
  output `producers` (`status` `searched` / `capped` / `off` / `unlisted`, the readers and their keys, the producers and their
  units). Pack coverage counts a producer outside the pack, or a capped producer search, as insufficient. The verifier gets
  the same producer units (`producers.<cid>` input, `contextSelections` scorer `producers`) for a finding in a reader file
  whose line is in a unit that parses a key, or whose text names a key that file's readers parse; with no plan (off, or
  per-check packs) it searches the finding's unit the same way. `ProducerMaxFiles: 0` turns both off.
- **Failure paths in a delta round (GitHub #211).** When a round reviews the changes since the last reviewed head (or a
  moved base's interdiff) and a changed line changes failure classification (a `catch` / `except`, a log level, a `Failed`,
  `Skipped` or "could not run" state), the plan holds the throw sites that can reach the changed handler, even where those
  lines are unchanged: the handler's callees that can throw (a `throw`, a parse, a typed JSON read), in the same file (after
  its changed units, beyond `SnippetMaxUnits`) and in related files (`throw-site` candidates, `rule:throw-site`). The node
  summary has a `Failure classification changed:` line and the output `failurePaths` lists the handlers and throw sites.
- **Rules.** A deleted file is skipped (its diff is in the pack). Snapshots, fixtures and generated files are summarised.
  A changed production or test file under `FullFileMaxChars` is `full`, a larger one holds its changed units. Tests of the
  changed files are `full`; callers and consumers hold the units naming a changed symbol; a declared file is `full`; a file
  opened in earlier runs holds its units naming a changed symbol, else it is `full` when small; a file related only by folder
  or import is skipped. `model` mode then asks one decision call (file list, signatures and the rule's reason, never whole
  files) to choose `full`, `snippet`, `summary` or `skip` for every file no hard rule settled.
- **Budget.** The full files and snippets fill the shared budget in priority order: changed production files, tests,
  callers and consumers, declared files, earlier reads, the rest. What does not fit is summarised and its reason says so.
- **Budget per group (GitHub #172 follow-up).** The shared section is the same bytes for every reviewer group, but each group
  whose first request does not read it from the provider's prompt cache pays a full cache write for it (and every later turn
  reads it again). A golden-set run with 4 groups and a 40k section roughly doubled the reviewers' cost. So the budget is
  `RunTokenBudget` divided by the groups expected to write the section, at most `SharedTokenBudget`: 80k over 4 groups is 20k,
  over 2 groups 40k. The plan counts the groups the group node will form for the selected checks (the same routes and grouping;
  a guard's minimum tier is not applied, and the packs node reports the actual groups). It assumes every group writes the
  section unless at least 3 reviewer calls after an iteration's first, in the repo's 20 newest earlier runs or this run's earlier
  iterations, recorded their shared-prefix hit (GitHub #162 follow-up). Then it expects one write plus the other groups' observed
  miss share. `RunTokenBudget: 0` sizes by `SharedTokenBudget` alone.
  The node summary shows how the budget was sized and the expected extra tokens per run, for both cases, for example
  `Expected extra per run: +19.8k tokens x 4 groups = 79.2k written to the prompt cache if the shared prefix misses across groups;
  19.8k written and 59.4k read if it hits`. The packs node adds the actual figure (`9900 tokens shared x 4 groups = 39600 extra
  prompt tokens per run`). Both are on the execution (`contextPlan.budget`: `groups`, `runTokenBudget`, `expectedWrites`,
  `prefixHitRate`, `prefixHitSamples`, `tokens`) and in the trace (`antiphon.context_plan.groups`, `.expected_cache_writes`,
  `.extra_tokens`, `.prefix_hit_rate`).
- **Output.** One `## Context plan` section in the shared pack prefix (class, then path), the same bytes for every group;
  a file only one group's checks declared goes in that group's tail. The plan ledger (file, decision, reason, tokens, rule or
  model) is on the node (side panel table, `contextPlan` on the execution), in the run trace
  (`antiphon.context_plan.ledger`) and in the BYOA page context of the node; the pack ledger has one `context-plan` row per file.
- **Reads.** After the reviewers finish, collate reads each group's retained transcripts and stores every file it opened or
  searched (`ReviewContextReads`: run, iteration, group, path, reads, greps, whether the pack held it, the plan's decision).
  Without retained transcripts (`Review:Artifacts`) nothing is recorded.
- **Context map (GitHub #274).** `GET /api/review-context/map?repo=owner/name[&kind=file|folder|pattern][&limit=]` ranks a
  repository's files, folders (a read file's folder, or a searched directory) and search patterns (grep and glob) by the
  distinct changes for which reviewers looked them up, each weighted `0.5^(age / HalfLifeDays)` by its latest lookup. Within the canonical
  repository, `pullRequests` counts each numbered pull request once. For reviews without a number, it counts each pinned
  `baseSha...headSha` pair once (GitHub #305). If either SHA is missing, the run counts separately. Two Local eval replays
  of one pair therefore contribute one change and two runs. History recognises the same pair as the run's own change.
  The map uses the reads above (`ReviewContextReads`, including history from before #274) and the search patterns from
  the lookups below. Each item has its pull requests, runs, calls, the runs that looked it up outside the pack, the runs whose pack
  held it when a reviewer opened it (`heldShare`; a held file that was opened is `heldAndUsed`, not dropped), the groups,
  first and last seen, `repoWide` (at least `MinPullRequests` distinct changes) and the newest runs behind it. A repository
  reviewed under another name shares the map through `Aliases` (an eval alias of the repository it replays): its pull
  requests count as the target's. `PUT /api/review-context/map/pins` (`{ repo, kind, key, action: pin | exclude }`) and
  `DELETE /api/review-context/map/pins?repo=&kind=&key=` pin or exclude an item: a pinned file is always a candidate of the
  context plan's history, an excluded file or any file under an excluded folder never is (pattern pins only mark the map).
  Reading needs instance scope or a grant on every repository name the map holds; a pin needs an operator or write access
  to the repository. The repos page links each repository's **Context map** (`/reviews/context-map?repo=`).

```yaml
Review:
  ContextMap:                  # live: a database override applies at once
    HalfLifeDays: 14           # a pull request's evidence counts half after this many days
    MinPullRequests: 2         # pull requests before an item is repo-wide (and a history candidate from another pull request)
    MaxAgeDays: 120            # evidence older than this is not read
    MaxRows: 50000             # the newest read rows (and search rows) the map reads; the response says when more were left out
    Aliases:                   # repositories that share a map
      - { Alias: acme/widgets-eval, Repo: acme/widgets }
```

- **Per-group prefetch (GitHub #275).** With `Prefetch:Mode` `rules` or `model` each reviewer group gets, in its own tail, the unchanged
  files it is likely to open, so a group does not spend turns opening them and other groups do not pay a cache write for them. A
  group's evidence is the context map's reads by groups with the same key (before a route `@...`, replica `-replica-N` or split `-N`
  suffix). The rules use the map's distinct change count, so replaying one commit pair cannot meet a threshold of two.
  A group gets a file it opened in an earlier iteration of the run, or in at least `MinPullRequests` changes unless
  the file was prefetched for it at least twice and never used. With `Evidence: used` (GitHub #275 follow-up: in the A/B only 3.4%
  of prefetched files were used, every one of them cited, none opened) an open counts only when the group then cited the file in a
  finding (one such pull request is enough), or in at least `MinPullRequests` numbered pull requests; eval replays of commit pairs
  count only through their citations. Each read records whether the group's findings cited the file (`ReviewContextReads.Cited`,
  from this version on; older reads count as not cited). Changed files, files the shared section already holds and excluded
  files (map pins) are never prefetched. In `model` mode one decision call (the decisions chain, for example System One) then sees
  the weaker candidates (map files a group opened in fewer pull requests, and the callers, tests, producers and declared files the
  shared section summarised, skipped or did not consider, with the units naming the changed symbols) and answers, per file, what to
  hold (`full`, `snippet`, `summary`, `skip`) and for which group (or all). Each group fills its own `GroupTokenBudget`, the rules'
  picks first, so changed files and tests do not crowd these out; a file over the budget, past `MaxItemsPerGroup` or summarised by
  the model is listed by name. With `Placement` `auto` a file picked for most groups goes in the shared section once (one cache
  write for the run) and counts against each group that picked it. The node output has `prefetch` (per group its files, the shared
  files it picked and those listed, each with `by` `rule` or `model`, the reason and the evidence: pull requests, score, an earlier
  iteration, earlier prefetches and how many were ignored) and its summary a `Prefetch (rules, auto): 5 files for 3 of 4 groups (1
  in the shared section), +14.2k tokens` line; the packs ledger has one `context-prefetch` row per group and file. At collate each
  group's files are recorded as opened (a read or a search hit although the pack held it), cited (a finding in the file) or ignored
  (`ReviewContextPrefetches`); the map divides a file's score by one plus its decayed ignored prefetches and shows `prefetched` and
  `prefetchUsed`, and a used one is a held-and-used read, so it keeps its place. `GET /api/review-runs/{id}/context-reads` lists each
  group's `prefetched` files with `opened`, `cited` and `used`, the run page's Files looked up view (under What happened) shows them, and the context metrics add
  `prefetchMode`, `prefetchItems`, `prefetchUsed` and `prefetchTokens` (the expected extra prompt tokens; the cache columns are
  measured). With the prefetch on, the shared section's history (`HistoryMaxFiles`) holds only pinned files: the map's other files
  go to the groups that opened them, and to the shared section once through `auto` placement when most groups did. With
  `Review:ContextPlan:Mode` `off` the plan holds only the prefetch: no shared section, no coverage check.
- **Lookups (GitHub #274).** Collate also stores every call itself (`ReviewContextLookups`), in order per group: a Read with its
  line range when partial, a Grep with its pattern, file filter (`type:cs` for a type filter) and the files its result named (up
  to 20), a Glob with its pattern, searches of a directory or the whole repo included. Each call has its turn (one model message
  of Claude Code, or Codex's shell calls between two reasoning steps) and, for a file, whether the pack held it (`held`), it was a
  changed file whose diff the pack did not hold (`changed`) or it was unchanged (`unchanged`). Codex shell commands count too
  (`sed -n '10,40p'`, `head -n 30`, `rg -g`, `rg --files` as a glob). `GET /api/review-runs/{id}/context-reads` returns them per
  iteration and group, each with the other groups that made the same lookup (same tool, file or directory, pattern and filter),
  the iteration's repeats across groups, and the run's numbers (reads held and not held, greps, globs, repeated calls) for live
  and dry runs as well as eval cases. The run page's **Lookups** tab shows them, outside the pack by default.
- **Context metrics on every run (GitHub #172 follow-up).** Collate records the iteration's metrics on every run, whoever started
  it (the API, a webhook or an eval), with the plan on or off. So the trade-off can be measured on live dry runs by comparing a
  plan-off run with a plan-on run of the same change. The metrics are the plan's mode, the reviewer groups, the plan's shared
  section and that section times the groups (`extraPlanTokens`), the packs' tokens (each reviewer's first request), the reviewer
  calls' prompt-cache reads and writes over every attempt, and their shared-prefix hit. When transcripts were retained they also
  hold the reviewers' reads (of files the pack held and of files it did not), the files they opened that the plan marked `skip`,
  and `readsAvoided`. That is, per group, the files the plan held for it that it did not open: at most the reads the plan saved.
  They are on the collate output (`contextMetrics`) and its summary (`Context: plan rules: shared 9.9k x 4 groups = 39.6k extra;
  packs 120.0k tokens; prompt cache 80.0k read, 160.0k written; reads 6 (1 of files the pack held, 5 outside it), 9 avoided`), on
  `GET /api/review-runs/{id}` (`contextMetrics`, one per iteration), in the trace (`antiphon.context_metrics.*` on the collate
  span) and in the `{{reviewers.context}}` summary slot.
- **Eval.** An eval variant turns it on per run with `"contextPlanMode": "rules"` (or `model`). Each case and the score carry
  `context`: reviewer reads, reads of files the pack held and of files it did not, files opened that the plan marked `skip`
  (`planSkipShare`), the packs' tokens (each reviewer's first request), prompt-cache reads and writes and total tokens. The
  N-way comparison adds them per column with `readsAvoided` (the first column's mean reads minus the column's), beside
  recall, noise and cost.
- **Pack coverage and the api tool loop (GitHub #173 follow-up).** The packs node checks the plan against what the packs hold:
  the pack is sufficient when every changed production file and every caller or consumer of the changed code is held in full or as a
  snippet (and readable at the head), and the caller search saw every related file (`search` on the plan: `searched`, `no-source`,
  `capped` past `MaxRelatedFiles`, `off`, `unlisted`). Its summary says `Pack coverage: sufficient` or `insufficient` with the files
  outside (`coverage` on the packs output). With `Review:Agents:Api:ToolLoop` `plan` (the default) an `api` reviewer call runs single
  shot on a sufficient pack (the cheap first pass) and the capped `Read`/`Grep` tool loop on an insufficient one; with no plan it is
  single shot. On the golden set, single shot cost about 42% of the CLI reviewers but missed the defects that needed a file outside
  the pack; the tool loop found them at 89% of the CLI cost.
- **Repeating the CLI-vs-API A/B.** Three variants that differ only in `reviewerTransport` and `reviewerToolLoop`: `cli`; `api` with
  `off` (single shot); `api` with `on` (or `plan`, with `contextPlanMode` `rules`). Each case score carries `reviewers`: the reviewer
  calls, their model turns and tool calls, how many ran the tool loop, and their tokens split into uncached input, cache write, cache
  read and output, and cost. The N-way comparison has them per column and per cell (`reviewers`, mean and range), beside cost,
  findings, missed must-finds, noise and latency. Each model call's own record (GitHub #171) keeps the same split per call.
- **Prefetch A/B (GitHub #275).** Variant fields `contextPrefetchMode` (`off`, `rules`, `model`), `contextPrefetchGroupTokens`,
  `contextPrefetchMinPullRequests`, `contextPrefetchPlacement` (`auto`, `group`, `shared`), `contextPrefetchEvidence` (`opened`,
  `used`), `contextPrefetchMaxItemsPerGroup` (1 to 50) and `contextPlanSharedTokens` (the shared budget) override the settings per
  case run, so arms can isolate each: prefetch on against off, rules against rules plus model, per-group against shared placement,
  evidence opened against used, eight files per group against fewer. Compare reviewer turns, tool calls, must-finds and cost per column; each case run's
  `context-reads` shows which prefetched files were used.
- **One resumed session against one call per group (GitHub #270).** Two variants that differ only in `reviewerSession`: `per-group` and
  `shared` (with `reviewerTransport` `cli` on the `claude-code` profile). The fan-out's `groups` carry each group's cost, turns, tool
  calls, prompt cache read and write and its `session`, so the arms compare per group as well as per case. GitHub #342: a third
  variant with `reviewerSession` `fork` compares the forked sessions on the same head; each case score keeps `sessionResumed` and
  `sessionFallbacks`, the case run's fan-out `forkChains` shows the one pack write per chain, and cost and must-finds sit side by side.

### Model-call cache for replays and A/B evals (GitHub #118)

Most calls in an A/B replay are identical to the baseline's: the same diff, the same categorise state, the same select
questions. The model-call cache serves such a call from the earlier answer when every input that can change the answer is
identical, so variant B pays only for the calls its change actually touched.

```yaml
Review:
  ModelCache:
    Mode: eval          # off (default) | eval | always
    Epoch: "1"          # bump to invalidate every entry
    TtlDays: 30         # 0 keeps entries until the size cap evicts them
    MaxEntries: 20000   # 0 is no entry cap
    MaxMegabytes: 512   # stored response bytes; 0 is no size cap
    PruneIntervalMinutes: 10
```

- **Modes.** `off` reads, writes and records nothing; calls are made exactly as without the cache. `eval` caches dry runs
  only, which includes every eval case run (#88, #94); live reviews call the model every time. `always` caches every review
  run. An unknown mode stops startup with `Review:ModelCache:Mode must be one of off, eval, always (got '...')`.
- **Per run.** `POST /api/review-runs` and `POST /api/review-evals/runs` take `modelCache`: `use` (the default) reads the
  cache and stores good answers, `refresh` never reads but calls again and replaces the entry (the force re-run), and
  `bypass` neither reads nor writes. Anything else is a 422 on `modelCache`. The run detail returns it as `modelCache`.
- **What is cached.** Decision and completion calls through their chains (every dialect: Jev HTTP, OpenAI-compatible
  chat, Anthropic Messages, seats, delegate seats and one-shot `claude-cli`), and whole reviewer sessions (the `cli` and
  `delegation` transports), each as one unit keyed on its initial input and the repository commit. Calls outside a review
  node step (for example intake text resolution) are never cached.
- **The key** is a SHA-256 over a canonical JSON of: the call kind; the request-builder schema version (a constant in
  `ReviewModelCacheKey`, bumped when a prompt template, CLI argument template or answer mapping changes); the epoch; the
  provider id, dialect, transport, endpoint and requested model; for a CLI, the profile, its executable's `--version`, the
  output mode, the read-only enforcement, the tools and the fixed isolation flags (no setting sources, no session
  persistence, strict MCP config); the sampling parameters (`MaxOutputTokens`, `Effort`, `ReasoningEffort` when set, `ApiVersion`); and the exact
  request: the decision state and questions, the completion instructions and inputs, or the reviewer's brief (with the run
  id, iteration, round and attempt blanked), pack, pack hash, assigned checks, group, tier, transport and agent (CLI
  model, or the delegate's kind, level, role and runner), host, repo, PR number, head commit, and whether the reviewer has
  a checkout. A reviewer reads a clean detached checkout of the head commit, so the commit stands for the worktree
  content. Timeouts, prices, confidence thresholds, run ids and timestamps do not enter the key, and neither does any
  credential: an API key is never hashed or stored. An eval run's repeat past the first (GitHub #294, CARD-2525) is in the
  key as `evalRepeat`, the way a decision sample carries its index: repeat 1 keeps the usual key, so under `use` an eval
  with `repeats: n` pays for n real samples of each cached call once, and a later run of the same eval replays all n (a
  reviewer pack names an eval run's trigger as `eval:<suite>/<case>`, without the eval id, so its key is the same in every run).
  Reviewer calls in a shared session (`reviewerSession: shared`, GitHub #270) are the exception: they are never read from
  or written to the cache, so every repeat and every re-run calls them again. A variant hits only where its change leaves
  a key alone. A reviewer key carries each assigned check's prompt hash (`request.checkHashes`, GitHub #390: the hash of
  the check's `@model` sections, the selector included), not `config.checks`. `config.checks` was one hash over every check
  file of every bundle, so a variant that added or edited any check file (a `files` or bundle override) missed every reviewer
  group of every case: $123.48 for a 45-case golden suite that the cached runs priced at about $12. Now a variant that edits a
  check misses only the reviewer groups that run it, and one that adds a check misses only that check's own calls, plus the
  select step of each case where it is a candidate (that step's question list names it). An edit to only a check's
  `@maintainers` or `@humans` sections misses nothing. The key manifest names each check as `check.<id>`, so a miss says which
  check changed. A check that a case selects can still change the shared pack prefix (GitHub #161 ranks the prefix by every
  group's checks), and with it the other groups' packs in that case. Decision and completion keys carry only `config.prompts`, so they miss only where
  their own input changed (a decision on findings that differ, a select question that names the check). A variant that
  changes no bundle file (a check set, chain routing) misses only the calls whose input changed, such as the reviewer
  groups whose checks it adds or drops.
- **Correctness.** Only good answers are stored. A provider failure, timeout, rate limit, truncation (`max_tokens`,
  `finish_reason: length`) or refusal is never cached, and neither is a decision with any refused answer, a completion the
  chain rejects as the wrong shape, or a reviewer answer that does not parse (a cached answer that is rejected is deleted
  and not served again). A CLI call whose `--version` cannot be read is not keyed, so it is made and recorded as
  `bypassed`. An alias model name (`jev-latest`) is keyed by the requested name: when the alias moves, bump the epoch.
- **Visibility.** Each node execution records `cacheStatus` (`hit`, `miss` or `bypassed`; absent when the cache was not in
  play), `cacheKey` and `cacheSavedUsd` (what the hits cost when first made). A hit spends nothing, so `costUsd` stays what
  was actually spent; the run detail adds `cacheSavedUsd` for the run, the node side panel shows
  `cache hit <key prefix> saved $…`, and an eval score reports `costUsd` (spent) and `savedUsd` per case and in total.
- **Why a miss missed (GitHub #136).** Every keyed call has a key manifest: the named components the key was hashed from
  (`kind`, `schema`, `epoch`, `provider.id`, `provider.dialect`, `provider.transport`, `provider.endpoint`,
  `provider.model`, `cli.name`, `cli.version`, `cli.flags`, `cli.tools`, `sampling.*`, `request.state`,
  `request.questions`, `request.instructions`, `request.expect`, `input.<name>`, `request.brief`, `pack.prefix`,
  `pack.suffix`, `repository.*`, `agent.*`), each with a 12-hex hash and a label (the value for a setting, only the size
  for a text). The manifest and the origin (run and execution) are stored in a cache entry's response JSON, and the step's
  lookups beside the execution's output (`modelCache`). When a step misses, the server compares the miss with the nearest
  of the newest 5 earlier executions of the same node and item on the same repository and PR (the newest 20 runs
  searched) and keeps a one-line reason: `miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal`,
  `miss: no prior entry for this call`, or `miss: the same key was cached … but is no longer usable`. The node side panel
  shows the reason with a details link to `GET /api/review-runs/{id}/nodes/{executionId}/cache` (the manifest, a hit's
  origin run, node and date, a miss's nearest entries and differing components); the eval score and trace diff report
  `cacheMisses` (`38 misses: 30 pack.suffix, 8 cli.version`); the BYOA page context of a node and the node events carry
  the status and reason. An execution with no output keeps no manifest.
- **Storage and cleanup.** Entries live in the database table `ReviewModelCacheEntries`. After a step that stored
  something, at most once per `PruneIntervalMinutes`, the server deletes expired entries, entries of another epoch or
  schema version, and then the least recently used entries past `MaxEntries` or `MaxMegabytes`.
- **Not built.** A variance option that keeps N samples per key, an HTTP proxy mode for external harnesses, and a UI to
  clear or browse the cache (bump `Epoch` to invalidate). GitHub #110 artifact storage is built: file, S3 and Postgres
  stores, the dated path, retention, the gzip cap, redaction, the listing route and run ZIP, eval replay, and Kafka
  artifact links. See "Model call artifacts (GitHub #110)". Cache entries stay in `ReviewModelCacheEntries`.


### Review rounds and cost per author, team and repo (GitHub #276)

The **Costs** page (`/reviews/costs`, linked from the runs list) totals review rounds and cost for the runs started in a
window (7, 30 or 90 days), one row per PR author, team or repository, so an operator can see who triggers many paid
rounds: a PR opened in rough shape and followed by many small pushes, each starting a round. Dry runs and eval runs are
left out, and the runs are those the viewer may read (the runs list's scope).

- A **round** is an iteration of the run. Its kind comes from the trigger: `push`; a command (`manual`, `another-round`,
  `recheck`, GitHub **Re-request review**), or other (`opened`, `base-moved`). Its cost is the iteration's node executions, the reviewer fan-out items
  included. The findings it raised and fixed are those created, and those whose last Fixed event falls, before the next
  round starts (external threads not counted). It is **bot-only** when no person (a login without `[bot]`) responded to a
  finding before the next round. It is a **rapid follow-up** when it is a push within `rapidMinutes` (default 10) of the
  previous round's start. It is **at the limit** when its route went to `bot-round-limit`.
- Each row has its PRs, rounds, rounds per PR (median, max and a sparkline, oldest first), cost and cost per PR and per
  round, push/command/other rounds, rapid follow-ups, bot-only rounds, findings raised and fixed per round, and rounds at
  the limit. A row's cost is the sum of its runs' stored costs (GitHub #357: a run's stored cost, or its node executions' sum when that is larger, as for a run from before #214 whose stored cost left out the reviewer calls), and every run is in exactly one row, so each view adds up
  to the same total.
- A run's **team** is the author's first team by key (effective memberships, `teamBy=author`, the default) or the
  subject's first code-owner team (`teamBy=owner`); with neither it is `(no team)`. Bot authors (logins ending `[bot]`)
  are rows of their own and marked; `bots=false` leaves their runs out.
- Expanding a row lists its pull requests; **Show rounds** opens a PR's rounds (trigger, cost, time since the previous
  round, findings raised and fixed, and the bot-only, rapid and limit marks).
- `GET /api/review-costs/{authors|teams|repos}?days=&since=&team=&repo=&bots=&teamBy=&rapidMinutes=&format=json|csv`
  returns the same numbers (CSV: one line per row, then the total), and `GET /api/review-costs/runs/{runId}` one PR's
  rounds, with `otherCostUsd`, any run cost outside every round. A window holds at most the newest 5,000 runs
  (`truncated`).

The optional nudges of #276 (a per-author push debounce and a weekly team summary) are not built yet.

## 10. Changing the workflow

The workflow is `server/Application/Review/Workflows/pr-review.yaml`. It is embedded in the review engine
assembly (`src/Antiphon.Server.Review`, which compiles `server/Application/Review` and `server/Infrastructure/Review`),
so changing it means editing that file and rebuilding. To change it for one instance without a fork, use
an overlay (below). Each run keeps the version of the workflow it
started with (stored by hash), so a change applies to new runs only. The run page's Workflow tab
shows the pinned graph and its hash. Choose **Validate** to check it against the server's graph and
execution rules. Error and warning counts appear on affected steps and routes. Select a location
in the validation results to open its section and focus the node inspector. Diagnostics without a
graph location remain in the results panel.

Select a node to see its authored parameters and effective policy under current server settings.
The inspector identifies an instance failure override, a repository gate rule, a value authored in
the workflow revision, or a step default.

Choose **Edit workflow** to open a local draft, then select a step. Edit the description or, when
supported by the step, its chain, failure action, fallback route and output declarations. The
canvas shows the pinned execution with diagnostic markers for the draft. Validation runs
after a short pause as you edit, or immediately when you choose **Validate**.

Drafts stay with their run and pinned revision as you navigate within the same browser tab.
Choose **Discard draft** to clear the preview. The draft lives in memory for the current page
session.

#### Editing the workflow graph

A draft can also change the graph. Choose **Draft** above the canvas to see the edited graph. It
opens by itself once the steps or routes differ from the pinned run; **Pinned run** shows the run
overlay again. For the selected step:

- **Add step** adds a catalogue step, a gate or a wait to a section. A step's id is fixed once
  added: to rename a step, add a new one, rewire its routes and delete the old one.
- **Delete step** asks first, then removes the step with its routes and section entry. The entry
  step (id `intake`, running `Intake`) cannot be deleted; a save refuses any other entry with
  `workflow_entry_fixed`.
- **Move up**, **Move down** and **Move to section** reorder steps.
- **Routes** lists the step's outgoing routes. Change a route's target or label (one of the step's
  outcomes, or unlabelled), set an **Iteration limit** and optionally choose the **Overflow gate** that opens over
  it for a live run, remove a route, or **Add route**. Validation flags an outcome with no route
  (`missing-successor`), or a label the step cannot take (`unknown-output`).

A saved revision applies to new runs at instance or repository scope. Runs already in flight keep
the revision they started with. When `Review:WorkflowEditors` lists logins, only those may save for
all repositories; the save panel disables that scope for everyone else. If someone saved at the same
scope after you started editing, **Save revision** is refused as a conflict: open the newest revision
to start again, or choose **Save anyway**.

**Nodes** have a `kind`:
- `code`, `decision` and `completion` run a step named by `run`;
- `gate` waits for a person;
- `wait` parks the run until a code-host event (`on: [push, merge, close, base-moved]`, plus
  `recheck`);
- `fan-out` and `join` run the reviewers and gather their results.
- `prompt` asks a completion model for a short structured answer (see
  [Writing a PR overview with a Prompt node](#writing-a-pr-overview-with-a-prompt-node)).

Params that work today:

| Param | Kinds | Effect |
|---|---|---|
| `run` | code, decision, completion | The step to run (table below) |
| `outputs` | code, decision | The outcomes the step can take. The validator checks declared outputs and routes against the registered step. |
| `onFailure` (`stop`), `fallback` | work nodes | `continue` goes on, taking `fallback` as the step's outcome if one is set |
| `chain` | decision, completion | The model chain to use |
| `inputs`, `summaryTemplate` | Publish | Declared outputs and optional Markdown for the PR summary |
| `decisions` | gate | Any of `approve`, `another-round`, `close` |
| `gateKind` | gate | `ReviewGate`, `ApprovalGate` or `MergeGate` |
| `optional` | gate | Lets `Review:Policy:GatesOff` switch the gate off |
| `title` | gate | A custom gate's readable name in run lists and the run header; without it the gate shows as `Gate <node-id>` (CARD-2214) |
| `on` | wait | The events that end the wait |
| `waitsOn` | wait | Who the wait is for in the `ShowCost` footer's waited time and the `duration.waited.*` slots (GitHub #194): `author` (the default), `human`, `ci` or `base`. A gate always waits on a person |
| `node`, `from` | fan-out, join | The reviewer node, and the fan-out to gather |

The YAML also accepts these params, but nothing acts on them yet:
- `queue`, `autoRetries` and `autoDecision` on gates;
- `timeout` on waits;
- `over` and `policy` on fan-outs;
- `role`, `output` and `runner` on agent nodes.

In **Edit workflow**, **Verify findings** accepts a draft timeout in whole seconds. Clear the value
to use the step default. Runtime deadlines require server support. A legacy wait value such as
`14d` is informational, and the wait ends when a configured event arrives.

**Edges:**
- `a -> b -> c` is a chain.
- `a[x|y] -> b` follows the edge when `a`'s outcome is `x` or `y`.
- The mapping form `{ edge: "a[x] -> b", maxIterations: 20, overflow: human-review, description: … }`
  limits a loop. Past the limit, a live run opens the optional overflow gate if configured. Otherwise the run closes with a `loop-limit` outcome naming the edge. Dry runs always close at the limit.
- An edge into `intake` starts a new iteration.
- Every cycle needs a gate, a wait or `maxIterations`.

**Steps available to `run`:** `Intake`, `Delta`, `SimpleChange`, `Categorise`, `SelectChecks`, `GroupChecks`,
`BuildPacks`, `CollateFindings`, `VerifyFindings`, `Publish`, `RouteAfterRound`,
`NeedsHumanApproval`, `BotApprove`, `RecordBaseDrift`, `CheckBaseMoved`, `BaseDriftCheck`,
`UpdateBranch`, `Merge`. Section 4 of design.md describes what each one does.

**Adding a gate** with the existing decisions and kinds needs YAML only. For example, this adds a
release sign-off after the merge gate that can be switched off per repo:

```yaml
  release-signoff: { kind: gate, gateKind: ApprovalGate, optional: true, decisions: [approve, close],
                     description: "A release manager signs off before the merge." }
edges:
  - merge-gate[approve] -> release-signoff        # replaces merge-gate[approve] -> base-moved
  - release-signoff[approve] -> base-moved
```

A new decision name, such as "approve with conditions", or a new gate kind needs code changes:
- the `ReviewGateDecision` or `ReviewGateKind` enum in `server/Domain/Enums/ReviewEngineEnums.cs`;
- the decision mapping in `ReviewService.cs`;
- the UI text in `client/src/features/review/run/gateRules.ts` and `reviewMeta.ts`.

**Adding a step** needs code:
1. Write a method `Task<NodeResult> MyStepAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution
   execution, CancellationToken ct)`. Return `NodeResult.Ok(outcome, summary, output)`: the outcome
   picks the edge. Model calls go through `DecisionChain` or `CompletionChain`, which you get from
   `walk.Services`.
2. Register it in `server/Application/Review/Workflows/ReviewWorkflowSteps.cs` with its kind,
   emitted outcomes and model chain contract. Optionally map it to a stage in `StageOf` in
   `ReviewWorkflowExecutor.cs`.
3. Add the node to the YAML with `run` and `outputs`, plus its edges.
4. Extend `tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowValidatorTests.cs` and
   `ReviewEndToEndApiTests.cs` to exercise the graph rules and actual outcomes.

`POST /api/review-workflows/validate` validates a graph, given as the JSON the run page's Workflow tab
uses. `GET /api/review-runs/{id}/workflow-policy` reads effective policy for that run's repository.
Pass `?revisionId=` to inspect another stored graph in the same repository context.

Choose **Compare with pinned workflow** while editing to see changed descriptions and parameters
next to their pinned values. Expand the pinned workflow details for its revision ID and hash.
The comparison is also available in fullscreen.

### An instance overlay (GitHub #81)

`Review:WorkflowOverlayPath` names a YAML file that changes the default graph rather than copying
it. Every new run applies it to the current default. So when an upgrade changes `pr-review.yaml`,
the next run picks up both the change and the overlay, with no merge by hand.

```yaml
extends: pr-review@3f2a9c1d0b7e    # the default it was written against; the hash part is optional
insert:                            # a node on an existing edge: packs -> note -> review
  - node: note
    between: "packs -> review"
    section: intake
    definition: { kind: code, run: RecordBaseDrift, description: "An extra step." }
add:
  nodes: { my-gate: { kind: gate, decisions: [approve, close] } }
  edges: [ "my-gate[approve] -> base-moved" ]
remove: [ record-drift ]           # the node, its edges and its place in a section
removeEdges: [ "merge-gate[approve] -> base-moved" ]
override:                          # the keys given replace the node's; the rest are kept
  categorise: { onFailure: stop, description: "Categorise, tuned here." }
```

- Every operation names its anchors. A missing anchor, such as a node removed or renamed upstream or
  an edge that is gone, is a conflict. So is a result that fails validation. Then no graph is made.
  New runs keep the last good overlaid graph, and the server logs one warning with the conflicts.
  Fix the overlay to move on.
- An overlay whose `extends` hash is older than the current default is applied again. If that is
  clean, the server logs that it was carried forward.
- Each overlaid graph is stored as a workflow revision named
  `pr-review+overlay <overlay hash> on <default hash>`, so both hashes are on record. Runs pin it
  like any revision. Nodes the overlay adds, inserts or overrides carry `overlay: added`, `inserted`
  or `overridden`, which the Workflow tab shows with their other parameters.
- GitHub #174 adds four operations, for the instance overlay and the layer bundles' `workflow.yaml` alike:

  ```yaml
  set:                              # one field of a node: a param, or description / run / kind
    "verify.onFailure": stop
    "review.params.maxReviewers": 4             # a dotted param path ("params." is optional)
    "reviewer.params.runner.labels": [review, gpu]   # each further dot goes into a mapping param
  skip: [ conventions ]             # bypassed: its incoming edges go to its one successor; the run records it as skipped
  replace:                          # the node's whole definition, keeping its id and edges
    verify: { kind: completion, run: VerifyFindings, chain: completions-deep }
  insert:                           # a sub-path on one edge: packs -> lint-a -> lint-b -> review
    - nodes: [ lint-a, lint-b ]
      between: "packs -> review"
      section: intake
      definitions: { lint-a: { kind: code, run: RecordBaseDrift }, lint-b: { kind: code, run: RecordBaseDrift } }
  ```

  Only a node with exactly one outgoing edge can be skipped. In a layer stack, changed nodes also carry
  `overlayLayer: <layer>`, the layer that changed them last, and an unknown operation is a conflict.
  A `set` key is `node.field` (`description`, `run`, `kind`, or a param) or, GitHub #81 follow-up, a dotted param path
  `node.params.name[.key...]`: each dot after the param goes into a mapping (missing ones are created), so a layer changes
  a model, a reviewer count or a budget without restating the node. A path through a param that is not a mapping is a
  conflict. A skipped node is recorded on the run with the layer that skipped it (`configBundles.skippedNodes`).
- A node runs a registered step, or it is a command node (CARD-2424, GitHub #81). Static analysis that CI already ran is one such step: insert `{ kind: code, run: AnalyseSarif, onFailure: continue }` on `"group -> packs"` (GitHub #80, see `Sarif` in section 8).

  A `kind: command` node runs an analyzer itself, on a detached worktree of the iteration's pinned head:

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

  It starts nothing unless both `Review:CommandNodesEnabled` and `Review:ScriptExtensionsEnabled` are true; both default to
  false, and the node then ends `FailedContinued` with `command-nodes-disabled` or `script-extensions-disabled`.
  `executable` is an absolute path that must also be in `Review:ScriptAllowedExecutables` when the node runs. `arguments` is a
  list of at most 16 quoted strings with no shell; the placeholders are `{checkout}`, `{scratch}` and `{headSha}`. Stdin is
  empty, stdout and stderr are capped at 16 KiB, and `output` (`sarif`, `findings` or `jsonl`) says how stdout becomes
  findings for collate (group `command:<node>`). `timeout` is 1 to 30 seconds (default `Review:CommandTimeoutSeconds`, 10), and
  an exit outside `acceptExit` (default `[0]`) discards stdout. An omitted `onFailure` is `continue` for this kind, so a refused,
  failed or timed-out command never stops the review. A shell string (`command`, `shell`) and a runner label (`runner`,
  `label`) are validation errors: choosing the runner and its toolchain is CARD-2216. The isolation boundary is in
  [Command nodes](http-extensions.md#command-nodes).

  Keep `onFailure: continue` on the `AnalyseSarif` node. The step does not tolerate malformed SARIF: bad JSON, a non-numeric `region.startLine` or a non-string `ruleId` throws while the file is parsed, and the node fails at once (it does not hang). With `onFailure: continue` the node ends `FailedContinued`, the packs carry no static-analysis section, and the model review goes on and posts as usual. Without it, one broken SARIF file from CI fails the whole run. A missing file, an empty code scanning listing, or a code scanning answer of 404 or 403 is not a failure: the step notes "Not run".

### Configuring the PR review summary

In a run's Workflow tab, choose **Edit workflow**, select **Publish**, and turn on **Declare Publish
inputs** to choose the producers. **Validate** checks the draft, including whether the required
producers run before Publish. Turn the switch off to restore the default input lookup.

Add the following parameters to the existing **Publish** node in the embedded workflow. Keep the
existing edges and the other nodes.

```yaml
  publish:
    kind: code
    run: Publish
    description: Post findings with review context.
    inputs: [collate, verify, categorise, select]
    summaryTemplate: |
      {{defaultBody}}

      {{blastRadius}}

      {{categories}}

      {{selectedChecks}}
```

The input list uses case-sensitive node IDs. Supply exactly one node running `CollateFindings` and
one running `VerifyFindings`. Both must precede Publish on every path in the same iteration, and
Verify must use the same Collate result. Publish fails before saving or posting findings if either
required output is unusable or Verify kept an ID outside that Collate result. A skipped or degraded
Verify can still supply a usable result. Omitting `inputs` preserves the original lookup for pinned
workflows.

A `Categorise` or `SelectChecks` node is optional. Their sections use the latest preceding
top-level output of that named node in the current iteration, or show **Unavailable** if the node
was bypassed or produced no usable output. Trigger-based selections from a degraded Select are
included. `blastRadius` and `categories` show the cumulative scores and category union from the
run page. `categorisation` shows the declared Categorise node's change kind, scores and categories
for this iteration.

| Slot | What it inserts |
|---|---|
| `{{run.title}}`, `{{run.subject}}` | PR title and repository/PR label |
| `{{round}}`, `{{iteration}}` | Current numbers |
| `{{defaultBody}}` | Standard heading and finding sections, with the below-bar count and verification note when present |
| `{{findings}}` | Inline and summary-only finding lists |
| `{{verification}}`, `{{belowBar}}` | Verification note and below-bar count, when present |
| `{{categorisation}}`, `{{selectedChecks}}` | Context from the corresponding declared producer |
| `{{blastRadius}}`, `{{categories}}` | Cumulative blast radius and categories |
| `{{cost.total}}`, `{{cost.actual}}`, `{{cost.estimated}}` | GitHub #114. Run cost so far: everything, then billed (`actual`) and API-equivalent seat cost (`estimated`, D-20) shown apart. Needs `ShowCost` |
| `{{cost.round}}`, `{{cost.iteration}}` | Cost of this round's iterations, and of this iteration. Needs `ShowCost` |
| `{{cost.byStage}}`, `{{cost.byModel}}` | Section slots: actual and estimated cost and calls per workflow node (with its models), or per model (with input and output tokens). `CostLayout` picks a list or a table. Needs `ShowCost` |
| `{{tokens.input}}`, `{{tokens.output}}`, `{{calls}}`, `{{models}}` | Token totals, the number of model calls (a model-call cache hit is not a call), and the models used. Needs `ShowCost` |
| `{{duration.sinceStart}}`, `{{duration.iteration}}` | Wall-clock time since the run, and this iteration, started (`45s`, `3m12s`, `1h02m`). It includes the time the run waited for the author or a person, so it is not how long the review took. `{{duration.run}}` is an alias of `{{duration.sinceStart}}` |
| `{{duration.work}}` | GitHub #194. The time the engine's own steps ran, from the stored node executions: steps that overlap (parallel reviewers) count once; wait nodes (`await-fixes`, `await-merge`), gates (`merge-gate` too) and the gaps between steps, where the run sat queued, are left out. A step still running counts up to now |
| `{{duration.models}}` | GitHub #194. The part of the work spent in model calls: decision and completion chain calls from their stored start and latency, and each other step that made a call (a reviewer) from its own start and end. A model-call cache hit is not a call |
| `{{duration.waited}}` | GitHub #194. The time spent in wait nodes and gates, all parties together. An open wait or gate counts up to now |
| `{{duration.waited.author}}`, `{{duration.waited.human}}`, `{{duration.waited.ci}}`, `{{duration.waited.base}}` | GitHub #194. The waited time by who was waited on: a gate waits on a person (`human`); a wait node on its `waitsOn` param, else on the author (`await-fixes` and `await-merge`). Nothing in the default workflow waits on CI or the base, so those are `0s` unless a wait node says `waitsOn: ci` or `waitsOn: base` |
| `{{runLink}}` | The run link (`Review:PublicBaseUrl`); a template that places it gets no second link appended. Empty without a public URL |
| `{{verdict.label}}`, `{{verdict.emoji}}` | GitHub #278. The round's verdict: `BLOCKERS` ❌, `MAJOR` ⚠️, `MINOR` 💬 (minors or nits only) or `CLEAN` ✅ on the summary. The emoji follow `Review:Policy:SummaryLayout:Emoji` when set; server-written |
| `{{counts.blocker}}`, `{{counts.major}}`, `{{counts.minor}}`, `{{counts.nit}}`, `{{counts.open}}` | GitHub #278. The open findings by severity: this round's posted ones and the ones still open from earlier rounds |
| `{{counts.fixed}}` | GitHub #278. The findings this round's fix check closed |
| `{{run.url}}`, `{{run.link}}` | GitHub #278. The run page's bare URL, escaped for an HTML attribute (for `<a href="{{run.url}}">...</a>`), and a ready HTML link, `<a href="...">Antiphon review</a>` (a Markdown link does not render inside `<summary>`). Without a public URL, empty and plain `Antiphon review` |
| `{{pr.number}}`, `{{repo}}` | GitHub #278. The PR number (`#123`, empty without a PR) and the repository |
| `{{fixCheck}}`, `{{stillOpen}}` | GitHub #278. Section slots: the fix check's verdicts (GitHub #115) and the findings still open from earlier rounds (GitHub #200), which before only `{{defaultBody}}` carried. Empty when there are none |
| `{{human.reasons}}` | CARD-2501. Section slot, always empty on Publish: the human verdict never shows here, because the needs-human question runs after Publish. It is accepted so one template text can serve Publish and the bot approval. In a summary layout title (GitHub #278) it is the short form instead, a few words per reason ([summary-layouts.md](summary-layouts.md)) |
| `{{cost.footer}}`, `{{costDetails}}` | GitHub #278. Section slots: the `ShowCost` footer (its headline and the collapsed Cost and cache details, GitHub #233), or the collapsed block alone, for an authored body, which otherwise gets no footer. Need `ShowCost` `summary` or `footer` |
| `{{reviewers.calls}}`, `{{reviewers.turns}}`, `{{reviewers.toolCalls}}`, `{{reviewers.activity}}` | GitHub #201. The reviewer calls that counted their agent turns and tool calls (one-shot `cli` and `api` reviewers), their turns and tool calls, and the footer's one-line summary (`3 calls, 41 turns (max 27: correctness), 38 tool calls (Read 22, Grep 14, Glob 2)`, or `none`). Needs `ShowCost` |
| `{{reviewers.prefixHits}}` | GitHub #162 follow-up. Per reviewer call, the part of the shared prompt prefix its first turn read from the provider's cache and that turn's cache read and write (`security 0 of 14.5k tokens (first turn 0 read, 36.8k written); data-loss 14.5k of 14.5k tokens (...)`, or `none`). Needs `ShowCost` |
| `{{reviewers.context}}` | GitHub #172 follow-up. The latest iteration's context metrics from its collate: the context plan's mode and shared section over the groups, the packs' tokens, the reviewers' prompt-cache read and write and prefix hit, and their reads with the reads the plan avoided (`plan rules: shared 9.9k x 4 groups = 39.6k extra; packs 120.0k tokens; prompt cache 80.0k read, 160.0k written; reads 6 (1 of files the pack held, 5 outside it), 9 avoided`, or `none`). Needs `ShowCost` |
| `{{reviewers.callouts}}` | GitHub #201. Section slot: one entry per reviewer call at or over `CostTurnsWarnAt` turns or capped, with its tool calls, file reads, reads of files not in the pack and a transcript link, or **None**. Needs `ShowCost` |
| `{{decisions.escalations}}` | GitHub #132. Section slot: each decision answer a later chain entry gave (GitHub #104 traces), with its stage, question, the providers it was handed off from and the model that answered, or **None**. `CostLayout` picks a list or a table. It shows no per-escalation cost; the `ShowCost` footer gives the escalated calls' extra cost when they were stored (GitHub #128). Needs `ShowCost` |

The usage slots (GitHub #114) are filled by the server from the usage already stored on the run's
node executions. The `duration.*` slots are not cost figures: they render whatever `ShowCost` is. Rendering them never calls a model. Publish runs before route and decide, so the
figures are the cost **up to publish**, and the breakdown headings say so. Amounts have 2 decimal
places, or 4 under 0.01, behind `Review:Policy:CostCurrencySymbol` (amounts are USD). The
`cost.*`, `tokens.*`, `reviewers.*`, `calls`, `models` and `decisions.escalations` slots render only when `Review:Policy:ShowCost` is
`summary` or `footer` for the repo. While it is `off` they render empty, and the execution records
a warning. All the new slots pass template validation either way.

Put each section slot on its own line. Place exactly one `{{defaultBody}}` or `{{findings}}` in
visible top-level Markdown text, outside code, HTML and links (or inside the one folded block described
below). The template is limited to 8 KiB
in UTF-8. Authored summaries use LF line endings and have a 48 KiB final limit that includes
the run link. An invalid or oversized template uses the standard layout with the same literal
escaping and records a warning on the execution. When that layout needs to be shortened,
Publish omits whole finding entries and adds a notice. The omitted findings remain in Antiphon.
The engine still decides which findings are posted and where. A summary is posted only if at
least one finding qualifies and the code host accepts reviews on the PR. A configured public run
URL is added once after rendering, unless the template places `{{runLink}}` itself, and is also
appended to each inline comment. A summary that renders empty (for example a template of only
`{{findings}}` on a round whose only news is the fix check) is never posted as an empty review:
with inline comments the review gets the standard heading, and with none nothing is posted and the
execution records a warning (GitHub #135).

The coverage slot can sit inside one folded block (CARD-2501, GitHub #278). The opening line is exactly
`<details><summary>LINE</summary>`, the closing line is exactly `</details>`, and each has a blank line after it.
LINE holds only authored text, inline slots (all server-written) and inline formatting tags (`a`, `b`, `code`,
`em`, `i`, `kbd`, `s`, `span`, `strong`, `sub`, `sup`), each closed on the line. No other `details` or
`summary` tag may appear between the two lines. Without them, the coverage slot must meet the rule above. A Markdown link does
not render inside `<summary>`, so link the run with `<a href="{{run.url}}">` or place `{{run.link}}`. Inside the block, a slot value's unbalanced
details tag (a model-written `</details>` in a fix-check citation, a carried finding or an advice title) is made inert, and a
fence the value leaves open is closed, so the block ends only at its own `</details>`. A server-written block such as
`{{costDetails}}` is kept. Templates without such a block render as before, byte for byte. A gate template cannot fold its
coverage slot.

```yaml
    summaryTemplate: |
      <details><summary>{{verdict.emoji}} <a href="{{run.url}}">Antiphon review</a> · round {{round}} · {{verdict.label}} · {{counts.open}} open</summary>

      {{findings}}

      {{fixCheck}}

      {{stillOpen}}

      {{costDetails}}

      </details>
```

#### Gate round summary and approval body (GitHub #135)

Publish runs before route and decide, so its summary cannot say whether a person must approve.
When a gate that waits for a person opens (an approval gate or a review gate, not the merge gate),
the gate posts a round summary as a PR conversation comment, because the code host cannot edit a
review that is already posted. It posts once per gate, when the gate opens. The default reads:

```
**Antiphon review**, round 2 (iteration 3): no open findings (F1 fixed in `abc1234`).

A human approval is still required because:
- the PR is large (size XL, LargeSizes)
- check persistent-data requires a human

Waiting on @acme/payments. [Open the gate in Antiphon](<https://antiphon.example/reviews/...>)
```

GitHub #200: the outcome lists every still-open finding raised in an earlier round, with this
iteration's fix verdict, for example `2 open findings above the bar (F1, F5); F4 fixed; carried
from round 1: F1 major, fix not verified (p=0.60); F5 minor, not fixed (p=0.87)`. A carried
finding that does not block says why (`, below round 2's bar (Rounds:CarryForward currentRound)`
or `, advice, below the approval bar`), and with one listed the outcome reads "no open findings
above the bar" rather than "no open findings". Route's summary and its output (`carried`,
`carryForward`) and the publish summary's "Still open from earlier rounds" line list the same
findings by the same rule, so the text and what blocks agree.

The same gate sets `antiphon/approval` to pending with the short reasons, for example
`Human approval: XL size; persistent-data check`, cut on a whole character with an ellipsis at
GitHub's 140-character limit, and with the run page (where the gate is decided) as its target URL.
When the gate is decided, the decision is posted once: `approved by lee`, `lee asked for another
round (round 3)` with the steer, or `closed by lee`. The decision commits under the run's write
lock while the gate is still open, so a second decision is refused (409 `review_gate_decided`) and
posts nothing. A dry run posts none of these. It records the pending status and the round summary
among its `dryRunWrites` (kinds `status` and `comment`) and ends Closed at the gate. A host without
conversation comments gets the status only.

A gate node's `summaryTemplate` replaces the default round summary. It uses the Publish template
grammar, with exactly one standalone `{{defaultBody}}` or `{{gate.reasons}}`:

| Slot | What it inserts |
|---|---|
| `{{run.title}}`, `{{run.subject}}`, `{{round}}`, `{{iteration}}`, `{{runLink}}` | As in Publish |
| `{{round.outcome}}` | The round's outcome: no open findings, with the findings the fix check closed and their commits, or the open findings above the bar by key |
| `{{gate.kind}}` | `approval gate` or `review gate` |
| `{{gate.reasons}}` | Section slot: why a person is needed, one list item per reason, as literal text |
| `{{gate.team}}` | The owning team: `@org/team` for a GitHub team, otherwise the team key without `@`; empty when the gate has none |
| `{{gate.link}}` | `[Open the gate in Antiphon](<run link>)`; empty without `Review:PublicBaseUrl` |
| `{{defaultBody}}` | The default round summary |
| `{{verdict.label}}`, `{{verdict.emoji}}`, `{{counts.*}}`, `{{run.url}}`, `{{run.link}}`, `{{pr.number}}`, `{{repo}}`, `{{human.reasons}}`, `{{cost.total}}` | GitHub #278. As in Publish; the verdict is `HUMAN REQUIRED` 👤 (or `BLOCKERS` ❌ with an open blocker), the counts are the open findings above the bar, and `{{human.reasons}}` is the reasons in a few words each |

```yaml
  human-approve:
    kind: gate
    queue: owning-team
    decisions: [approve, another-round, close]
    summaryTemplate: |
      Round {{round}}: {{round.outcome}}.

      {{gate.reasons}}

      Waiting on {{gate.team}}. {{gate.link}}
```

When no person is needed, the bot approval carries the GitHub #117 rationale. The bot-approve
node's `summaryTemplate` replaces the approval body, with exactly one standalone `{{defaultBody}}`
(the fixed first line `Approved by Antiphon: round N is clean and no rule needs a human.`, the
GitHub #198 structured rationale block unless `Approval:RationaleDetail` is `minimal`, and any
advice list) and the section slot `{{approval.rationale}}` (empty when no rationale is configured),
plus `{{run.title}}`, `{{run.subject}}`, `{{round}}`, `{{iteration}}` and `{{runLink}}`. GitHub #278 adds
the shared slots (`{{verdict.label}}`, always `APPROVED`, `{{verdict.emoji}}`, the `{{counts.*}}` of the advice it approved over,
`{{run.url}}`, `{{run.link}}`, `{{pr.number}}`, `{{repo}}`), `{{cost.total}}`
and the section slots `{{cost.footer}}` and `{{costDetails}}` (empty unless `ShowCost` is `summary` or `footer`). CARD-2501 adds the
section slot `{{human.reasons}}`: the reasons this iteration's needs-human question recorded, one literal list item each. It is empty
when none were recorded, which is the case for every bot approval in the default workflow. The approval body may fold its
`{{defaultBody}}` the way a Publish template folds its coverage slot. An authored
approval body gets no `ShowCost` footer unless it places one of those. Workflow validation rejects an invalid gate or approval
template (`invalid-summary-template`); at run time an invalid or empty one falls back to the
default with a warning on the execution.

Antiphon never posts an empty-bodied review, comment or reply: every code-host write that carries a
body skips and logs one that is empty or only whitespace (logger `Antiphon.Review.CodeHostPosts`).

The executor polls eligible work every 10 seconds by default. If a worker disappears after
committing Verify, another worker can claim the Running review after the lease expires
(300 seconds by default) and continue to Publish from that committed result. An executor error
that marks the run Failed leaves it outside the poll. Refresh retries a failed run.

### Writing a PR overview with a Prompt node

A `prompt` node asks a completion model for a short structured answer and hands it to Publish. The
worked example [examples/pr-review-with-overview.yaml](examples/pr-review-with-overview.yaml) is the
embedded workflow plus one node, `compose-summary`, between `verify` and `publish`:

```yaml
  compose-summary:
    kind: prompt
    inputs: [collate, verify, categorise, select]
    chain: completions-cheap
    onFailure: continue
    outputSchema: { summary: string }
    prompt: |
      Write two short plain-language sentences about this change and its risk.
      Use {{input.categorise}} for the change kind, risk scores and categories, ...
  publish:
    kind: code
    run: Publish
    inputs: [collate, verify, categorise, select, compose-summary]
    summaryTemplate: |
      {{defaultBody}}

      {{composedText}}
edges:
  - intake -> delta -> ... -> collate -> verify -> compose-summary -> publish -> route
```

To use it, either copy the node, the Publish parameters and the edge into `pr-review.yaml` and
rebuild, or build it in the Workflow tab's editor (see [Editing the workflow graph](#editing-the-workflow-graph)):

1. Choose **Edit workflow**, select **verify**, and under **Add step** choose **Prompt (a model writes
   text)** with the step id `compose-summary`. A new Prompt starts with `onFailure: continue` and one
   `summary` output field.
2. In its inspector, fill **Prompt inputs** (step ids, in order), tick **Prompt context** keys, set
   **Timeout (seconds)** if needed, adjust **Output fields**, and write the **Prompt**.
3. Reroute `verify -> compose-summary -> publish` in the route fields.
4. Select **publish**, turn on **Declare Publish inputs**, choose the Prompt under **Model-written
   overview**, and write the **Summary template** with `{{composedText}}` where the overview goes.
5. Choose **Validate**. An error that names a field (an undeclared `{{...}}` token, a bad timeout or
   context key) shows on that control. Then save the revision as for any other edit.

Editing and validating make no model call. A pinned run's Workflow tab shows a Prompt node's fields
read-only (its parameters and the input and context blocks it was given).

**Fields.** A Prompt node has no `run`. It accepts only these fields; anything else is a validation error.

| Field | Rule |
|---|---|
| `inputs` | Up to 8 node IDs, not the node itself. Each must run before the Prompt on every path in the iteration. An earlier Prompt is a valid input. |
| `context` | Optional list of run facts, each once, from the closed list `diff` and `findings`; any other key is a validation error. `findings` needs collate and verify nodes in the workflow. |
| `timeout` | Optional whole seconds, 1 to 600, for the context fetch and the whole chain. Default 120. Never more than the executor lease less 10 seconds. |
| `chain` | A completion chain; `completions-cheap` by default. |
| `onFailure`, `fallback` | As for other work nodes; `stop` by default. |
| `outputSchema` | 1 to 8 fields, each `string`, with identifier names. |
| `prompt` | Up to 8 KiB. The only `{{…}}` tokens allowed are `{{input.<id>}}` for declared inputs and `{{context.<key>}}` for declared context keys. |

**Input blocks.** Each input goes to the model as a separate data block named `input.<id>`, and
`{{input.verify}}` in the prompt becomes the words "the input.verify block": data is never
pasted into the instructions. The server adds fixed instructions to treat every block as evidence.
Blocks carry projections only: Collate gives counts, Verify gives kept/dropped counts and its
status, Categorise gives the change kind, the six scores and the categories, and Select gives the
selected checks' IDs and titles, and an earlier Prompt that succeeded gives its schema fields in
order. A producer with no usable output, or any other step, shows `[Unavailable]`.

**Context blocks.** Each declared `context` key adds a block named `context.<key>`, after the input
blocks. `diff` is the iteration's pinned base-to-head diff, up to 24,000 characters cut at a line;
a diff the host refuses is `[Unavailable]`. `findings` is the severity, path and title of each
finding Verify kept that clears this round's bar and nit budget, in Publish's order, up to 8,000
characters. It uses the finding's own flags for the bar bypass; a check's flags and findings
already posted in an earlier pass are not applied. All blocks together are capped at 40,000
characters, cut at whole records with `[Truncated]`.

**Output contract.** The server appends the schema requirement: exactly one JSON object, the
declared keys each once, each a nonblank string of up to 2,000 characters, nothing before or
after it. Any other answer is rejected and the chain moves to its next provider.

**Failure and the legacy body.** The node fails when the chain is exhausted, a request is
rejected, or the context fetch and the whole chain run past the node's `timeout` (default 120 seconds),
never more than the executor lease less 10 seconds. A timeout fails as "gave no answer within Ns"
and keeps the spend of the calls made before it; the cut call is listed as `Cancelled`. A server
shutdown is not a failure: the node goes back to pending and runs again. A push that starts a new
iteration while the Prompt runs discards its answer: the row shows skipped ("superseded by iteration
N"), is not charged, and nothing is posted for the old head. GitHub #328: another status change during
the step (the run re-queued or parked by another writer) also discards the answer, but the row goes back
to pending ("interrupted: ...") and runs again when the walk resumes; nothing after it runs first.
With `onFailure: continue` it shows failed-continued and the run goes on; with `stop` the review
fails. Publish uses only the latest Prompt row in the same iteration, and only if it succeeded.
Otherwise it posts exactly today's body.

**Publish.** In Publish `inputs`, a bare `compose-summary` reads the `summary` field and
`compose-summary.<field>` reads another declared field; naming an undeclared field is the
`unknown-prompt-output` error. `{{composedText}}` is valid only when a Prompt is bound. The text
appears once under a fixed **Model-written overview** label naming the model and provider: at the
slot, at the end when the template omits the slot, or after the header when there is no
template. It is written as literal text, so HTML, mentions and links stay inert. A clean round or
a host that does not take reviews still gets no review.

**Cost and storage.** Every call is charged to the node's spend and the run total, including a
paid answer the schema rejected. The label credits the call that was accepted. The node stores
only the accepted values and per-call metadata: provider, outcome, model, tokens, cost, cost
basis and latency. The prompt, the input data and raw model responses are never stored.

## 11. Check that it works

1. `GET /health` answers.
2. `GET /api/review-polling` lists your repos, and after the first pass `lastPass` shows `ok: true`.
3. Open a test PR, with the `RequireLabel` label if you set one. Then click **Check GitHub now** on
   the runs page, or comment `/antiphon review` on the PR.
4. On the run page, watch the steps go through intake, review, publish, and then the decision. On
   GitHub, the PR gets a review from the App's bot and the two `antiphon/*` statuses.
5. For an automated live check, run the command below with your scratch PR number. Label the PR
   `antiphon:live-check` and `antiphon:skip`. The test keeps the merge gate on.

   ```sh
   scripts/antiphon review-live-github --pr 123 --repo acme/widgets --vault-item "GitHub App - acme-review"
   ```

In `Development`, `POST /api/review-runs/demo` fills the UI with demo runs, so you can look around
before connecting GitHub.

## 12. Not built yet

These are in [design.md](design.md) but not in the code:
- Webhooks; polling is the only trigger.
- Sign-in with anything but GitHub, and checking who may decide a gate by team or trust. Sign-in
  checks repo access only.
- Gate queues by team.
- A repository `.antiphon/review/` bundle is read when `Review:Layers` is on (`workflow.yaml` as that layer's overlay; `checks/`, `prompts/reviewer.md`, and `policy.yaml` stay with the readers that already own them).
- Saving workflow edits from the UI.
- When `Review:WorkflowOverlayPath` extends an older default, a clean three-way result activates and a conflict or a low-confidence agent merge opens a gate (approve, edit, or reject) while runs keep the last good graph; the audit is a `ReviewSourcePinEvent` (method, confidence, approver) and there is no pull request. A `kind: command` node runs an allowlisted executable against the pinned head; it starts nothing unless `Review:CommandNodesEnabled` and `Review:ScriptExtensionsEnabled` are both true (both default off), and an omitted `onFailure` continues.
- Learn proposals and escalated disputes as gates.
- Seat decision providers.
- AI conflict resolution when updating a branch.
- Check runs.
- Dismissing the bot's GitHub approval when a new round starts.
