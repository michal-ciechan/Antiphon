import { Avatar } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { currentReviewApiMode, forceReviewApiMode } from '../features/review/reviewApi'
import { stubApi, type StubRoutes } from '../stories/support/stubApi'
import { CHROME_ROUTES, NO_SIGN_IN, PROXY_IDENTITIES, PROXY_VIEWER, storyClient } from './chromeSeed'
import { UserMenu } from './UserMenu'

/** The header's user menu, open: who you are signed in as, and the pages that live only here. */
const meta: Meta<typeof UserMenu> = {
  title: 'Shell/User menu',
  parameters: { layout: 'fullscreen' },
  component: UserMenu,
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <div style={{ display: 'flex', justifyContent: 'flex-end', alignItems: 'flex-start', maxWidth: 360, minHeight: 420 }}>
            <Story />
          </div>
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
  args: { fallback: <Avatar radius="xl" size="sm" color="active" /> },
}
export default meta

type Story = StoryObj<typeof UserMenu>

function as(routes: StubRoutes) {
  return () => {
    const mode = currentReviewApiMode()
    forceReviewApiMode('http')
    const restore = stubApi({ ...CHROME_ROUTES, ...routes })
    return () => {
      restore()
      forceReviewApiMode(mode)
    }
  }
}

/** Signed in with GitHub: the name shows three times, then six entries. */
export const SignedIn: Story = {
  beforeEach: as({}),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Signed in as asmith' }))
  },
}

/** Behind a company proxy: the menu shows the e-mail the proxy sent and lets the person correct which GitHub login they are. */
export const MappedIdentity: Story = {
  beforeEach: as({
    'GET /api/review-auth/status': NO_SIGN_IN, 'GET /api/review-me': PROXY_VIEWER, 'GET /api/me/identities': PROXY_IDENTITIES,
  }),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'User menu' }))
  },
}
