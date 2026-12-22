import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Bugs' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const Overdue: StoryObj = { name: 'Late cards say how late', render: () => <SuggestionPage id="overdue" /> }
export const PhoneApprove = page('phone-approve', 'Approving on a phone')
export const PhoneWide = page('phone-wide', 'Wide pages on a phone')
export const AgentNames = page('agent-names', 'Whole agent names')
export const Silent = page('silent', 'Failed buttons say so')
export const LostText = page('lost-text', 'A refused move keeps your text')
export const Revoke = page('revoke', 'Revoke asks first')
export const DeadLinks = page('dead-links', 'Links that lead somewhere')
export const Operator = page('operator', 'Who changed a card')
export const NoChannels = page('no-channels', 'Channels failed to load')
export const ObjectText = page('object', 'Rule history in words')
