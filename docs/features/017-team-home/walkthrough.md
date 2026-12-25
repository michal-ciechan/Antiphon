# First-day walkthrough (GitHub #241)

Antiphon walked through as three people on their first day:

- a new teammate signed in with GitHub, with no repo and no team;
- a repo owner;
- an operator.

Each step is a scenario story in the scenario book: `client/src/scenarios/J9-find-my-way-in.stories.tsx`, job J9 "Find my way in".
The screenshots come from the book's own capture (`screens-capture.mjs`, `mode: "book"`), at desktop (1440x900) and phone
(390x844) width, in [walkthrough/](walkthrough/).

**The rubric** (from #240):
- **Simple**, 1 to 5: where do I look?
- **Obvious**, 1 to 5: what do I do, and in how many clicks?

"First cut" is the first capture of #241. "Now" is after the fixes listed below.

## The steps

| # | Who | Lands on | What they understand in 10 s | What waits on them | How they find how to configure | First cut (simple / obvious) | Now |
|---|---|---|---|---|---|---|---|
| 1 | Sam Lee (new teammate) | `/` | "New to Antiphon?": Needs me lists what waits on them; nothing does yet | Nothing (Needs me 0, with what will show up there) | Add a repo or Get started in the notice: one click | 4 / 5 | 5 / 5 |
| 2 | Sam | `/guides` | Eight guides, each with what it sets up and when you need it | - | Read the guide, Markdown, Copy prompt on each card | 4 / 4 | 4 / 4 |
| 3 | Sam | `/guides/add-a-repo` | Four steps: Antiphon can read the repo, follows its PRs, the review layer, check it | - | The steps, or Copy prompt with the repo | 3 / 3 | 5 / 4 |
| 4 | Alice Smith (repo owner) | Team flow on `/` | Changes per stage; "lumen/widgets uses the built-in flow" under the pane | Two changes wait on a person | Configure flows, under the pane | 4 / 3 | 4 / 4 |
| 5 | Alice | `/guides/flows?repo=lumen/widgets` | The Flows guide with her repo already in the copy prompt | - | Copy prompt for your agent: one click | 4 / 4 | 5 / 5 |
| 6 | Kenji Sato (operator) | `/guides` | Which repos need a guide: a broken flow and a repo on the built-in flow; teams are under Teams and people | lumen/ledger's flow has a problem (hotfix.yaml: unknown key 'stage') | Fix it with the Flows guide; Teams and people card | 3 / 2 | 4 / 5 |

**Acceptance: a new GitHub user on `/` can tell what is waiting and reach the Add a repo guide in two clicks or fewer.** It takes
one click (Add a repo in the notice), or two through the header's help icon (Guides, then Add a repo).

### 1. Land on the home page (new teammate)

![The home page on the first day](walkthrough/land-on-home--desktop.png)

<img src="walkthrough/land-on-home--phone.png" alt="The home page on the first day, on a phone" width="260">

- First cut: simple 4. The Team flow pane showed its team and repo filters with nothing to filter, and "No team yet" led nowhere.
- Now: the filters are gone until there is something to filter, and "No team yet" links How teams work (the Teams and people guide).
- Left as is: Open cockpit stays at the top right. It is the files cockpit, not something a newcomer needs, but it is one quiet
  button.

### 2. Open the guides (new teammate)

![The Guides page](walkthrough/open-the-guides--desktop.png)

<img src="walkthrough/before-open-the-guides--phone.png" alt="First cut on a phone: the badge squeezes the Add a repo title" width="260"> <img src="walkthrough/open-the-guides--phone.png" alt="Now on a phone" width="260">

- First cut, on a phone: the badge "Antiphon follows no repo yet" squeezed the Add a repo title to one word per line (the book's
  `squeezed` check). The badge was also wrong for this person: their sign-in reaches only reviews, so Antiphon does not show them
  repos at all.
- Now: the header wraps, and the repo hints show only to someone who can see the repos.
- Still 4 / 4: eight cards with three actions each is a lot to scan, and a repo guide's `owner/name` box is not explained until
  you use it. #243 offers the person's own repos there (done: the box groups them, marked followed or not, and the page lists
  them under "Your repos").

### 3. Read Add a repo (new teammate)

<img src="walkthrough/before-read-add-a-repo--desktop.png" alt="First cut: the title and summary twice, then the agent's instructions" width="640">

![Now: the steps first](walkthrough/read-add-a-repo--desktop.png)

<img src="walkthrough/read-add-a-repo--phone.png" alt="Now on a phone" width="260">

- First cut: 3 / 3.
  - The page showed the title and summary, then the Markdown's own title and summary again.
  - Then "How to use this guide", which speaks to a coding agent ("You are a coding agent...").
  - On a phone the page was 802 px wide (a code block).
- Now: the page shows the steps straight after the copy prompt. The agent's block stays in the Markdown and in the copy prompt.
  Code blocks and tables scroll inside the guide, and the text is the app's small size. The BYOA usage guides use the same
  styles.
