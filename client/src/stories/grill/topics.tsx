import type { ComponentType } from 'react'
import { CatchUpFacts, CatchUpSince, CatchUpStory } from './options/catchup'
import { DecideBar, DecideCard, DecidePerFinding, DisputeInline, DisputeSides, DisputeThread } from './options/decide'
import { FindingsByFile, FindingsFocus, FindingsGrouped } from './options/findings'
import { InboxHub, InboxList, InboxSplit } from './options/inbox'
import { ListBoard, ListByMove, ListTable } from './options/lists'
import { LookBoth, LookDark, LookLight, NavFive, NavGroups, NavThree, RunBrief, RunStory, RunWorkspace } from './options/pages'
import { AgentsNow, AgentsSplit, AgentsWall, RunningGraph, RunningLanes, RunningSteps, TranscriptChat, TranscriptSplit, TranscriptSummary } from './options/running'
import { StatusBadge, StatusSentence, StatusTrack } from './options/status'
import type { ShotName } from './shots'

export interface Option {
  id: 'A' | 'B' | 'C'
  name: string
  gain: string
  cost: string
  View: ComponentType
}
export interface Ask {
  id: string
  q: string
  choices: string[]
  /** What I would answer, and why, so silence can mean yes. */
  mine: string
}
export interface Topic {
  id: string
  nav: string
  question: string
  today: { shot: ShotName; caption: string }[]
  wrong: string[]
  options: Option[]
  pick: 'A' | 'B' | 'C'
  because: string
  source?: { text: string; url: string }
  asks: Ask[]
}

