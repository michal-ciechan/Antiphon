import type { Suggestion } from '../registry'

export default [
  {
    id: 'run-header', area: 'Review page', title: 'The top says whose move it is, on fewer lines',
    asked: 'Sentence and steps. If it is running and needs you, show both; if nobody in the team took it, say “your team”. Keep a '
      + 'header with lots of '
      + 'info: smaller round, the blast bars, a single cost with the models on hover, one or two actions and the rest in a menu.',
    changed: [
      'One sentence says whose move it is and why: you, your team, a named person, the author or Antiphon. Two lines when two things '
        + 'are true.',
      'A small track shows how far the pull request is: review, fixes, decision, CI checks, merge.',
      'Round, blast bars, cost, findings, checks, owners and areas share one line. The cost has no “≈”; point at it for the cost of '
        + 'each model and round.',
      'One button for what you can do now. Sync, Check fixes and the full graph are icons beside it. The rest is in the menu.',
      'Why it started, new commits and the pause are part of the same block, not extra bars under it.',
      'On a phone the button is full width, and author, branch and owners fold away.',
    ],
    needs: 'Nothing from the server. The words come from the status, the open decision and the steps it already sends.',
    stories: [
      { id: 'review-review-run--findings-as-gate-reviewer', name: 'Your move', height: 900 },
      { id: 'review-review-run--timeline', name: 'Running, and your team has to decide', height: 900 },
      { id: 'review-run-header--busy', name: 'Paused, behind and yours to fix', height: 460 },
      { id: 'review-run-header--waiting-on-checks', name: 'Waiting for CI', height: 380 },
      { id: 'review-run-header--failed', name: 'Stopped', height: 380 },
      { id: 'review-run-header--cost-explained', name: 'Pointing at the cost', height: 560 },
      { id: 'review-run-header--more-actions', name: 'The menu', height: 560 },
      { id: 'review-review-run--workflow-live', name: 'Running, on a phone', phone: true },
    ],
    parts: ['Whose move sentence', 'Step track', 'Round', 'Blast bars', 'Cost', 'Finding counts', 'Owners and areas', 'Main button',
      'Sync and Check fixes icons', 'Menu'],
  },
  {
    id: 'run-tabs', area: 'Review page', title: 'Four tabs in place of eight, one selector on a phone',
    asked: 'Keep the density, make it more streamlined, with a selector on a phone rather than all tabs. Workflow keeps its own tab.',
    changed: [
      'Findings, Workflow, What happened (timeline, trace, files looked up) and Details (posted comment, slides, settings used).',
      'The second choice sits at the end of the same row, so it takes no extra height.',
      'A phone shows one selector with everything in it. The timeline scrolls sideways on its own, so the page no longer runs off the '
        + 'edge.',
      'Every old link still opens the same view.',
    ],
    stories: [
      { id: 'review-review-run--timeline', name: 'What happened', height: 900 },
      { id: 'review-review-run--findings-as-author', name: 'Findings', height: 900 },
      { id: 'review-review-run--timeline-on-phone', name: 'On a phone', phone: true },
    ],
    parts: ['Findings', 'Workflow', 'Timeline', 'Trace', 'Files looked up', 'Posted comment', 'Slides', 'Settings used'],
  },
  {
    id: 'run-since', area: 'Review page', title: 'Opens on what is new since you were here',
    asked: '“Since you were here” as the first tab. A model may write “What it does” if every line links to its source. Not posted to '
      + 'GitHub.',
    changed: [
      'A new first tab lists what happened since you last opened the review, newest first, with who did it and links to the findings.',
      'What you did yourself is not counted as news. The last few things you already saw stay under a line.',
      'The first time you open a review it tells the whole story so far.',
      'Beside it: what the change does, a few lines that each link to the code they came from, and what is still open, worst first.',
      'A link to one finding still opens that finding.',
    ],
    needs: 'Server work: remember when each person last opened a review, and have a model write “What it does” with a source per line. '
      + 'In these pictures both are made up. The list itself uses data the page already has.',
    stories: [
      { id: 'review-review-run--findings-as-gate-reviewer', name: 'Coming back', height: 1000 },
      { id: 'review-review-run--first-visit', name: 'First time here', height: 800 },
      { id: 'review-review-run--findings-as-author', name: 'Coming back as the author, on a phone', phone: true },
    ],
    parts: ['New since you were here', 'What you already saw', 'What it does', 'Still open'],
  },
  {
    id: 'run-live', area: 'Review page', title: 'Watch a running review: five steps and each reviewer',
    asked: 'Five steps and live reviewers. Guess the time left from past runs. Anyone on the team may pause or stop. A way to open '
      + 'the graph.',
    changed: [
      'While a review runs, a panel shows its five steps in plain words, with how long each took.',
      'One line per reviewer: model, time so far, what it says it is doing, tokens and cost. The tick on the bar is its usual time; a '
        + 'slow one turns orange.',
      'It guesses the time left from earlier rounds, or says it is taking longer than usual.',
      'Pause, Stop and the full graph are at hand, and the eye opens the reviewer’s transcript.',
    ],
    needs: 'The guess uses this review’s earlier rounds. For a first round the server must send the repository’s usual time (made up '
      + 'here). Stop closes the '
      + 'whole review, which is what the server can do today; stopping only this round, and letting everyone on the team do it, is '
        + 'server work.',
    stories: [
      { id: 'review-review-run--timeline', name: 'Round 3, one reviewer is slow', height: 900 },
      { id: 'review-review-run--running-first-round', name: 'First round', height: 800 },
      { id: 'review-review-run--workflow-live', name: 'Round 3, on a phone', phone: true },
    ],
    parts: ['Five steps', 'Time left', 'Reviewer lines', 'Usual-time tick', 'Pause and stop', 'Full graph link'],
  },
  {
    id: 'run-graph', area: 'Review page', title: 'A workflow graph that fills its space',
    asked: 'I want a way to open the graph. Use the empty space better and improve the routing.',
    changed: [
      'Steps spread over the full width and sections share a row, so the text is about 1.6 times as large in the page and 1.4 times '
        + 'in full screen.',
      'Lines go round the steps and never through them or on top of each other. The ways back to the start join into one. A few lines '
        + 'still cross.',
      'The reviewers stand between “review” and what comes after them.',
      'Labels sit on their own line, clear of the steps. Steps not reached yet can be read.',
      'The controls take one row in place of two; sections, editing and the legend are menus. Details open beside the graph only when '
        + 'you pick a step.',
      'Full screen fits everything. On a phone the graph is folded to two steps across and starts at the section that is running.',
    ],
    stories: [
      { id: 'review-review-run--workflow-live', name: 'In the page', height: 1350 },
      { id: 'review-review-run--workflow-fullscreen', name: 'Full screen', height: 900 },
      { id: 'review-review-run--workflow-each-reviewer', name: 'Each reviewer, one step picked', height: 1350 },
      { id: 'review-review-run--workflow-fullscreen-on-phone', name: 'Full screen, on a phone', phone: true },
    ],
    parts: ['Closer layout', 'Line routing', 'Labels', 'One row of controls', 'Full screen', 'Phone layout'],
  },
] satisfies Suggestion[]
