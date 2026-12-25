import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { seeded } from './afterMergeSeed'
import { EnvironmentsPane } from './EnvironmentsPane'
import { ReleasePage } from './ReleasePage'

/** GitHub #239: after merge, seeded so it renders with no network (data in afterMergeSeed.ts): the Environments pane and a release page. */

const meta: Meta<typeof EnvironmentsPane> = {
  title: 'Pages/After merge',
  component: EnvironmentsPane,
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter initialEntries={['/releases/d1']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof EnvironmentsPane>

/** The team home's Environments pane: dev and the beta lane passed, production waits on its approvers and the soak. */
export const Environments: Story = {}

/** Phone: the same pane stacked. */
export const EnvironmentsOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
}

/** A production release whose health regressed: the evidence, Roll back to the previous good release, its changes and the deck. */
export const RegressedRelease: Story = {
  render: () => (
    <Routes>
      <Route path="/releases/:id" element={<ReleasePage />} />
    </Routes>
  ),
}
