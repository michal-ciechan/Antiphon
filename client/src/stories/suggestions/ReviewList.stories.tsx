import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

/** The review list (`/reviews`). */
export default { title: 'Suggestions/Review list' } satisfies Meta

export const Rows: StoryObj = { name: 'Two-line rows in today’s cards', render: () => <SuggestionPage id="runs-rows" /> }
export const ShortTop: StoryObj = { name: 'A much shorter top', render: () => <SuggestionPage id="runs-top" /> }
export const SavedFilters: StoryObj = { name: 'Custom sections as saved filters', render: () => <SuggestionPage id="runs-saved-filters" /> }
