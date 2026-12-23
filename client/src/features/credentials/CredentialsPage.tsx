import { UserAvatar } from '../../shared/people/UserAvatar'
import {
  Alert,
  Badge,
  Box,
  Button,
  Code,
  CopyButton,
  Group,
  Modal,
  NumberInput,
  Paper,
  PasswordInput,
  Stack,
  Switch,
  Table,
  TagsInput,
  Text,
  TextInput,
  Tooltip,
} from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { TbCheck, TbCopy, TbHistory, TbKey, TbPlayerPlay, TbPlus, TbRefresh, TbTrash } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import {
  createCredential,
  credentialKeys,
  listCredentialEvents,
  listCredentials,
  revokeCredential,
  testCredential,
  updateCredential,
  type CreateStoredCredentialRequest,
  type StoredCredentialDto,
  type StoredCredentialTestDto,
} from '../../api/credentials'
import { useSuggestion } from '../../shared/suggestions'
import { GuideLink } from '../guides/GuideLink'
import { RevokeKeyModal } from './RevokeKeyModal'

function when(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString() : 'never'
}

function usd(value: number | null): string {
  return value === null ? '-' : `$${value.toFixed(2)}`
}

function statusBadge(c: StoredCredentialDto) {
  if (c.status === 'revoked') return <Badge color="danger" variant="light" size="sm">revoked</Badge>
  if (c.status === 'expired') return <Badge color="gray" variant="light" size="sm">expired</Badge>
  return <Badge color="success" variant="light" size="sm">active</Badge>
}

function scopeLine(c: StoredCredentialDto): string {
  const parts = [
    c.allowedRepos.length ? `repos ${c.allowedRepos.join(', ')}` : 'any repo',
    c.allowedProviders.length ? `providers ${c.allowedProviders.join(', ')}` : 'any provider',
  ]
  if (c.allowedBaseUrls.length) parts.push(`base URLs ${c.allowedBaseUrls.join(', ')}`)
  if (c.ownerRunsOnly) parts.push(`only runs ${c.owner} starts`)
  if (c.expiresAt) parts.push(`expires ${when(c.expiresAt)}`)
  return parts.join(' · ')
}

const EMPTY_FORM = {
  name: '',
  value: '',
  provider: '',
  ownerTeam: '',
  baseUrl: '',
  allowedRepos: [] as string[],
  allowedProviders: [] as string[],
  allowedBaseUrls: [] as string[],
  expiresOn: '',
  spendCapUsd: '' as number | string,
  spendCapDays: '' as number | string,
  ownerRunsOnly: false,
}

/**
 * GitHub #159: LLM credentials (user menu → LLM credentials, `/credentials`). People add their own (or their team's) LLM keys;
 * each is stored encrypted and is never shown again: only its fingerprint (last 4 characters, SHA-256 prefix). A run, eval
 * suite, repo policy or trigger selects one by its profile name (`cred:<id>`). Test makes one cheap call through the provider;
 * Rotate replaces the value; Revoke stops it at once. Administrators see every credential's metadata, never a value.
 */
