import type { Suggestion } from '../registry'

const pages = (id: string) => `home-needs-you-the-other-pages--${id}`

export default [
  {
    id: 'needs-you', area: 'Needs you', title: 'One list of what needs you, answered in place',
    asked: 'One list, answer in place, split by category like the review list. Longest wait first. Things that only inform go in a '
      + 'quiet section, and machine problems in their own.',
    changed: [
      'One list: reviews to decide, your pull requests to fix, questions, decisions, your team’s work nobody has taken, stuck '
        + 'machines, and a quiet “Good to know”.',
      'A question or a card decision shows its options as buttons, and a box for your own words. If the answer is refused, the reason '
        + 'is on the row and your words stay.',
      'The longest wait is on top of each group and late ones are red. The buttons at the top show one kind.',
      'Two lines for most rows, so about twice as many fit on a screen. Long groups show six and a “Show more”.',
      'Inbox notifications are in the quiet section.',
    ],
    needs: 'The server sends only the first line of a question or decision and no options, so today most would show the box without '
      + 'the buttons; '
      + 'the examples here carry the whole text. Stuck machines reach only operators. '
      + 'These do not arrive in the list yet: a card whose session was not found, approving a plan in a thread, reviewing a plan, '
      + 'design questions in a thread (only as a notification), marking a diff as read, and a workflow that waits for approval. '
      + 'Choosing how a conversation comes back, answering a spending limit, and asking for another round still open their own page. '
      + 'Red follows the server’s limits, so set those to 4 working hours.',
    stories: [
      { id: 'home-needs-me--very-busy', name: 'After a day off', height: 1500 },
      { id: 'home-needs-me--very-busy-on-phone', name: 'On a phone', phone: true, height: 1500 },
      { id: 'pages-team-home--desktop', name: 'On the first page', height: 900 },
      { id: 'home-needs-me--empty', name: 'Nothing waits', height: 250 },
    ],
    parts: [
      'The groups and their order', 'Options as buttons', 'The box for your own words', 'Your team’s work nobody has taken',
        'Stuck machines as a group',
      'The quiet “Good to know”', 'The buttons that show one kind', 'Two lines per row', 'The phone layout',
    ],
  },
  {
    id: 'needs-you-links', area: 'Needs you', title: 'Attention, Review queue and Inbox lead to the one list',
    asked: 'Attention, the review queue and Inbox go away, and their links lead to the new list.',
    changed: [
      'Each of the three addresses shows the new list with the right kind chosen: machines, reviews or questions.',
      'Links to one session, or to one count of leftover processes, still open their details.',
      'What only the Inbox had is folded below its list: questions answered earlier, and how questions reach you.',
      'The review queue’s filters are on the review list, one link away.',
    ],
    needs: 'The new side menu drops their entries; today’s top bar and the Attention and Decisions tabs on the orchestrator page still have them. '
      + 'Links in chat messages still say /inbox and /attention, and open the list, not the one question. '
      + 'People who are not operators see no machine problems there, though today’s Attention page shows them.',
    stories: [
      { id: pages('attention'), name: 'Attention', height: 800 }, { id: pages('review-queue'), name: 'Review queue', height: 800 },
      { id: pages('inbox'), name: 'Inbox', height: 800 }, { id: pages('inbox-on-phone'), name: 'Inbox on a phone', phone: true,
        height: 900 },
    ],
  },
] satisfies Suggestion[]
