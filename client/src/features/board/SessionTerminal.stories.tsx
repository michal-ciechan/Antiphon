import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { fireEvent, within } from 'storybook/test'
import { inApp, storyApi } from '../agents/agentsSeed'
import { SessionTerminal } from './SessionTerminal'
import { RUNNING, cardRoutes } from './cardSeed'
import { NOT_SENT, UNKNOWN } from './deliveryErrorSeed'

/** The live terminal of a session: what the agent's screen shows, and keys for it. */
const meta: Meta<typeof SessionTerminal> = {
  title: 'Board/SessionTerminal',
  component: SessionTerminal,
  args: { session: RUNNING.sessions[0] },
  decorators: [(Story) => <Box p="xs"><Story /></Box>, inApp],
  beforeEach: () => storyApi(cardRoutes(RUNNING)),
  // Today a key that fails is an unhandled rejection; Storybook would show it in place of the terminal.
  parameters: { test: { dangerouslyIgnoreUnhandledErrors: true } },
}
export default meta

type Story = StoryObj<typeof SessionTerminal>

export const Running: Story = {}

const pressesAKey: Story['play'] = async ({ canvasElement }) => {
  // A plain event: the frames of a suggestion page would take the focus from each other.
  await fireEvent.keyDown(await within(canvasElement).findByLabelText('Terminal input'), { key: 'Enter', code: 'Enter', keyCode: 13 })
}
const keyAnswers = (answer: unknown): Story['beforeEach'] => () => storyApi({ ...cardRoutes(RUNNING), 'POST /api/sessions/:id/input': answer })

/** The runner did not answer a key, so nobody knows whether it arrived (409). */
export const KeyUnknown: Story = { beforeEach: keyAnswers(UNKNOWN.input), play: pressesAKey }

/** The runner could not be reached, so the key was not sent (503). */
export const KeyNotSent: Story = { beforeEach: keyAnswers(NOT_SENT.input), play: pressesAKey }
