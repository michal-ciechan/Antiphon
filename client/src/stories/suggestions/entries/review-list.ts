import type { Suggestion } from '../registry'

const states = (id: string) => `review-review-runs-states--${id}`

export default [
  {
    id: 'runs-groups', area: 'Review list', title: 'The list grouped by whose move it is',
    asked: 'Grouped by whose move. Keep the table density, separate taken from not taken and mine from the team, two or three lines '
      + 'per pull request, '
      + 'owner and wait in one cell, columns that line up.',
    changed: [
      'One table with one set of columns. Yours comes first (to decide, to fix), then your pull requests, then your team, each split '
        + 'into “nobody has taken” and “taken”.',
      'Two lines per pull request: the whole title, and under it the findings, checks and why it waits.',
      'Who has it, their team and how long it has waited are one cell. The longest wait is on top, and it turns red after 4 working hours.',
      'The next step is a button on the row: Decide, Not me, See findings, Remind, Take, or let Antiphon pick somebody.',
      'Work that is not waiting for you or your team starts folded. On a phone each row folds onto a few lines.',
    ],
    needs: 'The 4 hours are set on this page only. Reminders and the server’s own “late” still use each team’s limit, so set those to '
      + '4 hours too. '
      + 'Working time is only known for reviews that wait for a decision; other rows show plain time and never turn red. '
      + 'Which groups you folded or hid is kept in the browser, not with your account as today’s sections are. '
      + 'Assigning work nobody took after some time needs rotas on the server.',
    stories: [
      { id: states('every-section'), name: 'Every group', height: 1500 },
      { id: states('sections-very-busy'), name: 'A very busy day', height: 1500 },
      { id: states('very-busy-on-phone'), name: 'On a phone', phone: true, height: 1500 },
    ],
    parts: [
      'The order of the groups', 'Taken and not taken as separate groups', 'Two lines per pull request', 'Owner, team and wait in one cell',
      'Red after 4 working hours', 'The buttons on the row', 'Which groups start folded', 'The phone layout',
    ],
  },
  {
    id: 'runs-top', area: 'Review list', title: 'A much shorter top',
    asked: 'I look at cost today and the models daily, so keep them, but they take a lot of height. The controls above the list need '
      + 'far less height.',
    changed: [
      'The top is about 120 pixels high instead of about 500, so the list starts near the top of the screen.',
      'All five numbers and the models are in one strip. They still filter, and what each one counts is in its tooltip.',
      'Search, saved filters and one Filters button share a line. Status, repository, decision, evals and “show finished” are inside '
        + 'Filters.',
      'Settings and reports are under More. The GitHub check is a dot and a time, and turns red with the reason when it fails.',
    ],
    stories: [
      { id: states('sections-by-default'), name: 'The review list', height: 900 },
      { id: states('sections-on-phone'), name: 'On a phone', phone: true, height: 900, with: 'phone-runs' },
    ],
    parts: ['The strip of numbers', 'Models in use', 'One Filters button', 'Settings under More', 'The GitHub check as a dot',
      'Groups, List and Board in one switch'],
  },
  {
    id: 'runs-saved-filters', area: 'Review list', title: 'Custom sections become saved filters',
    asked: 'Custom sections (YAML) become saved filters.',
    changed: [
      'A section your team set up, or you made, is a filter button with a count, next to the other saved filters.',
      'Press one to see only those reviews; press two to see what matches both. The link in the address bar keeps the choice.',
      'They no longer pull reviews out of the groups, so a review is always where you expect it.',
      '“Add section” goes away: save a search with the bookmark instead.',
    ],
    needs: 'Sections and saved filters are still two lists on the server. They should become one, so existing sections can be renamed '
      + 'and shared like filters.',
    stories: [{ id: states('custom-sections'), name: 'Two custom sections', height: 1000 }, { id: states('one-saved-filter'),
      name: 'One of them chosen', height: 900 }],
  },
  {
    id: 'initials', area: 'Bugs', title: 'Initials are readable when a bot opened the pull request',
    asked: 'Fix it: “via @release-train” is drawn over the author’s initials.',
    changed: ['The initials always have their own space.',
      'A small robot stands for “opened by a bot”; its tooltip says which bot and how the author was found.',
      'When nobody could be named, a question mark says so.'],
    stories: [{ id: 'review-review-runs--table', name: 'The review list', height: 1000 }, { id: states('every-section'),
      name: 'More kinds of author', height: 2200 }],
  },
  {
    id: 'phone-runs', area: 'Bugs', title: 'The review list fits a phone', asked: 'Fix it: the runs list runs off a phone’s edge.',
    changed: ['On a phone each row folds: the title first, then the pull request, author, state, team and button.',
      'The page itself never scrolls sideways. The flat list stays a table, and scrolls inside its own box.',
      'A desktop screen stays as it is.'],
    stories: [{ id: states('sections-on-phone'), name: 'The review list', phone: true, height: 2400 }],
  },
] satisfies Suggestion[]
