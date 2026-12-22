import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

/** The one list of what waits for a person, and the pages it replaces. */
export default { title: 'Suggestions/Needs you' } satisfies Meta

export const OneList: StoryObj = { name: 'One list, answered in place', render: () => <SuggestionPage id="needs-you" /> }
export const OldPages: StoryObj = { name: 'The pages it replaces', render: () => <SuggestionPage id="needs-you-links" /> }
