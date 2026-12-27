import type { Suggestion } from '../registry'

// CARD-2807. The answers of the server to a delivery that failed.
const diff = 'board-diffreview--comment'
const terminal = 'board-sessionterminal--key'

export default [
  {
    id: 'delivery-errors', area: 'Delivery', title: 'Say what happened to a comment or a key that failed',
    proposed: true,
    asked: 'When a comment or a key does not reach an agent, today’s screens do not say whether sending it again would type it twice, '
      + 'although the server now knows.',
    changed: [
      'Diff view: the red message shows the server’s sentence instead of “API Error 409”.',
      'It stays for 10 seconds instead of 4, because it is longer. The story keeps both versions open so you can compare them.',
      'Terminal: a key that failed shows the server’s sentence in a thin strip over the oldest lines. Today it shows nothing.',
      'The next key that arrives removes the strip. The terminal keeps its size, so the agent’s screen does not move.',
    ],
    stories: [
      { id: `${diff}-unknown`, name: 'Diff view: the comment may have arrived (409)', height: 620 },
      { id: `${diff}-not-sent`, name: 'Diff view: the comment was not sent (503)', height: 620 },
      { id: `${diff}-unknown`, name: 'Diff view: the comment may have arrived (409), on a phone', phone: true, height: 760 },
      { id: `${terminal}-unknown`, name: 'Terminal: the key may have arrived (409)', height: 460 },
      { id: `${terminal}-not-sent`, name: 'Terminal: the key was not sent (503)', height: 460 },
      { id: `${terminal}-unknown`, name: 'Terminal: the key may have arrived (409), on a phone', phone: true, height: 600 },
    ],
    parts: ['The server’s sentence in the diff view', '10 seconds instead of 4', 'The strip in the terminal'],
  },
] satisfies Suggestion[]