- Obvious stays at 4: step 2 needs write access to the repo or an operator, which a newcomer may not have. The guide says so.

### 4. See the repo is on the built-in flow (repo owner)

![The Team flow pane with the built-in flow hint](walkthrough/see-the-builtin-flow--desktop.png)

- First cut: obvious 3. Configure flows opened the Flows guide without the repo, so the owner typed it again.
- Now: the link carries `?repo=lumen/widgets`, and the guide's copy prompt starts with it filled in.
- Still 4 / 4: the hint is a small dimmed line under the pane.

### 5. Copy the Flows prompt (repo owner)

![The Flows guide with the repo filled in](walkthrough/copy-the-flows-prompt--desktop.png)

<img src="walkthrough/copy-the-flows-prompt--phone.png" alt="On a phone" width="260">

- First cut: 4 / 4. The same agent block came first, and on a phone the page was 415 px wide.
- Now: 5 / 5. The repo is filled in, so it is one click to copy. After the copy the page lists what the agent was told.

### 6. See which repos are set up (operator)

<img src="walkthrough/before-see-what-is-set-up--desktop.png" alt="First cut: counts but not which repos" width="640">

![Now: the repos that need a guide, first](walkthrough/see-what-is-set-up--desktop.png)

<img src="walkthrough/see-what-is-set-up--phone.png" alt="Now on a phone" width="260">

- First cut: 3 / 2. The cards said "2 of 3 repos with their own flows" but not which. lumen/ledger's broken flow, which silently
  falls back to the default, showed nowhere.
- Now: "Repos that need a guide" comes first, naming the broken flow's problem with Fix it with the Flows guide, and the repo on
  the built-in flow with Configure flows. Below the guides, every followed repo is listed with its flows, environments and
  screens.
- First try at the list: a table scrolled sideways on a phone and cut off its links. It is a list now.

## The copy prompt, checked by hand

The issue asks for one check by hand: paste the Flows prompt into an agent in a repo with no flows, and see that Antiphon reads
the file it writes. It was run on 2026-12-13:

- **The repo:** a small git repo with a README saying payments-core owns `src/Payments` and `migrations`.
- **The input:** the prompt from `GuidesService.Prompt`, with the facts "No flow file at the default branch: the built-in flow
  (build, code, merge) applies." and "Antiphon reports no problem in the flows."
- **The agent:** a fresh Claude Code subagent that knew nothing else. It read the rendered `/byoa/flows.md` from a file, because
  the sandbox had no network.

**The result**
- The agent made a branch `antiphon/flows` and wrote `.antiphon/flows/default.yaml`:
  - build;
  - an architecture stage with `require-person` on `src/Payments/**` and `migrations/**`, approvers `payments-core`, `sla: 1d`
    and `otherwise: agent`;
  - an advisory UI stage on `client/**`;
  - code;
  - merge.
- It wrote the pull request description, and kept `main` untouched.
- **`FlowParser.Parse` and `EnvironmentSpecs.Of` read the file with no problem** (flow `default`, 5 stages, 0 problems).

It could not run the prompt's step 3 (`GET /api/flows?repo=&sha=`), which needs the branch pushed and Antiphon reachable. #242
adds a check that needs neither.

It listed what it had to guess. The Flows guide now answers:
- how the parts of `when` and `require-person` combine (any part matches);
- that a stage whose `when` does not match is skipped before `require-person` is read;
- that `require-person` is read on an architecture stage, and what `otherwise: agent` means;
- the ids a stage without a review can use (`shape`, `build`, `merge` and their aliases);
- that `match` is optional;
- how to write a team;
- the order flows are picked in.

## Fixed along the way

- **Scenario files Storybook could not index.** J1, J2, J5, J7 and J8 exported `export default scenarioMeta('J1')`. Storybook
  indexes story files without running them, and refuses a default export that is not an object literal ("CSF: default export
  must be an object"). So a real scenario book build (#240) would have failed. Each file now exports
  `{ ...scenarioMeta(job), title: '<literal>' }`, and `scenario.test.ts` keeps each literal equal to `JOBS`. #240's smoke test
  rendered the stories in jsdom, which does not index them, so it missed this.
- **Wrapped text taken for overlapping text.** The book's `overlap` check measured a wrapped link or path as one box spanning both
  lines, which covered its neighbours. It now compares wrapped inline text line by line (`screens-lib.mjs`, `rects`).
- **CRLF in the guides.** On a Windows checkout (`text=auto`) the guides' raw strings carry CRLF. The title kept a stray `\r` and
  the guides were served with mixed line ends. `ConfigGuides.Render` and `Examples` now normalise to LF.

## Filed

- #242: check a config file without pushing it (`POST /api/config/check`), so an agent can do the prompt's check step.
- #243: offer the person's own GitHub repos in the copy prompt's repo box, with what Antiphon knows about them (done: `yourRepos`
  on `GET /api/guides`, see design.md "Your own repos").
- #244: a first-day Set up checklist on the home page that ticks itself (done: `GET /api/guides/setup`, see design.md "The Set up
  checklist").
