import type { Suggestion } from '../registry'

const story = 'agents-session-transcript-states--standing-session'

export default [
  {
    id: 'session-newest-lines', area: 'Agents', title: 'A long session opens with its newest lines',
    proposed: true,
    asked: 'A standing agent’s session has 80,000 lines, about 100 MB, and the page loads all of them before it shows one. You chose '
      + '“newest first, then Show older” for the board; this is the same for a session.',
    changed: [
      'The page loads the newest 2,000 lines. Ordinary sessions have fewer than 1,500 and look exactly as today.',
      '“Show older” above the first step brings the 2,000 lines before it. What you are reading stays where it is.',
      'The top line says “Newest 231 turns” instead of “360 turns” while older lines are not loaded.',
      '“Asked” is left out until the first message is loaded, because it would show a later one.',
      'Search, “Failures only” and the download cover the loaded lines only. The download menu and a search without a hit say that.',
    ],
    needs: 'The preview on the Attention page needs the same change: it still loads the whole session.',
    stories: [
      { id: story, name: 'A long session as it opens', height: 440 },
      { id: `${story}-going-back`, name: 'After going back once', height: 440 },
      { id: story, name: 'A long session, on a phone', phone: true, height: 600 },
    ],
    parts: ['Newest 2,000 lines first', 'The “Show older” button', '“Newest … turns” at the top', 'No “Asked” while older lines are missing'],
  },
] satisfies Suggestion[]
