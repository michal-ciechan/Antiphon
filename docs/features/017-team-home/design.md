# 017: Team home - delivery flow, approvals and environments for a team

Status: decided 2026-12-12 (analysis plus an owner grilling), not started. Phases are GitHub issues (see [Phases](#phases)).

Antiphon can review a PR as a team, but it can't yet run a team's delivery. The review engine already has people, teams,
queues, SLAs and personal notifications (asks). The rest of the app (cards, agent tasks, landing, the home page) was
built for one operator, stops at merge, and has no previews. This feature gives a team one repo-defined delivery flow
from shaping to production, shown on a personal home page that answers three questions: **what needs me**, **where are
my changes**, and **what is my team doing**.

The analysis behind it walked today's screens as scored scenarios, using the repo's own Storybook (130 stories rendered
headlessly on mock data). The screenshots used here are in [`screens/`](screens/).

## Decisions (owner grilling, 2026-12-12)

| # | Question | Decision | Recommended |
| --- | --- | --- | --- |
| D1 | How does a team run Antiphon? | **One shared server per team or org.** Everyone signs in. Each person's agents run on their own or shared runners that phone home, as server2's runner does today. | same |
| D2 | Identity for the whole app | **GitHub sign-in plus a second, non-GitHub login.** One login covers every route, including cards, agent tasks and fleet pages, which today always act as the seeded admin. | GitHub only |
| D3 | Who signs in and approves | **Developers only for now.** Designer, QA and product roles come later. | developers, designers and QA |
| D4 | What `/` shows | **The team home.** The operator's files cockpit is one click away (a tab or `/cockpit`). | same |
| D5 | Flow shape | **Named flows per work type** (feature, hotfix, docs, release, ...). Each declares its own stage list. | one flow whose stages skip by rule |
| D6 | When a person must approve architecture | **Repo rules decide**: paths such as domain, migrations or public API; size; an `arch` label. Every other plan gets a recorded agent architecture review and proceeds. | same |
| D7 | What a UI review approval blocks | **Nothing. UI review is advisory only.** Previews and an agent's visual check are shown; nobody is required to approve. | blocks merge |
| D8 | What "dev" and "beta" stages are | **Either, per stage.** A stage is a real deploy target (URL, deploy step, health checks) or a test lane on a pinned SHA, as Antiphon's own nightly and rc lanes are. | same |
| D9 | Who runs deploys | **Per environment.** Either CI deploys and Antiphon records it (GitHub Deployments or webhook) and gates promotion, or Antiphon runs the deploy command on a runner. | same |
| D10 | Rollback | **Antiphon proposes, a developer confirms.** A health regression raises a Rollback item with the evidence and the previous good release; one click runs it. | same |
| D11 | How Send agent to fix starts | **One click wherever findings or failures appear** (page, inbox, Telegram). A repo rule can make it automatic for chosen severities or test lanes. | same |
| D12 | Who fixes | **The agent that built the change**, resumed in its session or worktree. If that session is gone, the repo's default Code role. | same |
| D13 | What pushes to a phone | **All four:** needs my approval or answer; findings or failures on my change; a production health regression; my change reached production. | first three |
| D14 | Scenario book | **Report and flag.** Score drops and layout overlaps raise a review finding, not a hard block. | same |
| D15 | First phase | **Phase 1, Me.** | same |
| D16 | How a change gets its flow | **The intake agent picks one and records why** (title, paths, labels). A label, a card field or `/antiphon flow <name>` overrides it. | same |
| D17 | Team membership | **GitHub org teams, synced** (webhook or daily), plus CODEOWNERS for path ownership. Manual overrides in Antiphon win (review-engine design §12). | same |
| D18 | The non-GitHub login | **Trusted proxy header first:** Cloudflare Access, Tailscale serve, oauth2-proxy (#96). Generic OIDC follows. | generic OIDC first |
| D19 | Fleet trouble in Needs me | **Yes, as a Fleet section for operators** (dead sessions, held lands, stuck queues), with Attention's inline actions. Non-operators never see it. | same |

Standing rule that still applies: no human gate by default. A gate is a setting, overridable per layer, and every
automatic decision says why (owner rule, 2026-12-08). D6, D7 and D11 follow it.

## Jobs

The people are the **author** (opens changes, often through agents), the **reviewer** (architecture, UI or code), the
**team lead**, the **release owner**, and the **operator** who runs the agent fleet. `docs/product/user-stories.md`
covers the operator only and lists multi-user as "deliberately not stories yet". This feature replaces that line.

| Job | The person wants |
| --- | --- |
| J1 What needs me now? | Every approval, question and decision waiting on me, in one list, most urgent first |
| J2 Where are my changes? | Each change I own, its stage, who it waits on, and a one-click way to unstick it |
| J3 Fix what came back | Review findings or failed tests on my change, and an agent sent to fix them |
| J4 Approve a design early | Architecture feedback on the plan, revised in minutes, before code exists |
| J5 See what users will see | Rendered screens, Storybook stories and HTML examples, compared with before |
| J6 What is my team doing? | Work in flight by stage and by person, and what is stuck |
| J7 After merge | Dev and beta results, what waits for promotion, what is in production and how it behaves |
| J8 Be told at the right time | A ping for what needs me, a digest for the rest, quiet when nothing does |

## Today, scored

Each step is scored 1 to 5 on **simple** (few steps, little to remember) and **obvious** (you know where to look and what
to do). Pages without stories (Home, Attention, Inbox, Board, Thread) were scored from the code.

| Scenario | Steps today | Worst step | Verdict |
| --- | --- | --- | --- |
| S1 What needs me this morning? | `/` Needs you (3/2) · `/attention` (3/2) · Decisions badge (3/3) · `/review-queue` Mine (4/4) · `/inbox` (4/2) | Home's "Needs you" means any human, filtered by project, not person | 5 places, 2 personal |
| S2 My PR got findings, get them fixed | `/reviews` Waiting for me (4/3) · Findings tab (3/3) · send an agent (1/1) · recheck (4/3) | No action sends an agent to fix review findings | blocked at step 3 |
| S3 Approve a design before code | "To read" badge (3/2) · `/plans` (4/4) · `/thread` approve (3/2) · section comments and revision (2/2) | Hand back opens the Delegate modal; no section comments, no revision diff | approval yes, iteration no |
| S4 Review a UI change | find it (2/1) · see it rendered (1/1) · comment on a screen (1/1) | Text diffs only, nowhere | no previews |
| S5 Where is my change after merge? | stage (2/1) · dev and beta results (1/1) · promote or deploy (1/1) | Results stay in desktop JSON files and Telegram | not in the app |
| S6 Team lead: what is in flight? | Orchestrator pipeline (3/3) · `/reviews` sections (4/4) · both together (1/1) | Agent branches are not linked to PRs or review runs | two halves |
| S7 Tell me when something needs me | asks on chat (4/4) · decisions and blocked agents (3/2) · in the app (2/1) | No inbox count, no push | asks only |

What already works and is the model to copy: the review queue (Mine / My teams / All, working-time SLA, Take and Not me;
[`screens/review-review-queue--mine.png`](screens/review-review-queue--mine.png)), the review runs list's "waiting for
me" sections (#226), and asks' per-person delivery (#183).

### Layout defects found by the screenshots

Fix these in phase 1.

| Screen | Defect | Story |
| --- | --- | --- |
| Home tasks rail | Card identifier and state badge render on top of each other ("CARNEEDS DECISION") | `home-taskssection--rail` |
| Review run | Title column squeezed beside the toolbar: one word per line at 1440 px | `review-review-run--findings-as-author`, `--workflow-live` |
| Review run | The sticky "No replies drafted" bar covers the findings list and the gate panel | `review-review-run--findings-as-author` |
| Review queue | Actions column clipped ("Assign rand...") at 1440 px | `review-review-queue--mine` |

Also: the story "Pages/Home (Workflows)" renders the workflows dashboard, which is no longer the home page. Eight real
pages have no story: Home, Mobile home, Attention, Inbox, Board and card modal, Workflow detail, Thread, Plan reader.

## What exists, by area (facts from origin/master, 2026-12-12)

- **Identity.**
  - `CurrentUserMiddleware` always resolves the seeded admin.
  - `ReviewViewer` is the only real per-person identity: BYOA key, GitHub OAuth (`/api/review-auth/*`), the proxy header when `Review:AllowViewerHeader` is on, or `DefaultViewerLogin`.
  - `ReviewSignInGateMiddleware` lets a repository-scoped session reach only review routes.
  - Teams are configuration only (`Review:Viewers`, `Review:Layers:Teams`) plus CODEOWNERS on `ReviewSubject`. `ReviewService.GetQueueAsync` has a TODO for org sync.
- **Work items.**
  - `Card` has agent owners only (`OwnerSessionId`, `AssignedAgentId`), no human assignee or creator.
  - `AgentTask` callers are agent sessions.
  - `Ask` has login recipients. `Schedule` has `CreatorLogin`.
- **Waiting on a human**, nine places:
  - review gates (5 kinds)
  - asks
  - NeedsDecision cards
  - blocked agent tasks
  - card pipeline `WaitingForHumanReview`
  - legacy workflow gates
  - card completion acceptance
  - review configuration approvals
  - imported issues needing review

  Gates tell kinds of review apart only by gate kind, team key and reasons. Nothing models architecture, UI or code review.
- **Stage models**, four of them:
  - the review-engine graph (`pr-review.yaml`, overridable by `.antiphon/review/workflow.yaml`)
  - the card pipeline (`PipelineDefinition` in the database)
  - the board `WORKFLOW.md` (a prompt, no stages)
  - legacy `WorkflowTemplate`
- **Changes.**
  - Agent worktrees and land requests are not linked to PRs or review runs.
  - `GET /api/review-runs` has no author filter.
  - `GitHubMonitorService` is a placeholder.
- **Fix loops.**
  - fix-verify rechecks author pushes and reopens with "still present".
  - PR commands (`/antiphon recheck`, `accept`, `wontfix`).
  - Agent-side handoff, retry and refine.
  - File-review threads dispatch to a running agent (`POST /api/review/threads/{id}/dispatch`).
  - Nothing sends an agent to fix review-engine findings.
- **Notifications.**
  - Attention (about 67 kinds) is fleet ops, not per person.
  - Blocked, decision, escalation and incident notifiers ping every digest channel.
  - Asks are the only per-person channel: linked chat accounts, quiet hours, reminders, widening after 24 h, digest-only mode.
  - In the client: toasts, browser notifications only for "agent finished" and Critical alerts, no inbox count, no push.
- **Previews.**
  - Review decks (single-file HTML, including release kinds), the trace viewer, deliverable PDFs.
  - No screenshot, Storybook or UI preview generation for a change.
  - The repo has a contract-fixture Storybook screenshot chain (`docs/ui-screenshot-testing.md`).
- **After merge.**
  - No Environment, Deployment or Promotion entity.
  - nightly and rc results live in desktop JSON files (`last-complete-green.json`, `complete-green.json`) and Telegram.
  - Deploys are CLI commands (`deploy-local`, `deploy-server2*`, `promote-release`).
  - `StageOutcome` (`OrchestrationStage.Deploy`) and `AgentTaskRole.Test`/`Deploy` are the only server hooks.
  - Staging exists only for Antiphon itself (`docker-compose.server2-staging-server.yml`, what-if by default).

## The design

### Named flows in the repo (D5, D8, D16)

A repo declares its flows in `.antiphon/flows/<name>.yaml`, one file per work type. A flow can also come from the
team/org/instance layers. It is read at the base SHA and layered like `.antiphon/review/`. The existing
`.antiphon/review/workflow.yaml` stays the inside of the code-review stage, and the database `PipelineDefinition` stays
the inside of Build for agent work. A change keeps the flow revision it started on.

```yaml
# .antiphon/flows/feature.yaml
name: feature
default: true            # used when classification is unsure
stages:
  - id: shape            # card + plan
  - id: architecture
    review: architecture
    require-person: { paths: ["server/Domain/**", "**/Migrations/**", "docs/adr/**"], labels: [arch], size: ">600 lines" }
    otherwise: agent     # recorded agent architecture review (D6)
    approvers: { team: platform-arch }
    sla: 4h
  - id: build
  - id: ui
    review: ui
    when: { paths: ["client/src/**"] }
    preview: { storybook: changed-stories, screenshots: before-after }
    advisory: true       # D7: shown, never blocks
  - id: code
    review: code         # the review engine, .antiphon/review/
  - id: merge
  - id: dev
    environment: { kind: deploy, deployer: ci, checks: [smoke, e2e] }          # D8, D9
  - id: beta
    environment: { kind: lane, profile: rc, soak: 24h }                          # a test lane on a pinned SHA
    promote: { approvers: { team: payments-core } }
  - id: production
    environment: { kind: deploy, deployer: antiphon, command: "deploy-prod", watch: 2h }
    promote: { approvers: { team: payments-core } }
    rollback: propose    # D10
fix:
  auto: { findings: [blocker], lanes: [dev] }   # D11: optional automatic Send agent to fix
```

```yaml
# .antiphon/flows/hotfix.yaml
name: hotfix
match: { labels: [hotfix], branches: ["hotfix/**"] }   # hints for the classifier
stages: [build, code, merge, production]
```

**Classification (D16).** At intake the agent reads the card or PR (title, paths, labels, the `match` hints) and picks a
flow, recording why on the change. Overrides: a label `flow:<name>`, a card field, or the PR command
`/antiphon flow <name>`. A change whose flow is unsure gets the `default: true` flow and says so.

**Stage strip.** Every change shows its flow as a strip: done, current, waiting on a person, failed, skipped (a stage
whose `when` didn't match), not reached. The same strip appears on the home page, the change viewer, review runs and
cards.

### Team home (D4, D19)

`/` becomes the team home. A **Me / My team / Everyone** lens changes every pane at once. The operator's files cockpit
moves to `/cockpit`, linked from the menu.

- **Needs me**: one list over every place that waits on a person: review gates, asks, plan and architecture approvals, NeedsDecision cards, blocked agent questions, promotions and rollbacks.
  - Each item has a kind chip (Architecture, UI, Code, Decision, Question, Promote, Rollback), an SLA and an inline primary action: Approve, Answer, Open gate, Promote.
  - Operators also get a **Fleet** group with Attention's actions (D19).
  - Its count is in the menu on every page and on phones.
- **My changes**: each change I own (I authored it, or my agent built it), with its stage strip, "waiting on" (me, a reviewer, an agent, CI, an environment) and **Send agent to fix** when findings or failures are open.
- **Team flow**: counts per stage across the team, with waiting-on-a-person in a distinct colour, and the environments (dev, beta, production) with their latest result and anything waiting to promote.
- **While you were away**: the phone home's third band, per person.

On a phone the panes stack in this order, matching the three-band phone home already built.

### Three review lanes (D6, D7)

- **Architecture, on the plan.** Before code, on the plan or ADR.
  - Comment on a section; the agent revises in minutes; the revision diff is shown.
  - A person approves when the repo's rule requires one. Otherwise a recorded agent architecture review lets the change proceed.
  - Approval pins the plan revision, and code review later checks the code still matches it.
  - Builds on the Plan reader, the thread's Approve plan, and card grill (#182).
- **UI, on rendered screens (advisory).** Each change touching UI builds Storybook for the stories it affects and screenshots them before and after, with a visual diff and an agent's visual check.
  - Comments pin to a screenshot region and go to the agent like line comments.
  - Nothing blocks on it (D7).
  - Builds on the Storybook contract-fixture screenshot chain and review decks.
- **Code, in the review engine.** Unchanged: findings, gates, SLA, Take / Not me, GitHub threads.
  - New: Send agent to fix on findings, an author filter, and a link from the agent branch to its run.

### One change viewer

Today a change is read in five places: DiffReview (card modal), BranchDiffViewer (workflow), FilesReviewPanel (home),
FindingDetail (review run) and decks. Instead, one page per change, with the stage strip on top:

| Tab | Shows | A suggestion goes to |
| --- | --- | --- |
| Overview | What and why, explainer deck, stage, who it waits on | - |
| Design | Plan / ADR, section comments, revisions | agent or author |
| Files | Diff, raw, rendered (today's FilesReviewPanel) | agent (To agent), author, or a GitHub thread |
| Screens | Changed stories, before / after, visual diff, open in Storybook | agent, pinned to a region |
| Findings | Review findings and replies | Send agent to fix, or reply |
| Checks | CI, dev and beta results, health after deploy | Send agent to fix a failure |
| Timeline | Every stage entered, approval, deploy and message | - |

### Send agent to fix (D11, D12)

A button wherever open findings or failed checks appear: the change viewer, the review run, the Needs me item, the
Telegram ask.
- It resumes the agent that built the change, in its session or worktree, with the findings or failure attached (D12). If that session is gone, it starts the repo's default Code role.
- fix-verify (review findings) or the failed lane's re-run (tests) closes the loop.
- A flow's `fix.auto` makes it automatic for chosen severities or lanes (D11). An automatic start says why on the change.

### After merge (D8, D9, D10)

- **Entities:**
  - `Environment` (per repo, from the flows)
  - `Deployment`: SHA or release, environment, status, deployer (CI or Antiphon), started by, when
  - `Promotion`: a gate with approvers, soak and required checks
  - `TestRun`: per environment or lane, results posted by CI, the nightly runner or an Antiphon lane
  - `HealthWatch`: URL and expectations after a deploy
- **CI-deployed environments** report through GitHub Deployments or a webhook. **Antiphon-deployed ones** run the flow's command on a runner and record the verdict.
- **A health regression** raises a Rollback item, with evidence and the previous good release, to the authors of the shipped changes and the promotion approvers (D10).
- **Antiphon itself** becomes the first user: the nightly and rc lanes and the `deploy-*` commands post into this model instead of desktop files.

### Notifications (D13)

Every person-addressed event goes through asks, which already handle linked chat accounts, quiet hours, reminders,
widening and digests. The app adds an inbox count on every page and browser push.

| Event | To | Push (D13) |
| --- | --- | --- |
| Needs my approval or answer | assignee, then team after the SLA | yes |
| Findings or failures on my change (with Send agent to fix) | author | yes |
| Production health regression (with the proposed rollback) | authors of shipped changes, promotion approvers | yes |
| My change reached production | author | yes |
| My change moved stage | author, watchers | in-app only |
| Fleet trouble | operators | Attention, as today |
| Everything else | team | daily digest |

### Scenario book (D14)

Built on the contract-fixture chain (`docs/ui-screenshot-testing.md`):
- **Scenario stories:** one Storybook story per step of each job (J1 to J9), with the review stories' "Viewing as" switcher.
- **Scoring:** each step is screenshotted and scored 1 to 5 for simple and obvious by an agent from the screenshot, against a rubric: where do I look, what do I do, how many clicks. A person can override a score.
- **Gallery page:** regenerated on UI changes.
- **Report and flag (D14):** a score drop or a detected overlap or clipped control raises a review finding, not a hard block. The four defects above are the kind it must catch.
- **Missing stories:** add stories for the eight pages that have none, starting with Home, Inbox and Attention.

## Phases

| Phase | Issue | Scope |
| --- | --- | --- |
| 1 Me | #235 | One identity (GitHub plus the trusted-proxy header) across every route; human owners on cards and tasks; GitHub org team sync with Antiphon overrides; one Needs me endpoint and list with a Fleet group for operators; header count and browser push; team home at `/` with the cockpit at `/cockpit`; the four layout defects |
| 2 My changes and fixes | #236 | Link agent branches to PRs and review runs; author filter; My changes pane; Send agent to fix (findings and failures) from page, inbox and Telegram, resuming the building agent |
| 3 Named flows | #237 | `.antiphon/flows/*.yaml` with layers; intake classification with overrides; stage strip everywhere; Team flow pane; architecture / UI / code review kinds; architecture section comments and revisions |
| 4 Screens | #238 | Per-change Storybook build for affected stories; before/after screenshots and visual diff; agent visual check; region comments to the agent (advisory) |
| 5 After merge | #239 | Environment, Deployment, Promotion, TestRun, HealthWatch; CI and Antiphon deployers; promotion and rollback items; Antiphon's own lanes and deploys report into it |
| Alongside | #240 | Scenario book: scenario stories, per-step screenshots and agent scoring, gallery, report-and-flag; stories for the eight missing pages |

## Phase 1 as built (#235)

**Who you are.** `PersonMiddleware` runs after the review sign-in gate. The person is the review viewer: GitHub sign-in, the
trusted proxy header (`Review:AllowViewerHeader`, `X-Review-Viewer`), BYOA, or `Review:DefaultViewerLogin`. They get a
`Users` row (id derived from the login, so it is stable across databases; `IdentitySource`, `LastSeenAt`), and
`ICurrentUser` becomes them for the rest of the request, so audit and owner fields record the person. No viewer means
the seeded admin: the bootstrap and break-glass identity, never written per request.

A GitHub sign-in is instance-wide when the login is on `Review:Auth:AllowedLogins` (or repository checks are off); it
then reaches the whole API as the person. A sign-in that only has repository grants stays confined to review routes, as
before, plus the person's own `/api/me`, `/api/needs-me` (review gates in their repositories only: no asks, cards,
agent questions or Fleet) and `/api/push`.

**Owners.** Cards carry `OwnerLogin` and `CreatedByLogin`; agent tasks carry `OwnerLogin`. A card created over the API is
owned by its creator unless the request names an owner. A card an agent creates (task token) is owned by that task's owner.
A task takes its parent's owner, else the caller's, else its card's. `PUT /api/cards/{id}/owner` hands a card over; the card
modal's owner badge does the same ("Take it", "Clear").

**Teams.** `TeamSyncHostedService` reads the GitHub organisation's teams and members (through the repo's code-host
connection and its ETag cache) every `IntervalHours`, and again within 20 s of an `organization`, `team` or `membership`
webhook. GitHub decides `Synced`; an operator's `Include` or `Exclude` override always wins and survives syncs. Effective
team keys (`slug` and `org/slug`) join the viewer's teams, so review assignment, the review queue's Teams view and Needs me
all see them.

**Needs me.** `NeedsMeService` gathers, for the viewer: review gates (`Mine`; `Teams` under My team; `All` under
Everyone), open asks, NeedsDecision cards and blocked agent questions, owned by the person (or a team mate, by lens).
Unowned decisions and questions go to operators. Each item has its primary action inline: Approve, Take, Answer (ask
options and text), Decide (sends the card back to the column it came from, with the decision as the move reason) and
Reply. Operators also get every other attention row, with Attention's own actions. The page calls the list **Needs you** and splits it by
what to do: reviews to decide, fixes, questions, decisions, what nobody in the team has taken, stuck machines, and what is good to
know. `/?needs=questions` opens it on one kind; `/review-queue`, `/inbox` and `/attention` are the same list on reviews, questions and
machines.

**Where it shows.** `/` is the team home: Needs me with the Me / My team / Everyone lens, and My work in flight (cards
and tasks the person owns). The files cockpit moved to `/cockpit` (menu link and a button on the home). On a phone the
first band is Needs me. The menu's count is on every page and on phones; it replaces the Decisions badge.

**Push.** "Notify me" registers `/sw.js` and subscribes with the server's VAPID key. Every `CheckSeconds`
`NeedsMePushHostedService` works out each subscriber's Needs me ids and sends a payload-less push for new ones (the first
pass is a baseline). The worker reads `/api/needs-me/count` and shows one notification (tag `needs-me`) that opens the
newest item. A gone subscription (404/410) is removed. While a tab is open but hidden, the page raises the same
notification itself.

**Review-only hosts** (GitHub #252). With `ReviewOnly:Enabled` there are no agents, cards or session runner: Needs me
lists review gates, asks, changes, stages, screens and after-merge items, skips Attention (so no machines are listed),
and never asks the runner for its sessions. The push service is not started on such a host (#235).

**Operators.** The seeded admin, everyone in `TeamHome:Operators`, and anyone an operator marks (`PUT /api/people/{login}/operator`).

**People as avatars** (GitHub #289). Every place a person appears (queue and run lists, owner chips, gate decisions and passes,
finding, thread and comment authors, card owners, BYOA activity, the header) shows the shared `UserAvatar`: the chosen icon (a
robot for a service login), else a short alias of up to 3 characters on a colour of the person's own. Colours come from a hash
of the login, moved on within an alias group so two people with the same alias never share one while colours last. The full
name is the accessible name; hovering shows the hover card (name, logins, email, teams, role, local time, "reviewing N", "N PRs
waiting", links to the profile, their PRs and their queue); a click opens `/people/<login>`. The profile page has the identity
links, the avatar and alias editor (the person themselves, or an operator for anyone: service accounts get "RB" and a robot this
way), what waits on them and on their PRs, their open runs, and the last 30 days' review stats and costs (#276). The alias,
icon and an edited display name live on `Users` (`ShortAlias`, `AvatarIcon`, `DisplayNameEdited`); a sign-in no longer
overwrites a display name the person chose. A client test fails when a table cell renders a login as text.

**Avatar icons, pictures and moderation** (GitHub #290). The icon set is 553 cartoon objects, animals, food, vehicles and
places from Microsoft's Fluent Emoji Flat (MIT; the notice ships as `client/public/avatars/icons/LICENSE.txt`), each a 32x32
SVG with a name and search tags; the manifest is embedded in the server (`avatar-icons.json`, `AvatarIconSet`) and served at
`GET /api/avatars`. The #289 keys all still name an icon. On first sight (the first sign-in, or the first request after this
change) a person gets the icon they were already shown (the entry at an FNV-1a hash of the lower-cased login, computed the same
way in the client) when no teammate has it and it is not reserved, else a random icon no teammate has; only when every
unreserved icon is taken do teammates share. A service login gets `People:Avatars:ServiceAccountIcon` (a robot). After each team
sync and membership override, a randomly assigned icon another member of the team also has moves (the later member moves;
chosen icons never do). The picker searches names and tags and previews the icon on the person's colour; reserved icons are
locked for everyone but operators. A person may instead upload a picture: the page crops it to a square (zoom and move) and
sends a PNG of at most 256 pixels that fits `MaxUploadBytes`; with `UploadsNeedApproval` it waits on `/people` for an operator
to approve or reject it. Operators also reserve icons (with a note), reset a person's avatar (a new random icon) and set any
person's icon, service accounts included. `People:Avatars:Style` `IconWithAlias` adds the alias as a small badge on an icon or
picture. `Users.AvatarSource` records how the avatar was set (auto, chosen, admin, alias, upload) and `AvatarUploadSha` the
shown picture; the pictures live in `UserAvatarUploads`, reservations in `AvatarIconReservations`.

**Configuration** (`TeamHome` section):

| Key | Default | Meaning |
| --- | --- | --- |
| `Operators` | empty | Logins that are always operators |
| `TeamSync:Organization` | unset (no sync) | GitHub organisation whose teams are read |
| `TeamSync:Repository` | `{org}/.github` | A repo in that org whose code-host connection is used to read teams |
| `TeamSync:IntervalHours` | 24 | Full sync interval; webhooks trigger sooner |
| `TeamSync:MaxTeams` | 500 | Cap on teams read per sync |
| `Push:Enabled` | true | Web Push on or off |
| `Push:Subject` | `mailto:antiphon@localhost` | VAPID subject (a contact URL or mailto) |
| `Push:PublicKey`, `Push:PrivateKey` | unset | VAPID key pair (base64url); unset means a generated pair kept at `Push:KeyPath` |
| `Push:KeyPath` | `%LOCALAPPDATA%/Antiphon/web-push-vapid.json` | Generated key file; the private key is stored data-protected |
| `Push:CheckSeconds` | 60 | How often new Needs me items are looked for |

**Avatars** (`People:Avatars` section, live, GitHub #290):

| Key | Default | Meaning |
| --- | --- | --- |
| `Style` | `Icon` | `Icon`: the icon or picture alone; `IconWithAlias`: with the alias as a small badge |
| `UploadsNeedApproval` | false | An uploaded picture waits for an operator before others see it |
| `MaxUploadBytes` | 262144 | Largest uploaded PNG |
| `MaxUploadPixels` | 512 | Largest side of an uploaded picture (at least 16; it must be square) |
| `ServiceAccountIcon` | `robot` | The icon a bot or service login gets on first sight; reserved for operators |
| `Display` | `auto` | GitHub #329: how people show to a viewer who has not chosen in My review settings: `avatar`, `letters`, `full` or `auto` (see below) |

**People display (GitHub #329).** A person chip has three forms: the bare avatar, the avatar with the person's letters (their
alias, at most six characters, in a monospace label), and the avatar with their full name. Each place says how much room it
has: tight (stacked owner chips, mobile), medium (table columns: the queue's author and assignee, the runs list, a profile's
gates) or wide (the run header, the gate panel, finding history). The viewer's display picks the widest form the place may use:
`avatar` always the bare avatar; `letters` the letters outside tight places; `full` the full name outside tight places; `auto`
the full name in wide places and the letters in medium ones. A chip whose label is cut (a truncated name, letters past the
space) steps down a form and steps back up when the space returns. Tight places stay bare in every display. The accessible name
is always "Name (@login)" and hovering still opens the person card. A viewer chooses on My review settings
(`/reviews/settings`); the choice is stored with their review preferences (`PUT /api/review-preferences/people-display`) and
every view changes at once. Until they choose, `People:Avatars:Display` applies.

**Not in phase 1.** Blocked questions and NeedsDecision cards are not delivered to chat (only existing asks are). The
card pipeline's `WaitingForHumanReview` is never set anywhere, so it is not a Needs me source. Promote and Rollback kinds
exist for phase 5.

## Phase 2 as built (#236)

**Links.** A `ChangeLinks` row ties one PR (repo and number) to the agent task and card that built it and to the person who
owns that work. `POST /api/cards/{id}/pr` records it when Antiphon opens the PR (source `opened`). Otherwise it is
detected (source `detected`): a PR whose head branch is an agent task's worktree branch (the latest task on it) or a card's
worktree branch. A background pass links PRs reviewed in the last 14 days every 90 s, and reading a run's change links it
at once. Detection does not run inside review intake: intake can run inside the poller's transaction, and a failed link
write must not abort it. A detection never overwrites an opened link's task or owner.

**Both ways.** The review run page shows "Built by" (task, card, owner) above its tabs (`GET /api/review-runs/{id}/change`).
The agent task drawer and the card modal list the PRs that task or card built, each with its run's stage (`GET
/api/changes/links`).

**My changes.** `GET /api/review-runs?author=me` keeps the viewer's PRs. `GET /api/my-changes` adds the PRs the viewer's
agents built, whoever opened them, plus linked PRs that have no run yet. Each change says who it waits on: `agent` (a fix
is running), `me` (a gate assigned to me, open findings, waiting for a push, or a failed check), `reviewer` (someone
else's gate), `review` (Antiphon is reviewing), `ci` (checks still running), `merge` (approved) or `nobody`. Failed and
running checks come from the code host's check runs for the head, cached 90 s. The team home shows My changes beside My
work in flight; on a phone it comes after Needs me.

**Send agent to fix.** One service (`ChangeService.SendToFixAsync`) behind four buttons: the run page, a My changes row, a
Needs me item (source `MyChange`: my changes waiting for fixes, hidden while a fix runs) and the finding ask's `/fix [note]`.
It takes the open findings (Open, WillFix, Accepted) and, when asked or when no finding is open, the head's failed checks.
- The agent that built the branch gets a follow-up (`FollowUpOnTask`, same agent and context; mode `resumed`). If that
  agent has retired, the follow-up machinery starts a fresh delegate with the task's context (D12): in the same directory
  for a task that ran in place (sent as Shared, so it does not cut a new worktree off the default base), or continuing the
  committed branch for a worktree task.
- With no building task, a new Code task runs in a worktree of the project whose git URL is the repo (mode `fresh`). A
  repo with no such project is refused (409 `change_fix_no_checkout`).
- The fix works in one tree, which becomes the request's own directory: the building agent's (or, once retired, its task's
  directory, or the repository of a worktree task), or the project checkout. A person's request has no delegation token, so
  without this the tree would also need to be under `Delegation:AllowedRoots`. No other directory is opened up.
- The brief says to fetch the PR head, fix, run the tests, and `git push origin HEAD:<head ref>` without opening a PR or
  merging. The pushed head moves the run, and the next round (fix-verify) checks it.
- The task is owned by the person who pressed the button. A `ChangeFixes` row records who started the fix (or `auto-fix`),
  why, the findings and checks it got, and the task. The run page lists every fix with its agent's state.
- A second press while the agent works returns the running fix (`alreadyRunning`).

**Repo rule.** Until named flows land (phase 3, `fix.auto`), the rule lives on the polled repo:

| Key (`Review:Polling:Repos[]:AutoFix`) | Default | Meaning |
| --- | --- | --- |
| `Severities` | empty | Finding severities that start a fix when raised in the run's current round (once per round) |
| `CheckNames` | empty | Check runs (exact name, case-insensitive; `*` any) whose failure on the head starts a fix (once per head) |
| `AgentChangesOnly` | true | Only PRs an Antiphon agent built; a person's own PR is never pushed to unasked |

The pass runs with the link pass as the `auto-fix` system viewer, on runs waiting for fixes (findings) or approved and
waiting to merge (checks). Each automatic fix says why on the change, for example `Repo rule
Review:Polling:Repos[acme/widgets].AutoFix: 1 new Blocker finding(s) in round 2`.

**Not in phase 2.** There is no `check_run` webhook, so a failed check is seen when My changes is read or the rule's
pass runs, not pushed. A repository-scoped sign-in sees its own runs in My changes but cannot start an agent (agent tasks
are instance-wide).

## Phase 3 as built (#237)

**Flow files.** `FlowCatalog` reads `<name>.yaml` (or `.yml`) flow files in four layers, lowest first:
1. The instance folder `TeamHome:Flows:Directory`.
2. The org bundle's `flows/`.
3. The repo's layer team's bundle `flows/` (the bundles `Review:Layers` already configures for review).
4. The repo's `.antiphon/flows/`, read at the PR's base SHA. A card with no PR reads the default branch's tip.

A flow replaces a lower layer's flow of the same name, and the highest layer that marks one `default: true` names the default.
With no flow anywhere, a built-in flow (build, code, merge) applies.

Stage fields:
- `id`, `name`, `review` (`architecture`, `ui`, `code`).
- `when` and `require-person`, each with `paths`, `labels`, `branches` and `size` (for example `">600 lines"`).
- `otherwise`, `approvers` (`team`/`teams`, `user`/`users`), `sla` and `advisory`.
- Any other key, such as `environment`, `promote` or `preview`, is kept on the stage for phase 5.

A stage can be just its id (`stages: [build, code, merge]`). A file that does not parse, or a stage without an id or with an
unknown review kind, becomes a problem shown on the change page, the strip and `GET /api/flows`. The rest of the flows still
load.

**Pinning.** A change keeps the flow it started with. Its `ChangeFlows` row stores the definition as JSON, with the layer,
location, commit and a content revision (a hash of the file), so a later edit to the file does not move a change mid-flight.
A new flow is pinned only when the change's flow itself changes (an override).

**Classification (D16).** `FlowService` runs as a sweep every `TeamHome:Flows:SweepSeconds` (60 s) as the `flows` system
viewer. It classifies PRs with a review run from the last 14 days, and cards in progress, in review or needing a decision that had
an agent task in the last 14 days, 25 of each per pass.
The first rule that applies picks the flow:
1. A `flow:<name>` label (the PR's labels, or the card's).
2. The `/antiphon flow <name>` command (any PR author or trusted commenter). With no name, it replies with the current flow and
   the list.
3. The card's flow field (`PUT /api/changes/flow`). A PR built from a card inherits the card's flow.
4. The intake agent (`TeamHome:Flows:ClassifierChain`). It gets the title, description, labels, branch, changed paths (or the
   paths a card's plan names) and each flow's `match` hints, and answers with a flow and a reason.
5. The `match` hints, when no chain is configured or the agent is unsure.
6. The `default: true` flow, marked unsure and saying so.

The row records the source and the reason. Every `RecheckMinutes` (5) an open PR's labels and files are read again, so a
`flow:` label added or removed later re-pins the change.

**Stage strip.** `FlowStripBuilder` turns the pinned flow plus the change's facts into stage states: card status, building
task, PR state, review run status and stage, open findings, who an open gate waits on, and architecture decisions.

| Stage | How its state is set |
| --- | --- |
| Any stage whose `when` does not match the change | Skipped |
| Architecture, require-person matched, no person's decision | Waiting on the approvers |
| Architecture, otherwise | Done once an agent or rule review approved. Agent concerns wait on a person. |
| UI | Done (advisory) once there is a PR. It is never waiting or failed. |
| Code | Follows the review run: running is Current, awaiting fixes is Failed, a gate is Waiting, approved is Done. |
| Merge | Current when approved ("ready to merge"), Done when merged, Failed when closed |
| Environments | Not reached ("environments are tracked from phase 5") |

The strip is one `FlowStripDto`, computed by one method and stored on the row. It appears on:
- the change page `/changes?repo=&pr=` (or `?card=`, `?run=`);
- the review run (`GET /api/review-runs/{id}/change`);
- My changes;
- the card modal, where a card with a PR shows the PR's strip.

`FlowApiTests` asserts all four surfaces serialize the same strip.

**Team flow pane.** `GET /api/team-flow?lens=&team=&repo=` counts active changes at their current stage per flow. Changes
waiting on a person, and failed ones, are counted apart. The lens is Needs me's (me, my team, everyone).

**Review kinds (D6, D7).**
- Architecture is a gate kind of its own. A change waiting on a person's architecture approval is a Needs me item with the
  Architecture chip, an SLA from the stage's `sla`, and Approve / Request changes (`POST /api/changes/architecture`).
  - Only a listed approver may decide (403 `architecture_not_approver`). With no approvers listed, anyone but the change's
    owner may.
  - Without a require-person match, the sweep records an agent architecture review (`TeamHome:Flows:ArchitectureChain`).
    With no chain configured, a rule records it and says no model read the plan.
- UI decisions use the same endpoint with `stageId` and never block.
- Review engine gates are Code (disputes and learn proposals are Decisions). The old text heuristic that guessed
  Architecture/UI from a gate's reason is gone.

**Architecture iteration.**
- The plan reader has a review panel: comment on a section (`POST /api/plan-reviews/comments`, pinned to the file's current
  commit), then send the open comments to an agent (`POST /api/plan-reviews/send`).
  - The agent is a Plan-role worktree task owned by the person who sent them. Its brief quotes each section and comment and
    asks for a revised plan, committed.
  - The panel lists the file's revisions (`GET /api/plans/revisions`) and shows the diff between any two
    (`GET /api/plans/diff`).
- Approving the architecture on the change page pins the plan: its file, commit and content (up to 100 KB) are stored on the
  `ArchitectureReviews` row.
- The code review pack then carries an "Approved plan" section (up to 20,000 characters) with that content, and asks the
  reviewer to flag code that departs from it.

| Key (`TeamHome:Flows`) | Default | Meaning |
| --- | --- | --- |
| `Enabled` | true | Classify changes and keep strips current |
| `Directory` | unset | The instance layer folder |
| `ClassifierChain` | `completions-cheap` | The intake agent's chain; empty uses the match hints |
| `ArchitectureChain` | `completions-cheap` | The recorded agent architecture review's chain; empty records by rule |
| `SweepSeconds` | 60 | The sweep interval (10 to 3600) |
| `RecheckMinutes` | 5 | How often an open PR's labels and files are re-read |
| `CacheMinutes` | 10 | How long flows read for one repo commit are kept |

**Not in phase 3.**
- UI screenshots and the visual diff are phase 4 (built in #238, below). In phase 3 the UI stage recorded a person's look or suggestion.
- Environments and promotion are phase 5.
- `fix.auto` is parsed and kept, but the phase 2 repo rule still starts automatic fixes.

## Phase 4 as built (#238)

**Opting in.** A repo opts in with `.antiphon/screens.yaml`. Antiphon reads it at the PR's base, so a PR cannot change the command it
runs. Every key is optional:

```yaml
workdir: client                            # the Storybook project's folder (package.json, .storybook)
command: node scripts/screens-capture.mjs  # run in workdir of the project's checkout; the spec path is appended
stories: "src/**/*.stories.{ts,tsx,js,jsx}"
viewports:                                 # at most 4; default desktop 1440x900 and phone 390x844
  - { name: desktop, width: 1440, height: 900 }
  - { name: phone, width: 390, height: 844 }
max-stories: 40
timeout: 20m                               # never above TeamHome:Screens:TimeoutMinutes
```

**When a run starts.** `ScreensService` sweeps every `TeamHome:Screens:SweepSeconds` (60 s) as the `screens` system viewer. It
looks at active PR flows whose latest review run's head has no screens run. For each head it records one `ScreensRuns` row,
queued or skipped with the reason:
- no `.antiphon/screens.yaml` at the base;
- no changed file under `workdir`;
- the flow has a UI stage and its `when` skipped it (a flow without a UI stage still gets screens when the repo opts in);
- the PR's author has no write access (not OWNER, MEMBER or COLLABORATOR) and no Antiphon agent built it. Anyone signed in can
  start such a run from the Screens tab (`POST /api/screens/run`), which also retries a failed run.

A new push is a new head, so it gets a new run. That is how an agent's revision regenerates the screenshots.

**The run.** The worker runs one queued run at a time, in the checkout of the project whose repository URL is the PR's repo. It
starts the command with a JSON spec (base and head SHAs, changed files, viewports, the output folder) and stops it, with its
children, at the timeout. The repo's command does the capture. Antiphon's own, `client/scripts/screens-capture.mjs`:
1. Fetches both commits and checks them out as detached worktrees under the run folder, holding only the workdir and the root
   files (a full checkout there can pass Windows' path limit). `node_modules` is a junction to the checkout's when
   `package-lock.json` matches, else `npm ci`.
2. Works out the affected stories (`screens-lib.mjs`): story files the change touched, and story files whose relative imports
   reach a changed file. A change under `.storybook/`, or to a file the preview imports, affects every story.
3. Builds Storybook at the head, and at the base when an affected story existed there. Only the affected story files are built
   (`STORYBOOK_STORIES`, read by `.storybook/main.ts`).
4. Serves each build locally and screenshots every story at every viewport with playwright-core and a headless installed Edge or
   Chrome (`SCREENS_BROWSER` or `SCREENS_CDP_URL` override). It waits for Storybook's own mark that the story settled (rendered,
   threw or empty), so a broken story costs no timeout. A story that threw gets a `render-error` finding with the message, and no
   layout check; it is introduced when the base rendered that story.
5. Diffs each before/after pair on a canvas in the browser (a red-on-grey diff image and the share of pixels changed).
6. Measures every visible control (buttons, links, inputs, tabs) and flags pairs that overlap and controls that are clipped (text
   cut off, past the viewport edge, or cut by an ancestor that hides overflow). A finding the base did not have is "introduced".
7. Writes `manifest.json`, keeps the head Storybook build and removes the worktrees and the base build.

Checked against this repo (base f7b9eb975c, head dc61b1a292, 6 stories, 2 viewports): it built both Storybooks and captured every
pair. It also showed that `Delegations/Board` and `Delegations/History` throw on master (no router decorator); before the
render mark, each such shot waited out the selector timeout. A throwaway commit that gave every task card `marginTop: -48` was
flagged on both viewports: "Open CARD-0003 overlaps Open aaaaaaaa" and the card's menu covered by the next card, all introduced. A
card's own corner menu (small, on top) is not flagged.

Antiphon reads the manifest into `ScreenShots` rows (only files inside the run folder count) and writes the visual check's note:
- With `TeamHome:Screens:NoteChain` configured, an agent writes it from the measurements and the changed files. Every introduced
  finding is listed after its text, so none is lost.
- Otherwise a rule writes what changed per story and viewport and names each introduced overlap or clipped control.

The model does not see the pixels. The layout check measures overlaps and clipping in the page, and the note reports them.

**Where it shows.**
- The change page has a Screens tab (`/changes?repo=&pr=&tab=screens`). Per story: before, after and diff at each viewport, the
  findings, and Open in Storybook. Antiphon serves the head build from the run (`GET /api/screens/runs/{id}/files/...`), so the story
  opens live. The run's status, the note and the log of a failed run are on top.
- The UI stage's detail carries the run ("3 of 5 stories changed on screen, 1 flagged control", "screens failed (...)"). Its state
  stays Done. Nothing waits on screens and the merge never does.
- Needs me lists a done run with changed screens as a UI item for the logins in `TeamHome:Screens:NeedsMeLogins` and the UI
  stage's approvers, until they mark the stage looked at (Looked at / Suggest changes, the phase 3 UI decision). Only flows with
  a UI stage list it.

**Region comments.** Drag a rectangle on a screenshot (or pin to the whole image) and say what to change
(`POST /api/screens/comments`; the rectangle is stored as fractions of the image). Send the open comments
(`POST /api/screens/send`):
- `to: agent` resumes the agent that built the PR (else a fresh one in the project checkout), like phase 2's Send agent to fix.
  The brief names each story, viewport, side and region in pixels, links the screenshot and the live story, and says how to push.
  It is recorded as a `ChangeFix` with no findings.
- `to: author` posts them as one PR comment.

| Key (`TeamHome:Screens`) | Default | Meaning |
| --- | --- | --- |
| `Enabled` | true | Queue and run screens; off hides Screens items |
| `ArtifactsRoot` | `%TEMP%/antiphon/screens` | Where runs keep their screenshots and head Storybook builds |
| `SweepSeconds` | 60 | The sweep interval (10 to 3600) |
| `TimeoutMinutes` | 30 | The most a run's command may take |
| `KeepDays` | 14 | Older runs are deleted with their files; a PR's newest run is kept |
| `NoteChain` | `completions-cheap` | The visual check's chain; empty uses the rule's note |
| `NeedsMeLogins` | `[]` | Logins that opted in to UI items in Needs me |

**Not in phase 4.**
- The note is written from measurements, not by a model looking at the screenshots.
- Runs build in a project's local checkout on the Antiphon host; a remote runner is not supported yet.
- Region comments are not re-anchored when a later run moves the story.

## Phase 5 as built (#239)

**Environments come from the flows.** An environment is a flow stage with an `environment` key. A name alone
(`environment: staging`) is a CI deploy target whose GitHub environment is that name. A mapping says more:

```yaml
- id: dev
  environment:
    github-environment: Development    # the GitHub Deployments environment (default: the stage id)
    checks: [smoke]                    # checks posted for this environment after a deploy
- id: beta
  environment:
    kind: lane                         # deploy (default) or lane: a test profile run on a pinned SHA
    profile: e2e                       # the test run name that counts (default: the stage id)
- id: production
  environment:
    deployer: antiphon                 # ci (default: CI deploys, Antiphon records) or antiphon (Antiphon runs the command)
    command: pwsh -File deploy.ps1     # run in the project's checkout; ANTIPHON_DEPLOY_SHA, _RELEASE, _ENVIRONMENT, _REPO, _ID, _ROLLBACK
    rollback-command: pwsh -File rollback.ps1
    source: github                     # for ci: github (poll GitHub Deployments, default) or api (reports only)
    url: https://widgets.example.com
    watch: 30m                         # watch health this long after each deploy
    health: { url: https://widgets.example.com/health, status: 200, contains: ok }
    soak: 1h
    production: true                   # default: the last environment stage
  promote:                             # a gate into this environment
    approvers: { users: ["@lead"], team: release }
    checks: [e2e]                      # test runs that must have passed on the SHA
    soak: 1h                           # time since the SHA passed the previous environment
  rollback: propose                    # propose (default when watched) or none
```

A flow that gets these wrong does not validate, and the problems are shown as for any flow. Every few minutes
(`EnvironmentSyncMinutes`) Antiphon reads each tracked repo's flows at the default branch into `Environments` rows. An environment
no flow declares any more stays as undeclared, with its history.

**Model.** `Environments`, `Deployments` (a SHA or release, status, deployer, source, started by, times, rollback of),
`Promotions` (one per environment and SHA: waiting, approved, rejected, deploying, done, failed or superseded), `TestRuns` (per
environment or lane, or none), `HealthWatches` (one per deployment) and two that tie them to changes: `ShippedChanges` (a merged PR
and its merge commit) and `ChangeReaches` (where that change is in each environment).

**How a change moves.** `AfterMergeService` sweeps every `SweepSeconds` as the `after-merge` system viewer, and at once when a
deploy or rollback is queued.
- A merged PR flow becomes a shipped change with the merge commit GitHub reports.
- **CI environments** (`deployer: ci`): with `source: github`, GitHub Deployments are polled every `GitHubPollSeconds` (the newest
  10, each with its latest status). GitHub's `deployment_status` webhook does the same at once (`POST /api/deployments/github`,
  signed with `WebhookSecret`). Anything can report with `POST /api/deployments`; the same `externalId` updates the same deployment.
- **Antiphon environments** (`deployer: antiphon`): Antiphon queues a deploy when a promotion is approved, or, with no gate, when
  the previous environment passes (the first environment after merge gets each newest merge). The worker runs the command in the
  checkout of the project whose repository is the repo. It records the verdict and the last 60 log lines, and stops the process
  tree at `DeployTimeoutMinutes`.
- **Lanes** take test runs (`POST /api/test-runs`). A run with no environment goes to the lane whose profile or key is its name.
- A deployment or run "contains" a change when its SHA has the merge commit (the code host's compare). Then the change's reach
  there is deploying, deployed (passed for a lane) or failed. A later deployment does not undo deployed. A failed check posted for
  a deploy environment fails the reach of the changes that arrived with that SHA. A succeeded rollback to a SHA without the change
  marks it rolled back.
- **Promotions.** When a release passes an environment and the next one has `promote`, a promotion opens (an older waiting one is
  superseded). It is ready when every required check passed on the SHA and the soak is over. Its approvers (users, or members of
  the teams) approve or reject it; approving one that is not ready answers 409 with what it waits for. For an Antiphon environment
  approval queues the deploy; for a CI one the deploy job asks `GET /api/promotions/gate` and the promotion is done when CI reports
  that SHA there.

**Health and rollback (D10).** A succeeded deployment to a watched environment starts a watch; the previous one stops. Each probe
is a GET (10 s) that must answer the status and contain the text. `FailuresToRegress` failures in a row mark it regressed, with the
evidence (the last 20 failed probes). If the environment proposes rollbacks and has an earlier good release, a rollback to it is
proposed. Antiphon never runs it by itself. One click (`POST /api/rollbacks/{id}/confirm`) by an author of the shipped changes, an
approver or an operator runs the rollback command (else the deploy command) at the previous release, recorded as a rollback
deployment. A CI environment without a rollback command gets a requested rollback, which its next deployment of that SHA completes.
Dismiss closes it.

**Where it shows.**
- **Strip:** a merged change's environment stages show its reach: current while deploying, waiting while a promotion waits on its
  approvers, done when deployed or passed, failed when a deploy or check failed or it was rolled back. Before merge they read "after
  merge". A merged change stays in flight (on the team home) while an environment stage is current, waiting or failed.
- **Team home:** the Environments pane shows each repo's environments in flow order: what each runs now, a waiting promotion with its
  checks, and health. A release opens its page.
- **Release page** (`/releases/{deploymentId}`): the changes that first arrived with it and their strips, the checks on its SHA, the
  promotion, health with the evidence and Roll back, the deploy log, and the release explainer deck (the multi-PR deck from the
  previous release to this one).
- **Needs me (D13; each new item is a push):**
  - Promote, for its approvers.
  - Rollback, for the shipped changes' authors and the approvers.
  - Shipped ("#12 reached production"), for the author, cleared by Got it.
  - Failed after merge, for the author: a failed deploy or check, or a rollback, with Send agent to fix. The agent gets a follow-up
    brief: start a branch from the base, fix, open a new PR that names the merged one, and change nothing if the failure is not this
    change's.

**Antiphon dogfoods it.** `.antiphon/flows/default.yaml` declares local, rc (a lane), release and server2 (promoted by the owner
once rc passed on the SHA). With the operator token, best effort, and off with `ANTIPHON_AFTER_MERGE_REPORT=0`:
- The nightly runner posts each finished run as a test run on its SHA: `rc` for a candidate, else `nightly`.
- `deploy-local` posts a deployment to local, an executed `deploy-server2-server` to server2, and `promote-release` to release at
  the tag's SHA.

So the rc qualification result is a TestRun the UI reads from the API, not from desktop files.

| Key (`TeamHome:AfterMerge`) | Default | Meaning |
| --- | --- | --- |
| `Enabled` | true | Sweep, record reports and show items |
| `SweepSeconds` | 60 | The sweep interval (10 to 3600) |
| `EnvironmentSyncMinutes` | 10 | How often each repo's flows are read again |
| `GitHubPollSeconds` | 300 | How often GitHub Deployments are polled per CI environment |
| `HealthProbeSeconds` | 60 | Between probes of a watched deployment |
| `FailuresToRegress` | 3 | Failed probes in a row that mark a regression |
| `DeployTimeoutMinutes` | 60 | The most a deploy command may take |
| `LookbackDays` | 30 | Merged changes older than this are not tracked |
| `NoticeDays` | 7 | Shipped, failure and rollback items older than this drop out of Needs me |
| `WebhookSecret` | empty | GitHub's webhook secret; empty turns the webhook route off (404) |

**Not in phase 5.**
- Deploy commands run on the Antiphon host, in the project's checkout; a remote runner is not supported yet.
- Containment needs the code host's compare (GitHub); a local-only repo records deployments but not which changes they carry.
- Dev and beta failures reach the author as Needs me items; a chat message for them is not sent yet.

## Scenario book as built (GitHub #240, decision D14)

**What it is.** One Storybook story per step of each team job (J1 to J9), screenshotted at desktop and phone width, scored 1 to 5 for
*simple* (where do I look?) and *obvious* (what do I do, in how many clicks?), on a gallery at `/scenarios` that is made again when the
web client changes. It reports and flags; it never blocks.

**The stories.**
- `client/src/scenarios/J<n>-*.stories.tsx`, titled `Scenarios/<job>/<n> <step>`. `scenario.tsx` gives `scenarioMeta(job)` and
  `step(job, n, title, person, goal)`.
- Each step sets `parameters.scenario` = { job, jobTitle, step, stepTitle, person, goal } and makes its person the viewer. That is
  the review fake's "Viewing as" (`useFakeViewerStore`) and the team home's signed-in person (the `MeDto` seeded into
  `teamHomeSeed.ts`).
- The people are the review fake's: Alice Smith (author), Hugo Martin (architecture reviewer), Dana Ruiz (UI reviewer) and Kenji
  Sato (team lead).
- `withScenario` puts the scenario on the page as `data-scenario`, which the capture reads. It adds nothing visible, so the score is
  of the page alone.
- The steps reuse the page and pane stories' seeds: `teamHomeSeed.ts`, `afterMergeSeed.ts`, `screensSeed.ts`, `planSeed.ts`, the
  review fake, and the Inbox contract fixtures.

| Job | Steps |
| --- | --- |
| J1 What needs me now? | Open the home page; act on the top item; answer the agent in the inbox |
| J2 Where are my changes? | See my changes and who each waits on; see who built a change and what runs on it |
| J3 Fix what came back | Read the findings on my change; send an agent to fix them; watch the fix |
| J4 Approve a design early | Find the design waiting on me; read the plan before code exists; approve or ask for another round |
| J5 See what users will see | Compare the screens with before; pin what to change and send it |
| J6 What is my team doing? | See work in flight by stage; see what waits on my team; check the team's review queue |
| J7 After merge | See dev, beta and production; look into the regressed release |
| J8 Be told at the right time | Turn on pings for what needs me; set quiet hours and a digest |
| J9 Find my way in (GitHub #241) | Land on the home page; open the guides; read Add a repo (a new teammate); see my repo is on the built-in flow; copy the Flows prompt (a repo owner); see which repos are set up (an operator) |

**Page stories.** The eight pages without a story now have one. Home, Mobile home, Inbox, Attention, Board and card modal, Thread
and Workflow detail are seeded from contract fixtures captured by `ContractSnapshotTests.Page_story_contracts`
(`Contracts/PageStoriesContract.cs`): `attention.json`, `asks-open.json`, `inbox.json`, `ask-preferences.json`, `boards-page.json`,
`board-detail.json`, `board-columns.json`, `card-thread.json` and `workflow-detail.json`. The plan reader's catalog is a typed seed,
because `/api/plans` reads the server's own checkout.

**The book.**
- `.antiphon/screens.yaml` gets `book: true` (the default glob `src/scenarios/**/*.stories.{ts,tsx}`) or a glob of its own.
- A book is a screens run with PR number 0, at the default branch head.
- The screens sweep makes one for each repo with recent PR screens runs:
  - when that head has no book and files under the workdir changed since the last done book;
  - when there is no book yet.
  - Otherwise it records a skipped run with why.
- `POST /api/scenarios/run` makes one by hand.
- The capture (`screens-capture.mjs`, spec `mode: "book"`) checks out the head alone, builds Storybook for the book's story files and
  screenshots every story at each viewport.
- The gallery keeps the last done book until a newer one is done.

**Layout checks** (`screens-lib.mjs`, per screenshot, beside #238's overlapping and clipped controls):
- `overlap` of two unrelated pieces of text (the home tasks rail's id under its badges);
- `squeezed`: three or more words wrapped about one per line in a box under 200 px (the review run title);
- `covered`: text or a control under a sticky or fixed bar (the review run's draft bar over the findings);
- `overflow`: the page is wider than the screen (with `clipped`, the review queue's Actions).

The capture also writes an outline of each shot for the scorer: its headings, the actions above the fold, the number of controls,
the amount of text and the page size.

**Scoring.**
- `TeamHome:Screens:ScoreChain` (default `completions-cheap`) gets the screenshot as an image, with the step's person and goal, the
  outline and the layout problems. Pictures go to the OpenAI-chat and Anthropic-messages dialects through `CompletionRequest.Images`.
- The chain answers `simple: N`, `obvious: N` and `why: ...`.
- When no chain is configured, it fails, or it answers without both scores, the rule scores the shot (`ScoredBy` `rules`):
  - simple loses a point past 20 controls above the fold (two past 35), one past 3000 characters, and one per layout problem (at
    most two);
  - obvious loses one with no heading, two with no action, one with more than 15 actions above the fold, and one with any layout
    problem.
- At most 120 shots per run go to the chain.
- A person's score (`POST /api/scenarios/overrides`) is kept per repo, story and viewport in `ScenarioScoreOverrides`, so it
  survives every new book. The gallery shows it beside the scorer's.

**Report and flag (D14).** On a pull request's screens run, each changed scenario step is scored at the base and the head. A drop on
either score adds an introduced `score-drop` finding ("simple 5 -> 4"). It counts in Flagged with the layout findings, so it reaches
the UI stage's detail, the visual check's note and Needs me. Nothing waits on it.

| Key (`TeamHome:Screens`) | Default | Meaning |
| --- | --- | --- |
| `ScoreChain` | completions-cheap | The completion chain that scores scenario steps from the screenshot; empty uses the rule |
| `BookLookbackDays` | 30 | Repos with PR screens runs this recent get a book from the sweep |

**Also.** `npm run screenshots` captures scenario steps at phone width as well (`<id>--phone.png`).

## Onboarding and guides as built (GitHub #241)

**What it is.** Someone new should be able to tell what waits on them and how to set Antiphon up, from the home page, in two clicks
or fewer. The walkthrough that checked it, as three people, with screenshots and scores, is in [walkthrough.md](walkthrough.md).

**The guides.** Eight configuration guides (`server/Application/Services/ConfigGuides.cs`), each with what it sets up and when you
need it: Get started, Add a repo, Flows, Screens, After merge, Teams and people, Notifications, Agents and runners.
- Each is Markdown at `/byoa/{id}.md` (and `GET /api/byoa/guides/{id}`), like the BYOA usage guides, with `{{BASE_URL}}` filled.
  The BYOA index lists them under "Configure Antiphon". They are kept out of `ByoaGuides.All`, so the `/api/byoa` index stays the
  usage guides.
- Each starts with the same "How to use this guide" block for an agent: edit what is there, check the result, open a pull request
  on a new branch, never write a secret.
- Every example names its file (```` ```yaml file=.antiphon/flows/default.yaml ````). `ConfigGuideExamplesTests` parses each with
  the real parser (`FlowParser` and `EnvironmentSpecs`, `ScreensConfig.Parse`, the review policy reader) and fails on any problem,
  so a format change breaks the build instead of leaving a guide wrong. `GuidesApiTests` checks every route a guide names is
  registered.

**The Guides page** (`/guides`, `GuidesPage.tsx`) shows a card per guide: title, what it sets up, when you need it, Read the guide,
Markdown, and Copy prompt for your agent.
- **Read the guide** opens `/guides/:id`: the Markdown without its title, summary and the block for the agent, which the page and
  the prompt already carry. `?repo=owner/name` fills in the copy prompt's repo.
- **Followed repos** (only for a sign-in that can see them):
  - a repo guide's card says how many have it set up ("1 of 3 repos with their own flows");
  - "Repos that need a guide" comes first, naming a flow with a problem (which falls back to the default) and the repos on the
    built-in flow, each with a link to the Flows guide for that repo;
  - every followed repo is listed below the guides.

The page is linked from:
- the menu's help icon, on every page;
- the home page's next steps and empty states;
- each settings page: Review repos and My review settings (Add a repo), Settings, Hosts, LLM credentials and BYOA keys (Agents
  and runners), and the Inbox's chat accounts (Notifications).

**Copy prompt for your agent** (`GET /api/guides/{id}/prompt`, `GuidesService.Prompt`), BYOA style. The prompt names this site,
the guide's Markdown URL and what the guide sets up, then what Antiphon already knows:
- a repo guide, for the repo picked on the card (the followed repos are offered): the flows at the default branch with their
  stages and every problem (`FlowService.CatalogAsync`), or that the built-in flow applies; the environments read; whether
  `.antiphon/screens.yaml` exists and what it says (`ScreensService.ConfigAtHeadAsync`); whether Antiphon follows the repo;
- a person guide: who you are, your teams, operator or not.

Then the steps: read the existing files, write in the guide's format, check the result (`POST /api/config/check` before pushing;
`GET /api/flows?repo=&sha=` once pushed, for flows), open it as a pull request on a new branch. It never holds a key; for a short-lived one, the menu's BYOA drawer offers it. A
sign-in that reaches only reviews gets the guide and the steps without the repo facts, unless the repo is one of its own (below).

**Your own repos** (GitHub #243). A GitHub sign-in already reads, once, which reviewed repos the person may push to
(`ReviewSignInService`: GitHub's collaborator permission through the GitHub App, so only repos the App can read; write access or
more), and carries their repository keys in the session. `GET /api/guides` names them in `yourRepos[{ repo, followed }]`, even for a
sign-in that reaches only reviews:
- the name comes from Antiphon's own records of the repo: the review trigger repositories (webhook-seen, enrolled or configured),
  then the review subjects (`IReviewSignInStore.GitHubRepoNamesAsync`, the name a key was last reviewed under);
- `followed` is true when Antiphon has changes, environments or screens runs there in the last 30 days, or reviews its pull requests
  (polling or enrollment).

The repo box offers them first, grouped "Your repos, followed by Antiphon" and "Your repos, not followed yet", then the other
followed repos. For a sign-in that reaches only reviews the Guides page lists them under "Your repos" (Configure flows for a
followed one, Add it for one that is not), and the home page's "New to Antiphon?" names them. A prompt for one of your repos
carries what an operator's does (its flows and problems, whether a flow file exists, its screens.yaml, its environments), because
reading your own repo is enough. Every repo prompt now starts with whether Antiphon follows the repo. A repo that is not yours, for
a sign-in that reaches only reviews, still gets no facts, and the prompt says so. Sign in again to pick up a repo you were given
push access to since.

**Checking a file before it is pushed** (GitHub #242). `POST /api/config/check` with `{ file, text, repo? }` reads one file with the
reader Antiphon reads it with at a commit (`ConfigCheckService`) and answers `{ file, kind, ok, problems[], warnings[], read[] }`:
- `.antiphon/flows/*.yaml`: `FlowParser` (with the stages' environments) and the catalog's 64,000-character cap;
- `.antiphon/screens.yaml`: `ScreensConfig.Parse`;
- `.antiphon/review/policy.yaml`: the triggers and policy readers, then the policy layering a review runs over this instance's
  `Review:Policy` (`repo` picks its `Review:Policy:Repos` entry), every `policyPaths` entry applied as if the change touched it. A
  layer a review would leave out is a problem; what a reader passes over, or a value a guard refuses, is a warning.

`read` says what Antiphon understood (a flow's stages, the screens' viewports and book, the policy's sections). The route reads no
repo, no commit and nothing stored, so any BYOA key may call it (and a sign-in that reaches only reviews). Rules between files (two
flows marked `default: true`, a team layer's flow of the same name) need the files together: `GET /api/flows?repo=&sha=` checks
those once the branch is pushed. That route, `GET /api/environments`, `GET /api/screens` and `GET /api/scenarios` are open to a key
with `reviews.read`, so the guides' "Check it" steps work with a key. Every guide example is also checked through the route in
`ConfigGuideExamplesTests`.

**The Set up checklist** (GitHub #244). Under the next steps, the home page shows a small "Set up" checklist for the signed-in
person (`GET /api/guides/setup`, `GuideSetupService`), each item linking its guide and ticking itself from what Antiphon knows:
1. A repo followed (Add a repo): for a sign-in that sees every repo, any repo Antiphon follows; otherwise one of your own repos
   (`yourRepos`) that Antiphon follows.
2. Its own flows (Flows): one of those repos has declared flows (`yourRepos[].flows`, the same state as the followed repos'). Not
   done, it links the Flows guide for the repo on the built-in flow.
3. Notifications on (Notifications): a browser push subscription, or a linked chat account (not revoked) that receives asks.
4. A BYOA key made (Agents and runners): any key you made, even one since revoked or expired.

It hides once every item is done, or when the person dismisses it (`PUT /api/guides/setup` with `{ dismissed }`). The dismissal is
kept per person in `PersonSettings` (one row per lowercased login, `SetupDismissedAt`), so it holds on every device; `false` shows
it again. A BYOA key cannot read or change it (the guides routes are not in the BYOA table).

**The home page.**
- With no repo followed: "Antiphon is not following any repo yet", with Add a repo, Get started and All guides.
- For a sign-in that reaches only reviews: "New to Antiphon?", what Needs me lists, and the same links.
- An empty Needs me says what will show up there (reviews, approvals, agents' questions, card decisions, promotions and
  rollbacks), with Get started.
- Under the Team flow pane: the repos still on the built-in flow, with Configure flows (for one repo, the guide opens with it
  filled in). The pane hides its team and repo filters while there is nothing to filter.
- "No team yet" under the greeting links the Teams and people guide.
