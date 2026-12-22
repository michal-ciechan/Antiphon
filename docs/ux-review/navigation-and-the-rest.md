# Navigation, settings and the rest of the app

Judged from story screenshots on 2026-12-22 by one agent. Scores are its opinion, not user testing. Start with [the summary](README.md).

**The three things that matter most**
1. On a phone there is no way to open the menu. The menu button is off the right edge at 390 px and 430 px.
2. On a normal laptop or desktop the menu wraps to two rows and the header cuts both off. The current page is never highlighted.
3. "What is waiting on me" is answered in five places. Home "Needs me" is the good one; the others should fold into it.

## Design critique

### Navigation: 1/5
What I saw:
- 14 flat entries with equal weight and no grouping (a 15th, Storybook, in dev builds only).
- One row needs about 1,800 px with the Needs-me badge, about 1,600 px without it (measured without the Storybook link). Below that it is two rows, both clipped by the 56 px header. At 820 px the rows run over the page title.
- The badge reads "4 N..." and "Report bug" is cut to "Repor".
- On a phone the badge, robot, help and "Report bug" push the menu button and user menu off screen.

**Every route in `client/src/App.tsx`** (48: 46 inside the layout, 2 full screen)

| Route | Menu label | How it is reached otherwise |
|---|---|---|
| `/` | Home | also the Needs-me badge |
| `/cockpit` | Cockpit | "Open cockpit" on Home |
| `/inbox` | Inbox | |
| `/workflows` | Workflows | |
| `/workflow/:id` | none | link only: workflow card, new-workflow dialog, toast |
| `/boards` | Boards | |
| `/boards/:id` | none | link only: boards, tasks, backlog rows |
| `/agents` | Agents | |
| `/agents/:id/files` (full screen) | none | link only: agent page, task detail |
| `/schedules` | Schedules | |
| `/hosts` | Hosts | |
| `/channels` | Channels | |
| `/reviews` | Reviews | |
| `/reviews/:runId` | none | link only: many places |
| `/reviews/:runId/decks/:deckId` (full screen) | none | link only: run's deck, release page |
| `/reviews/:runId/executions/:executionId/transcript` | none | link only: run page |
| `/reviews/evals` | none | link only: buttons on Reviews |
| `/reviews/evals/compare` | none | link only: evals list |
| `/reviews/evals/:evalId` | none | link only: evals list |
| `/reviews/routing` | none | link only: buttons on Reviews |
| `/reviews/policy` | none | link only: buttons on Reviews |
| `/reviews/repos` | none | link only: buttons on Reviews |
| `/reviews/settings` | none | link only: buttons on Reviews |
| `/reviews/costs` | none | link only: Reviews, stats, profile |
| `/reviews/stats/code-host` | none | link only: buttons on Reviews |
| `/reviews/stats/people/:login` | none | link only: person's profile |
| `/reviews/stats/teams/:org/:team` | none | **no link in the client**; only a link the server puts in the stats it sends |
| `/reviews/teams/:org/:team` | none | link only: trigger rules |
| `/reviews/rules/:scope` | none | link only: trigger rules |
| `/reviews/context-map` | none | link only: review repos |
| `/reviews/coverage` | none | link only: polling strip |
| `/review-checks/:checkId` | none | link only: check names |
| `/review-queue` | Review queue | |
| `/changes?repo=&pr=` | none | link only: flow strips, Needs me |
| `/plans?...` | none | link only: card thread, change, task card |
| `/thread/:cardId` | none | link only: change, Home, task card |
| `/releases/:id` | none | link only: environments pane |
| `/scenarios` | Scenarios | |
| `/orchestrator` | Orchestrator | |
| `/attention` | none | link only: glance on Cockpit, attention drawer |
| `/people` | none | user menu, only when signed in |
| `/people/:login` | none | user menu, avatars |
| `/credentials` | none | user menu ("LLM credentials") |
| `/byoa/keys` | none | user menu ("BYOA keys"), robot drawer |
| `/byoa/:area` | none | link only: robot drawer |
| `/guides` | none | "?" icon in the header |
| `/guides/:id` | none | link only: "Guide:" links on pages |
| `/settings` | Settings | |

