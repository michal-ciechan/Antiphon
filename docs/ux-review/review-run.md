# One review run: findings, decisions, transcript, deck

Judged from story screenshots on 2026-12-22 by one agent. Scores are its opinion, not user testing. Start with [the summary](README.md).

## Design critique

Overall: the content is good (titles, diffs, reasons are clear) but almost every screen shows how the engine works before it shows what the
person has to do. Three changes would help most:
1. **One decision card at the top of a run**: what is asked, why in one sentence, 2-3 buttons. Everything else goes below it.
2. **A transcript that reads like a conversation**, with the span tree as a second view.
3. **Fewer places**: a run has eight tabs. Trace, Timeline, Workflow and Lookups all answer "what did the engine do"; Config and Prompts
   answer "with which settings". Suggested: Findings, Activity, Deck, Settings.

### Decide

**Gate panel: 2/5**
- The choice comes last: reasons, then every passed check, then three radios with small grey text, then a disabled "Pick a decision" button.
- Engine wording at the most important moment: "antiphon/approval -> success at the reviewed head", "Reversal after months 5 >= 4",
  "Resets the bot-only counter", "human approval is sticky for the rest of this PR".
- A disputed finding is described twice (reasons list, then its row). With one dispute there are two sets of radios for the same ruling.
- Also: a red required check does not change the Approve option. A viewer who may not decide sees every disabled choice first and the reason
  last. "Close run" and "Another round" are shown as decided with a green tick, like an approval.
- Improve: three real buttons, **Approve**, **Send back** (opens the steer box), **Close**, under one sentence saying why a person is needed.
  Fold passed checks to "4 checks passed". For a dispute: "The reviewer says / the author says", then **Finding stands** / **Drop it**.
- Merge: move it to the top of the run page, and join it with the disputed finding's detail.

**Finding detail: 3/5**
- The best screen of the set: title, diff and explanation are easy to read.
- A finding that waits for a ruling does not say so or who rules. It still shows the author's answers (Will fix, Fixed...), while the ruling
  is in the gate panel.
- Noise before the title: "p 0.93", "bypasses round bar", "raised in R1", and "Read as: ... (model p 0.91) Correct", where "Correct" can be
  read as a verdict or as a button. The reply box is at the very bottom.
- Improve: a status line under the title ("Alice disputes this. Waiting for a ruling from payments-core") with the ruling buttons there.

**Response composer: 3/5**
- Six equal small buttons (seven for a blocker), no usual answer. Dismiss then asks for one of 7 reasons and one of 4 scopes.
- The preview repeats what was typed ("Fixed. Fixed in 3b81f0d").
- Unfinished or internal wording: "trust thresholds arrive with the trust API", "dismiss.blocker, default author", "the adjudicator can hold
  but can't concede alone".
- Improve: two clear answers, **I'll fix it** and **I disagree**, with the rest under "More". Ask for scope only after "Don't raise this again".

**Submit bar: 2/5**
- Broken on a phone: the bar is 707px wide on a 390px screen, so the post button is off screen.
- The name appears twice ("signed - Alice Smith via Antiphon", "Post 3 replies to GitHub as Alice Smith via Antiphon"). Empty state is a
  disabled "Post 0 replies".
- Improve: "Post 3 replies", hidden while there are none.

**Wide scope dialog: 2/5.** Says "Preview only in this slice... arrive with the learn API", so confirming looks like it does more than it does.
Improve: hide the wide scopes until they work.

**Fix checks: 3/5.** Shows probabilities and "below the 0.80 bar"; after a person ruled it still leads with "not confirmed". Improve: lead with
the latest ruling, by name. **Dropped and shadow findings: 2/5.** Needs the words "collate", "verifier" and "candidates" to be understood.
Improve: one "Not posted" list, with a plain reason per row. Merge both into Findings as a filter.

### Understand a run

