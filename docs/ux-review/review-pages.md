# Other review pages, the queue and people

Judged from story screenshots on 2026-12-22 by one agent. Scores are its opinion, not user testing. Start with [the summary](README.md).

81 stories in 11 new files, plus 4 seed/harness files. No product code or existing story was changed, and no git command that changes anything was run.
`tsc -b` shows no errors in `features/review` or `features/people`; eslint is clean on my files; no line is over 140 characters.
All 81 were screenshotted after the last seed change, with no missing stub routes. I looked at every one at least once, many of them scaled down on contact sheets.

**The main finding:** there are 21 review pages plus 2 people pages, and the runs list links to 7 of them from one row of buttons.
The two lists people work from (queue and runs) show the same gates in two layouts. Merge those first.

## Critique (5 = simple and obvious)

### Pages people work from

**Review queue: 3/5.** Merge with the runs sections.
- Every row has 4 to 6 buttons of equal weight, wrapped over 2 or 3 lines. With 57 gates the page is 5,500px tall.
- The same fact appears up to three times: "Approval" badge, "needs approval" badge, then the reasons. On My PRs, the Author column is always you.
- On My PRs, who you wait on is a small avatar and initials in the fifth column. An unassigned gate only says "Unassigned", not which team must pick it up.
- On a phone the table scrolls inside its card, so only Kind and part of the title show. SLA, Take and Open are off screen.
- Improve: one main button per row (Take, Open or Nudge), the rest in a menu. On My PRs, start the row with "Waiting on Hugo Martin, 3.6h of 4h".

**Review runs, sections view: 3/5.** The best model of the set, because sections say who acts next. Make it the one inbox.
- About 560px of controls come first: 10 buttons, 6 filters, chips, polling line, KPI cards, model bars, 11 status pills. On a phone that is about 1,600px, nearly two screens.
- Columns do not line up between sections. Titles are cut ("Refunds: idempotenc...") while blank columns stay wide. "Everything else" uses a different table.
- Owner is said up to three times ("waiting on HM", team chip, "claimed by hmartin"), mixing initials and logins.
- Improve: open on the sections. Move KPIs and model bars to Insights, the polling line to Health, and the admin buttons to one Settings link.

**KPI strip 2/5:** mixes work (in review, waiting on humans) with money and model use; "calls" wraps in the model bars. Keep the first two, move the rest.
**Polling strip 2/5:** "0 unrecognised, 2 fallback polls, 0 missed, 1 late" is for operators, and failure is only small red text in the same line. Show it only when something is wrong.
**Filter bar 4/5:** compact, and its error names the valid values. The "x" beside "Refunds" looks detached from its chip.
**Publish dry runs 4/5:** a good preview, and the button says "Publish 2". Rows that will not publish still list what they would write; grey those out or group them below.
**Extensions modal 2/5:** a developer test console with raw JSON schemas, opened from the main list. Move to Settings.

### Numbers

**Team and person stats: 3/5.** Merge with costs into Insights; make person stats a tab of the profile.
- Four charts take the first 700px. The two gates past their SLA, the only thing to act on, sit in small text under Speed.
- "Hover or focus a column for its value" is printed four times. Checks are bare ids ("CHK-0510"). "11% / 18% (-9.2 pp) / 5%" packs three measures into one value.
- Improve: overdue gates first, then four headline numbers with their change, then charts.

**Costs: 2/5.** Merge into Insights.
- 13 columns, four-decimal dollars ("$2.1695", "$0.0000"), and "Superseded", "Bot-only", "At limit" unexplained.
- Three unlabelled switches in a row. "Author's team / Code-owner team" shows even when viewing authors.
- Empty shows "0 PRs, $0.0000" and a table header, with no message.
- Improve: 5 columns (who, PRs, rounds per PR, cost, cost per PR), two decimals, the rest in the opened row.

**Code host calls: 2/5.** Operator diagnostics filed under "stats". Raw milliseconds and bytes ("142000000"), full run GUIDs, and the reconcile failure at the very bottom. Move to Health, failures first, readable units.

### Rules and tuning