export const TOPICS: Topic[] = [
  {
    id: 'status', nav: 'Say the state once', question: 'How should a review say where it stands?',
    today: [{ shot: 'run-header', caption: 'payments-api#612 today, seen by Hugo, who has to decide it' }],
    wrong: [
      'It says a person is needed four times: “At gate”, “At human review (bot-round limit)”, “Waiting on humans” and “Waiting on a person”. None of them says the person is you.',
      'On payments-api#618 the labels disagree: “Running” and “Waiting on Antiphon” sit above a banner saying the dispute is open and you can decide it.',
      'Words like gate, bot-only 3/3 and blast need explaining to anyone new.',
    ],
    options: [
      { id: 'A', name: 'One sentence', gain: 'Nothing to decode. It names you, the job and the reason.', cost: 'Every state needs a sentence written for it, about 14 of them.', View: StatusSentence },
      { id: 'B', name: 'Sentence and steps', gain: 'Also shows how far along it is.', cost: 'Takes more height, and reviews go round in loops, which a straight track hides.', View: StatusTrack },
      { id: 'C', name: 'One label', gain: 'Smallest change to today’s page.', cost: 'You still have to work out why, and what to do.', View: StatusBadge },
    ],
    pick: 'A', because: 'Whose move it is should be the one idea behind every page: the list, the run and the alerts would all use the same sentence. The server already knows most of this as waiting-on data.',
    source: { text: 'Gerrit does this with its attention set: who has to act, why, and since when', url: 'https://gerrit-review.googlesource.com/Documentation/user-attention-set.html' },
    asks: [
      { id: 'status-words', q: 'Can I drop the word “gate” from every screen and say “needs your decision”?', choices: ['Yes', 'Only for people who are not operators', 'No'], mine: 'Yes. Keep gate in the API and the docs.' },
      { id: 'status-both', q: 'A review can be running and also need you, as with an open dispute. What wins?', choices: ['You win: show your move first', 'Antiphon wins until it stops', 'Show both'], mine: 'You win. Work that can go on without you should not hide work that cannot.' },
      { id: 'status-team', q: 'If a review waits for your team and nobody has taken it, is it your move?', choices: ['Yes, for everyone in the team', 'No, a separate “your team” group', 'Only after 2 hours'], mine: 'A separate line inside “Your move”, marked “Your team”, so it is seen but not blamed on you.' },
    ],
  },
  {
    id: 'inbox', nav: 'One place to answer', question: 'Where do you go to see everything that needs you?',
    today: [
      { shot: 'home', caption: 'Home has “Needs me”' }, { shot: 'inbox', caption: 'Inbox has “What Antiphon needs from you”, then notification settings' }, { shot: 'attention', caption: 'Attention has “Needs you now”. No menu link leads here' }, { shot: 'queue', caption: 'Review queue has “Mine”' },
    ],
    wrong: [
      'Four pages answer the same question with four names. Cockpit and Orchestrator have lists of their own. One blocked question from an agent can show up in seven places.',
      'The same question from an agent has Accept and Reject on Home, but Accept, Reject, Explain, Defer, a command box, Send and Thread in the Inbox.',
      'It matters where you click. Deciding a card on Home records who decided and puts the card back. Doing it from Decisions opens a “move card” window instead.',
    ],
    options: [
      { id: 'A', name: 'One list, answer in place', gain: 'Everything is on one page, with what each answer unblocks.', cost: 'Long questions make long rows.', View: InboxList },
      { id: 'B', name: 'List and reading pane', gain: 'Fast to clear with the keyboard. Moves to the next one by itself.', cost: 'On a phone it becomes two screens.', View: InboxSplit },
      { id: 'C', name: 'Counts that link out', gain: 'Every page stays as it is.', cost: 'You still visit four places.', View: InboxHub },
    ],
    pick: 'A', because: 'It is the simplest thing that ends the four lists, and it works the same on a phone. Home becomes this list. The reading pane can be added later for people with long queues.',
    source: { text: 'GitHub’s new pull request inbox splits work the same way: needs you, needs fixing, ready to merge', url: 'https://github.blog/changelog/2026-07-09-new-pull-requests-dashboard-is-now-generally-available' },
    asks: [
      { id: 'inbox-kill', q: 'May I remove the Attention page, the review queue page and the Inbox page, and send their links to the new list?', choices: ['Yes, all three', 'Keep Review queue', 'Keep all, just add the list'], mine: 'Yes, all three. Old links should keep working.' },
      { id: 'inbox-order', q: 'What goes first?', choices: ['Longest wait', 'Most people blocked', 'Quickest to answer', 'Due soonest'], mine: 'Due soonest, then longest wait. The rule should be written on the page.' },
      { id: 'inbox-info', q: 'Should things that only inform you, such as “review finished”, ever be in this list?', choices: ['Never', 'In a separate quiet section', 'Yes'], mine: 'Never. If it needs no answer it does not belong here.' },
    ],
  },
  {
    id: 'list', nav: 'The review list', question: 'What should the list of reviews look like?',
    today: [{ shot: 'runs', caption: 'Review runs: the first pull request starts 640px down' }, { shot: 'queue', caption: 'Review queue: the same pull requests, six buttons per row' }, { shot: 'runs-phone', caption: 'Review runs on a phone' }],
    wrong: [
      'Three rows of controls, a polling bar and six tiles come before the first pull request. Three of the tiles are about cost or models.',
      'Fourteen reviews are spread over thirteen sections, and four of the sections are empty.',
      'On a phone it is 644px wide on a 390px screen, and “needs approval” is stacked one or two letters per line.',
      'Review queue and Review runs show the same pull requests with different names for the same state.',
    ],
    options: [
      { id: 'A', name: 'Grouped by whose move', gain: 'Your work is on top and says what to do. One button per row.', cost: 'You cannot compare columns at a glance.', View: ListByMove },
      { id: 'B', name: 'Board', gain: 'Shows where work piles up.', cost: 'Titles get narrow. A phone shows one column at a time.', View: ListBoard },
      { id: 'C', name: 'Table with saved views', gain: 'Best for a lead watching 50 or more.', cost: 'Reads as data, not as a to-do list.', View: ListTable },
    ],
    pick: 'A', because: 'It replaces both pages. Offer C as a second view for leads, since the data is the same. Numbers about cost and models move to the statistics page.',
    asks: [
      { id: 'list-kpi', q: 'Who looks at “cost today” and “models in use” on this page?', choices: ['I do, daily', 'Now and then: move it to Statistics', 'Nobody'], mine: 'Move it to Statistics and keep one line of cost per review in its details.' },
      { id: 'list-sections', q: 'Custom sections (YAML, order, repeat, hide) are powerful. Does anyone use them?', choices: ['Yes, keep them', 'Turn them into saved filters', 'Drop them'], mine: 'Turn them into saved filters in the table view. Five fixed groups for everyone else.' },
      { id: 'list-late', q: 'After how long should a review turn red?', choices: ['4 working hours', '1 working day', 'Never, just show the time'], mine: 'Keep 4 working hours, but say “Late: 5h” and drop “Breached”.' },
    ],
  },
  {
    id: 'run', nav: 'The review page', question: 'What do you see when you open one review?',
    today: [{ shot: 'run', caption: 'payments-api#612 for Hugo' }, { shot: 'run-phone', caption: 'The same page on a phone. The decision starts about 2,880px down' }],
    wrong: [
      'Eight buttons of the same weight sit at the top. None is the one you came for.',
      'Eight tabs: Findings, Workflow, Timeline, Trace, Deck, Lookups, Summary, Effective config. Four of them only matter when you debug Antiphon.',
      'The page never says what the pull request is for.',
      'On a phone you scroll past every finding to reach Approve, and the page is 637px wide.',
    ],
    options: [
      { id: 'A', name: 'Brief with a side panel', gain: 'The blocker and your decision are both on the first screen. Three tabs.', cost: 'Smaller findings take one more click.', View: RunBrief },
      { id: 'B', name: 'One column, no tabs', gain: 'Reads like a letter. The same on a phone.', cost: 'Long. Harder to jump around with 20 findings.', View: RunStory },
      { id: 'C', name: 'Three panes', gain: 'Closest to today. Fast for people who do this all day.', cost: 'Needs a wide screen. A newcomer sees three things at once.', View: RunWorkspace },
    ],
    pick: 'A', because: 'It keeps the split people know and puts the one decision beside the one problem. Workflow, trace, lookups, summary layout and settings move under Details. The eight buttons become “More”.',
    source: { text: 'Developers say review is moving toward intent, and more context on intent helps most', url: 'https://arxiv.org/html/2611.18939' },
    asks: [
      { id: 'run-buttons', q: 'Which of the eight buttons do you use every week?', choices: ['Request round and Close', 'Also Sync and Check fixes', 'All of them'], mine: 'Request a round and Stop reviewing. Sync, reconcile and check fixes should happen by themselves, with the buttons under More.' },
      { id: 'run-tabs', q: 'Findings, What happened, Details: is anything missing from that?', choices: ['No, that is enough', 'Deck needs its own tab', 'Workflow needs its own tab'], mine: 'That is enough. The deck becomes a link inside a finding, where it explains something.' },
      { id: 'run-github', q: 'Do reviewers read findings here or on GitHub?', choices: ['Here', 'On GitHub', 'Both'], mine: 'I do not know, and it matters: if it is GitHub, this page should be about deciding, not reading.' },
    ],
  },
  {
    id: 'catchup', nav: 'Coming in late', question: 'How does someone new find out what is going on?',
    today: [{ shot: 'run-header', caption: 'All a newcomer gets today: numbers and codes' }, { shot: 'timeline', caption: 'The Timeline tab: precise, but written for the engine’s authors' }],
    wrong: [
      'Nothing says what the change does, what was already settled, or why a person is needed.',
      'The history is there, but as “parked 43.3h on await-fixes → push 4a77b10 after 19.5 wh”.',
      'Someone who comes back cannot see what is new since their last visit.',
    ],
    options: [
      { id: 'A', name: 'Five facts', gain: 'A stranger is ready in half a minute.', cost: 'The summary has to be written by a model and could be wrong.', View: CatchUpFacts },
      { id: 'B', name: 'Since you were here', gain: 'Best for people who come back.', cost: 'We must record when each person last looked.', View: CatchUpSince },
      { id: 'C', name: 'The story so far', gain: 'Explains how it got here.', cost: 'You read the past before the present.', View: CatchUpStory },
    ],
    pick: 'B', because: 'Show B when you have been here before and A when you have not. They fill the same spot. C becomes the “What happened” tab.',
    source: { text: 'People resumed interrupted work twice as often with automatic activity cues as with notes alone (2010 study of their own work)', url: 'https://www.microsoft.com/en-us/research/publication/evaluating-cues-for-resuming-interrupted-programming-tasks/' },
    asks: [
      { id: 'catch-model', q: 'May a model write “What it does” if every line links to its source?', choices: ['Yes', 'Only from the pull request’s own text', 'No'], mine: 'Yes, with links, and marked as written by Antiphon.' },
      { id: 'catch-seen', q: 'Is it fine to record when each person last opened a review?', choices: ['Yes', 'Only in their own browser', 'No'], mine: 'Yes, visible only to that person.' },
      { id: 'catch-where', q: 'Should the same summary also be posted on the GitHub pull request?', choices: ['Yes, one comment kept up to date', 'No'], mine: 'Yes. That is where most newcomers arrive.' },
    ],
  },
  {
    id: 'findings', nav: 'Findings', question: 'How should you read what the reviewers found?',
    today: [{ shot: 'findings', caption: 'Findings, grouped by how they were posted' }],
    wrong: [
      'The groups are Open, Tracking, Not posted inline and Closed. That is the engine’s filing, not what matters to you.',
      'Each row carries a code (F1), a severity, a flag, a file, a sync icon and sometimes a state label. “p 0.93” and “bypasses round bar” mean nothing to a newcomer.',
      'A reviewer gets the author’s replies too: “Will fix” and “Fixed” are offered to Hugo, who did not write the code.',
    ],
    options: [
      { id: 'A', name: 'Grouped by what it means', gain: 'Two groups are open, the small stuff is folded and counted.', cost: 'A long blocker pushes the rest down.', View: FindingsGrouped },
      { id: 'B', name: 'One at a time', gain: 'Full focus. Best on a phone.', cost: 'You lose the overview.', View: FindingsFocus },
      { id: 'C', name: 'By file', gain: 'Feels like GitHub. Good for the author while fixing.', cost: 'Mixes blockers with trivia.', View: FindingsByFile },
    ],
    pick: 'A', because: 'Reviewers need weight first. Authors fixing things want C, so make it a switch and open C for the author.',
    source: { text: 'In 178 repositories, short comments tied to exact lines led to more changes', url: 'https://arxiv.org/html/2508.18771v2' },
    asks: [
      { id: 'find-title', q: 'Each finding would lead with the harm (“One merchant can receive another’s refund”) and not the code fault. Agree?', choices: ['Yes', 'Show both', 'Keep the code fault'], mine: 'Harm first, fault second. The reviewers’ prompt has to ask for that line.' },
      { id: 'find-p', q: 'Where should confidence (p 0.93) go?', choices: ['Hide it', 'Words: “2 of 4 reviewers found it”', 'Keep the number'], mine: 'Words. Keep the number under Details.' },
      { id: 'find-dropped', q: 'Should people see findings Antiphon threw away?', choices: ['A count and a link', 'Yes, listed', 'No'], mine: 'A count and a link. It builds trust without adding noise.' },
    ],
  },
  {
    id: 'decide', nav: 'Approve or send back', question: 'How do you approve, or refuse to?',
    today: [{ shot: 'gate', caption: 'Today’s decision panel for Hugo' }],
    wrong: [
      'There is no plain “no”. You choose between “Another round” and “Close run”, and neither says the author has to fix something.',
      'The reasons are rules, not reasons: “Reversal after months 4 ≥ 4”, “External contract 5 ≥ 4”.',
      'Approving over a blocker takes the same effort as approving a clean one, and you are not asked why.',
    ],
    options: [
      { id: 'A', name: 'Decision card', gain: 'Says what each choice does. Asks for a reason only when you override a blocker.', cost: 'One extra click.', View: DecideCard },
      { id: 'B', name: 'Rule on each problem', gain: 'You cannot approve without looking at every serious problem.', cost: 'Slower when you already know the answer.', View: DecidePerFinding },
      { id: 'C', name: 'Bar that stays put', gain: 'Always in reach, best on a phone.', cost: 'Easy to press without reading.', View: DecideBar },
    ],
    pick: 'A', because: 'It is honest about what happens next and slows you down only where it counts. On a phone, C can be the button that opens A.',
    source: { text: 'People approve 97% of simple permission prompts, but reject 39% of plans: ask rarely, and ask something real (vendor data)', url: 'https://claude.com/blog/auto-mode-default-in-claude-code' },
    asks: [
      { id: 'dec-reason', q: 'Must you write a reason to approve over a blocker?', choices: ['Yes, always', 'Yes, but one click for common reasons', 'No'], mine: 'Yes, always. It is rare, and the reason is what the next person needs.' },
      { id: 'dec-back', q: '“Send back” would start fixes by an agent if the author’s agent is available. Do you want that?', choices: ['Yes, automatically', 'Offer it as a second button', 'No'], mine: 'Offer it as a second button.' },
      { id: 'dec-sticky', q: 'Today one approval counts for the rest of the pull request, whatever is pushed later. Keep that?', choices: ['Yes', 'Only for small pushes', 'No, ask again on every push'], mine: 'Only while new pushes stay small and add no blocker, and the card should say so.' },
      { id: 'dec-undo', q: 'How long should Undo work?', choices: ['10 seconds', 'Until it is merged', 'No undo'], mine: 'Until it is merged. An approval can always be taken back.' },
    ],
  },
  {
    id: 'dispute', nav: 'Settle a dispute', question: 'How do you settle an argument between a person and Antiphon?',
    today: [{ shot: 'dispute', caption: 'Today’s panel with three disputed findings, one already settled' }],
    wrong: [
      'The argument is one pink line: “F1 (major, CHK-0142) disputed by @asmith: the outbox consumer writes the entry”. Antiphon’s answer and the code are not in the panel.',
      'The choices appear twice in different words: Dismiss, Keep open and Undecided for each finding, then “Agree with the author”, “Agree with the review” and “Leave undecided” for all.',
      '“Leave undecided: close this gate” makes the question go away without an answer, and Antiphon does not ask again.',
    ],
    options: [
      { id: 'A', name: 'Both sides and the code', gain: 'The line of code that settles it is on the screen.', cost: 'Somebody has to pick that line. Antiphon would.', View: DisputeSides },
      { id: 'B', name: 'The conversation', gain: 'Nothing is left out or reworded.', cost: 'You read it all.', View: DisputeThread },
      { id: 'C', name: 'From the list', gain: 'Ten seconds.', cost: 'Tempts you to rule without looking at the code.', View: DisputeInline },
    ],
    pick: 'A', because: 'A ruling needs evidence, not a transcript. I found no study of this kind of screen, so treat it as a design to try with real disputes.',
    source: { text: 'Even after a correct warning, bad code survived in 9 of 16 sessions, mostly because people did not look at the code', url: 'https://arxiv.org/html/2606.05647v1' },
    asks: [
      { id: 'dis-who', q: 'Who may settle a dispute?', choices: ['Anyone in the owning team but the author', 'Only code owners', 'The author too, for minor ones'], mine: 'Anyone in the owning team but the author. Minor ones the author may dismiss alone.' },
      { id: 'dis-learn', q: 'When the author wins, should Antiphon stop raising that kind of finding?', choices: ['Only here', 'Suggest a rule change', 'Everywhere at once'], mine: 'Only here, and suggest a rule change after the same check loses three times.' },
      { id: 'dis-block', q: 'Should an open dispute stop the merge?', choices: ['Only if the finding blocks', 'Always', 'Never'], mine: 'Only if the finding blocks.' },
    ],
  },
  {
    id: 'running', nav: 'While it runs', question: 'What do you want to see while Antiphon is reviewing?',
    today: [{ shot: 'workflow', caption: 'The Workflow tab for payments-api#618, mid-review' }],
    wrong: [
      'It draws 22 steps and a legend of 10 symbols to say “three of four reviewers are done”.',
      'Step names are the engine’s: collate, record-drift, packs, delta.',
      'It does not say how long is left, or that one reviewer has taken more than twice as long as it did in round 1.',
    ],
    options: [
      { id: 'A', name: 'Five steps and live reviewers', gain: 'Plain words, and each reviewer says what it is doing.', cost: 'Hides retries and loops.', View: RunningSteps },
      { id: 'B', name: 'Lanes', gain: 'The slow one stands out at once.', cost: 'Says little about what they do.', View: RunningLanes },
      { id: 'C', name: 'Five-box picture', gain: 'Still a graph, with a link to the full one.', cost: 'A picture where a list would do.', View: RunningGraph },
    ],
    pick: 'A', because: 'Most people only ask “is it stuck, and do I need to do anything?”. Keep today’s full graph under Details for whoever edits the workflow.',
    source: { text: 'Linear’s rules for agents: always show whether one is thinking, waiting, working or finished', url: 'https://linear.app/developers/aig.md' },
    asks: [
      { id: 'run-eta', q: 'Should it guess the time left (“about 6 minutes”) from past runs?', choices: ['Yes', 'Only “slower than usual”', 'No'], mine: 'Only “slower than usual”. A wrong countdown is worse than none.' },
      { id: 'run-stop', q: 'May anyone on the team pause or stop a review?', choices: ['Yes', 'Author and owners', 'Operators only'], mine: 'Author and owners.' },
      { id: 'run-graph', q: 'Who opens the full graph?', choices: ['Me, often', 'Only when something breaks', 'Nobody'], mine: 'Only when something breaks, so it belongs under Details.' },
    ],
  },
  {
    id: 'transcript', nav: 'Transcripts', question: 'How do you check what an agent did?',
    today: [{ shot: 'transcript', caption: 'A reviewer’s transcript today' }],
    wrong: [
      'It starts at the beginning. The answer is at the end.',
      'Every tool call has the same weight as the moment it found the bug.',
      'Counts such as “3x 4.6k 1.5k 281.0k+6.3k” and “done (end_turn)” are for developers. A running turn ends with “idle 1m 00s”, which reads as if it had stopped.',
    ],
    options: [
      { id: 'A', name: 'Answer first, then key moments', gain: 'You know in ten seconds whether to read on.', cost: 'Needs a good short summary from each reviewer.', View: TranscriptSummary },
      { id: 'B', name: 'Conversation', gain: 'Natural to read. Tool calls fold into one line.', cost: 'Still in time order.', View: TranscriptChat },
      { id: 'C', name: 'Outline and detail', gain: 'Best for debugging an agent.', cost: 'Heavy for everyone else.', View: TranscriptSplit },
    ],
    pick: 'A', because: 'You open a transcript to check a claim. Put the claim and its proof first. Its “Show all” can use B’s layout.',
    source: { text: 'Laminar rebuilt its trace viewer around this question: why did it do that here?', url: 'https://laminar.sh/blog/transcript-view-agent-traces' },
    asks: [
      { id: 'tr-from', q: 'Where do you open transcripts from?', choices: ['A finding', 'The reviewer list', 'The agent page'], mine: 'A finding. “How did it find this?” should jump to that moment.' },
      { id: 'tr-one', q: 'There are separate transcript views for reviewers, agents and tasks. Merge them into one?', choices: ['Yes', 'No, they differ'], mine: 'Yes, one component everywhere.' },
      { id: 'tr-think', q: 'Show the model’s thinking?', choices: ['Folded', 'Always', 'Never'], mine: 'Folded.' },
    ],
  },
  {
    id: 'agents', nav: 'Agents at work', question: 'How do you see what every agent is doing?',
    today: [{ shot: 'agents', caption: 'The Agents page' }, { shot: 'cockpit', caption: 'The Cockpit, with nothing selected' }],
    wrong: [
      'Agents, Cockpit, Delegations and Orchestrator each show part of what is running.',
      'A card shows a folder path, “2 queued” and labels that squeeze the name down to “pay...”. It does not say what the agent is doing.',
      'The Cockpit gives two thirds of the screen to two empty panes until you pick an agent.',
    ],
    options: [
      { id: 'A', name: 'What each is doing now', gain: 'Sorted by who needs help. One button each.', cost: 'You open an agent to read more.', View: AgentsNow },
      { id: 'B', name: 'Wall', gain: 'Good on a big screen in the office.', cost: 'No order, so problems do not stand out.', View: AgentsWall },
      { id: 'C', name: 'List and live view', gain: 'Watch and talk without leaving.', cost: 'Wide screens only.', View: AgentsSplit },
    ],
    pick: 'A', because: 'It answers “what is running and is anything wrong?” in one look. Opening an agent gives you C.',
    asks: [
      { id: 'ag-lead', q: 'Lead each line with the job or with the agent’s name?', choices: ['The job', 'The name'], mine: 'The job. Names matter only for standing agents.' },
      { id: 'ag-merge', q: 'Can Agents, Delegations and the Cockpit’s task list become this one page?', choices: ['Yes', 'Keep the Cockpit for me', 'No'], mine: 'Yes, but build it beside the Cockpit and let you switch when you prefer it.' },
      { id: 'ag-idle', q: 'Show idle agents?', choices: ['Folded', 'Always', 'Never'], mine: 'Folded.' },
    ],
  },
  {
    id: 'nav', nav: 'The menu', question: 'Which places should the menu have?',
    today: [{ shot: 'layout', caption: 'The menu today on a 1440px screen. It wraps and both rows are cut off (Storybook shows only in development)' }],
    wrong: [
      'Fourteen links of equal weight. They need about 1,800px to fit on one row, and Home, Cockpit and Inbox all sound like the place to start.',
      'On a phone the menu button is off the edge of the screen, so there is no way to open the menu at all.',
      'The page you are on is never highlighted.',
      'More than a dozen review pages, such as costs, evals and policy, have no menu link at all.',
    ],
    options: [
      { id: 'A', name: 'Five places', gain: 'Each has one job. Click them to see what moves where.', cost: 'Operators click once more to reach Hosts.', View: NavFive },
      { id: 'B', name: 'Three and a search box', gain: 'As small as it can be.', cost: 'You must know what to search for.', View: NavThree },
      { id: 'C', name: 'Today’s links in groups', gain: 'Nothing moves.', cost: 'Still fourteen things to choose from.', View: NavGroups },
    ],
    pick: 'A', because: 'Five fits a phone’s bottom bar and matches how people talk: what needs me, reviews, work, agents, settings. Add B’s search box as well.',
    asks: [
      { id: 'nav-home', q: 'Is “Needs you” the right first page for everyone?', choices: ['Yes', 'Operators should start on Agents', 'Let each person choose'], mine: 'Yes for everyone.' },
      { id: 'nav-side', q: 'Side menu or top bar?', choices: ['Side, bottom on phones', 'Top'], mine: 'Side, and a bottom bar on phones.' },
      { id: 'nav-name', q: 'What do we call the place for cards, boards and plans?', choices: ['Work', 'Boards', 'Projects'], mine: 'Work.' },
    ],
  },
  {
    id: 'look', nav: 'The look', question: 'Which look should we move to?',
    today: [{ shot: 'run', caption: 'Today: about ten label colours on one page, many in small capitals' }],
    wrong: [
      'Severity, state, team, model, category and round all use bright labels, so none stands out.',
      'Most labels are 9 to 11px capitals.',
      'The app is dark only.',
    ],
    options: [
      { id: 'A', name: 'Dark and calm', gain: 'Closest to today. Colour means only two things: whose move, and what is wrong.', cost: 'Dark only.', View: LookDark },
      { id: 'B', name: 'Light', gain: 'Easier in daylight and on shared screens.', cost: 'A big change for people used to dark.', View: LookLight },
      { id: 'C', name: 'Both', gain: 'Follows the computer’s setting.', cost: 'Every page has to be checked twice.', View: LookBoth },
    ],
    pick: 'A', because: 'Get the colours down to a few with meaning first. Once they are tokens, C is cheap to add.',
    asks: [
      { id: 'look-type', q: 'Is 15px text with 13px as the smallest acceptable, even if fewer rows fit?', choices: ['Yes', 'Add a compact mode', 'No, keep it dense'], mine: 'Yes, with a compact mode for the table only.' },
      { id: 'look-caps', q: 'Drop small capitals everywhere?', choices: ['Yes', 'No'], mine: 'Yes.' },
      { id: 'look-order', q: 'What should be built first?', choices: ['The review page', 'The “Needs you” list', 'The review list', 'The menu'], mine: 'The review page: it is where the decision happens, and its parts are reused in the others.' },
    ],
  },
]
