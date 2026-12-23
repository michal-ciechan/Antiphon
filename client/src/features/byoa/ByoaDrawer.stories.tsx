import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import type { ByoaAuthModeDto, ByoaKeyCreatedDto } from '../../api/byoa'
import { BYOA_AUTH, storyClient } from '../../shared/chromeSeed'
import { NEVER, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { useByoaContextStore } from './byoaContext'
import { ByoaDrawer } from './ByoaDrawer'
import { byoaContextReset, KEYS, RUN_CONTEXT, RUN_SELECTION } from './byoaSeed'

/** The real "Talk to AI about what I see" drawer, opened from the header on any page (the mocks under Proposals/BYOA came first). */
const meta: Meta<typeof ByoaDrawer> = {
  title: 'BYOA/Drawer',
  component: ByoaDrawer,
  parameters: { layout: 'fullscreen' },
  args: { opened: true, onClose: () => undefined },
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={['/reviews/run-612?tab=findings']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof ByoaDrawer>

/** On a review run with a finding open, unless `described` is false. */
function on(auth: Partial<ByoaAuthModeDto> | typeof NEVER = {}, described = true, more: StubRoutes = {}) {
  return () => {
    byoaContextReset()
    if (described) {
      useByoaContextStore.getState().setPage('story', RUN_CONTEXT)
      useByoaContextStore.getState().setSelection('story', RUN_SELECTION)
    }
    const restore = stubApi({ 'GET /api/byoa/auth': auth === NEVER ? NEVER : { ...BYOA_AUTH, ...auth }, ...more })
    return () => {
      restore()
      byoaContextReset()
    }
  }
}

/** On a review run: the prompt about to be copied, with the open finding first. */
export const OnAReviewRun: Story = { beforeEach: on() }

/** The other tab: what this is, for a person. */
export const ForYou: Story = {
  beforeEach: on(),
  play: async () => {
    await userEvent.click(await within(document.body).findByRole('tab', { name: 'For you' }))
  },
}

const ONE_OFF: ByoaKeyCreatedDto = {
  key: { ...KEYS[2], status: 'active', expiresAt: '2026-12-21T16:00:00Z' }, secret: '<the one-off key shows here>',
  environmentVariable: 'ANTIPHON_API_KEY',
  header: 'X-Antiphon-Api-Key',
}

/** After "Include a short-lived key": the copy now acts as you, and the warning says for how long. */
export const WithAShortLivedKey: Story = {
  beforeEach: on({}, true, { 'POST /api/byoa/keys': ONE_OFF, 'GET /api/byoa/keys': KEYS }),
  play: async () => {
    await userEvent.click(await within(document.body).findByTestId('byoa-one-off'))
    await within(document.body).findByTestId('byoa-one-off-warning')
  },
}

/** Behind a company gateway that keeps keys out: the agent has to get a token instead. */
export const BehindAGateway: Story = {
  beforeEach: on({
    mode: 'header-identity', keysReachApp: false, deviceFlowCommand: 'lumen-login token --audience antiphon', gatewaySetup: 'B',
    forwardedAccessToken: true,
    forwardedTokenExpiresAt: '2026-12-21T16:00:00Z', credentialSource: 'token-command',
    envoySnippet: 'apiVersion: gateway.networking.k8s.io/v1\nkind: HTTPRoute\nmetadata:\n  name: antiphon-agents',
  }),
}

/** On a page that says nothing about itself: only its address goes into the prompt. */
export const PageWithoutContext: Story = { beforeEach: on({}, false) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: on() }
