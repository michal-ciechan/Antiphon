import { Alert, Button, Group, NativeSelect, Paper, SimpleGrid, Stack, Text, Textarea, TextInput, Title } from '@mantine/core'
import { useState } from 'react'
import type { TriggerPathRule } from '../../../api/reviewEngine'
import { matchingPathEntry, pathOwners, pathPatterns } from './triggerPaths'

export interface PathEntryDraft {
  id: number
  patterns: string
  owners: string
  behavior: Omit<TriggerPathRule, 'match' | 'owners'>
}

export function pathEntryDraft(rule: TriggerPathRule, id: number): PathEntryDraft {
  const { match, owners, ...behavior } = rule
  return { id, patterns: match?.join('\n') ?? '', owners: owners?.join(', ') ?? '', behavior }
}

export function pathEntrySettings({ patterns, owners, behavior }: PathEntryDraft): TriggerPathRule {
  const match = pathPatterns(patterns)
  const ownerList = pathOwners(owners)
  return { ...behavior, ...(match.length && { match }), ...(ownerList.length && { owners: ownerList }) }
}

const inherit = { value: '', label: 'Inherit' }
const behaviorFields = [
  { key: 'start', label: 'Start', choices: ['Auto', 'Label', 'Command', 'Off'] },
  { key: 'updates', label: 'Updates', choices: ['Auto', 'Command', 'Off'] },
  { key: 'baseMoved', label: 'Base moved', choices: ['Auto', 'Off'] },
] as const

export function TriggerPathEditor({ entries, onChange, disabled, error }: {
  entries: PathEntryDraft[]
  onChange: (entries: PathEntryDraft[]) => void
  disabled: boolean
  error?: { message: string; indexes: number[] }
}) {
  const [nextId, setNextId] = useState(entries.length)
  const [file, setFile] = useState('')
  const [owners, setOwners] = useState('')
  const matched = file.trim() ? matchingPathEntry(entries.map(pathEntrySettings), file.trim(), pathOwners(owners)) : -1

  function update(index: number, changes: Partial<PathEntryDraft>) {
    onChange(entries.map((entry, position) => position === index ? { ...entry, ...changes } : entry))
  }

  function move(index: number, offset: number) {
    const ordered = [...entries]
    ordered[index] = entries[index + offset]
    ordered[index + offset] = entries[index]
    onChange(ordered)
  }

  return (
    <Stack gap="sm">
      <Title order={4}>Files and owners</Title>
      <Text size="sm">The last matching entry wins per file. A PR takes the most active value across its files, with the shortest update debounce.</Text>
      <Text size="sm" c="dimmed">Set patterns, owners, or both. If you set both, the file must match a pattern and have a listed owner.</Text>
      {entries.map((entry, index) => (
        <Paper key={entry.id} component="fieldset" withBorder p="sm" m={0}>
          <Text component="legend" size="sm" fw={600}>Path entry {index + 1}</Text>
          <Stack gap="xs">
            {error?.indexes.includes(index) && <Alert color="red" role="alert">{error.message}</Alert>}
            <SimpleGrid cols={{ base: 1, sm: 2 }}>
              <Textarea label="Match patterns" description="One CODEOWNERS pattern per line. Use docs/ for a folder, * within a segment, and ** across segments."
                value={entry.patterns} disabled={disabled} onChange={(event) => update(index, { patterns: event.currentTarget.value })} />
              <TextInput label="Owners" description="Logins or @org/team, separated by commas or spaces."
                value={entry.owners} disabled={disabled} onChange={(event) => update(index, { owners: event.currentTarget.value })} />
              {behaviorFields.map(({ key, label, choices }) => (
                <NativeSelect key={key} label={label} data={[inherit, ...choices]} value={entry.behavior[key] ?? ''} disabled={disabled}
                  onChange={(event) => update(index, { behavior: { ...entry.behavior, [key]: event.currentTarget.value || null } })} />
              ))}
              <TextInput label="Update debounce (seconds)" type="number" min={0} max={2147483647}
                placeholder="Inherit" value={entry.behavior.updateDebounceSeconds ?? ''} disabled={disabled}
                onChange={(event) => update(index, { behavior: { ...entry.behavior,
                  updateDebounceSeconds: event.currentTarget.value === '' ? null : Number(event.currentTarget.value),
                } })} />
            </SimpleGrid>
            <Group gap="xs">
              <Button type="button" size="xs" variant="default" disabled={disabled || index === 0} onClick={() => move(index, -1)}>Move up</Button>
              <Button type="button" size="xs" variant="default" disabled={disabled || index === entries.length - 1}
                onClick={() => move(index, 1)}>Move down</Button>
              <Button type="button" size="xs" variant="subtle" color="red" disabled={disabled}
                onClick={() => onChange(entries.filter((item) => item.id !== entry.id))}>Remove entry</Button>
            </Group>
          </Stack>
        </Paper>
      ))}
      <Group>
        <Button type="button" size="xs" variant="light" disabled={disabled} onClick={() => {
          onChange([...entries, pathEntryDraft({}, nextId)])
          setNextId(nextId + 1)
        }}>Add path entry</Button>
      </Group>
      {!!entries.length && (
        <Stack gap="xs">
          <SimpleGrid cols={{ base: 1, sm: 2 }}>
            <TextInput label="Test a path" placeholder="docs/setup.md" value={file}
              onChange={(event) => setFile(event.currentTarget.value)} />
            <TextInput label="Code owners for test path" description="Enter known owners to test owner conditions."
              value={owners} onChange={(event) => setOwners(event.currentTarget.value)} />
          </SimpleGrid>
          {file.trim() && <Text size="sm" role="status">{matched < 0 ? 'No matching path entry.' : `Matches path entry ${matched + 1}.`}</Text>}
        </Stack>
      )}
    </Stack>
  )
}
