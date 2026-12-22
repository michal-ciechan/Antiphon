import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { NEVER, status, type StubRoutes } from '../../../stories/support/stubApi'
import { httpApi, storyFrame } from '../run/runStorySeed'
import { DECK_RUN, deckDetail, deckList, deckSummary } from './deckStorySeed'
import { DeckStandalonePage } from './DeckStandalonePage'
import { DeckTab } from './DeckTab'

/** The explainer deck of a pull request: the run page's Deck tab, and the deck on its own page. */
const meta: Meta = {
  title: 'Review/Deck',
}
export default meta

type Story = StoryObj

const deck = deckSummary()
const LIST = 'GET /api/review-runs/:id/decks'
const OPEN = 'POST /api/review-runs/:id/decks/open'
const ready: StubRoutes = {
  [LIST]: deckList([deck]),
  'GET /api/review-runs/:id/decks/:deckId': deckDetail(deck),
}
const serve = (routes: StubRoutes) => () => httpApi(routes)

const tab = (query = '') => storyFrame(<DeckTab runId={DECK_RUN.id} />, { path: `/reviews/${DECK_RUN.id}?tab=deck${query}` })
const page = (deckId = deck.id) =>
  storyFrame(<DeckStandalonePage />, { path: `/reviews/${DECK_RUN.id}/decks/${deckId}`, route: '/reviews/:runId/decks/:deckId' })

const next = (times: number): Story['play'] => async ({ canvasElement }) => {
  await within(canvasElement).findByRole('heading', { name: /A refund can now be partial/ })
  for (let i = 0; i < times; i++) await userEvent.keyboard('{ArrowRight}')
}

/** The Deck tab with a deck ready: its first slide says what changed, why, and how risky it is. */
export const TabReady: Story = { beforeEach: serve(ready), render: () => tab() }

/** The deck describes an older commit; a newer one can be written. */
export const TabStale: Story = {
  beforeEach: () => {
    const old = deckSummary({ headSha: '7c1e9a2f00aa', iteration: 2, stale: true, staleReason: 'The pull request moved to 3b81f0d' })
    return httpApi({
      [LIST]: deckList([old]),
      'GET /api/review-runs/:id/decks/:deckId': deckDetail(old),
      [OPEN]: status(409, { code: 'review_deck_inputs_pending', detail: 'Waiting for the round 3 results.' }),
    })
  },
  render: () => tab(`&deck=${deck.id}`),
}

/** No deck yet and the round is still running: it opens once the results are in. */
export const TabWaiting: Story = {
  beforeEach: serve({
    [LIST]: deckList([]),
    [OPEN]: status(409, { code: 'review_deck_inputs_pending', detail: 'Waiting for the round 3 results.' }),
  }),
  render: () => tab(),
}

/** The deck is being written. */
export const TabWriting: Story = { beforeEach: serve({ [LIST]: deckList([]), [OPEN]: NEVER }), render: () => tab() }

/** Writing the deck failed. */
export const TabError: Story = {
  beforeEach: serve({ [LIST]: deckList([]),
    [OPEN]: status(502, { title: 'Bad Gateway', detail: 'The model did not answer in 120 seconds.' }) }),
  render: () => tab(),
}

/** Decks are turned off by policy. */
export const TabDisabled: Story = {
  beforeEach: serve({
    [LIST]: deckList([], {
      state: 'disabled',
      kinds: null,
      generation: { mode: 'never', source: 'team payments-core', set: true, policyMode: 'never', policySource: 'team payments-core',
        userPreference: null },
    }),
  }),
  render: () => tab(),
}

/** The deck on its own page: first slide. */
export const PageFirstSlide: Story = { parameters: { layout: 'fullscreen' }, beforeEach: serve(ready), render: () => page() }

/** The call path beside the lines that changed. */
export const PageCallPath: Story = { ...PageFirstSlide, play: next(1) }

/** What to ask before approving. */
export const PageQuestions: Story = { ...PageFirstSlide, play: next(2) }

/** What is tested and what is not. */
export const PageTestPlan: Story = { ...PageFirstSlide, play: next(3) }

/** A link to a deck this run does not have. */
export const PageNoSuchDeck: Story = {
  parameters: { layout: 'fullscreen' },
  beforeEach: serve(ready),
  render: () => page('5eed00d0-0000-4000-8000-00000000ffff'),
}

/** The viewer may not read the run. */
export const PageForbidden: Story = {
  parameters: { layout: 'fullscreen' },
  beforeEach: serve({ [LIST]: status(403, { title: 'Forbidden', detail: 'This run belongs to a team you are not in.' }) }),
  render: () => page(),
}

/** The first slide on a phone. */
export const PageOnPhone: Story = { ...PageFirstSlide, globals: { viewport: { value: 'iphone12' } } }
