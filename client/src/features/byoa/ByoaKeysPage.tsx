import {
  Alert,
  Badge,
  Box,
  Button,
  Code,
  CopyButton,
  Group,
  Modal,
  MultiSelect,
  NumberInput,
  Paper,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
} from '@mantine/core'
import { useState } from 'react'
import { TbCheck, TbCopy, TbHistory, TbPlus, TbShieldCheck, TbTrash } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { BYOA_KEY_ENV, BYOA_KEY_HEADER, type ByoaKeyCreatedDto, type ByoaKeyDto } from '../../api/byoa'
import { useByoaPageContext } from './byoaContext'
import { ByoaIcon } from './ByoaIcon'
import { useByoaKeyRequests, useByoaKeys, useByoaScopes, useCreateByoaKey, useRevokeByoaKey } from './useByoa'
import { useSuggestion } from '../../shared/suggestions'
import { RevokeKeyModal } from '../credentials/RevokeKeyModal'
import { GuideLink } from '../guides/GuideLink'

const LIFETIMES = [
  { value: 'default', label: 'Instance default (30 days unless changed)' },
  { value: '480', label: '8 hours' },
  { value: '10080', label: '7 days' },
  { value: '43200', label: '30 days' },
  { value: '129600', label: '90 days' },
]

function when(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString() : 'never'
}

function scopeColor(scope: string): string {
  if (scope.endsWith('.approve')) return 'warning'
  if (scope.endsWith('.read')) return 'gray'
  return 'active'
}

/**
 * GitHub #113: BYOA keys (user menu → BYOA keys, `/byoa/keys`). Each key acts as you, limited to its scopes, with an
 * optional expiry and a per-minute limit. It is shown once when made; only its hash is kept. The list shows when each
 * key was last used and how many requests it made; History shows each request, and Revoke stops the key at once.
 */
