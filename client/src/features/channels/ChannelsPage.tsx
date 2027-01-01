import {
  Alert,
  Badge,
  Button,
  Group,
  Paper,
  Select,
  Stack,
  Switch,
  Table,
  Text,
  Title,
  Tooltip,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbBrandTelegram, TbBrandWhatsapp, TbBrandDiscord, TbMessageCircle } from 'react-icons/tb'
import { useChannels, useOutboundProfiles, useUpdateChannel, type AlertSeverity, type ChatChannelDto } from '../../api/channels'
import { useAgentList } from '../../api/agents'
import { getApiErrorMessage } from '../../api/client'
import { PhoneTable } from '../../shared/PhoneTable'

const PROVIDER_META: Record<string, { icon: typeof TbMessageCircle; color: string; label: string }> = {
  telegram: { icon: TbBrandTelegram, color: 'blue', label: 'Telegram' },
  whatsapp: { icon: TbBrandWhatsapp, color: 'green', label: 'WhatsApp' },
  discord: { icon: TbBrandDiscord, color: 'violet', label: 'Discord' },
}

function ProviderBadge({ provider }: { provider: string }) {
  const meta = PROVIDER_META[provider] ?? { icon: TbMessageCircle, color: 'gray', label: provider }
  return (
    <Badge leftSection={<meta.icon size={13} />} color={meta.color} variant="light">
      {meta.label}
    </Badge>
  )
}

function relativeTime(iso: string | null): string {
  if (!iso) return '—'
  const deltaMs = Date.now() - new Date(iso).getTime()
  const mins = Math.floor(deltaMs / 60_000)
  if (mins < 1) return 'just now'
  if (mins < 60) return `${mins}m ago`
  const hours = Math.floor(mins / 60)
  if (hours < 24) return `${hours}h ago`
  return `${Math.floor(hours / 24)}d ago`
}

function ChannelRow({ channel }: { channel: ChatChannelDto }) {
  const { data: agents } = useAgentList()
  const { data: outboundProfiles } = useOutboundProfiles()
  const update = useUpdateChannel()

  const agentOptions = (agents ?? []).map((a) => ({ value: a.id, label: a.name }))
  // CARD-2932: the list leaves out stopped task workers; a channel still bound to one keeps it as its shown choice.
  if (channel.agentId && !agentOptions.some((option) => option.value === channel.agentId))
    agentOptions.push({ value: channel.agentId, label: channel.agentName ?? channel.agentId })

  const onAgentChange = (agentId: string | null) => {
    update.mutate(
      { id: channel.id, request: agentId ? { agentId } : { unbindAgent: true } },
      {
        onError: (e) =>
          notifications.show({ color: 'red', message: getApiErrorMessage(e, 'Failed to update channel') }),
      },
    )
  }

  const onEnabledChange = (enabled: boolean) => {
    update.mutate(
      { id: channel.id, request: { enabled } },
      {
        onError: (e) =>
          notifications.show({ color: 'red', message: getApiErrorMessage(e, 'Failed to update channel') }),
      },
    )
  }

  const onAlertsChange = (value: string | null) => {
    update.mutate(
      {
        id: channel.id,
        request: value ? { alertMinSeverity: value as AlertSeverity } : { clearAlertMinSeverity: true },
      },
      {
        onError: (e) =>
          notifications.show({ color: 'red', message: getApiErrorMessage(e, 'Failed to update channel') }),
      },
    )
  }

  const onDigestChange = (digestEnabled: boolean) => {
    update.mutate(
      { id: channel.id, request: { digestEnabled } },
      { onError: (e) => notifications.show({ color: 'red', message: getApiErrorMessage(e, 'Failed to update channel') }) },
    )
  }

  const onOutboundChange = (name: string | null) => {
    update.mutate(
      { id: channel.id, request: name ? { outboundAgentProfile: name } : { clearOutboundAgentProfile: true } },
      { onError: (e) => notifications.show({ color: 'red', message: getApiErrorMessage(e, 'Failed to update outbound profile') }) },
    )
  }

  return (
    <Table.Tr>
      <Table.Td>
        <ProviderBadge provider={channel.provider} />
      </Table.Td>
      <Table.Td>
        <Stack gap={2}>
          <Text size="sm" fw={500}>
            {channel.title ?? channel.externalId}
          </Text>
          <Text size="xs" c="dimmed">
            {channel.kind}
            {channel.title ? ` · ${channel.externalId}` : ''}
          </Text>
        </Stack>
      </Table.Td>
      <Table.Td>
        <Stack gap={2} maw={340}>
          <Text size="sm" lineClamp={1}>
            {channel.lastMessagePreview ?? '—'}
          </Text>
          <Text size="xs" c="dimmed">
            {channel.lastAuthor ? `${channel.lastAuthor} · ` : ''}
            {relativeTime(channel.lastMessageAt)} · {channel.messageCount} msg
            {channel.messageCount === 1 ? '' : 's'}
            {channel.lastReplyAt ? ` · ↩ ${relativeTime(channel.lastReplyAt)}` : ''}
          </Text>
        </Stack>
      </Table.Td>
      <Table.Td>
        <Select
          placeholder="No agent"
          data={agentOptions}
          value={channel.agentId}
          onChange={onAgentChange}
          clearable
          searchable
          size="xs"
          w={200}
          disabled={update.isPending}
        />
      </Table.Td>
      <Table.Td>
        <Stack gap={2}>
          <Select
            aria-label={`Outbound profile for ${channel.title ?? channel.externalId}`}
            placeholder="Source files only"
            data={(outboundProfiles ?? []).map((profile) => ({ value: profile.name, label: profile.name }))}
            value={channel.outboundAgentProfile}
            onChange={onOutboundChange}
            clearable
            clearButtonProps={{ 'aria-hidden': false, 'aria-label': `Clear outbound profile for ${channel.title ?? channel.externalId}` }}
            searchable
            size="xs"
            w={190}
            disabled={update.isPending || !channel.enabled || !channel.agentId}
          />
          {channel.outboundProfile && (
            <Tooltip label={`Project ${channel.outboundProfile.projectId}; converter ${channel.outboundProfile.agentName} (${channel.outboundProfile.agentId}); prompt SHA-256 ${channel.outboundProfile.promptRevision}; ${channel.outboundProfile.trigger}; ${channel.outboundProfile.timeoutSeconds}s deadline; ${channel.outboundProfile.authorization}`} withArrow>
              <Text size="xs" c="dimmed" lineClamp={1}>
                {channel.outboundProfile.agentName} · {channel.outboundProfile.trigger} · {channel.outboundProfile.timeoutSeconds}s · metered
              </Text>
            </Tooltip>
          )}
        </Stack>
      </Table.Td>
      <Table.Td>
        <Tooltip label={channel.enabled ? 'Routing on' : 'Routing paused'} withArrow>
          <Switch
            checked={channel.enabled}
            onChange={(e) => onEnabledChange(e.currentTarget.checked)}
            disabled={update.isPending}
            size="sm"
          />
        </Tooltip>
      </Table.Td>
      <Table.Td>
        <Tooltip
          label="Deliver operational alerts (grouped, max 1 message per 5 min) at or above this severity"
          withArrow
        >
          <Select
            placeholder="Alerts off"
            data={[
              { value: 'Warning', label: 'Warning+' },
              { value: 'Error', label: 'Error+' },
              { value: 'Critical', label: 'Critical' },
            ]}
            value={channel.alertMinSeverity}
            onChange={onAlertsChange}
            clearable
            size="xs"
            w={130}
            disabled={update.isPending}
          />
        </Tooltip>
      </Table.Td>
      <Table.Td>
        <Tooltip label={channel.digestEnabled ? 'Away digest enabled' : 'Away digest off'} withArrow>
          <Switch
            checked={channel.digestEnabled}
            onChange={(e) => onDigestChange(e.currentTarget.checked)}
            disabled={update.isPending}
            size="sm"
          />
        </Tooltip>
      </Table.Td>
    </Table.Tr>
  )
}