**Policy: 2/5.** Merge with routing, trigger rules and the team page.
- A raw JSON editor is always open. "Layer", "graph" and "bundle" assume inside knowledge.
- Revisions read "r4 r3 r2 r1", without who, when or why. Delete sits right beside Save.
- The preview, which answers "what will happen to my PR?", comes last.
- Improve: lead with "What applies to this repo, and where it comes from"; put JSON behind Edit.

**Routing plan: 2/5.** A simulator using config names ("Review:Reviewers", split, absorb, merge). The placeholder is cut ("owner/name (instance p"). Make it Policy's preview.

**Trigger rule (org): 1/5.**
- Almost 3,000px and about 40 fields, nearly all empty and marked "Inherited: -".
- The heading is "Review trigger rule" and never says which org or repo you are editing.
- The most important choice (start automatically or not) comes after 12 other fields.
- Improve: put the scope in the title, show only the settings this rule changes, and add an "Add a setting" button.

**My review settings: 2/5.** The same form for one person: 17 rule fields to say "review my pushes only when I ask". Improve: two plain questions (start on its own? re-review on each push?) and Advanced for the rest.

**Cap banners: 4/5.** Clear about what stopped, when it resets and what was skipped. Several stacked banners would push the page down.
**Repos empty / coverage empty / broken rule link: 2/5.** One grey sentence with no next step. Coverage empty does not say whether that is good news. The broken link says "Choose an instance, organization or repository rule" but offers nothing to choose.

**Context map: 1/5.** Make it a tab of the repo page.
- "Outside pack", "held", "score" and "half-life" mean nothing without the design doc.
- With no repository it is an empty form; with no items it is a table header.
- Improve: one sentence saying "files reviewers often needed but were not given", with Pin as the action.

**Check page: 3/5.**
- The heading is "CHK-0087"; the readable title is small below it. What the check looks for comes last.
- 18 stat tiles dominate, half of them "Shadow".
- Improve: title, what it looks for, then "raises a finding in 35% of runs, 17% dismissed". Collapse shadow and source.

**Evals list: 4/5.** Clear. With no evals at all it still says "No evals match these filters", and Compare is disabled without saying why.
**One eval: 2/5.** Tiny text in a column about 190px wide with the rest of the card empty; comparing needs a typed eval id. Merge with Compare.
**Compare evals: 2/5.** 5 or 6 monospace lines per cell and no winner marked. Trace badges show cut field names ("MODEL, INPUTTOKENS, OUTPUTT..."). Improve: passed, recall and cost only, best value marked, the rest on opening.

### People

**People list: 2/5.** Operator tasks (uploads, reserved icons) sit above the list. The list has no team, role, last seen or search, only whether the avatar was chosen. Every row has a red "Reset". Improve: person, team, last seen, waiting count; avatar admin on its own tab.

**Profile: 3/5.** "Waiting on them" is very useful. But your own profile also says "them" and "their", and the avatar editor pushes your work below the fold. "Their PRs waiting" and "Open pull requests and runs" list the same PR. Improve: work first, "you" on your own page, one PR list, editor behind a button.

**Shared parts: 3/5.** Two styles of round pips. The blast mini chart needs a legend. The code-host thread link is a tiny icon with no visible label. A PersonChip note is larger than the name.

### How many pages, what confuses, what to merge

**21 review routes:** runs, run, deck, transcript, evals, eval, compare evals, routing, policy, repos, team, trigger rule, my settings, code host calls, team stats, person stats, costs, context map, coverage, check, queue. **Plus 2:** people, profile.

A newcomer would confuse:
1. Queue and runs: both list what waits for me.
2. Policy, trigger rule, team page and my settings: four places for "how are my PRs reviewed?"
3. Stats, costs and profile: three places for one person's numbers, in different formats.
4. Routing (which model reviews) and triggers (when a review starts).
5. Evals and dry runs: both are runs that do not post.
6. "Repos" is also the way in to trigger rules, which its name does not say.

Suggested shape, five places instead of 21 (run, deck, transcript and check stay as detail pages):

