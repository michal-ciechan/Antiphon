import { useState } from 'react'
import { Alert, Badge, Button, Group, Modal, Select, Stack, Switch, Table, Text, TextInput, Textarea, Title } from '@mantine/core'
import { useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import { useSessionRunners } from '../../api/sessionRunners'
import { SettingListRowModal } from './SettingListRowModal'
import {
  ALL_RUNNERS_SCOPE,
  SERVER_SCOPE,
  runnerScope,
  useClearSettingOverride,
  usePutSettingOverride,
  useRunnerSettings,
  useSettingOverrideHistory,
  useSettingsCatalog,
  type SettingCatalogEntryDto,
} from '../../api/settingOverrides'
import { PhoneTable } from '../../shared/PhoneTable'

/**
 * GitHub #264 slice 2: every configuration key the server reads, where its value comes from, and database overrides for the server,
 * every runner or one runner. View state lives in the URL (`?scope=`, `?q=`, `?overridden=1`) so a copied link shows the same list.
 * A save is checked by the server first (secrets and bootstrap keys refused, the key's spelling and kind, the settings' own options
 * validation), and its message is shown as is.
 */
export function ConfigurationSettingsTab() {
  const [params, setParams] = useSearchParams()
  // Match the API's .NET whitespace rules before choosing the catalog and the scope for writes.
  const scope = params.get('scope')?.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '') || SERVER_SCOPE
  const runners = useRunnerSettings()
  const catalogue = useSessionRunners()
  const [editing, setEditing] = useState<{ key: string; value: string; isNew: boolean } | null>(null)
  const [clearing, setClearing] = useState<string | null>(null)
  const [historyKey, setHistoryKey] = useState<string | null>(null)

  const runnerIds = new Set<string>([
    ...(catalogue.data ?? []).map((runner) => runner.runnerId),
    ...(runners.data?.runners ?? []).map((runner) => runner.runnerId),
    ...(runners.data?.overrides ?? []).map((o) => o.scope).filter((s) => s !== ALL_RUNNERS_SCOPE).map((s) => s.slice('runner:'.length)),
  ])
  const options = [
    { value: SERVER_SCOPE, label: 'Server' },
    { value: ALL_RUNNERS_SCOPE, label: 'Every runner' },
    ...[...runnerIds].sort().map((id) => ({ value: runnerScope(id), label: `Runner ${id}` })),
  ]
  if (!options.some((option) => option.value === scope)) options.push({ value: scope, label: scope })

  const set = (name: string, value: string | null) =>
    setParams((previous) => {
      const next = new URLSearchParams(previous)
      if (value) next.set(name, value)
      else next.delete(name)
      return next
    })

  return (
    <Stack gap="md" data-testid="configuration-settings-tab">
      <div>
        <Title order={4}>Configuration</Title>
        <Text size="sm" c="dimmed">
          Override a configuration key from the database without editing appsettings. Live keys apply at once; the rest at the next
          restart, marked until then. Secrets are never stored here.
        </Text>
      </div>
      <Select
        label="Scope"
        data={options}
        value={scope}
        onChange={(value) => set('scope', value === SERVER_SCOPE ? null : value)}
        allowDeselect={false}
        searchable
        w={{ base: '100%', sm: 360 }}
        data-testid="configuration-scope"
      />
      {scope === SERVER_SCOPE ? (
        <ServerSettings
          filter={params.get('q') ?? ''}
          overriddenOnly={params.get('overridden') === '1'}
          onFilter={(value) => set('q', value)}
          onOverriddenOnly={(value) => set('overridden', value ? '1' : null)}
          onEdit={(entry) => setEditing({ key: entry.key, value: entry.override?.value ?? entry.value ?? '', isNew: false })}
          onClear={setClearing}
          onHistory={setHistoryKey}
        />
      ) : (
        <RunnerSettings key={scope} scope={scope} onAdd={() => setEditing({ key: '', value: '', isNew: true })}
          onEdit={(key, value) => setEditing({ key, value, isNew: false })} onClear={setClearing} onHistory={setHistoryKey} />
      )}
      {editing && <OverrideModal scope={scope} initial={editing} onClose={() => setEditing(null)} />}
      {clearing && <ClearModal scope={scope} settingKey={clearing} onClose={() => setClearing(null)} />}
      <HistoryModal scope={scope} settingKey={historyKey} onClose={() => setHistoryKey(null)} />
    </Stack>
  )
}

