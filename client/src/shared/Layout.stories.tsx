import { Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider, type QueryClient } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { expect, userEvent, within } from 'storybook/test'
import type { AgentTaskListSummaryDto } from '../api/agentTasks'
import { byoaContextReset } from '../features/byoa/byoaSeed'
import { TeamHomePage } from '../features/teamHome/TeamHomePage'
import { seedGuides } from '../features/guides/guidesSeed'
import { LENS_STORAGE_KEY } from '../features/teamHome/needsMeVisuals'
import { seeded } from '../features/teamHome/teamHomeSeed'
import { currentReviewApiMode, forceReviewApiMode } from '../features/review/reviewApi'
import { useConnectionStore, type ConnectionStatus } from '../stores/connectionStore'
import { stubApi, type StubRoutes } from '../stories/support/stubApi'
import { CHROME_ROUTES, needsMeCount, NO_SIGN_IN, storyClient } from './chromeSeed'
import { Layout } from './Layout'

/** The whole app chrome on a page: the header with every menu entry, the badge, the icons and the user menu. Signed in as Alice Smith. */
const meta: Meta<typeof Layout> = {
  title: 'Shell/Navigation',
  component: Layout,
  decorators: [
    // Undoes Storybook's own margin, which before-and-after frames (`bare`) already leave out.
    (Story, { globals }) => <div style={{ margin: globals.bare === 'on' ? 0 : '-2rem' }}><Story /></div>,
  ],
  parameters: {
    layout: 'fullscreen',
    viewport: {
      options: {
        wide: { name: 'Wide desktop 1920', styles: { width: '1920px', height: '1080px' } },
        laptop: { name: 'Laptop 1280', styles: { width: '1280px', height: '800px' } },
        tablet: { name: 'Tablet 820', styles: { width: '820px', height: '1180px' } },
        phone: { name: 'Phone 390', styles: { width: '390px', height: '844px' } },
      },
    },
  },
}
export default meta

type Story = StoryObj<typeof Layout>

const RUNNING_WORK: AgentTaskListSummaryDto = { active: 9, blocked: 2, runs: 3, totalCostUsd: 31.4, byStatus: { Working: 5, Blocked: 2, Queued: 2 } }

/** Header data and the live connection's state; both go back to how they were when the story unmounts. */
function chrome(status: ConnectionStatus = 'connected', routes: StubRoutes = {}) {
  return () => {
    const mode = currentReviewApiMode()
    forceReviewApiMode('http')
    byoaContextReset()
    window.localStorage.removeItem(LENS_STORAGE_KEY)
    const before = useConnectionStore.getState().status
    useConnectionStore.getState().setStatus(status)
    const restore = stubApi({ ...CHROME_ROUTES, 'GET /api/agent-tasks/summary': RUNNING_WORK, ...routes })
    return () => {
      restore()
      byoaContextReset()
      forceReviewApiMode(mode)
      useConnectionStore.getState().setStatus(before)
    }
  }
}

/** The body of a page the story is not about: only its name, so the chrome is what you look at. */
function PageName({ children }: { children: string }) {
  return (
    <Stack gap={4}>
      <Text fw={700} size="xl">
        {children}
      </Text>
      <Text size="sm" c="dimmed">
        The page goes here.
      </Text>
    </Stack>
  )
}

function App({ path, client }: { path: string; client?: QueryClient }) {
  return (
    <QueryClientProvider client={client ?? storyClient()}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route element={<Layout />}>
            <Route index element={<TeamHomePage />} />
            <Route path="reviews" element={<PageName>Review runs</PageName>} />
            <Route path="*" element={<PageName>Page</PageName>} />
          </Route>
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>
  )
}

/** Desktop at 1440, on the home page: what a person sees first. Fourteen menu entries (fifteen in dev) wrap to two clipped rows. */
export const Desktop: Story = {
  beforeEach: chrome('connected', { 'GET /api/environments': { repo: null, repos: [], environments: [] } }),
  render: () => <App path="/" client={seedGuides(seeded({ displayName: 'Alice Smith' }))} />,
}

/** At 1920 the whole menu fits on one line. Reviews is the current page, though nothing marks it. */
export const WideDesktop: Story = {
  globals: { viewport: { value: 'wide' } },
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
}

/** On a 1280 pixel laptop: the menu's two rows are cut off at the top and the bottom of the header. */
export const Laptop: Story = {
  globals: { viewport: { value: 'laptop' } },
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
}

/** On a tablet: still the desktop menu (the burger starts below 768 pixels), so its rows run over the page. */
export const Tablet: Story = {
  globals: { viewport: { value: 'tablet' } },
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
}

/** On a phone, menu closed. The header is wider than the screen: the connection, the user menu and the burger are off its right edge. */
export const OnPhone: Story = {
  globals: { viewport: { value: 'phone' } },
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
}

/** On a phone with the menu open (a script opens it: the burger is off screen): every destination in one flat list. */
export const PhoneMenuOpen: Story = {
  globals: { viewport: { value: 'phone' } },
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: /^(Toggle navigation menu|More)$/ }))
    await expect(await within(document.body).findByRole('dialog', { name: 'Menu' })).toBeInTheDocument()
  },
}

/** A page no menu entry leads to (Guides): nothing in the menu is marked as current, only the help icon knows. */
export const PageOutsideTheMenu: Story = {
  beforeEach: chrome(),
  render: () => <App path="/guides" />,
}

/** The user menu open, signed in with GitHub: profile, People, BYOA keys and LLM credentials live only here. */
export const UserMenuOpen: Story = {
  beforeEach: chrome(),
  render: () => <App path="/reviews" />,
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Signed in as asmith' }))
    await expect(await within(document.body).findByTestId('user-menu-sign-out')).toBeInTheDocument()
  },
}

/** A calm day on an instance without sign-in: no badge, and the operator's emblem instead of a person. */
export const NothingWaiting: Story = {
  beforeEach: chrome('connected', { 'GET /api/needs-me/count': needsMeCount(0), 'GET /api/review-auth/status': NO_SIGN_IN }),
  render: () => <App path="/reviews" />,
}

/** A bad day: 128 things waiting and the live connection lost, so what the page shows may be old. */
export const BusyAndDisconnected: Story = {
  beforeEach: chrome('disconnected', { 'GET /api/needs-me/count': needsMeCount(128) }),
  render: () => <App path="/reviews" />,
}
