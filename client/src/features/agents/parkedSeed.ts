import type { AttentionItemDto } from '../../api/attention'
import type { QueuedMessageDto } from '../../api/sessions'
import { AGENTS, ago, session } from './agentsSeed'

/**
 * Three messages that the server parked. `parkedText` is what the server would send with the suggestion `parked-message`.
 * All three carry three attempts, as in the app: several ways to park a message fill the count up.
 */
interface ParkedCase {
  message: QueuedMessageDto
  agent: string
  /** The server refuses "Send now" at this moment. */
  refused: boolean
}
const parked = (n: number, agent: string, origin: string, refused: boolean, body: string, parkedText: string): ParkedCase => ({
  agent, refused,
  message: {
    id: `parked-${n}`, sequence: n, body, status: 'Pending', createdAt: ago(20 * n), deliveryAttempts: 3, origin, parked: true, parkedText,
  },
})

export const NOT_CONFIRMED = parked(1, 'payments-lead', 'Ui', false, 'Use the staging ledger, not the local one.',
  'Typed 3 times, but nothing shows that the agent got it. It will not be sent again by itself. Send it now, or delete it.')
export const NO_INPUT_BOX = parked(2, 'release-notes', 'Delegation', true, 'The tests are green. Open the pull request.',
  'Held back: no input box in the terminal. Send it when the box is back, or delete it if it already arrived.')
export const GROK_BUSY = parked(3, 'grok-review', 'Ui', true, 'Check the refund path as well.',
  'Typed, but nothing shows that Grok got it. Grok is busy: wait, then send it, or delete it if it arrived.')

/** The row the server writes for it today, or with the suggestion: the same sentence, and "Send now" only while it works. */
export const parkedRow = ({ message, agent, refused }: ParkedCase, suggested: boolean): AttentionItemDto => ({
  kind: 'ParkedMessage', severity: 'Error', title: `Parked message to ${agent}`,
  headline: suggested && message.parkedText ? message.parkedText
    : `${message.origin} message parked after ${message.deliveryAttempts} delivery attempt(s) \u2014 nothing will retry it.`,
  evidence: message.body, sinceUtc: message.createdAt, taskId: null, sessionId: session(1).id, agentId: AGENTS[0].id, messageId: message.id,
  subtreeCostUsd: null, actions: [suggested && refused ? 'OpenAgent' : 'SendNow', 'CancelMessage'],
})
