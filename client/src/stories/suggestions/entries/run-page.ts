import type { Suggestion } from '../registry'

export default [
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
] satisfies Suggestion[]
