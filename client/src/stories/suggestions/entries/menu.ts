import type { Suggestion } from '../registry'

export default [
  {
    id: 'side-menu', area: 'Menu', title: 'A menu down the side, and along the bottom on a phone',
    asked: 'Today’s links in groups. A side menu, at the bottom on phones. “Needs you” first, “Boards” for cards and plans.',
    changed: [
      'All of today’s links stay, in five groups: For you, Work, Code review, Agents, System. “Home” is now “Needs you”.',
      'Icons with names. One button folds it to icons only, and small screens start that way.',
      'The page you are on is highlighted.',
      'Reviews opens to its nine sub-pages, and Boards opens to Plans.',
      'Numbers: what needs you, jobs waiting for an answer, jobs running. The job numbers are fetched every 15 seconds.',
      'The top bar is gone. BYOA, help, report bug, connection and your account are at the foot of the menu.',
    ],
    stories: [
      { id: 'pages-home--busy', name: 'The cockpit' },
      { id: 'shell-navigation--laptop', name: 'Reviews, opened to its sub-pages' },
      { id: 'pages-home--busy-on-phone', name: 'Phone', phone: true },
      { id: 'shell-navigation--phone-menu-open', name: 'Phone, after “More”', phone: true },
    ],
    parts: ['Groups', 'Highlighted page', 'Numbers', 'Fold to icons', 'Reviews sub-pages', 'Tools at the foot', 'Bottom bar on a phone',
      '“More” on a phone'],
  },
] satisfies Suggestion[]