export function ChannelsPage() {
  const { data: channels, isLoading, error, refetch, isFetching } = useChannels()
  const sayFailure = !!error

  return (
    <Stack gap="md">
      <Group justify="space-between">
        <Title order={2}>Channels</Title>
      </Group>
      <Text c="dimmed" size="sm">
        External conversations discovered from connected providers. Bind a channel to an agent to route
        its messages into that agent's session — the agent's answers flow back down the channel.
      </Text>

      {sayFailure && (
        <Alert color="red" variant="light" title="Could not load the channels">
          <Group justify="space-between" gap="xs">
            <Text size="sm">
              {getApiErrorMessage(error, 'The server did not answer.')}
              {channels ? ' This is the list from before.' : ''}
            </Text>
            <Button size="compact-sm" variant="default" loading={isFetching} onClick={() => void refetch()}>Try again</Button>
          </Group>
        </Alert>
      )}

      {!(sayFailure && !channels) && (
        <Paper withBorder radius="md" p={0}>
          <PhoneTable phone={{ rows: ['fit', 'grow', { as: 'line', order: 1 }, { as: 'half', order: 2 }, { as: 'half', order: 3 }, 'fit',
            { as: 'half', order: 4 }, { as: 'half', order: 5, label: 'Digest' }] }} striped highlightOnHover verticalSpacing="sm">
            <Table.Thead>
              <Table.Tr>
                <Table.Th w={130}>Provider</Table.Th>
                <Table.Th>Conversation</Table.Th>
                <Table.Th>Last message</Table.Th>
                <Table.Th w={220}>Agent</Table.Th>
                <Table.Th w={220}>Outbound profile</Table.Th>
                <Table.Th w={90}>Enabled</Table.Th>
                <Table.Th w={140}>Alerts</Table.Th>
                <Table.Th w={100}>Digest</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {(channels ?? []).map((c) => (
                <ChannelRow key={c.id} channel={c} />
              ))}
              {!isLoading && (channels ?? []).length === 0 && (
                <Table.Tr>
                  <Table.Td colSpan={8}>
                    <Text c="dimmed" ta="center" py="lg" size="sm">
                      No channels yet — they appear automatically when a connected provider (e.g. the
                      Telegram bot) receives its first message.
                    </Text>
                  </Table.Td>
                </Table.Tr>
              )}
            </Table.Tbody>
          </PhoneTable>
        </Paper>
      )}
    </Stack>
  )
}
