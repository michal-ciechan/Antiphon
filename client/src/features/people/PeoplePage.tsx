import { Alert, Anchor, Badge, Button, Group, Image, Loader, Select, Stack, Table, Text, TextInput, Title } from '@mantine/core'
import { useState } from 'react'
import { Link } from 'react-router'
import {
  useAvatarConfig,
  useAvatarDecision,
  useAvatarUploads,
  useIconReservation,
  usePeople,
  type AvatarConfigDto,
} from '../../api/people'
import { useMe } from '../../api/teamHome'
import { avatarIconUrl } from '../../shared/people/avatars'
import { UserAvatar } from '../../shared/people/UserAvatar'
import { PhoneTable } from '../../shared/PhoneTable'
import { usePhoneSuggestion } from '../../shared/usePhone'

/** How an avatar was set, as people read it. */
const SOURCES: Record<string, string> = {
  auto: 'assigned',
  chosen: 'chosen',
  admin: 'set by an operator',
  alias: 'alias',
  upload: 'picture',
}

/**
 * GitHub #290: `/people`: everyone known with their avatar. Operators also approve or reject uploaded pictures, reserve icons (kept out of
 * the random pick and the picker, for service accounts say) and reset a person's avatar.
 */
export function PeoplePage() {
  const phone = usePhoneSuggestion('phone-wide')
  const me = useMe()
  const isOperator = me.data?.isOperator ?? false
  const people = usePeople()
  const config = useAvatarConfig()
  const decision = useAvatarDecision()
  return (
    <Stack gap="lg" p="md" maw={1100} data-testid="people-page">
      <Title order={2}>People</Title>
      {decision.isError && (
        <Alert color="red">{decision.error instanceof Error ? decision.error.message : 'Could not change the avatar'}</Alert>
      )}
      {isOperator && <PendingUploads />}
      {isOperator && config.data && <ReservedIcons config={config.data} />}
      <Stack gap="xs">
        <Title order={4}>Everyone ({people.data?.length ?? 0})</Title>
        {people.isLoading ? (
          <Loader size="sm" />
        ) : people.isError ? (
          <Text size="sm" c="dimmed">
            The people list is not available.
          </Text>
        ) : (
          <Table data-testid="people-table">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Person</Table.Th>
                <Table.Th>Avatar</Table.Th>
                {isOperator && <Table.Th />}
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {(people.data ?? []).map((p) => (
                <Table.Tr key={p.login} data-login={p.login}>
                  <Table.Td>
                    <Group gap={phone ? '2px 10px' : 'xs'} wrap={phone ? 'wrap' : 'nowrap'}>
                      <UserAvatar login={p.login} displayName={p.displayName} withName />
                      {p.isOperator && <Badge variant="light" size="xs">operator</Badge>}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    <Text size="xs" c="dimmed">
                      {SOURCES[p.avatar?.source ?? ''] ?? 'not set yet'}
                    </Text>
                  </Table.Td>
                  {isOperator && (
                    <Table.Td>
                      <PersonActions login={p.login} decision={decision} />
                    </Table.Td>
                  )}
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
      </Stack>
    </Stack>
  )
}

function PendingUploads() {
  const uploads = useAvatarUploads()
  const decision = useAvatarDecision()
  const list = uploads.data ?? []
  return (
    <Stack gap="xs" data-testid="people-pending-uploads">
      <Title order={4}>Pictures waiting for approval ({list.length})</Title>
      {list.length === 0 ? (
        <Text size="sm" c="dimmed">
          {uploads.isError ? 'Uploads are not available.' : 'No picture waits for approval.'}
        </Text>
      ) : (
        <PhoneTable phone={{ rows: ['fit', 'grow', { as: 'line', order: 1 }, 'fit'] }}>
          <Table.Tbody>
            {list.map((u) => (
              <Table.Tr key={u.login} data-login={u.login}>
                <Table.Td w={64}>
                  <UploadedPicture login={u.login} url={u.url} />
                </Table.Td>
                <Table.Td>
                  <UserAvatar login={u.login} withName />
                </Table.Td>
                <Table.Td>
                  <Text size="xs" c="dimmed">
                    {`${Math.ceil(u.size / 1024)} KB, ${new Date(u.uploadedAt).toLocaleString()}`}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <UploadActions login={u.login} decision={decision} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </PhoneTable>
      )}
    </Stack>
  )
}

type Decision = ReturnType<typeof useAvatarDecision>

function PersonActions({ login, decision }: { login: string; decision: Decision }) {
  return (
    <Group gap="xs" justify="flex-end" wrap="nowrap">
      <Anchor component={Link} to={`/people/${encodeURIComponent(login)}`} size="xs">
        Edit
      </Anchor>
      <Button size="compact-xs" variant="subtle" color="red" aria-label={`Reset the avatar of ${login}`}
        loading={decision.isPending && decision.variables?.login === login} onClick={() => decision.mutate({ login, action: 'reset' })}>
        Reset
      </Button>
    </Group>
  )
}

function UploadedPicture({ login, url }: { login: string; url: string }) {
  return <Image src={url} alt={`Picture uploaded for @${login}`} w={40} h={40} radius="xl" />
}

function UploadActions({ login, decision }: { login: string; decision: Decision }) {
  return (
    <Group gap="xs" justify="flex-end" wrap="nowrap">
      <Button size="compact-xs" aria-label={`Approve the picture of ${login}`} loading={decision.isPending}
        onClick={() => decision.mutate({ login, action: 'approve' })}>
        Approve
      </Button>
      <Button size="compact-xs" variant="default" color="red" aria-label={`Reject the picture of ${login}`} loading={decision.isPending}
        onClick={() => decision.mutate({ login, action: 'reject' })}>
        Reject
      </Button>
    </Group>
  )
}

function ReservedIcons({ config }: { config: AvatarConfigDto }) {
  const reservation = useIconReservation()
  const [key, setKey] = useState<string | null>(null)
  const [note, setNote] = useState('')
  const reserved = new Set(config.reserved.map((r) => r.key))
  const names = new Map(config.icons.map((i) => [i.key, i.name]))
  const options = config.icons.filter((i) => !reserved.has(i.key)).map((i) => ({ value: i.key, label: `${i.name} (${i.key})` }))
  return (
    <Stack gap="xs" data-testid="people-reserved-icons">
      <Title order={4}>Reserved icons ({config.reserved.length})</Title>
      <Text size="sm" c="dimmed">
        Reserved icons are never assigned at random and only operators can give them ({config.serviceAccountIcon} stays for service accounts).
      </Text>
      {config.reserved.length > 0 && (
        <Table>
          <Table.Tbody>
            {config.reserved.map((r) => (
              <Table.Tr key={r.key} data-icon={r.key}>
                <Table.Td w={48}>
                  <img src={avatarIconUrl(r.key)} alt="" width={28} height={28} />
                </Table.Td>
                <Table.Td>
                  <Text size="sm">{names.get(r.key) ?? r.key}</Text>
                </Table.Td>
                <Table.Td>
                  <Text size="xs" c="dimmed">
                    {r.note ?? ''}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Button size="compact-xs" variant="subtle" aria-label={`Release the icon ${r.key}`} loading={reservation.isPending}
                    onClick={() => reservation.mutate({ key: r.key, reserve: false })}>
                    Release
                  </Button>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      <Group align="flex-end" gap="xs">
        <Select label="Icon" placeholder="Search icons" searchable limit={60} data={options} value={key} onChange={setKey}
          nothingFoundMessage="No icon matches" w={260} data-testid="people-reserve-icon"
          leftSection={key ? <img src={avatarIconUrl(key)} alt="" width={18} height={18} /> : undefined} />
        <TextInput label="Note" placeholder="For the release bot" value={note} maxLength={200} onChange={(e) => setNote(e.currentTarget.value)}
          w={260} />
        <Button disabled={!key} loading={reservation.isPending} data-testid="people-reserve"
          onClick={() =>
            key &&
            reservation.mutate(
              { key, note: note.trim() || null, reserve: true },
              {
                onSuccess: () => {
                  setKey(null)
                  setNote('')
                },
              },
            )
          }>
          Reserve
        </Button>
      </Group>
      {reservation.isError && (
        <Alert color="red">{reservation.error instanceof Error ? reservation.error.message : 'Could not change the reservation'}</Alert>
      )}
    </Stack>
  )
}
