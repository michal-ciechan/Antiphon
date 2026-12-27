import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Delivery' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const DeliveryErrors = page('delivery-errors', 'A comment or a key that failed')
