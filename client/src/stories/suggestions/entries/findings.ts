import type { Suggestion } from '../registry'

export default [
  {
    id: 'finding-progress', area: 'Findings and decisions', title: 'Say how far a fix is: asked for, or partly done',
    asked: 'From GitHub #382, #383 and #384: a request to a bot, and half a fix, were both shown as a fix, so they looked done.',
    changed: [
      'Under the title: who was asked for the fix, by whom and when, until a push is checked.',
      'A partly fixed finding says what is left, in the words of the reply. It stays open.',
      'The list says “asked @agentbot” or “partly fixed” on the same finding.',
      'In the thread, each reply that a rule read differently from the model says why, for example that it names no commit.',
    ],
    stories: [
      { id: 'review-finding-detail--fix-requested', name: 'A fix the agent was asked for', height: 900 },
      { id: 'review-finding-detail--partly-fixed', name: 'Half of it is fixed', height: 900 },
    ],
    parts: ['The line under the title', 'What is left of a partly fixed finding', 'The mark in the list', 'Why a reply was read that way'],
  },
] satisfies Suggestion[]
