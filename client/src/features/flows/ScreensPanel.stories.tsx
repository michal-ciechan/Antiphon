import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { ScreensView } from './ScreensPanel'
import { VIEW } from './screensSeed'

/** GitHub #238: the change page's Screens tab (data in screensSeed.ts). */

const meta: Meta<typeof ScreensView> = {
  title: 'Flows/Screens',
  component: ScreensView,
  decorators: [
    (Story) => (
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <div style={{ maxWidth: 1100 }}>
            <Story />
          </div>
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}

export default meta
type Story = StoryObj<typeof ScreensView>

export const Done: Story = { args: { data: VIEW } }

export const Failed: Story = {
  args: {
    data: {
      ...VIEW, shots: [], comments: [],
      run: { ...VIEW.run!, status: 'failed', reason: 'The command exited with code 1.', note: null, log: 'storybook build exited 1 in client\nError: Cannot find module ./LeaseCard.css' },
    },
  },
}
