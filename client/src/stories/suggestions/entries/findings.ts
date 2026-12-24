import type { Suggestion } from '../registry'

export default [
  {
    id: 'finding-progress', area: 'Findings and decisions', title: 'Say when a fix was only asked for',
    asked: 'From GitHub #382 and #383: a request to a bot was shown as a fix, so one the bot never acted on looked done.',
    changed: [
      'Under the title: who was asked for the fix, by whom and when, until a push is checked.',
      'The list says “asked @agentbot” on the same finding.',
      'In the thread, each reply that a rule read differently from the model says why, for example that it names no commit.',
    ],
    stories: [
      { id: 'review-finding-detail--fix-requested', name: 'A fix the agent was asked for', height: 900 },
    ],
    parts: ['The line under the title', 'The mark in the list', 'Why a reply was read that way'],
  },
] satisfies Suggestion[]