export function CredentialsPage() {
  const queryClient = useQueryClient()
  const credentials = useQuery({ queryKey: credentialKeys.all, queryFn: listCredentials })
  const invalidate = () => void queryClient.invalidateQueries({ queryKey: credentialKeys.all })
  const create = useMutation({ mutationFn: (request: CreateStoredCredentialRequest) => createCredential(request), onSuccess: invalidate })
  const revoke = useMutation({ mutationFn: (id: string) => revokeCredential(id), onSuccess: invalidate })
  const rotate = useMutation({ mutationFn: ({ id, value }: { id: string; value: string }) => updateCredential(id, { value }), onSuccess: invalidate })
  const test = useMutation({ mutationFn: (id: string) => testCredential(id), onSettled: invalidate })
  const [form, setForm] = useState(EMPTY_FORM)
  const [rotating, setRotating] = useState<StoredCredentialDto | null>(null)
  const [newValue, setNewValue] = useState('')
  const [historyFor, setHistoryFor] = useState<StoredCredentialDto | null>(null)
  const [tested, setTested] = useState<{ name: string; result: StoredCredentialTestDto } | null>(null)

  const set = <K extends keyof typeof EMPTY_FORM>(key: K, value: (typeof EMPTY_FORM)[K]) => setForm((f) => ({ ...f, [key]: value }))

  const submit = () => {
    create.mutate(
      {
        name: form.name.trim(),
        value: form.value,
        provider: form.provider.trim() || null,
        ownerTeam: form.ownerTeam.trim() || null,
        baseUrl: form.baseUrl.trim() || null,
        allowedRepos: form.allowedRepos,
        allowedProviders: form.allowedProviders,
        allowedBaseUrls: form.allowedBaseUrls,
        expiresAt: form.expiresOn ? new Date(`${form.expiresOn}T23:59:59Z`).toISOString() : null,
        spendCapUsd: typeof form.spendCapUsd === 'number' ? form.spendCapUsd : null,
        spendCapDays: typeof form.spendCapDays === 'number' ? form.spendCapDays : null,
        ownerRunsOnly: form.ownerRunsOnly,
      },
      // The value leaves the form as soon as it is stored; it is never shown again.
      { onSuccess: () => setForm(EMPTY_FORM) },
    )
  }

  const runTest = (c: StoredCredentialDto) =>
    test.mutate(c.id, { onSuccess: (result) => setTested({ name: c.name, result }) })

  const askFirst = useSuggestion('revoke')
  const [revoking, setRevoking] = useState<StoredCredentialDto | null>(null)

  const submitRotation = () => {
    if (!rotating || !newValue) return
    rotate.mutate(
      { id: rotating.id, value: newValue },
      {
        onSuccess: () => {
          setRotating(null)
          setNewValue('')
        },
      },
    )
  }

  return (
    <Stack gap="sm" p="md" maw={1400}>
      <Box>
        <Group gap={10}>
          <TbKey size={22} />
          <Text fw={700} size="lg">
            LLM credentials
          </Text>
          <GuideLink id="agents-and-runners" title="Agents and runners" />
        </Group>
        <Text size="xs" c="dimmed" maw={820}>
          Your own LLM keys for review runs, A/B tests and eval suites. Each is stored encrypted and never shown again: only its fingerprint (last 4
          characters and a SHA-256 prefix). Select one with its profile name, for example as <Code fz={10}>credentialProfile</Code> when starting a run
          or an eval. Revoking stops new calls at once.
        </Text>
      </Box>

      {tested && (
        <Alert
          color={tested.result.ok ? 'success' : 'danger'}
          variant="light"
          withCloseButton
          onClose={() => setTested(null)}
          title={tested.result.ok ? `“${tested.name}” works` : `“${tested.name}” failed`}
          data-testid="credential-test-result"
        >
          <Text size="xs">
            {tested.result.message} Provider {tested.result.provider}
            {tested.result.model ? `, model ${tested.result.model}` : ''}, {tested.result.latencyMs} ms
            {tested.result.failureKind ? `, ${tested.result.failureKind}${tested.result.statusCode ? ` (${tested.result.statusCode})` : ''}` : ''}.{' '}
            {tested.result.remainingThisHour} test call(s) left this hour.
          </Text>
        </Alert>
      )}
      {(test.error || (revoke.error && !revoking) || rotate.error) && (
        <Alert color="danger" variant="light">
          {getApiErrorMessage(test.error ?? revoke.error ?? rotate.error, 'The request failed.')}
        </Alert>
      )}

      <Paper withBorder radius="md">
        <Table.ScrollContainer minWidth={1100} type="native">
          <Table verticalSpacing="sm" fz="sm" data-testid="credentials-table">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Name</Table.Th>
                <Table.Th>Owner</Table.Th>
                <Table.Th>Fingerprint</Table.Th>
                <Table.Th>Created</Table.Th>
                <Table.Th>Last used</Table.Th>
                <Table.Th>Last rotated</Table.Th>
                <Table.Th>Spent</Table.Th>
                <Table.Th>Status</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {credentials.isLoading && (
                <Table.Tr>
                  <Table.Td colSpan={9}>
                    <Text size="sm" c="dimmed">Loading credentials…</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {credentials.error && (
                <Table.Tr>
                  <Table.Td colSpan={9}>
                    <Text size="sm" c="danger">{getApiErrorMessage(credentials.error, 'Could not load the credentials.')}</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {credentials.data?.length === 0 && (
                <Table.Tr>
                  <Table.Td colSpan={9}>
                    <Text size="sm" c="dimmed">No credentials yet. Add one below.</Text>
                  </Table.Td>
                </Table.Tr>
              )}
              {credentials.data?.map((c) => (
                <Table.Tr key={c.id} data-testid={`credential-${c.id}`} style={{ opacity: c.status === 'active' ? 1 : 0.55 }}>
                  <Table.Td>
                    <Text size="sm" fw={600}>
                      {c.name}
                    </Text>
                    <Group gap={4} wrap="nowrap">
                      <Text size="xs" c="dimmed" ff="monospace">
                        {c.profile}
                      </Text>
                      <CopyButton value={c.profile}>
                        {({ copied, copy }) => (
                          <Tooltip label={copied ? 'Copied' : 'Copy the profile name'}>
                            <Button size="compact-xs" variant="subtle" color="gray" onClick={copy} aria-label={`Copy profile of ${c.name}`}>
                              {copied ? <TbCheck size={12} /> : <TbCopy size={12} />}
                            </Button>
                          </Tooltip>
                        )}
                      </CopyButton>
                    </Group>
                    <Text size="xs" c="dimmed">
                      {c.provider} · {scopeLine(c)}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    {c.ownerKind === 'team' ? `team ${c.owner}` : c.owner}
                  </Table.Td>
                  <Table.Td ff="monospace" fz="xs">
                    {c.fingerprint}
                  </Table.Td>
                  <Table.Td>{when(c.createdAt)}</Table.Td>
                  <Table.Td>{when(c.lastUsedAt)}</Table.Td>
                  <Table.Td>{when(c.lastRotatedAt)}</Table.Td>
                  <Table.Td>
                    {usd(c.spentUsd)}
                    {c.spendCapUsd !== null && (
                      <Text size="xs" c="dimmed">
                        cap {usd(c.spendCapUsd)}
                        {c.spendCapDays ? ` / ${c.spendCapDays} d` : ''}
                      </Text>
                    )}
                  </Table.Td>
                  <Table.Td>{statusBadge(c)}</Table.Td>
                  <Table.Td>
                    <Group gap={4} wrap="nowrap" justify="flex-end">
                      <Button size="xs" variant="subtle" color="gray" leftSection={<TbHistory size={14} />} onClick={() => setHistoryFor(c)}>
                        History
                      </Button>
                      {c.canManage && (
                        <>
                          <Button
                            size="xs"
                            variant="subtle"
                            leftSection={<TbPlayerPlay size={14} />}
                            loading={test.isPending && test.variables === c.id}
                            onClick={() => runTest(c)}
                            data-testid={`credential-test-${c.id}`}
                          >
                            Test
                          </Button>
                          <Button size="xs" variant="subtle" leftSection={<TbRefresh size={14} />} onClick={() => setRotating(c)} data-testid={`credential-rotate-${c.id}`}>
                            Rotate
                          </Button>
                        </>
                      )}
                      {c.canRevoke && (
                        <Button
                          size="xs"
                          variant="subtle"
                          color="danger"
                          leftSection={<TbTrash size={14} />}
                          loading={revoke.isPending && revoke.variables === c.id}
                          onClick={() => { if (askFirst) { revoke.reset(); setRevoking(c) } else revoke.mutate(c.id) }}
                          data-testid={`credential-revoke-${c.id}`}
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

      <Paper withBorder radius="md" p="md" maw={900}>
        <Text fw={600} size="sm" mb="xs">
          Add a credential
        </Text>
        <Stack gap="xs">
          <Group grow align="flex-start">
            <TextInput label="Name" placeholder="my-anthropic-key" value={form.name} onChange={(e) => set('name', e.currentTarget.value)} />
            <TextInput label="Provider" placeholder="anthropic, openai, gateway…" value={form.provider} onChange={(e) => set('provider', e.currentTarget.value)} />
          </Group>
          <PasswordInput
            label="Value"
            description="Write-only: it is encrypted when stored and never shown again."
            value={form.value}
            onChange={(e) => set('value', e.currentTarget.value)}
            autoComplete="off"
          />
          <Group grow align="flex-start">
            <TextInput label="Team (optional)" description="Owned by a team you are in instead of you" value={form.ownerTeam} onChange={(e) => set('ownerTeam', e.currentTarget.value)} />
            <TextInput label="Base URL (optional)" placeholder="https://gateway.example/v1" value={form.baseUrl} onChange={(e) => set('baseUrl', e.currentTarget.value)} />
          </Group>
          <TagsInput label="Allowed repos" description="owner/name, * and ? globs; empty is every repo" value={form.allowedRepos} onChange={(v) => set('allowedRepos', v)} />
          <Group grow align="flex-start">
            <TagsInput label="Allowed providers" description="Provider ids its key may be sent to; empty is any" value={form.allowedProviders} onChange={(v) => set('allowedProviders', v)} />
            <TagsInput label="Allowed base URLs" description="URL prefixes its key may be sent to; empty is any" value={form.allowedBaseUrls} onChange={(v) => set('allowedBaseUrls', v)} />
          </Group>
          <Group grow align="flex-start">
            <TextInput label="Expires on (optional)" type="date" value={form.expiresOn} onChange={(e) => set('expiresOn', e.currentTarget.value)} />
            <NumberInput label="Spend cap, USD (optional)" min={0} decimalScale={2} value={form.spendCapUsd} onChange={(v) => set('spendCapUsd', v)} />
            <NumberInput label="Cap window, days (optional)" min={1} value={form.spendCapDays} onChange={(v) => set('spendCapDays', v)} />
          </Group>
          <Switch
            label="Only for runs I start"
            description="Triggers, policies and other people cannot use it"
            checked={form.ownerRunsOnly}
            disabled={form.ownerTeam.trim().length > 0}
            onChange={(e) => set('ownerRunsOnly', e.currentTarget.checked)}
          />
          {create.error && <Text size="xs" c="danger">{getApiErrorMessage(create.error, 'The credential was not added.')}</Text>}
          <Group justify="flex-end">
            <Button
              leftSection={<TbPlus size={16} />}
              onClick={submit}
              loading={create.isPending}
              disabled={form.name.trim().length === 0 || form.value.trim().length === 0}
              data-testid="credential-create"
            >
              Add credential
            </Button>
          </Group>
        </Stack>
      </Paper>

      <Modal opened={!!rotating} onClose={() => setRotating(null)} title={rotating ? `Rotate “${rotating.name}”` : ''}>
        <Stack gap="xs">
          <Text size="xs" c="dimmed">
            The new value replaces the old one for the next call; calls already sent finish with the old one.
          </Text>
          <PasswordInput label="New value" value={newValue} onChange={(e) => setNewValue(e.currentTarget.value)} autoComplete="off" data-autofocus />
          <Group justify="flex-end">
            <Button onClick={submitRotation} loading={rotate.isPending} disabled={!newValue.trim()} data-testid="credential-rotate-submit">
              Rotate
            </Button>
          </Group>
        </Stack>
      </Modal>

      {askFirst && (
        <RevokeKeyModal
          name={revoking?.name ?? null}
          facts={revoking && <>
            {revoking.provider} key <Code>{revoking.fingerprint}</Code>, owned by{' '}
            {revoking.ownerKind === 'team' ? `team ${revoking.owner}` : revoking.owner}. Last used {when(revoking.lastUsedAt)},{' '}
            {revoking.executions} calls so far.
          </>}
          effect={revoking ? `Runs, tests and evals set to ${revoking.profile} fail at their next call.` : ''}
          busy={revoke.isPending}
          error={revoke.error ? getApiErrorMessage(revoke.error, 'The key was not revoked.') : null}
          onRevoke={() => revoking && revoke.mutate(revoking.id, { onSuccess: () => setRevoking(null) })}
          onClose={() => { revoke.reset(); setRevoking(null) }}
        />
      )}

      <HistoryModal credential={historyFor} onClose={() => setHistoryFor(null)} />
    </Stack>
  )
}

function HistoryModal({ credential, onClose }: { credential: StoredCredentialDto | null; onClose: () => void }) {
  const events = useQuery({
    queryKey: credentialKeys.events(credential?.id ?? ''),
    queryFn: () => listCredentialEvents(credential!.id),
    enabled: !!credential,
  })
  return (
    <Modal opened={!!credential} onClose={onClose} title={credential ? `History of “${credential.name}”` : ''} size="xl">
      {events.isLoading && <Text size="sm" c="dimmed">Loading…</Text>}
      {events.error && <Text size="sm" c="danger">{getApiErrorMessage(events.error, 'Could not load the history.')}</Text>}
      {!!events.data?.length && (
        <Table fz="xs" verticalSpacing={4}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>When</Table.Th>
              <Table.Th>What</Table.Th>
              <Table.Th>Who</Table.Th>
              <Table.Th>Detail</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {events.data.map((e) => (
              <Table.Tr key={e.id}>
                <Table.Td>{when(e.createdAt)}</Table.Td>
                <Table.Td>{e.action}</Table.Td>
                <Table.Td>{e.actor ? <UserAvatar login={e.actor} size="xs" /> : ''}</Table.Td>
                <Table.Td>{e.runId ? `run ${e.runId}` : e.detail ?? ''}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Modal>
  )
}
