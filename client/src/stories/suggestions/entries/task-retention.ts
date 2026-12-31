import type { Suggestion } from '../registry'

// CARD-2896. A new Settings tab for task retention. The three versions are alternatives: choose one. Before is Settings today, which has
// no such tab and opens on Templates.
const story = 'pages-settings--task-retention'
const screens = (height: number) => [
  { id: story, name: 'Task retention, on a desktop', height },
  { id: story, name: 'Task retention, on a phone', phone: true, height: height + 900 },
]
const asked = 'A page in the app for task retention: the counts, the next trees to go, why a tree is kept, and the archives with a '
  + 'preview of what a restore would bring back. Today all of it is only in the sweep’s log lines and the task-retention command.'
const needs = 'Server work. (1) No route sends the counts, the next trees or the reasons yet: the stories call a proposed '
  + 'GET /api/task-retention/overview built from what the sweep already logs. (2) The archives and restore routes take the operator '
  + 'token, which the browser does not have; the tab needs read access for a signed-in operator, and the restore preview a dry run '
  + 'that is allowed the same way. (3) Archives hold ids only, so the page shows the root task id where a card and title would help. '
  + 'Restoring itself stays the command the preview shows; a Restore button would be a separate decision.'

export default [
  {
    id: 'task-retention-numbers', area: 'Task retention', title: 'Numbers first, then three tables',
    asked, needs,
    changed: [
      'A new tab, Settings → Task retention. One line says the mode in words and when the next sweep runs.',
      'Five numbers: older than the window, free to go, kept, removed in 7 days, archives.',
      'One line about the last sweep: how many went, how many were kept back.',
      'Three tables below: next to go (card, title, when due), kept and why, and the archives.',
      '“Restore preview” on an archive asks the server for a dry run and shows what would come back, what is fixed on the way, and the command.',
      'On a phone the tables scroll sideways: the due date and the Restore preview button are off to the right.',
    ],
    stories: screens(1900),
    parts: ['The five numbers', 'Last sweep line', 'Next to go', 'Kept, and why', 'Archives with a restore preview'],
  },
  {
    id: 'task-retention-path', area: 'Task retention', title: 'The path a tree takes',
    asked, needs,
    changed: [
      'The same tab, drawn as the steps a tree goes through: older than the window → nothing uses it → marked → removed into an archive.',
      'Each step shows how many trees are there. Tap one to see them below; it opens on “marked”, with the soonest due first.',
      'Kept trees sit off the path in one badge. Tap it for the reasons, each with a bar.',
      'Archives open one at a time, each with its restore preview.',
    ],
    stories: screens(1100),
    parts: ['The steps with counts', 'Kept, off the path', 'Reasons as bars', 'Archives one at a time'],
  },
  {
    id: 'task-retention-find', area: 'Task retention', title: 'Look up one tree',
    asked, needs: `${needs} (4) This version also needs a search route: the story searches only the trees and archives on screen.`,
    changed: [
      'The same tab, built around one question: where is this tree? All the counts fit in one sentence at the top.',
      'Search by card number, title or task id.',
      'Before you type: the trees removed lately and the ones going next.',
      'Pick one to see its story: when its last task finished, when it was marked, when it goes or went, and for an archive the restore preview.',
    ],
    stories: screens(1000),
    parts: ['Counts in one sentence', 'Search', 'Removed lately / going next', 'One tree’s timeline'],
  },
] satisfies Suggestion[]
