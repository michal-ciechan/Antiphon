import type { Suggestion } from '../registry'

// CARD-2733. The three ways to shorten a busy stage are alternatives: choose one. The totals line goes with any of them.
const night = 'orchestrator-pipeline-stages--busy-night'
const screens = (name: string, height: number) => [
  { id: night, name: `${name}, on a phone`, phone: true, height },
  { id: `${night}-desktop`, name: `${name}, on a desktop`, height },
]
const asked = 'A busy stage should not grow without limit. One or two tasks keep their titles; a busy one is short, with a way to open the rest.'

export default [
  {
    id: 'pipeline-fold-more', area: 'Pipeline', title: 'A busy stage shows two tasks and “more”',
    asked,
    changed: [
      'A busy stage shows its first two tasks. One line below says how many more and what they are doing.',
      'A stage of three stays whole: hiding one task would save nothing.',
      'Tap that line to open the whole stage. “Show fewer” closes it again.',
      'A blocked task is always shown. The five Backlog candidates fold the same way.',
    ],
    stories: screens('A busy night', 1260),
    parts: ['Two tasks per busy stage', 'The “more” line', 'Blocked always shown'],
  },
  {
    id: 'pipeline-fold-counts', area: 'Pipeline', title: 'A busy stage folds into one line of counts',
    asked,
    changed: [
      'A stage with three or more tasks shows one line, such as “4 running · 3 queued”. Tap it to see the tasks.',
      'A blocked task is still shown on its own line.',
      'This is the shortest list: most of the night fits on one phone screen.',
    ],
    stories: screens('A busy night', 1260),
    parts: ['One line per busy stage', 'Blocked always shown'],
  },
  {
    id: 'pipeline-fold-ids', area: 'Pipeline', title: 'A busy stage lists card numbers only',
    asked,
    changed: [
      'A stage with three or more tasks shows its card numbers in a row, each with its coloured dot. Tap a number to open that task.',
      '“titles” opens the stage with full titles.',
      'A blocked task is still shown on its own line.',
    ],
    stories: screens('A busy night', 1260),
    parts: ['Card numbers in a row', 'Tap a number to open it', 'Blocked always shown'],
  },
  {
    id: 'pipeline-totals', area: 'Pipeline', title: 'One line of totals at the top',
    asked: 'One line at the top: cards done in the last 24 hours and 7 days, cards in Backlog, cards in progress.',
    changed: [
      'Four numbers above the list: done in 24 hours, done in 7 days, in Backlog, in progress.',
      'In Backlog is the pipeline’s count of Backlog cards without a task yet. In progress counts each card on the list once.',
      'The “slots” line stays below it.',
    ],
    needs: 'The two done numbers. No route sends them yet; the story shows made-up ones. '
      + '/api/cards?status=Done&updatedSince= lists cards changed since a time, not when they were done, and only page by page. '
      + 'The pipeline route needs a done count for 24 hours and for 7 days. Without it the app shows a dash. '
      + 'In Backlog and in progress come from the pipeline route today.',
    stories: screens('A busy night', 1300),
    parts: ['Done in 24 hours', 'Done in 7 days', 'In Backlog', 'In progress'],
  },
] satisfies Suggestion[]