There is no catch-all route, so an unknown address shows the header over an empty page.

**Overlaps**
- Waiting on me: Home "Needs me", Inbox, Review queue, `/attention`, and Orchestrator's "Needs attention" and "Decisions" tabs.
- Two homes: Home and Cockpit.
- Keys: Settings > API Keys, Settings > LLM Providers, LLM credentials, BYOA keys.
- Guides: `/guides` and `/byoa/:area`.
- Routing: Settings > Routing, `/reviews/routing`, and Orchestrator > Needs attention.
- Host limits: Hosts, Settings > Concurrency, and Orchestrator > Pipeline.

**Proposed: five destinations**

| Destination | Holds |
|---|---|
| **Home** | Needs me (absorbs Inbox, `/attention`, Needs attention, Decisions, and the personal review queue), My changes, Team flow. Cockpit goes away. |
| **Reviews** | Queue, Runs, Stats and costs, Evals, Rules (policy, repos, triggers, routing), as a sub-menu. A pull request gets **one** page: change, run, plan and thread as tabs. |
| **Work** | Boards, Tasks (Orchestrator's Delegations and History), Workflows, Schedules |
| **Agents** | Agents, Hosts and their limits, Channels |
| **Settings** | Projects, Keys (all four kinds), Models and routing, Configuration, Scenario book |

Header: Needs-me badge, "?" (guides, report a bug, talk to AI), user menu. People sits under the user menu, or in Home > Team.
Smallest first step, with no page moved: group the existing 14 entries under these five, fix the phone header, and highlight the current page.

### Other screens

| Screen | Score | Worst problems seen | One improvement | Merge with |
|---|---|---|---|---|
| User menu | 3 | Your name appears up to three times. Mapped identity shows a bare "user" and an unlabelled login box. | One name line, a label on the login box | - |
| Building blocks | 3 | The crash box shows raw JavaScript text. The large avatar is a rounded square. | Plain sentence, details folded | - |
| Change page | 2 | The decision sits under the strip, tabs and a flow settings card. "Picked by match hints: match hints of 'feature': title 'split'". On a phone, review text is squeezed beside its badge. | Put "Approve architecture" first; fold the flow card to one line | Review run page |
| Stage strip | 4 | A skipped stage is a struck-out "UI" with two icons and no reason visible. Long flows take 3-4 rows on a phone. | Hide skipped stages behind "1 skipped" | - |
| Team flow | 4 | Red numbers and "+2" have no label. Empty stages take the same room as busy ones. | Label the count "waiting on a person" | stays on Home |
| Plan review | 2 | Comments are listed away from the text they are about. The plan change is raw Markdown diff. Purple button is used nowhere else. | Comments beside the rendered plan | Change page tab |
| Needs me | 4 | Nine items is a long list, and late items are not grouped. A refused action only shows a brief toast. | "Late" group on top; show the refusal on the card | absorbs the four others |
| Run change | 3 | Failure text is dense and "Failed" has no colour. "Send agent to fix" is quiet exactly when it is needed. | Red status, one line of reason, primary button | Change page |
| Scenario book | 3 | Phone shots leave tall empty gaps. Scores are tiny. "Make it now" does not say what it makes. | "Take new screenshots"; worst scores first | Settings or Help |
| BYOA drawer | 2 | Three switches, a scope control and a key button come before "Copy prompt", which is all most people need. On a phone that button is cut at the bottom edge. | One big "Copy prompt", the rest under "Options" | "?" menu |
| BYOA keys | 3 | Permissions are up to seven code-like badges per row, cut off on a phone. Revoke does not ask. | "Can read reviews and cards", details on click | Keys |
| Guides | 3 | Each of 8 cards has a title link and a "Read the guide" button to the same place, plus Markdown, a prompt and a repo box. A repo that is merely not set up is shown in red. | Title and one line; copy actions inside the guide | BYOA guides |
| Schedules | 2 | Five filters above six rows. Text such as "every 10080 min" and "CARD-2431 → InProgress (Release)". Failure is only a small cut-off badge beside five unlabelled icons. | Plain sentence per row, "weekly", failed rows on top | Work |
| New schedule form | 2 | Create is off until Preview, with no hint why. Checkbox names are jargon. | One "Preview and create" step | - |
| Channels | 2 | Eight columns. "Outbound profile", "Source files only". A person writing to a channel with no agent does not stand out. | List of conversations, "nobody answers here" in amber, settings on click | Agents |
| LLM credentials | 2 | A 12-field form is always open below the table. Fingerprint, created and rotated columns crowd out spend. Spend near its cap is not marked. | "Add key" button; name, use, spend against cap | Keys |
| Settings overall | 2 | Nine flat tabs, opening on Templates, which is rarely wanted. | Four groups: Projects, Keys, Models, System | - |
| Settings > Routing | 1 | 5,650 px tall at 1440 wide. "Effective next create" says "unknown — ..." for nearly every role. "Inherits Any role" and Configure repeat 22 times. A policy paragraph nobody can use. | One list: "Hard: Fable, then GPT-6 Astra, then Opus", plus only the exceptions | absorbs review routing and model holds |
| Settings > Concurrency | 2 | "BUILT-IN DEFAULT" on every row, "LEGACYOPEN". | Show only changed limits, link "all limits" | Hosts |
| Settings > Configuration | 3 | Usable, but Override, Clear and History repeat on every row. Source badge is cut off. | Actions on row click | - |
| Settings > API Keys | 2 | A replace box is open on every row. "Value (missing)" as a label. | Set or not set, with "Replace" | Keys |
| Settings > Projects | 4 | Clear. Three unlabelled icons. Table runs off a phone. | "1 missing" should open what is missing | - |
| Settings > Templates | 3 | Built-in and custom badges are cut to "BUILT…" and "CUST…". | Sort custom first, drop the badge | Workflows |
| Settings > LLM Providers | 3 | Clear by itself, but it is one of four key screens. | Move into Keys | Keys |
| Settings > AI Agent TUI | 3 | The name means nothing to a newcomer. | "Agent programs" | Agents |
| Settings > Status | 3 | Clear, but only about GitHub. | Rename "GitHub" | Projects |
| Orchestrator > Cards | 2 | Page title sits in the middle, under "Auto-processing". Six tiles, two empty tables, then the backlog. "Tick", "SEQ 220". | What is running first; tiles in one line | Work |
| Orchestrator > Delegations, History | 3 | The board reads well; four or five badges per card do not. | Keep model and state, hide the rest | Work > Tasks |
| Orchestrator > Pipeline | 2 | Host limit forms come before the pipeline. | Move the limits to Hosts | Agents > Hosts |
| Orchestrator > Needs attention | 2 | Model holds and routing chains sit above the one blocked question. | Question first | Home |
| Orchestrator > Decisions | 4 | One question, whole text, one button. | Keep this card as the model for Needs me | Home |
| Workflow gate | 4 desktop, 1 phone | Desktop is clear, though Reject weighs as much as Approve. On a phone the feedback box vanishes and Send is off screen. | Stack the bar on a phone | - |
| Going back | 2 | "Course Correction: Affected Stages", "Update from diff", "Confirm Cascade". | "These later stages used the old version. Redo them?" | - |
| Outputs and Branch diff | 3 | Two views of the same files. File names wrap in a narrow column. | One file view with a diff switch | each other |
| Conversation, Audit | 3 | Agent Markdown shows raw `**`. A loud blue answer block in Audit. | Render the Markdown | - |

## Product bugs

Paths are under `client/src/`. "Seen" means in a screenshot or measured; "code" means read only.

1. `shared/Layout.tsx:208` Burger and user menu are off screen at 390 and 430 px, so a phone has no menu. Seen, measured.
2. `shared/Layout.tsx:111` Mantine's Anchor takes the `style` function, so the current page is never coloured. Seen, measured.
3. `shared/Layout.tsx:74` 14 entries wrap and are clipped below about 1,800 px. Seen, measured.
4. `App.tsx` has no catch-all route. Code.
5. `features/gate/GateActionBar.tsx:41` and `features/gate/PromptBar.tsx:39` do not wrap: 362 px too wide on a phone. Seen.
6. `features/workflow/StagePipeline.tsx:32` does not wrap or scroll: 440 px too wide on a phone. Seen.
7. `features/channels/ChannelsPage.tsx:211` ignores the load error and says there are no channels. Seen.
8. `features/schedules/SchedulesPage.tsx:156` says "No schedules match." under a load error, and also when none exist. Seen.
9. `features/workflow/GateView.tsx:72` says "Artifact ready for review" when there is no document. Seen.
10. `features/workflow/WorkflowOutputsTab.tsx:276` has no table extension, so a Markdown table becomes one run-on line ("TryWaitsThen11 mintry again"). Seen.
11. `features/workflow/messages/AgentMessage.tsx:35` prints Markdown as raw text. Seen.
12. Tables wider than a phone make the whole page scroll sideways: `ChannelsPage.tsx:224` (643 px), `SchedulesPage.tsx:163` (400), `settings/ProjectConfig.tsx:290` (406), `orchestrator/OrchestratorPanel.tsx:207` and `:295` (732), `settings/ConfigurationSettingsTab.tsx` (618). In Routing the columns overlap instead. Seen.
13. `features/flows/PlanReviewPanel.tsx:119` and `features/flows/ChangeViewerPage.tsx:261` do not wrap: text falls to a 50-100 px column on a phone. Seen.
14. `api/client.ts:21` builds "API Error 500: ..." and `settings/StatusTab.tsx:56`, `ProjectConfig.tsx:79`, `TemplateManager.tsx:196`, `OrchestratorPanel.tsx:136` show it, dropping the server's own explanation. Other pages use `getApiErrorMessage`. Seen. The blank after the colon may be the stub, which sends no status text.
15. `features/orchestrator/KeepSixPanel.tsx:34` `formatInstant` prints raw ISO time; Routing does the same for holds and usage. `RoutingSettingsTab.tsx:192` prints "AutoDetected". Seen.
16. `features/credentials/CredentialsPage.tsx:289` and `features/byoa/ByoaKeysPage.tsx:221` revoke a key on one click, with no confirmation. Code.
17. `features/credentials/CredentialsPage.tsx:401` shows "run run-612" and drops the detail when there is a run. Seen.
18. `features/teamHome/NeedsMePane.tsx:228` a refused action is only a toast; the card stays as if nothing happened. Seen.
19. `shared/ErrorBoundary.tsx:30` shows the raw error; its button says "Go to Dashboard" but the page is called Home (`:43`). Seen.
20. `shared/people/UserAvatar.tsx:22,25,30` `radius="xl"` leaves the large avatar a rounded square. Seen.
21. Badges cut off at 1440 px: Schedules (`SchedulesPage.tsx:238`, `:253`), Templates (`TemplateManager.tsx:235`), Configuration (`ConfigurationSettingsTab.tsx:164`), credential status (`CredentialsPage.tsx:49-51`). Seen.

**Storybook, not product:** seven existing story files set `Date.now` for good when loaded: `HomePage`, `TasksSection`, `AttentionPage`, `DelegationsBoard`, `DelegationsHistory`, `PipelineStagesPanel`, `BacklogSection`. After the owner opens one, "2h ago" labels in later stories can be wrong until a reload. My Orchestrator stories set it and put it back.

## Not covered

- Not made: edit windows for a template, provider, project, project setup and agent program; the routing cell editor; the side-by-side diff; the version history menu when open.
- ArtifactViewer and VersionHistory appear only inside the gate stories, not by themselves.
- Phone shots do not exist for every Settings and Orchestrator tab: only Projects, Routing, Configuration, Cards and Needs attention.
- `/attention`, Inbox, Hosts, Agents, Boards, Reviews and Cockpit were not mine. I judge their overlap from code and routes, not from a design look.
- Not checked: light theme, keyboard use, screen readers, Safari or Firefox, or any of this against a real server. The link map comes from a text search, so a link built in an unusual way could be missing.
