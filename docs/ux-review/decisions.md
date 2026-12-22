# What was decided, 2026-12-22

The owner's answers to the review pack. They lead over the pack's own recommendations and over the critiques in this folder.

## The rule for all of it

Keep today's dense look. Improve by regrouping, combining rows, using empty space, icons and hover details, and folding on phones. Do not move to
the simpler, roomier style of the pack. Nothing changes in the app until it has been seen before and after in Storybook, under **Suggestions**.

## Screen by screen

| Screen | Decision |
|---|---|
| State of a review | One sentence plus a small step track. "Needs your decision" replaces "gate". Running and needing you are both shown. Work nobody has taken is "your team", not "yours" |
| Review header | Stays full of information. Smaller round, blast bars kept, one cost without "≈", models only when hovering the cost. One or two actions shown, the rest in a menu |
| Everything that needs you | One list, split by category like the reviews, answered in place, longest wait first, information in a quiet section. Replaces Attention, Review queue and Inbox |
| Review list | Grouped by whose move, claimed apart from unclaimed. Table density kept, two or three lines per review, assignee and time limit together. Cost today and models stay. Custom sections become saved filters. Red after 4 working hours |
| Review page | Dense, tabs moved up and regrouped, Workflow keeps its own tab, a selector on phones. "Since you were here" is the default tab. Not posted to GitHub |
| Findings | Two panes stay. Grouped by what they mean. Harm and code fault both shown, confidence number kept. Default view: what was found and why, and both sides of a dispute. The thread is the extended view |
| Deciding | Rule on each problem inside the findings list; decided ones collapse. A reason is needed to approve over a blocker, one click for common ones. Fixing by an agent is a second button. Approval carries over small pushes only. Undo until merged |
| Disputes | Both sides and the code. The author may settle minor ones. An open dispute stops the merge only if the finding blocks. When the author wins, a rule change is suggested, and suggested rule changes have a view |
| While it runs | Five steps and live reviewers, time left guessed from past runs, anyone on the team may pause or stop. The full graph stays one click away, with better routing and less empty space |
| Transcripts | One viewer for reviewers, agents and tasks, opened from the reviewer list. Answer first, then key moments; thinking folded. Raw input and output of every step, the prompt and the final output can be downloaded |
| Agents at work | Grow the Cockpit rather than build another page. Lead with the job, idle agents folded |
| Menu | Today's links in groups, at the side, at the bottom on phones. "Needs you" is the first page. Cards, boards and plans are "Boards" |
| Look | Dense, small capitals stay, dark |
| Asking people | Compare versions with other people, note which parts they use, and send the result to GitHub issues |
| Bugs | Fix all 17, each shown before and after |

Decided later the same day:

- **Rule changes: both.** Antiphon keeps testing suggested rule changes and opening their pull requests by itself. What is still suggested is tracked
  apart from what was merged, and merged changes can be followed over time.
- **Order of going live:** the bug fixes, then the review page. Each still waits for the final look in Storybook.
