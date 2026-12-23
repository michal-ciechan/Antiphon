import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionIndex } from './SuggestionPage'

/** UI changes waiting for approval, each shown before and after on the real screens. */
export default { title: 'Suggestions/Start here' } satisfies Meta

export const All: StoryObj = { name: 'All suggestions', render: () => <SuggestionIndex /> }
