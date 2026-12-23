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
  {
    id: 'phone-menu', area: 'Bugs', title: 'The menu button fits on a phone',
    asked: 'Fix it: on a phone the menu button and your account are off the right edge.',
    changed: [
      'The menu button and your account are back on the screen.',
      '“Report bug” moved into the menu on a phone.',
      'Not needed if the side menu is approved.',
    ],
    stories: [
      { id: 'pages-home--busy-on-phone', name: 'The top bar', phone: true, height: 420 },
      { id: 'shell-navigation--phone-menu-open', name: 'The menu, opened', phone: true },
    ],
  },
  {
    id: 'menu-cut', area: 'Bugs', title: 'The top menu stays on one line and highlights the page you are on',
    asked: 'Fix it: the menu wraps to two rows, both cut off, and the current page is never highlighted.',
    changed: [
      'One line. Links that do not fit are under “More”.',
      'The page you are on is highlighted. If it is under “More”, its name shows there.',
      'Not needed if the side menu is approved.',
    ],
    stories: [
      { id: 'pages-home--busy', name: 'On the cockpit', height: 420 },
      { id: 'shell-navigation--laptop', name: 'On Reviews', height: 420 },
    ],
  },
] satisfies Suggestion[]