**Run header: 2/5**
- Eight to ten buttons of equal weight share a box with the metrics. Nothing says which one matters now.
- The state is said three times: "AWAITING FIXES", "Awaiting fixes", "WAITING ON AUTHOR".
- Overlapping actions: Sync from code host, Reconcile threads, Check fixes, Request review round, Review latest changes. On a phone the buttons
  fill the first screen.
- Also: config hashes in the header; categories follow "Owners:" as if they were owners; the paused banner has two pause icons.
- Improve: title, one status sentence ("Waiting for Alice to fix 3 findings, since 2h"), one main button for that state, the rest in a "..." menu.
  Move cost, models and hashes to Activity.

**Transcript page: 2/5**
- It is a trace debugger. Rows read "execute_tool Read" and "chat opus", with no file, command or first line of text, so finding out what
  the agent did takes a click per row.
- Content is off by default, so the first view is a tree and "Content is off".
- A successful review opens with a red "Failures below" box, and its Succeeded badge has the same blue as Failed. The result (the finding) is
  raw JSON inside one row.
- On a phone the details sit under a tall tree, and badges are cut off.
- Improve: a conversation by default: thinking (folded), "Read RefundService.cs", "Ran tests: 1 of 3 failed", then the answer as finding cards.
- Merge: one reader for this page, the Trace tab's sessions and the step panel.

**Trace tab: 2/5**
- Two switches, three toggles, a search and two export links come before any data. Every row carries a "SPAN" badge.
- With waiting included, days of waiting make every bar invisible.
- Improve: hide waits by default and open on "By cost", which is the useful table. Merge with Timeline and Workflow as "Activity".

**Workflow step panel: 2/5**
- 460px wide, but the reviewer table needs more: Tokens is cut and Cost and Time are out of view.
- Each round appears three times: a table row, an output card, a "Show raw input and output" link.
- "p 96%" and "selected" run into the check's title, so picked and not picked look alike.
- Improve: open on the current round only, with older rounds folded; show checks as a tick list. Merge into Activity.

**Lookups and diff coverage: 2/5**
- The one important fact ("9 production files no reviewer saw") sits under a sentence of eleven numbers and a token table.
- Pack, group tail, shared section, prefetched: these are for people who tune the engine.
- Improve: put "No reviewer read these 9 files" on the Findings tab; move the rest to engine statistics.

**Deck: 4/5**
- The clearest screen here: a plain title per slide, risk, questions, missing tests. The Questions slide is what an approver needs.
- The tab wraps it in tools: deck type switch, policy select, Generate again, Rebuild from scratch, Regenerate slide, model and token counts, and a
  "Decks over several pull requests" form under every state.
- The call path text is too small to read at half width. On a phone the risk badge shrinks to "HI...".
- After a failure it says "Opening this tab generates one", which is not what just happened.
- Improve: show only the deck, a "..." menu and "Open full screen". Use its first and Questions slides as the top of the decision card.

### Settings and actions

**Config tab: 2/5.** Eight sub-tabs inside a tab. Opens on hashes. The policy table shows keys and JSON
(`post[round=1].minSeverity`, `["public-api","migration"]`), and the risk tier link is repeated on each row. On a phone it is 704px wide.
Improve: open with "What is different from the defaults" in sentences ("Majors block, because this touches money movement"), with the raw tables under "Details".

**Final prompts: 3/5.** Colouring text by who wrote it, and asking for a change in plain words, are good ideas. But the ten-colour legend is wider than
the prompt, and "matches the stored request byte for byte" is the loudest badge. That a section can be clicked is only said in grey text.
Improve: an "Edit" link per section. Merge with Config > Prompts.

**Summary layout: 2/5.** A template editor comes before the comment. Improve: show the comment first, "Change layout" second. It is a
setting, so move it from the run to repository settings.

**Risk tier: 2/5.** "money-movement (applied)", "GUARDS APPLY", "repo riskTiers[0]"; a high risk is shown in green. Improve: "High risk: moves money.
Needs a person's approval." in a warning colour.

