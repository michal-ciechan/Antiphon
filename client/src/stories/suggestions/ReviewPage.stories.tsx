import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Review page' } satisfies Meta

export const SinceYouWereHere: StoryObj = { name: 'Since you were here', render: () => <SuggestionPage id="run-since" /> }
