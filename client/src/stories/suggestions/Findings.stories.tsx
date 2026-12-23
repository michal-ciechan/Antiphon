import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Findings and decisions' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const Groups = page('findings-groups', 'Findings grouped by what they mean')
export const Detail = page('finding-detail', 'A finding you can follow')
export const DecideInList = page('decide-in-list', 'Rule on each finding in the list')
export const DisputeSides = page('dispute-sides', 'A dispute: both sides')
export const RuleChanges = page('rule-changes', 'Suggested rule changes')
export const Tick = page('tick', 'Bug: only an approval gets the tick')
export const PhonePost = page('phone-post', 'Bug: post button on a phone')
export const RetryWords = page('retry-words', 'Bug: is a failed reply sent again?')