**Dialogs (request round, close, pause, resume): 4/5.** Short, one main button, clear refusals. Error codes ("review_run_finished - HTTP 409") could go.
"Reviews the current head again in the same round" is confusing in a dialog called "Request review round".
**Publish and promote a dry run: 3/5.** The preview of what will be posted is good. Two similar ideas with different names; the promote text explains internals
("runs await-fixes live"). Improve: one "Go live" dialog with two choices.

**Badges: 2/5 as a system.** Nine kinds. Awaiting fixes, At gate, Approved and Done each exist as both a status and a stage, in different colours.
Finding statuses are all the same grey with a tiny dot, so Open and Fixed look alike. The run list mixes emoji and icons. Improve: one status per run
with four colours: working, waiting on you, waiting on others, finished.

## Product bugs

Paths are under client/src/features/review/ unless they start with `features/` or `shared/` (then under client/src/).

1. `run/findings/SubmitBar.tsx:66`: `wrap="nowrap"` with a long button makes the bar 707px wide on a 390px phone; the post button is off screen.
2. `run/RiskTierPanel.tsx:54`: the file `Code` chips have no break between them, so Config > Policy overflows a phone (704px). The policy table is also wider than the
   screen on its own.
3. `run/PublishDryRunModal.tsx:62` and `:137`: after the server refuses because the pull request moved, "Publish review" stays enabled and can only be refused again.
4. `run/findings/SubmitBar.tsx:82` says a failed post "stays pending and is retried"; `run/findings/FindingDetail.tsx:150` says a failed sync "is not retried on its own".
5. `ExecutionTranscriptPage.tsx:123`: the status badge has no colour per status, so Failed is blue.
6. `features/trace-viewer/TraceTreeView.tsx:205`: `background` is mixed with `backgroundImage/Size/Position` (207-211). React logs a styling error whenever a row is
   selected (10 log lines over my stories).
7. `run/RunHeader.tsx:360`: the failure reason runs into the next sentence: "...after 2 repair attempts Sync from code host rechecks...".
8. `run/GatePanel.tsx:72` and `:270`: green tick and green border for every decision, including Close and Another round.
9. Backticks in finding titles are shown as typed: `run/findings/FindingDetail.tsx:218`, `run/GatePanel.tsx:140`, `run/findings/WideScopeModal.tsx:56`.
10. `run/RunPauseControls.tsx:160-161`: the banner has a pause icon and a pause emoji.
11. `deck/DeckBlocks.tsx:61`: the risk badge shrinks to "HI..." on a phone (`wrap="nowrap"`, no fixed badge width).
12. Likely, not proven: `shared/people/usePeopleDisplay.ts:50`: a name that was shortened to initials does not widen again, so threads show "AN" or "HM" with room to spare.
13. Fixture, not product: `fake/nodeDecisionFixture.ts:18` holds a script-injection test string that shows as text wherever the shared fake run's select step is open.

## Not covered, or not checked

- Trace tab, Waterfall view: it reads a text (JSONL) route, and `stubApi` answers only JSON.
- Config sub-tabs Prompts and Diff: no story. Final prompts "what a run would send now" and "Diff with the repo now": no story.
- Deck: Release and Linked change decks, slide regeneration, and the Rollout slide have no story of their own.
- Phone width: gate panel, finding detail, submit bar, run header, transcript, trace, config policy and deck page only. Not the dialogs, lookups, final
  prompts, summary layout or step panel.
- Hover cards (run health details, tooltips) have no story. Only the dark theme was looked at. No keyboard or screen reader check.
- I did not press the buttons that change something, apart from the refusals shown in stories, and I did not compare any screen with the live server.
- `submit-bar-on-phone` and `config-policy-on-phone` overflow on purpose: they show bugs 1 and 2.
- Late in the work the shared browser on :9222 stopped producing screenshots (all timed out, for any story). I left it running and took the final shots with my
  own short-lived headless Chromium. It may need a restart before anyone uses it for screenshots.
- Every story was looked at once. After that I only re-wrapped long lines and corrected fixture names; the final pass re-shot all 134 and I looked again at 13 of them.
