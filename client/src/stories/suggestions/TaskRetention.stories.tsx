import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Task retention' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const Numbers = page('task-retention-numbers', 'Numbers first, then three tables')
export const Path = page('task-retention-path', 'The path a tree takes')
export const Find = page('task-retention-find', 'Look up one tree')
