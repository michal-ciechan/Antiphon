import type { Suggestion } from '../registry'

const states = (id: string) => `review-review-runs-states--${id}`

export default [
  {
    id: 'runs-rows', area: 'Review list', title: 'Two-line rows, in the cards you have today',
    asked: 'Second round. You said: “I like the new data rows double height with more info, but I prefer the collapsible cards in the '
      + 'previous design”.',
    changed: [
      'The cards stay as they are: the same sections in the same order, folding, hiding, and your choices kept with your account.',
      'Inside them each review has two lines: the whole title, and under it the findings, checks and why it waits.',
      'Who has it, their team and how long it has waited are one cell. The time turns red after 4 working hours, and the card says how '
        + 'many are late.',
      'In your pull requests and in a team’s card, what nobody has taken comes first, apart from what somebody has. The longest wait is on top.',
      'The next step is a button on the row: Decide, Not me, See findings, Remind, Take, or let Antiphon pick somebody.',
      'The columns line up from the first card to the last, also in “Everything else”, which had a table of its own.',
    ],
    needs: 'The 4 hours are set on this page only. Reminders and the server’s own “late” still use each team’s limit, so set those to '
      + '4 hours too. Working time is only known for reviews that wait for a decision; other rows show plain time and never turn red. '
      + '“Everything else” no longer shows the models used; they are on the review itself.',
    stories: [
      { id: states('every-section'), name: 'Every card open', height: 1500 },
      { id: states('sections-by-default'), name: 'As it opens', height: 1100 },
      { id: states('very-busy-on-phone'), name: 'On a phone', phone: true, height: 1500 },
    ],
    parts: ['Two lines per review', 'Owner, team and wait in one cell', 'Red after 4 working hours', 'Taken apart from not taken',
      'The buttons on the row', 'The same rows in “Everything else”', 'The phone layout'],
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
      { id: states('sections-on-phone'), name: 'On a phone', phone: true, height: 900 },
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
] satisfies Suggestion[]