| New place | Absorbs |
|---|---|
| Reviews (inbox) | queue, runs |
| Insights | team stats, person stats, costs, KPI cards |
| Review settings, by scope (instance, org, team, repo, me) | policy, routing, trigger rules, team page, repos, context map, my settings, extensions |
| Evals | list, one eval, compare |
| Health (operators) | code host calls, coverage, polling strip |

Inconsistent across pages:
- Back link says "Reviews", "Review runs" or "Evals", or is missing (stats, policy).
- Costs appear as $2.1695, $21.40, $6 and 62¢. Dates are ISO on some pages and local with seconds on others.
- One gate is "Approval" in the queue and "Approval gate" in its filter and on the profile. The queue shows the gate's own title, which my seed sets, so check this against real data.

## Product bugs

Paths are under `client/src/`.

1. **Revision history prints "[object Object]"** for the notify setting. `features/review/triggers/useTriggerPolicy.ts:27` calls `String(value)` on an object. The history also shows raw names (`maxRunsPerDay`, `lockedFields`) and raw JSON for paths (`TriggerRuleEditor.tsx:79`). See `review-trigger-pages--org-rule`.
2. **Profile errors lose the server's message** and show "API Error 404:". `features/people/PersonProfilePage.tsx:46`, also 199 and 202; same pattern in `PeoplePage.tsx:39`, 226 and `AvatarUploader.tsx:104`. Other pages use `getApiErrorMessage`. I saw it only at line 46; the rest is from reading.
3. **Page scrolls sideways on a phone** (page width at a 390px screen): costs 1090, context map 1087, check page 851, runs sections 764, policy 578, profile 469, people 467. The tables have no scroll container: `review/costs/ReviewCostsPage.tsx:164`, `review/contextMap/ReviewContextMapPage.tsx:84`, `review/checks/ReviewCheckPage.tsx:255`, `review/runs/RunSections.tsx:471`, `review/policy/ReviewPolicyPage.tsx:121`, `people/PersonProfilePage.tsx:269` and 325, `people/PeoplePage.tsx:52`, 101 and 177. On People this cuts off Approve and Reject.
4. **Badges shrink until unreadable.** Gate and status badges become blank squares on a phone (`people/PersonProfilePage.tsx:282`, 338). The costs "bot" badge reads "B..." on desktop (`review/costs/ReviewCostsPage.tsx:183`).
5. **Overlapping text** in the runs sections: "via @renovate[bot]" is drawn over the author's initials. `review/runs/RunSections.tsx:374` (`RowAuthor`).
6. **Policy offers a "New layer" form when the layers failed to load.** `review/policy/ReviewPolicyPage.tsx:407`. See `review-policy--load-error`.
7. **Invalid HTML, React console error:** a Badge (div) inside a Text (p). `review/checks/CheckLink.tsx:25-26`. See `review-check-page--from-a-run`.
8. **No empty message** on costs, context map or the people list, only a table header.
9. **Profile rounds small costs too far:** $1.28 per PR shows as "$1". `fmtCost`, `review/reviewFormat.ts:15`.
10. Minor: in `review/ReviewQueuePage.tsx` the author checks around "Take" can never be true, because authors get other buttons; the page's footnote still says "Take is disabled on your own PRs". A stray doc comment sits above `GateReasonDto` in `api/reviewEngine.ts` (about line 303).

## Not covered or not checked

- Real server responses. Everything is seeded; types match the DTOs, but values and wording are mine. In `review-costs--by-author`, every row has the same findings figure (2 / 1.2).
- Light theme, keyboard use, screen readers, hover cards and tooltips, and tablet widths.
- Actions (Take, Save, Publish, Approve) were not clicked through, apart from what a few stories do to open their state.
- No phone stories for routing, one eval, compare, code host calls, org rule or the two modals.
- Loading stories only for the check page and team stats.
- `/reviews/teams/...`, the filled repos and coverage pages, and other trigger pages were already in `ReviewTriggers.stories.tsx`; I did not re-judge them.
- Stories pin the clock to 2026-12-21 09:30 UTC, but "Local time" on a profile still follows the real clock, so that text changes between screenshots.
- Phone screenshots include Storybook's own 32px padding, so real phones have slightly more room than shown.
