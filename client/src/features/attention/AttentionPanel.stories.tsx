import { Box, MantineProvider } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import { screen, userEvent, within } from 'storybook/test'
import { parseSuggestions } from '../../shared/suggestions'
import { NEVER, status } from '../../stories/support/stubApi'
import { theme } from '../../theme'
import { inApp, storyApi } from '../agents/agentsSeed'
import { GROK_BUSY, NOT_CONFIRMED, NO_INPUT_BOX, parkedRow } from '../agents/parkedSeed'
import { AttentionPanel } from './AttentionPanel'
import { BLOCKED_ROW, LEAKED_ROW, MASTER_CI_ROW, attentionOf, attentionRoutes } from './attentionSeed'

/** The attention list itself (see Pages/Attention for the page): everything that is stuck, worst first. */
const meta: Meta<typeof AttentionPanel> = {
  title: 'Attention/AttentionPanel',
  component: AttentionPanel,
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

type Story = StoryObj<typeof AttentionPanel>

/** A busy afternoon: three things only a person can move, three broken, three suspect, one failure folded away. */
export const Busy: Story = {}

/** Answering a delegate's question without leaving the list. */
export const AnswerInline: Story = {
  beforeEach: () => storyApi(attentionRoutes(attentionOf([BLOCKED_ROW]))),
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByRole('button', { name: 'Answer it' })),
}

/** Killing a session asks first. */
export const ConfirmKill: Story = {
  beforeEach: () => storyApi(attentionRoutes(attentionOf([LEAKED_ROW]))),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Kill session' }))
    await screen.findByRole('button', { name: 'Leave it running' })
  },
}

/** A quiet day, but the runner did not answer, so leaked sessions are unknown. */
export const NothingStuck: Story = { beforeEach: () => storyApi(attentionRoutes(attentionOf([], { runnerConsulted: false }))) }

/** Still loading. */
export const Loading: Story = { beforeEach: () => storyApi({ ...attentionRoutes(), 'GET /api/attention': NEVER }) }

/** The list could not be read. */
export const LoadError: Story = {
  beforeEach: () => storyApi({ ...attentionRoutes(), 'GET /api/attention': status(500, { title: 'The attention list timed out' }) }),
}

/** Phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

/**
 * CARD-2736. One question, the red-tests line, and one leaked session. Suggestions / Attention
 * shows this list before and after, on a phone and a desktop, in the dark theme and the light one.
 */
const redTests = () => storyApi(attentionRoutes(attentionOf([BLOCKED_ROW, MASTER_CI_ROW, LEAKED_ROW])))

function Light({ children }: { children: ReactNode }) {
  return (
    <MantineProvider theme={theme} forceColorScheme="light">
      <Box bg="var(--mantine-color-body)" mih="100vh">{children}</Box>
    </MantineProvider>
  )
}

const phoneList = () => (
  <Box maw={390} mx="auto">
    <AttentionPanel />
  </Box>
)

export const RedTestsOnPhone: Story = {
  beforeEach: redTests,
  render: () => phoneList(),
  globals: { viewport: { value: 'iphone12' } },
}

export const RedTestsDesktop: Story = {
  beforeEach: redTests,
  render: () => <AttentionPanel />,
}

export const RedTestsOnPhoneLight: Story = {
  beforeEach: redTests,
  render: () => <Light>{phoneList()}</Light>,
  globals: { viewport: { value: 'iphone12' } },
}

export const RedTestsDesktopLight: Story = {
  beforeEach: redTests,
  render: () => <Light><AttentionPanel /></Light>,
}

/** Three parked messages. The server writes these rows, so here the suggestion `parked-message` changes the data, not the list. */
export const ParkedMessages: Story = {
  beforeEach: ({ globals }) => {
    const set = parseSuggestions(globals.suggest)
    const suggested = set === 'all' || set.has('parked-message')
    return storyApi(attentionRoutes(attentionOf([NOT_CONFIRMED, NO_INPUT_BOX, GROK_BUSY].map((one) => parkedRow(one, suggested)))))
  },
}
