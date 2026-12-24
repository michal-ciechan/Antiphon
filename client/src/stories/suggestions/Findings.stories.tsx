import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

/** A finding on the review page. */
export default { title: 'Suggestions/Findings' } satisfies Meta

export const Progress: StoryObj = { name: 'Say when a fix was only asked for', render: () => <SuggestionPage id="finding-progress" /> }