export function ByoaKeysPage() {
  const keys = useByoaKeys()
  const scopes = useByoaScopes()
  const create = useCreateByoaKey()
  const revoke = useRevokeByoaKey()
  const [name, setName] = useState('')
  const [chosen, setChosen] = useState<string[]>(['reviews.read'])
  const [lifetime, setLifetime] = useState<string>('default')
  const [rate, setRate] = useState<number | string>('')
  const [created, setCreated] = useState<ByoaKeyCreatedDto | null>(null)
  const [historyFor, setHistoryFor] = useState<ByoaKeyDto | null>(null)
  const askFirst = useSuggestion('revoke')
  const [revoking, setRevoking] = useState<ByoaKeyDto | null>(null)

  useByoaPageContext({
    area: 'other',
    title: 'BYOA keys',
    route: '/byoa/keys',
    visible: { keys: keys.data?.length ?? null, active: keys.data?.filter((k) => k.status === 'active').length ?? null },
    // Names, prefixes and scopes only: never a key.
    items: (keys.data ?? []).slice(0, 50).map((k) => ({
      kind: 'byoa-key',
      id: k.id,
      label: k.name,
      fields: { prefix: k.prefix, scopes: k.scopes, status: k.status, lastUsedAt: k.lastUsedAt, requests: k.requestCount, expiresAt: k.expiresAt },
    })),
    apiRoutes: [{ method: 'GET', path: '/api/byoa/me', description: 'which key the agent holds and its scopes' }],
    omitted: ['Key values are never part of the context; the key list routes are not open to keys.'],
  })

  const submit = () => {
    create.mutate(
      {
        name,
        scopes: chosen,
        expiresInMinutes: lifetime === 'default' || lifetime === 'never' ? null : Number(lifetime),
        neverExpires: lifetime === 'never',
        rateLimitPerMinute: typeof rate === 'number' ? rate : null,
      },
      {
        onSuccess: (result) => {
          setCreated(result)
          setName('')
        },
      },
    )
  }

  const scopeOptions = (scopes.data ?? []).map((s) => ({ value: s.name, label: s.name }))

  return (
    <Stack gap="sm" p="md" maw={1280}>
      <Group justify="space-between" align="flex-end">
        <Box>
          <Group gap={10}>
            <ByoaIcon size={22} />
            <Text fw={700} size="lg">
              BYOA keys
            </Text>
            <GuideLink id="agents-and-runners" title="Agents and runners" />
          </Group>
          <Text size="xs" c="dimmed" maw={760}>
            A BYOA (bring your own agent) key lets an agent on your machine act as you. It can never do more than you can, it is limited to its scopes,
            and every request it makes is recorded against it. The agent sends it as <Code fz={10}>{BYOA_KEY_HEADER}</Code>, read from{' '}
            <Code fz={10}>{BYOA_KEY_ENV}</Code>.
          </Text>
        </Box>
      </Group>

      {created && (
        <Alert color="warning" variant="light" title={`Your new key “${created.key.name}”: copy it now`} withCloseButton onClose={() => setCreated(null)} data-testid="byoa-key-created">
          <Stack gap={6}>
            <Text size="xs">This is the only time it is shown. Only its hash is kept. Set it where your agent runs and never commit it:</Text>
            <Group gap="xs" wrap="nowrap">
              <Code block fz={12} style={{ flex: 1, wordBreak: 'break-all' }}>
                {`export ${created.environmentVariable}='${created.secret}'`}
              </Code>
              <CopyButton value={created.secret}>
                {({ copied, copy }) => (
                  <Button size="xs" onClick={copy} leftSection={copied ? <TbCheck size={14} /> : <TbCopy size={14} />}>
                    {copied ? 'Copied' : 'Copy key'}
                  </Button>
                )}
              </CopyButton>
            </Group>
          </Stack>
        </Alert>
      )}

      <Paper withBorder radius="md">
        <Table.ScrollContainer minWidth={980} type="native">
          <Table verticalSpacing="sm" fz="sm" data-testid="byoa-keys-table">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Name</Table.Th>
                <Table.Th>May</Table.Th>
                <Table.Th>Created</Table.Th>
                <Table.Th>Last used</Table.Th>
                <Table.Th>Expires</Table.Th>
                <Table.Th>Limit</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {keys.isLoading && (
                <Table.Tr>
                  <Table.Td colSpan={7}>
                    <Text size="sm" c="dimmed">Loading keys…</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {keys.error && (
                <Table.Tr>
                  <Table.Td colSpan={7}>
                    <Text size="sm" c="danger">{getApiErrorMessage(keys.error, 'Could not load your keys.')}</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {keys.data?.length === 0 && (
                <Table.Tr>
                  <Table.Td colSpan={7}>
                    <Text size="sm" c="dimmed">No keys yet. Make one below.</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {keys.data?.map((k) => (
                <Table.Tr key={k.id} data-testid={`byoa-key-${k.prefix}`} style={{ opacity: k.status === 'active' ? 1 : 0.55 }}>
                  <Table.Td>
                    <Text size="sm" fw={600}>
                      {k.name}
                    </Text>
                    <Text size="xs" c="dimmed" ff="monospace">
                      byoa_{k.prefix}… · {k.requestCount} requests{k.oneOff ? ' · one-off' : ''}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    <Group gap={4} maw={340}>
                      {k.scopes.map((s) => (
                        <Badge key={s} size="sm" radius="sm" tt="none" variant="light" color={scopeColor(s)} style={{ fontFamily: 'var(--mantine-font-family-monospace)' }}>
                          {s}
                        </Badge>
                      ))}
                    </Group>
                  </Table.Td>
                  <Table.Td>{when(k.createdAt)}</Table.Td>
                  <Table.Td>
                    <Text size="sm" c={k.lastUsedAt ? undefined : 'dimmed'}>
                      {when(k.lastUsedAt)}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    {k.status === 'revoked' ? (
                      <Badge color="danger" variant="light" size="sm">revoked</Badge>
                    ) : k.status === 'expired' ? (
                      <Badge color="gray" variant="light" size="sm">expired</Badge>
                    ) : (
                      when(k.expiresAt)
                    )}
                  </Table.Td>
                  <Table.Td>{k.rateLimitPerMinute}/min</Table.Td>
                  <Table.Td>
                    <Group gap={4} wrap="nowrap" justify="flex-end">
                      <Button size="xs" variant="subtle" color="gray" leftSection={<TbHistory size={14} />} onClick={() => setHistoryFor(k)}>
                        History
                      </Button>
                      {k.status === 'active' && (
                        <Button
                          size="xs"
                          variant="subtle"
                          color="danger"
                          leftSection={<TbTrash size={14} />}
                          loading={revoke.isPending && revoke.variables === k.id}
                          onClick={() => { if (askFirst) { revoke.reset(); setRevoking(k) } else revoke.mutate(k.id) }}
                          data-testid={`byoa-revoke-${k.prefix}`}
                        >
                          Revoke
                        </Button>
                      )}
                    </Group>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Paper>

      <Box style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(320px, 1fr))', gap: 12, alignItems: 'start' }}>
        <Paper withBorder radius="md" p="md">
          <Text fw={600} size="sm" mb="xs">
            New key
          </Text>
          <Stack gap="xs">
            <TextInput label="Name" placeholder="Which agent or machine is this for?" value={name} onChange={(e) => setName(e.currentTarget.value)} />
            <MultiSelect
              label="Scopes"
              data={scopeOptions}
              value={chosen}
              onChange={setChosen}
              searchable
              placeholder={scopes.isLoading ? 'Loading scopes…' : 'Pick scopes'}
              description="area.read reads; .dryrun starts dry runs; .write changes things; .run starts runs; .approve decides gates as you."
            />
            <Group grow align="flex-start">
              <Select label="Lifetime" data={LIFETIMES} value={lifetime} onChange={(v) => setLifetime(v ?? 'default')} allowDeselect={false} />
              <NumberInput label="Requests per minute" placeholder="Instance default" min={1} value={rate} onChange={setRate} />
            </Group>
            {chosen.some((s) => s.endsWith('.approve')) && (
              <Text size="xs" c="warning">
                Approve lets the agent decide gates as you. The guides tell it not to unless you ask or give it standing permission.
              </Text>
            )}
            {create.error && <Text size="xs" c="danger">{getApiErrorMessage(create.error, 'The key was not made.')}</Text>}
            <Group justify="flex-end">
              <Button leftSection={<TbPlus size={16} />} onClick={submit} loading={create.isPending} disabled={chosen.length === 0 || name.trim().length === 0} data-testid="byoa-create-key">
                Make key
              </Button>
            </Group>
          </Stack>
        </Paper>
        <Paper withBorder radius="md" p="md">
          <Text fw={600} size="sm" mb="xs">
            What a key can never do
          </Text>
          <Stack gap={6}>
            {['Make, widen or revoke keys', 'Change sign-in or identity settings', 'Read secrets or settings', 'Do anything you cannot do yourself'].map((t) => (
              <Group key={t} gap={8} wrap="nowrap">
                <TbShieldCheck size={16} color="var(--mantine-color-success-5)" />
                <Text size="sm">{t}</Text>
              </Group>
            ))}
          </Stack>
        </Paper>
      </Box>

      {askFirst && (
        <RevokeKeyModal
          name={revoking?.name ?? null}
          facts={revoking && <>
            Key <Code>byoa_{revoking.prefix}…</Code>, last used {when(revoking.lastUsedAt)}, {revoking.requestCount} requests so far.
            It may:{' '}
            {revoking.scopes.join(', ')}.
          </>}
          effect="An agent that uses it is refused at its next request."
          busy={revoke.isPending}
          error={revoke.error ? getApiErrorMessage(revoke.error, 'The key was not revoked.') : null}
          onRevoke={() => revoking && revoke.mutate(revoking.id, { onSuccess: () => setRevoking(null) })}
          onClose={() => { revoke.reset(); setRevoking(null) }}
        />
      )}

      <KeyHistoryModal keyRow={historyFor} onClose={() => setHistoryFor(null)} />
    </Stack>
  )
}

function KeyHistoryModal({ keyRow, onClose }: { keyRow: ByoaKeyDto | null; onClose: () => void }) {
  const history = useByoaKeyRequests(keyRow?.id ?? null)
  return (
    <Modal opened={!!keyRow} onClose={onClose} title={keyRow ? `Requests made with “${keyRow.name}”` : ''} size="xl">
      {history.isLoading && <Text size="sm" c="dimmed">Loading…</Text>}
      {history.error && <Text size="sm" c="danger">{getApiErrorMessage(history.error, 'Could not load the history.')}</Text>}
      {history.data?.length === 0 && <Text size="sm" c="dimmed">This key has not been used.</Text>}
      {!!history.data?.length && (
        <Table fz="xs" verticalSpacing={4}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>When</Table.Th>
              <Table.Th>Request</Table.Th>
              <Table.Th>Status</Table.Th>
              <Table.Th>Outcome</Table.Th>
              <Table.Th>Agent</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {history.data.map((r) => (
              <Table.Tr key={r.id}>
                <Table.Td>{when(r.at)}</Table.Td>
                <Table.Td ff="monospace">
                  {r.method} {r.path}
                </Table.Td>
                <Table.Td>{r.statusCode}</Table.Td>
                <Table.Td>{r.outcome}</Table.Td>
                <Table.Td c={r.agent ? undefined : 'dimmed'}>{r.agent ?? '—'}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Modal>
  )
}
