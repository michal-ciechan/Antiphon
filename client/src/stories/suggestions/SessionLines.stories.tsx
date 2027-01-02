import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Session lines' } satisfies Meta

export const NewestLines: StoryObj = { name: 'A long session opens with its newest lines', render: () => <SuggestionPage id="session-newest-lines" /> }
