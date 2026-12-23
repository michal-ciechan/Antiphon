import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import type { ChannelOutboundProfileDto, ChatChannelDto } from '../../api/channels'
import { storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { AGENTS } from '../agents/agentsSeed'
import { ChannelsPage } from './ChannelsPage'

/** Chat channels (`/channels`): which agent answers each Telegram or Slack chat, and which chats get alerts and digests. */
const meta: Meta<typeof ChannelsPage> = {
  title: 'Pages/Channels',
  component: ChannelsPage,
  parameters: { layout: 'fullscreen' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof ChannelsPage>

/** "2h ago" stays true whenever the story is opened. */
const ago = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString()

const PDF: ChannelOutboundProfileDto = {
  name: 'pdf-reports', projectId: 'project-1', agentId: 'pdf', agentName: 'PDF converter', promptRevision: 'r14',
  trigger: 'MarkdownSources', timeoutSeconds: 120, maxPending: 8,
  authorization: 'One metered worker invocation per matching agent reply',
}

const channel = (id: string, title: string | null, extra: Partial<ChatChannelDto>): ChatChannelDto => ({
  id, provider: 'telegram', externalId: `-100${id}`, kind: 'Group', title, agentId: null, agentName: null, enabled: true,
  lastMessageAt: ago(2),
  lastMessagePreview: 'Is the payout fix in production yet?', lastAuthor: 'Dana Ruiz', lastReplyAt: null, lastReplyPreview: null,
  messageCount: 184,
  createdAt: '2026-09-01T00:00:00Z', alertMinSeverity: null, digestEnabled: false, digestLastSentAt: null, outboundAgentProfile: null,
  outboundProfile: null, ...extra,
})

const [LEAD, , , , NIGHTLY] = AGENTS
const CHANNELS: ChatChannelDto[] = [
  channel('2201', 'payments-core', {
    agentId: LEAD.id, agentName: LEAD.name, lastReplyAt: ago(2), lastReplyPreview: 'Yes, since 13:05.', digestEnabled: true,
    digestLastSentAt: '2026-12-21T08:00:00Z',
    outboundAgentProfile: PDF.name, outboundProfile: PDF,
  }),
  channel('2202', 'platform-alerts', {
    provider: 'slack', kind: 'Broadcast', agentId: NIGHTLY.id, agentName: NIGHTLY.name, alertMinSeverity: 'Error', lastAuthor: null,
    lastMessageAt: null, lastMessagePreview: null, messageCount: 0,
  }),
  channel('2203', null, {
    kind: 'Direct', lastAuthor: 'Kenji Sato', messageCount: 2, lastMessageAt: ago(7),
    lastMessagePreview: 'Hi, who do I ask about the November export? The totals in the file and on the page do not match for two accounts.',
  }),
  channel('2204', 'release-party-2025', { enabled: false, lastMessageAt: ago(24 * 346), lastMessagePreview: 'Thanks all!',
    lastAuthor: 'Hugo Martin', messageCount: 57 }),
]

const channels = (answer: StubRoutes[string]) => () => stubApi({ 'GET /api/channels': answer, 'GET /api/channels/outbound-profiles': [PDF],
  'GET /api/agents': AGENTS })

/** Four chats: one answered by an agent, one for alerts, one nobody answers, and one turned off. */
export const Channels: Story = { beforeEach: channels(CHANNELS) }

/** No chat has written yet. */
export const Empty: Story = { beforeEach: channels([]) }

/** The list could not be read. The page says the same as when there are no channels. */
export const LoadFailed: Story = { beforeEach: channels(status(500)) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: channels(CHANNELS) }
