import type { Suggestion } from '../registry'

const queue = 'agents-sessionmessagequeue--parked'

export default [
  {
    id: 'parked-message', area: 'Delivery', title: 'Say why a message is parked, and only what works',
    asked: 'The text of a parked message counts tries that never happened, and it says “send now” when the server refuses that.',
    proposed: true,
    changed: [
      'The text says why the message is parked. It gives a number of tries only when the message was typed that often.',
      'It advises “send now” only while the server accepts it. Otherwise it says what to wait for.',
      'Attention list: the same text. While “Send now” would be refused, “Open agent” stands in its place.',
      'Nothing else changes: same places, same sizes, no new elements.',
    ],
    needs: 'One new field on a queued message, parkedText: the server writes the sentence, because only it knows the reason and '
      + 'whether “Send now” works at that moment. The attention list needs no new field: its headline and its actions already come '
      + 'from the server. The stories show made-up data.',
    stories: [
      { id: `${queue}-not-confirmed`, name: 'Message queue: typed 3 times, not confirmed', phone: true, height: 230 },
      { id: `${queue}-no-input-box`, name: 'Message queue: no input box in the terminal', phone: true, height: 230 },
      { id: `${queue}-grok-busy`, name: 'Message queue: Grok is busy', phone: true, height: 230 },
      { id: 'attention-attentionpanel--parked-messages', name: 'Attention list: the same three messages', phone: true, height: 510 },
      { id: 'attention-attentionpanel--parked-messages', name: 'Attention list, on a desktop', height: 450 },
    ],
    parts: ['The reason', 'Only advice that works', '“Open agent” instead of a refused “Send now”'],
  },
] satisfies Suggestion[]
