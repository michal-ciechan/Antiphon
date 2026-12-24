import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

/** A finding on the review page. */
export default { title: 'Suggestions/Findings' } satisfies Meta

export const Progress: StoryObj = { name: 'Say how far a fix is', render: () => <SuggestionPage id="finding-progress" /> }
