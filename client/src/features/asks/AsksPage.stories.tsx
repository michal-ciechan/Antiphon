import type { Meta, StoryObj } from '@storybook/react'
import { InboxPage } from '../../scenarios/InboxPage'

/** GitHub #240: the Inbox page (`/inbox`), seeded from the asks, inbox and ask-preferences contract fixtures. */
const meta: Meta = {
  title: 'Pages/Inbox',
  parameters: { layout: 'padded' },
}
export default meta

type Story = StoryObj

/** Two open asks (one with Accept / Reject), two notifications, and the delivery settings. */
export const Desktop: Story = { render: () => <InboxPage /> }

/** Phone: the same page stacked. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => <InboxPage /> }