// Always use the complete scope. A search can hide siblings of a visible field or even the last row.
function useListRows(scope: string, keys: string[]) {
  const [editing, setEditing] = useState<{ removePath?: string } | null>(null)
  return {
    add: <Button size="xs" onClick={() => setEditing({})}>Add list row</Button>,
    remove(key: string) {
      const row = /^(.+:\d+):.+$/.exec(key)?.[1]
      return row && <Button size="xs" variant="subtle" color="red" onClick={() => setEditing({ removePath: row })}>Remove row</Button>
    },
    modal: editing && (
      <SettingListRowModal scope={scope} keys={keys} removePath={editing.removePath} onClose={() => setEditing(null)} />
    ),
  }
}

function ServerSettings({ filter, overriddenOnly, onFilter, onOverriddenOnly, onEdit, onClear, onHistory }: {
  filter: string
  overriddenOnly: boolean
  onFilter: (value: string) => void
  onOverriddenOnly: (value: boolean) => void
  onEdit: (entry: SettingCatalogEntryDto) => void
  onClear: (key: string) => void
  onHistory: (key: string) => void
}) {
  const catalog = useSettingsCatalog()
  const rows = useListRows(SERVER_SCOPE, catalog.data?.entries.map((entry) => entry.key) ?? [])
  if (catalog.isLoading) return <Text size="sm">Loading settings...</Text>
  if (catalog.error) return <Alert color="red">{getApiErrorMessage(catalog.error, 'The settings could not be read.')}</Alert>
  const data = catalog.data!
  const needle = filter.trim().toLowerCase()
  const entries = data.entries.filter((entry) =>
    (!overriddenOnly || entry.override !== null) && (needle === '' || entry.key.toLowerCase().includes(needle)))
  return (
    <Stack gap="sm">
      {!data.overridesEnabled && (
        <Alert color="yellow" data-testid="configuration-overrides-off">
          Database overrides are off (Settings:DatabaseOverrides:Enabled is false): changes are stored but not applied.
        </Alert>
      )}
      {data.error && <Alert color="red" data-testid="configuration-read-error">The last read of the overrides failed: {data.error}</Alert>}
      <Group gap="md" align="end">
        <TextInput label="Filter" placeholder="Section:Key" value={filter} onChange={(e) => onFilter(e.currentTarget.value)}
          w={{ base: '100%', sm: 320 }} data-testid="configuration-filter" />
        <Switch label="Only overridden" checked={overriddenOnly} onChange={(e) => onOverriddenOnly(e.currentTarget.checked)}
          data-testid="configuration-overridden-only" />
        {rows.add}
      </Group>
      {rows.modal}
      <PhoneTable phone={{ rows: ['fit', 'rest', 'fit', 'rest', 'fit'] }} striped highlightOnHover data-testid="configuration-entries">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Key</Table.Th>
            <Table.Th>Value</Table.Th>
            <Table.Th>Source</Table.Th>
            <Table.Th>Applies</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {entries.map((entry) => (
            <Table.Tr key={entry.key} data-testid={`configuration-entry-${entry.key}`}>
              <Table.Td><Text size="sm" ff="monospace">{entry.key}</Text></Table.Td>
              <Table.Td>
                {entry.secret ? <Text size="sm" c="dimmed">set (secret, hidden)</Text> : <Text size="sm" ff="monospace">{entry.value ?? ''}</Text>}
                {entry.pendingRestart && (
                  <Text size="xs" c="orange">running with {entry.runningValue ?? '(unset)'} until restart</Text>
                )}
                {entry.refused && <Text size="xs" c="red">override not applied: {entry.refused}</Text>}
              </Table.Td>
              <Table.Td><Badge variant="light" color={entry.source === 'database' ? 'blue' : 'gray'}>{entry.source}</Badge></Table.Td>
              <Table.Td>
                {entry.live ? <Badge color="green" variant="light">live</Badge> : <Badge color="gray" variant="light">restart</Badge>}
                {entry.pendingRestart && <Badge color="orange" variant="light" ml={4}>pending restart</Badge>}
              </Table.Td>
              <Table.Td>
                <Group gap={4} justify="end" wrap="nowrap">
                  {!entry.secret && <Button size="xs" variant="light" onClick={() => onEdit(entry)}>Override</Button>}
                  {entry.override && <Button size="xs" variant="subtle" color="red" onClick={() => onClear(entry.key)}>Clear</Button>}
                  {entry.override && rows.remove(entry.key)}
                  <Button size="xs" variant="subtle" onClick={() => onHistory(entry.key)}>History</Button>
                </Group>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </PhoneTable>
      {entries.length === 0 && <Text size="sm" c="dimmed">No key matches.</Text>}
    </Stack>
  )
}

function RunnerSettings({ scope, onAdd, onEdit, onClear, onHistory }: {
  scope: string
  onAdd: () => void
  onEdit: (key: string, value: string) => void
  onClear: (key: string) => void
  onHistory: (key: string) => void
}) {
  const view = useRunnerSettings()
  const overrides = view.data?.overrides.filter((o) => o.scope === scope) ?? []
  const rows = useListRows(scope, overrides.map((o) => o.key))
  if (view.isLoading) return <Text size="sm">Loading runner settings...</Text>
  if (view.error) return <Alert color="red">{getApiErrorMessage(view.error, 'The runner settings could not be read.')}</Alert>
  const runnerId = scope === ALL_RUNNERS_SCOPE ? null : scope.slice('runner:'.length)
  const states = view.data!.runners.filter((state) => runnerId === null || state.runnerId === runnerId)
  return (
    <Stack gap="sm">
      <Text size="sm" c="dimmed">
        {runnerId === null
          ? 'Sent to every connected runner; a runner\'s own overrides beat these key by key.'
          : `Sent to ${runnerId} on top of the every-runner overrides.`}{' '}
        Runners apply SessionRunner:Herdr:AllowUnverifiedProtocol and MinProtocol at once; other keys at their next restart.
      </Text>
      <Group>
        <Button size="xs" onClick={onAdd} data-testid="configuration-runner-add">Add override</Button>
        {rows.add}
      </Group>
      {rows.modal}
      <PhoneTable phone={{ rows: ['fit', 'rest', 'line', 'line'] }} striped data-testid="configuration-runner-overrides">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Key</Table.Th>
            <Table.Th>Value</Table.Th>
            <Table.Th>Changed</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {overrides.map((o) => (
            <Table.Tr key={o.key} data-testid={`configuration-runner-override-${o.key}`}>
              <Table.Td><Text size="sm" ff="monospace">{o.key}</Text></Table.Td>
              <Table.Td><Text size="sm" ff="monospace">{o.value}</Text></Table.Td>
              <Table.Td><Text size="xs" c="dimmed">{o.updatedBy}, {new Date(o.updatedAt).toLocaleString()}{o.reason ? `: ${o.reason}` : ''}</Text></Table.Td>
              <Table.Td>
                <Group gap={4} justify="end" wrap="nowrap">
                  <Button size="xs" variant="light" onClick={() => onEdit(o.key, o.value)}>Change</Button>
                  <Button size="xs" variant="subtle" color="red" onClick={() => onClear(o.key)}>Clear</Button>
                  {rows.remove(o.key)}
                  <Button size="xs" variant="subtle" onClick={() => onHistory(o.key)}>History</Button>
                </Group>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </PhoneTable>
      {overrides.length === 0 && <Text size="sm" c="dimmed">No overrides in this scope.</Text>}
      <Title order={5}>Runners</Title>
      {states.length === 0 && <Text size="sm" c="dimmed">No runner has been sent settings yet.</Text>}
      {states.map((state) => (
        <Alert key={state.runnerId} color={!state.supported ? 'yellow' : state.refused.length > 0 ? 'orange' : 'gray'}
          title={`${state.runnerId}${state.connected ? '' : ' (disconnected)'}`} data-testid={`configuration-runner-state-${state.runnerId}`}>
          {!state.supported ? (
            <Text size="sm">{state.error}</Text>
          ) : (
            <Stack gap={2}>
              <Text size="sm">{state.applied.length} applied{state.pushedAt ? `, sent ${new Date(state.pushedAt).toLocaleString()}` : ''}</Text>
              {state.pendingRestart.length > 0 && <Text size="sm" c="orange">Waiting for its restart: {state.pendingRestart.join(', ')}</Text>}
              {state.refused.map((r) => <Text key={r.key} size="sm" c="red">Refused {r.key}: {r.refusal}</Text>)}
            </Stack>
          )}
        </Alert>
      ))}
    </Stack>
  )
}

function OverrideModal({ scope, initial, onClose }: { scope: string; initial: { key: string; value: string; isNew: boolean }; onClose: () => void }) {
  const [key, setKey] = useState(initial.key)
  const [value, setValue] = useState(initial.value)
  const [reason, setReason] = useState('')
  const save = usePutSettingOverride()
  return (
    <Modal opened onClose={onClose} title={initial.isNew ? 'Add override' : `Override ${initial.key}`}>
      <Stack gap="sm">
        {initial.isNew && (
          <TextInput label="Key" placeholder="SessionRunner:Herdr:MinProtocol" value={key} onChange={(e) => setKey(e.currentTarget.value)}
            data-testid="configuration-override-key" />
        )}
        <TextInput label="Value" value={value} onChange={(e) => setValue(e.currentTarget.value)} data-testid="configuration-override-value" />
        <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize minRows={2}
          data-testid="configuration-override-reason" />
        {save.error && <Alert color="red" data-testid="configuration-override-error">{getApiErrorMessage(save.error, 'The override was not saved.')}</Alert>}
        <Group justify="end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button loading={save.isPending} disabled={key.trim() === ''} data-testid="configuration-override-save"
            onClick={() => save.mutate({ key: key.trim(), value, reason: reason.trim() || null, scope }, { onSuccess: onClose })}>
            Save
          </Button>
        </Group>
      </Stack>
    </Modal>
  )
}

function ClearModal({ scope, settingKey, onClose }: { scope: string; settingKey: string; onClose: () => void }) {
  const [reason, setReason] = useState('')
  const clear = useClearSettingOverride()
  return (
    <Modal opened onClose={onClose} title={`Clear the override of ${settingKey}`}>
      <Stack gap="sm">
        <Text size="sm">The key goes back to the value its other sources give it.</Text>
        <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize minRows={2}
          data-testid="configuration-clear-reason" />
        {clear.error && <Alert color="red">{getApiErrorMessage(clear.error, 'The override was not cleared.')}</Alert>}
        <Group justify="end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button color="red" loading={clear.isPending} data-testid="configuration-clear-confirm"
            onClick={() => clear.mutate({ key: settingKey, scope, reason: reason.trim() || null }, { onSuccess: onClose })}>
            Clear
          </Button>
        </Group>
      </Stack>
    </Modal>
  )
}

function HistoryModal({ scope, settingKey, onClose }: { scope: string; settingKey: string | null; onClose: () => void }) {
  const history = useSettingOverrideHistory(scope, settingKey)
  return (
    <Modal opened={settingKey !== null} onClose={onClose} title={`History of ${settingKey ?? ''}`} size="lg">
      {history.isLoading && <Text size="sm">Loading...</Text>}
      {history.data && history.data.length === 0 && <Text size="sm" c="dimmed">Never overridden.</Text>}
      <Stack gap={4} data-testid="configuration-history">
        {(history.data ?? []).map((revision) => (
          <Text key={revision.revision} size="sm">
            #{revision.revision} {revision.cleared ? 'cleared' : <Text span ff="monospace">{revision.value}</Text>} by {revision.updatedBy},{' '}
            {new Date(revision.updatedAt).toLocaleString()}{revision.reason ? `: ${revision.reason}` : ''}
          </Text>
        ))}
      </Stack>
    </Modal>
  )
}
