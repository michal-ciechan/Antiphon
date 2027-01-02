import type { Suggestion } from '../registry'

export default [
  {
    id: 'worker-archive-badge', area: 'Agents', title: 'Label archived workers',
    proposed: true,
    asked: 'Show stopped task workers on request. An archived worker can look just like a recently stopped one.',
    changed: ['A small “archived” badge appears on the worker’s card when the archive date is set.'],
    stories: [
      { id: 'pages-agents--archived-workers', name: 'Stopped task workers' },
      { id: 'pages-agents--archived-workers', name: 'Stopped task workers on a phone', phone: true },
    ],
  },
] satisfies Suggestion[]
