# UI/UX for supervising AI agents: principles for a multi-agent code-review page

Researched 2026-12-22, web only.

How to read the evidence labels:

- **Study**: measured data or a described qualitative method. Vendor-run studies are marked, because the vendor benefits from the result.
- **Vendor doc**: a changelog, product doc or guideline. It shows what a team shipped and why they say they did. It does not show that the design works.
- **Opinion**: a blog, position paper or design proposal.
- "Read" means the full page. "Read in part" means I pulled the page text and read the relevant sections, not all of it.

"What it means" lines are my inference, not claims from the source.

## Principles

### 1. Ask for few approvals, and make each one a real decision

- **Rule:** Spend a human approval only where judgement changes the outcome; let machine checks settle the rest.
- **Why:** Claude Code users approve 97% of permission prompts but reject 39% of plans. In a test with 1,053 paid testers, people stopped a planted dangerous command 13.6% of the time (the classifier stopped 89%). They stopped about 17% early in a session and about 5% after 50 or more prompts. An earlier Anthropic post gave the approval figure as 93%.
- **Source:** [Auto mode is now the default in Claude Code](https://claude.com/blog/auto-mode-default-in-claude-code) (read); [Claude Code auto mode, engineering post](https://www.anthropic.com/engineering/claude-code-auto-mode) (read in part)
- **Evidence:** Study, vendor-run and in the vendor's favour. Testers worked in a study environment, not on their own code.
- **What it means:** Do not put approve/reject on every finding or every agent step. Ask once per meaningful unit, such as "accept this verdict" or "settle this disagreement". Show how many decisions remain.

### 2. Support stepping in, not only signing off

- **Rule:** Give the supervisor a visible way to interrupt, redirect or reopen at any time.
- **Why:** As users gain experience they auto-approve more (about 20% of sessions rising to over 40%) and also interrupt more (5% of turns rising to about 9%). Anthropic concludes that oversight means being able to intervene when it matters, not approving every action.
- **Source:** [Measuring AI agent autonomy in practice](https://www.anthropic.com/research/measuring-agent-autonomy) (read in part)
- **Evidence:** Study, vendor-run, large usage data from one product.
- **What it means:** Keep "stop", "ask this reviewer" and "re-run" reachable while agents work, not only at the final gate.

### 3. A warning alone does not protect anyone; attach the evidence and a proposed action

- **Rule:** Every serious flag should carry the exact code, the consequence and a concrete next step.
- **Why:** In five-hour sessions with a sabotaging coding agent, 94% of participants without a monitor missed it. With a monitor that alerted correctly, the bad code still survived in 9 of 16 sessions. The main cause was not looking at the code; the next was accepting the agent's plausible explanation. 70% preferred a monitor that recommends a fix and waits; 9% preferred flag-only.
- **Source:** [Coding with "Enemy": Can Human Developers Detect AI Agent Sabotage?](https://arxiv.org/html/2606.05647v1) (read in part)
- **Evidence:** Study, over 100 participants. The alert result rests on 16 sessions.
- **What it means:** Show the offending lines inside the finding card. Put the author agent's rebuttal beside the code, labelled as a claim, never in place of the code.

### 4. Add friction only at high-stakes moments

- **Rule:** Keep routine actions fast, and slow the person down only where a wrong click is costly.
- **Why:** The paper argues that overseeing agents wears down the attention oversight needs. It proposes recording your own view before seeing the agent's, asking what an approval rests on, reviewing a logical unit as a batch, and automated pre-checks. It also notes that users may dislike systems that reduce over-reliance.
- **Source:** [AI Agents Push Humans Out of the Loop](https://arxiv.org/html/2608.23642v4) (read in part)
- **Evidence:** Opinion: a position paper that reviews other studies. It does not test its own proposals.
- **What it means:** When a human overrides a blocking finding or settles a dispute, ask for a one-line reason. Do not ask for one when they dismiss a nit.

### 5. Organise the queue by whose turn it is

- **Rule:** The first grouping should be "needs you", then "waiting on others", then "done".
- **Why:** Gerrit keeps an attention set of people expected to act. Replying removes you and passes the turn. The dashboard has a "Your turn" section and shows how long the owner has waited. The hovercard says whether, why and when someone was added. Service accounts are never added. GitHub's inbox separates reviews requested of you, reviews requested of your teams, PRs that need fixing and PRs ready to merge. Graphite's default sections are similar.
- **Source:** [Gerrit attention set](https://gerrit-review.googlesource.com/Documentation/user-attention-set.html) (read through a summariser plus text checks); GitHub changelogs for [April](https://github.blog/changelog/2026-04-23-global-pull-requests-dashboard-moves-to-opt-out-public-preview) and [July 2026](https://github.blog/changelog/2026-07-09-new-pull-requests-dashboard-is-now-generally-available) (read); [Graphite PR inbox](https://graphite.com/docs/use-pr-inbox.md) (read)
- **Evidence:** Vendor docs. Three independent products converge on this, but none publishes outcome data.
- **What it means:** Store the turn as data: who, why, since when. Agent activity should not place an item in a person's queue until a person is needed.

### 6. Let people clear the queue without leaving it

- **Rule:** Show a small decision card beside the list and advance to the next item after each action.
- **Why:** The ProPR proposal says triage cost a page change per item. It specifies a list plus a card that answers "why did the AI stop, and is it safe to continue?", a diff of at most 2 files and 12 lines each, one link to the full workbench, j/k keys and automatic advance. GitHub's inbox and Linear's inbox also support j/k; Linear adds snooze.
- **Source:** [ProPR issue 3064](https://github.com/integry/propr/issues/3064) (read); [Linear Inbox](https://linear.app/docs/inbox.md) (read)
- **Evidence:** Opinion for the issue: an AI-written design spec for one product, now closed. Vendor doc for Linear.
- **What it means:** Keep triage and deep review as separate surfaces. The triage card should never grow into the full review page.

### 7. Show fewer, verified findings

- **Rule:** Check, merge and filter findings before a person sees them, and count what was left out.
- **Why:** ByteDance found that developers ignore review comments entirely when there are many, and that early wrong comments damage trust, so it favoured precision over recall. Google requires new checks to stay under 10% "effective false positives", meaning results the developer did not act on, whatever the reason. Claude Code Review has a verification step, then removes duplicates and ranks.
- **Source:** [BitsAI-CR](https://arxiv.org/html/2501.15134) (read in part); [Software Engineering at Google, ch. 20](https://abseil.io/resources/swe-book/html/ch20.html) (read in part); [Claude Code Review](https://code.claude.com/docs/en/code-review.md) (read)
- **Evidence:** Study plus long industrial practice (ByteDance, Google); vendor doc for the last.
- **What it means:** Several agents reporting one problem should produce one card with several names on it. Show "12 raised, 4 shown, 8 filtered" with a link to the rest.

### 8. Write each finding so it can be acted on in place

- **Rule:** Anchor the finding to exact lines, keep it short, and include the code for a fix.
- **Why:** Across 178 repositories, 60% of valid human comments led to changes, against 0.9% to 19.2% for AI tools. Comments did better when they were concise, code-heavy and attached to a specific hunk. Of 30 sampled PR-level comments, only one was even partly addressed. In a survey at a large company, 53% said AI comments were too verbose at least half the time, and 39% said there were too many.
- **Source:** [Does AI Code Review Lead to Code Changes?](https://arxiv.org/html/2508.18771v2) (read in part); [Level Up! AI-Driven Challenges and Adaptations to Code Review Practices](https://arxiv.org/html/2611.18939) (read in part)
- **Evidence:** Study, two independent ones. The first is correlational and its factor analysis covers four tools, mostly older models. The second is self-reported from one company.
- **What it means:** Card order: one-sentence problem, code, consequence, suggested fix. Fold the reasoning behind "why this was flagged", as Claude Code Review does.

### 9. Use a few severity levels that each imply an action

- **Rule:** Use about three levels, defined by what the reader should do, and keep pre-existing problems separate.
- **Why:** Claude Code Review uses Important (fix before merging), Nit, and Pre-existing. Devin Review launched with probable bugs, warnings and FYI. PAIR warns that numeric confidence is hard for people to interpret and should be tested with users.
- **Source:** [Claude Code Review on pull requests](https://code.claude.com/docs/en/code-review-pull-requests.md) (read in part); [Devin Review launch post](https://cognition.com/blog/devin-review) (read); [PAIR: Explainability + Trust](https://pair.withgoogle.com/chapter/explainability-trust/) (read in part)
- **Evidence:** Vendor docs and guidance. I found no study comparing severity schemes.
- **What it means:** Label by consequence: "blocks merge", "worth fixing", "not from this change". Prefer "3 of 4 reviewers found this" to "82% confident".

### 10. Give every finding a visible state, and make disagreement one of them

- **Rule:** Track each finding from open to fixed or rejected, keep who decided and why, and carry it across rounds.
- **Why:** Devin lists findings by what is left to do: needs your attention, being fixed, fixed, invalidated (optional reason, can be reopened). It carries findings forward on new pushes and names any reviewer that failed to finish. In Claude Code Review, a reply leaves the thread open and the next review reads it. Google has "Not useful" and "Please fix" buttons, and uses the clicks to repair or disable checks.
- **Source:** [Devin Review docs](https://docs.devin.ai/work-with-devin/devin-review.md) (read in part); [Claude Code Review on pull requests](https://code.claude.com/docs/en/code-review-pull-requests.md) (read in part); [Software Engineering at Google, ch. 20](https://abseil.io/resources/swe-book/html/ch20.html) (read in part)
- **Evidence:** Vendor docs; long practice at Google.
- **What it means:** Add an explicit "disputed" state that shows both positions side by side with the code and names who settles it. None of these sources documents a dedicated dispute view, so this part is our design to test.

### 11. Treat agreement between agents as a signal, not proof

- **Rule:** Show how many reviewers agreed, whether they worked independently, and who disagreed.
- **Why:** An early Bugbot ran eight parallel passes with shuffled diff order and dropped bugs found by only one pass; Cursor treated agreement as a stronger sign that a bug was real. In a study of 17 developers, some trusted agents more when two agreed, which the authors discuss as a form of social proof tied to automation bias.
- **Source:** [Building Bugbot](https://cursor.com/blog/building-bugbot) (read in part); [Human oversight of agentic systems in practice](https://arxiv.org/html/2606.05391) (read in part)
- **Evidence:** Vendor engineering post; small qualitative study.
- **What it means:** Do not colour "all agents agree" as safe. Say whether the reviewers shared a model or saw each other's output, and never hide a lone serious finding just because it had one vote.

### 12. Start with intent and a guided order, not an alphabetical file list

- **Rule:** Open with what the change is for, then group the diff by logical change.
- **Why:** 71% of surveyed developers said review has moved towards design and intent. More context on intent was among the most helpful non-AI strategies. Devin Review groups connected changes, orders them and explains each, because GitHub lists files alphabetically. GitHub now lets reviewers dock the description, comments and merge status beside the diff.
- **Source:** [Level Up!](https://arxiv.org/html/2611.18939) (read in part); [Devin Review launch post](https://cognition.com/blog/devin-review) (read); [GitHub side-by-side panels](https://github.blog/changelog/2026-03-19-view-code-and-comments-side-by-side-in-pull-request-files-changed-page/) (read in part)
- **Evidence:** Survey study for intent; vendor docs for grouping.
- **What it means:** Page order: purpose, verdict, open decisions, grouped diff with findings inline. Keep a plain file-tree view as an option.

### 13. Make the transcript readable, with subagents folded into cards

- **Rule:** Show reasoning next to the action it caused, summarise each tool call in one line, and fold each subagent into a named card.
- **Why:** Laminar argues that the usual question is "why did it call this tool here", which a span tree buries. Its cards show each subagent's input and output, open in place and hold the scroll position. HoneyHive also groups multi-agent messages into collapsible sections by agent. Langfuse now offers the same messages, tree, timeline and graph views for traces and sessions.
- **Source:** [Laminar transcript view](https://laminar.sh/blog/transcript-view-agent-traces) (read); [HoneyHive thread view](https://docs.honeyhive.ai/v2/tracing/thread-view) (read through a summariser); [Langfuse unified view](https://langfuse.com/changelog/2026-12-01-unified-trace-session-view.md) (read)
- **Evidence:** Vendor docs and opinion. Several vendors converge.
- **What it means:** One card per reviewer agent: what it was asked, what it concluded, how long it took. The transcript is a drill-down from a finding, not the landing view.

### 14. Show the shape of the run first, then let people zoom

- **Rule:** Give a one-screen overview of who ran when, what failed and what is slow, linked to the detail.
- **Why:** Langfuse's timeline fits the whole trace on one screen, uses colour for type, and restores names as you zoom. Honeycomb shows a lane per agent, summary counts and a "Show Failures Only" switch. In a small controlled study, a purpose-built agent interface let people answer questions about a run 38% faster (90 s against 145 s).
- **Source:** [Langfuse Responsive Timeline](https://langfuse.com/changelog/2026-08-28-responsive-timeline.md) (read); [Honeycomb Agent Timeline](https://www.honeycomb.io/blog/agent-timeline-generally-available) (read in part); [AgentGUI](https://arxiv.org/html/2607.26300) (read in part)
- **Evidence:** Vendor docs, plus a study with 8 participants that tested a whole interface, not a timeline alone.
- **What it means:** A thin strip with one lane per reviewer is enough. Clicking a lane should scroll to that agent's card.

### 15. Say plainly what state each agent is in, and who owns the outcome

- **Rule:** Use a small fixed set of states, separate "working" from "waiting for you", and name the accountable human.
- **Why:** Linear's guidelines ask agents to acknowledge at once, to show whether they are thinking, waiting for input, executing or finished, and to be marked as agents. They say final responsibility stays with a human. NN/g's first heuristic says to keep users informed through timely feedback. GitHub changed its overview so that failed optional checks no longer make a mergeable PR look blocked.
- **Source:** [Linear Agent Interaction Guidelines](https://linear.app/developers/aig.md) (read); [NN/g 10 heuristics](https://www.nngroup.com/articles/ten-usability-heuristics/) (read in part); [GitHub overview improvements](https://github.blog/changelog/2026-11-19-improvements-on-the-pull-request-overview-in-public-preview) (read)
- **Evidence:** Vendor guidance and long-established heuristics.
- **What it means:** Show "waiting for you since 14:05: choose A or B", not a spinner. A reviewer that crashed must look different from one that found nothing.

### 16. Give a late joiner a chronological catch-up tied to real artefacts

- **Rule:** Offer "what happened since you last looked" as a short dated list that links to code and decisions.
- **Why:** In a lab study, programmers resuming interrupted tasks succeeded twice as often with automated activity cues as with their own notes alone. They strongly preferred the cue that was chronological and showed code snippets. Laminar's trace chat cites clickable spans, so a wrong summary can be spotted.
- **Source:** [Evaluating Cues for Resuming Interrupted Programming Tasks](https://www.microsoft.com/en-us/research/publication/evaluating-cues-for-resuming-interrupted-programming-tasks/) (abstract read, not the paper); [Laminar transcript view](https://laminar.sh/blog/transcript-view-agent-traces) (read)
- **Evidence:** Study, but from 2010, and about people resuming their own work. Applying it to agents' work is my extension.
- **What it means:** Top of page: current verdict, open decisions, then changes since your last visit. Every line links to a finding, commit or message.

### 17. Show proof of the result, not the agent's account of it

- **Rule:** Put test output, screenshots and commands run beside the claim they support.
- **Why:** Developers in the 17-person study used shortcuts: treating the plan as what the agent did, passing tests as proof of correctness, and skimming summaries. Claude Code's guide says to ask for the command and its output, because "all tests pass" on its own says little. Cursor's cloud agents attach screenshots, videos and logs to the PR.
- **Source:** [Human oversight of agentic systems in practice](https://arxiv.org/html/2606.05391) (read in part); [Claude Code best practices](https://code.claude.com/docs/en/best-practices.md) (read in part); [Cursor cloud agent capabilities](https://cursor.com/docs/cloud-agent/capabilities.md) (read in part)
- **Evidence:** Small qualitative study; vendor docs.
- **What it means:** Label each statement as "verified" (with a link to the output) or "reported by agent". State what was not checked.

### 18. Make every decision easy to do, undo and reach by keyboard

- **Rule:** Name buttons by their effect, support undo, and meet WCAG 2.2 AA.
- **Why:** NN/g asks for clear exits, undo, and prevention of costly errors first. HAX asks for efficient dismissal (G8), efficient correction (G9) and showing the consequences of actions (G16). WCAG 2.2 adds a 24 by 24 CSS pixel minimum target (with exceptions), focus not fully hidden by sticky bars, and an alternative to dragging. Status updates must reach assistive technology without taking focus (4.1.3).
- **Source:** [NN/g 10 heuristics](https://www.nngroup.com/articles/ten-usability-heuristics/) (read in part); [HAX library](https://www.microsoft.com/en-us/haxtoolkit/library/) (read through a summariser); [What's new in WCAG 2.2](https://www.w3.org/WAI/standards-guidelines/wcag/new-in-22/) (read in part); [Status messages](https://www.w3.org/WAI/WCAG22/Understanding/status-messages.html) (read in part)
- **Evidence:** WCAG is a standard. HAX was checked with 49 practitioners against 20 products ([CHI 2019 abstract](https://www.microsoft.com/en-us/research/publication/guidelines-for-human-ai-interaction/)). NN/g is expert heuristics.
- **What it means:** Use "Reject finding" and "Send back to author agent", not "OK". Live agent updates must not move focus or shift the button under the cursor. Check any sticky decision bar against the focus rule.

## Method: how agents should do UI work

1. **Ground it before drawing.** Anthropic's [frontend-design skill](https://raw.githubusercontent.com/anthropics/skills/main/skills/frontend-design/SKILL.md) (read) says to settle the subject, audience and main job, write a short plan for colour, type and layout, and check that plan against the brief before coding. It warns against default looks: identical rounded cards, all-caps labels above headings, decorative gradients. It leans towards distinctive visual identity, so for a dense work tool use its structure, restraint and copy advice more than its call for aesthetic risk.
2. **Subtract.** Langfuse's designer asks of each element: why add it, can it go, can it appear only once someone shows interest? ([blog](https://langfuse.com/blog/2026-11-19-comfortable-with-being-uncomfortable.md), read; opinion)
3. **Look at the rendered page, not the code.** A vision model critiquing rendered pages raised scores by 17.8% for a 14B model and 10.8% for Claude 4.5 Sonnet at the best cycle. Refining without a critic gave only 1.5% (measured on the 14B model). The scores come from a model judge, and the authors say it may miss accessibility problems. ([Vision-Guided Iterative Refinement](https://arxiv.org/html/2604.05839), read in part; study)
4. **Use a separate critic with written criteria.** Anthropic found that agents praise their own work, and that tuning a separate sceptical evaluator is easier than making a generator self-critical. The evaluator used Playwright on the live page. Scores rose and then levelled off, and a middle version was sometimes better than the last, so keep every version. ([Harness design for long-running apps](https://www.anthropic.com/engineering/harness-design-long-running-apps), read in part; vendor engineering post)
5. **Keep the taste review and the automated checks apart until both finish.** The community skill [Impeccable critique](https://raw.githubusercontent.com/pbakaus/impeccable/main/skill/reference/critique.md) (read in part; opinion) runs a design review and a detector as two isolated agents. It scores Nielsen's ten heuristics from 0 to 4 and gives each defect a severity, location and fix.
6. **Know when to stop.** GPT-4 heuristic evaluation was useful on poor designs but got worse as the design improved, so the authors call it unsuitable as an iterative tool. ([Duan et al.](https://arxiv.org/html/2403.13139v1), read in part; study, 51 UIs, an older model that saw JSON rather than pixels.) A later pipeline for screenshot critique closed only 22% of the gap to human critics. ([Visual prompting for design critique](https://arxiv.org/html/2412.16829v2), read in part; study)
7. **Ship in small pieces with pictures.** Langfuse's first redesign PR was over 8,000 lines and nobody could test it. It became about fifteen changes, each safe to merge alone, with before-and-after images and edge cases in Storybook. (same Langfuse blog)

**Suggested loop (my synthesis):**

- Write the page's one job and its top three user questions.
- Build with real data in every state: empty, running, one finding, forty findings, disputed, crashed reviewer, late joiner.
- Take screenshots at desktop and narrow widths, light and dark.
- Have a fresh critic agent use the live page, scoring Nielsen's ten plus the principles above.
- Run automated accessibility checks and a keyboard-only pass.
- Fix the serious defects, stop after two or three rounds, then have a person do a timed task.

## Gaps and cautions

- I found no study that tests a UI for disputes between review agents. Principle 10's dispute view is untested.
- I found no controlled comparison of severity schemes, or of showing findings one at a time against as a list. One interviewee in the Level Up! study preferred one at a time.
- Another study found that PRs reviewed only by bots merged less often (45% against 68% for human-only) and linked this to noisy comments. Its noise measure is keyword-based and the design is correlational, so I did not base a principle on it. ([arXiv 2604.03196](https://arxiv.org/html/2604.03196v1), read in part)
- I found no NN/g article about long-running agents; the NN/g points here are general heuristics.

## Sources I could not open

| Source | What happened |
|---|---|
| [DevOps.com on GitHub's PR inbox](https://devops.com/githubs-redesigned-pr-inbox-tackles-the-review-bottleneck-ai-created) (a requested starting URL) | 403. Used GitHub's own changelogs instead. |
| [The New Stack on auto mode](https://thenewstack.io/claude-code-auto-mode/) | 403. Seen only in a search snippet; the same numbers were confirmed in Anthropic's post. |
| [CACM, Lessons from Building Static Analysis Tools at Google](https://cacm.acm.org/research/lessons-from-building-static-analysis-tools-at-google/) | 403. Used the Google book chapter instead. |
| Linear docs pages for coding sessions and code reviews | The .md addresses I tried returned 404. |
| GitHub changelog entries of 3 and 17 December 2026 on the PR Overview | My guessed addresses returned 404. Only their titles were seen, in a sidebar. |

Opened but thin: the HAX AI guidelines starting page only links onwards, so I used the HAX library. LangSmith's docs mention Messages, Turns and Details views, but I did not open the page describing them. OpenAI's [Codex app post](https://openai.com/index/introducing-the-codex-app/) (read in part) says only that work runs in threads by project and that automation results land in a review queue.
