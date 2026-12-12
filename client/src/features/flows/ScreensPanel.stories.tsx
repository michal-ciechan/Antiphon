import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import type { ScreenShotDto, ScreensViewDto } from '../../api/screens'
import { ScreensView } from './ScreensPanel'

/**
 * GitHub #238: the change page's Screens tab. The screenshots are inline SVGs standing in for the run's PNGs (a story has no
 * server): the head moved the Cancel button over Save, which the layout check flags.
 */
function mock(saveX: number, cancelX: number, accent: string, width = 720, height = 450) {
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 720 450">
    <rect width="720" height="450" fill="#1a1b1e"/>
    <rect x="40" y="40" width="640" height="370" rx="10" fill="#25262b" stroke="#373a40"/>
    <rect x="70" y="70" width="260" height="22" rx="4" fill="#c1c2c5"/>
    <rect x="70" y="110" width="520" height="12" rx="3" fill="#5c5f66"/><rect x="70" y="132" width="440" height="12" rx="3" fill="#5c5f66"/>
    <rect x="70" y="180" width="200" height="120" rx="8" fill="${accent}"/>
    <rect x="${saveX}" y="340" width="110" height="40" rx="6" fill="#228be6"/><text x="${saveX + 36}" y="366" fill="#fff" font-family="sans-serif" font-size="16">Save</text>
    <rect x="${cancelX}" y="340" width="110" height="40" rx="6" fill="#495057"/><text x="${cancelX + 26}" y="366" fill="#fff" font-family="sans-serif" font-size="16">Cancel</text>
  </svg>`
  return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`
}

function diff() {
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="720" height="450" viewBox="0 0 720 450">
    <rect width="720" height="450" fill="#2b2c30"/><rect x="40" y="40" width="640" height="370" rx="10" fill="#34353a"/>
    <rect x="70" y="180" width="200" height="120" rx="8" fill="#ff0040"/><rect x="420" y="340" width="230" height="40" fill="#ff0040"/>
  </svg>`
  return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`
}

const RUN = 'run-238'
const shot = (overrides: Partial<ScreenShotDto>): ScreenShotDto => ({
  id: 's', storyId: 'components-lease-card--default', title: 'Components/Lease card', name: 'Default', file: 'client/src/features/lease/LeaseCard.stories.tsx',
  why: 'imports client/src/features/lease/LeaseCard.tsx', viewport: 'desktop', width: 1440, height: 900,
  beforeUrl: mock(420, 540, '#2b8a3e'), afterUrl: mock(420, 470, '#5f3dc4'), diffUrl: diff(), diffRatio: 0.063, changed: true,
  findings: [{ kind: 'overlap', element: 'button "Cancel"', other: 'button "Save"', introduced: true, rect: { x: 940, y: 680, width: 160, height: 80 } }],
  storyUrl: '#', ...overrides,
})

const VIEW: ScreensViewDto = {
  repo: 'lumen/payments-web', prNumber: 412,
  run: {
    id: RUN, repo: 'lumen/payments-web', prNumber: 412, headSha: '9f2c1ab4e7d0', baseSha: '1c0ffee', status: 'done', reason: null,
    note: 'The lease card accent changed from green to violet and the action row moved left on desktop.\n\nFlagged by the layout check:\n- Components/Lease card / Default at desktop: button "Cancel" overlaps button "Save"',
    noteBy: 'agent', stories: 2, changed: 1, flagged: 1, storybookUrl: '#', createdAt: '2026-12-12T11:00:00Z', startedAt: '2026-12-12T11:00:05Z',
    finishedAt: '2026-12-12T11:04:00Z', log: null,
  },
  shots: [
    shot({ id: 's1' }),
    shot({ id: 's2', viewport: 'phone', width: 390, height: 844, diffRatio: 0.041, findings: [] }),
    shot({
      id: 's3', storyId: 'pages-leases--list', title: 'Pages/Leases', name: 'List', why: 'imports client/src/features/lease/LeaseCard.tsx', changed: false, diffRatio: 0,
      beforeUrl: mock(420, 540, '#1c7ed6'), afterUrl: mock(420, 540, '#1c7ed6'), findings: [],
    }),
  ],
  comments: [
    {
      id: 'c1', runId: RUN, storyId: 'components-lease-card--default', viewport: 'desktop', side: 'after', rect: { x: 0.6, y: 0.72, width: 0.34, height: 0.14 },
      body: 'Cancel sits on top of Save; keep the gap from the base.', author: 'dana', state: 'open', sentTo: null, fixId: null, createdAt: '2026-12-12T11:10:00Z',
    },
  ],
  canSendToAgent: true,
  cannotSendReason: null,
}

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
