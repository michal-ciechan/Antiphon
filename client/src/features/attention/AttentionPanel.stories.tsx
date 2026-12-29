import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import { screen, userEvent, within } from 'storybook/test'
import { NEVER, status } from '../../stories/support/stubApi'
import { parseSuggestions } from '../../shared/suggestions'
import { inApp, storyApi } from '../agents/agentsSeed'
import { GROK_BUSY, NOT_CONFIRMED, NO_INPUT_BOX, parkedRow } from '../agents/parkedSeed'
import { AttentionPanel } from './AttentionPanel'
import {
  BLOCKED_ROW, LEAKED_ROW, MASTER_CI_ROW, REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW, attentionOf, attentionRoutes,
} from './attentionSeed'
import { REFUSED_PUSH_BADGES } from './attentionVisuals'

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

/** Goes with `parameters: LIGHT`, which switches Storybook's own theme. */
const Light = ({ children }: { children: ReactNode }) => <Box bg="var(--mantine-color-body)" mih="100vh">{children}</Box>
const LIGHT = { colorScheme: 'light' }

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
  parameters: LIGHT,
  globals: { viewport: { value: 'iphone12' } },
}

export const RedTestsDesktopLight: Story = {
  beforeEach: redTests,
  render: () => <Light><AttentionPanel /></Light>,
  parameters: LIGHT,
}

/** Three parked messages. "Send now" stands only where the server accepts it. */
export const ParkedMessages: Story = {
  beforeEach: () => storyApi(attentionRoutes(attentionOf([NOT_CONFIRMED, NO_INPUT_BOX, GROK_BUSY].map(parkedRow)))),
}

/**
 * CARD-2879. Today a refused push shows nowhere in this list, so Before has no such line. After adds one for a finished card
 * and one for a reopened card.
 */
const refusedPushes: Story['beforeEach'] = ({ globals }) => {
  const on = parseSuggestions(globals.suggest)
  const shown = on === 'all' || Object.keys(REFUSED_PUSH_BADGES).some((id) => on.has(id))
  return storyApi(attentionRoutes(attentionOf([BLOCKED_ROW, ...(shown ? [REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW] : []), LEAKED_ROW])))
}

export const RefusedPushOnPhone: Story = { ...RedTestsOnPhone, beforeEach: refusedPushes }
export const RefusedPushDesktop: Story = { ...RedTestsDesktop, beforeEach: refusedPushes }
export const RefusedPushOnPhoneLight: Story = { ...RedTestsOnPhoneLight, beforeEach: refusedPushes }
export const RefusedPushDesktopLight: Story = { ...RedTestsDesktopLight, beforeEach: refusedPushes }
