import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

/** The review list (`/reviews`). */
export default { title: 'Suggestions/Review list' } satisfies Meta

export const Groups: StoryObj = { name: 'Grouped by whose move it is', render: () => <SuggestionPage id="runs-groups" /> }
export const ShortTop: StoryObj = { name: 'A much shorter top', render: () => <SuggestionPage id="runs-top" /> }
export const SavedFilters: StoryObj = { name: 'Custom sections as saved filters', render: () => <SuggestionPage id="runs-saved-filters" /> }
