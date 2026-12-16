import { useState } from 'react'
import { Alert, Button, Group, Modal, Stack, Text, Textarea, TextInput } from '@mantine/core'
import { getApiErrorMessage } from '../../api/client'
import { usePutSettingOverride } from '../../api/settingOverrides'

// Configuration keys are case insensitive. Indices can have gaps and the catalog sorts them as text.
function nextRowPath(keys: string[], path: string) {
  const prefix = path.toLowerCase() + ':'
  let next = 0n
  for (const key of keys) {
    const normalized = key.toLowerCase()
    if (!normalized.startsWith(prefix)) continue
    const segment = normalized.slice(prefix.length).split(':', 1)[0]
    if (!/^\d+$/.test(segment)) continue
    const index = BigInt(segment)
    if (index >= next) next = index + 1n
  }
  return `${path}:${next}`
}

interface Props {
  scope: string
  keys: string[]
  removePath?: string
  onClose: () => void
}

export function SettingListRowModal({ scope, keys, removePath, onClose }: Props) {
  const [path, setPath] = useState('')
  const [fields, setFields] = useState([{ name: '', value: '' }, { name: '', value: '' }])
  const [reason, setReason] = useState('')
  const save = usePutSettingOverride()
  const row = removePath || nextRowPath(keys, path.trim())
  const overrides = removePath
    ? keys.filter((key) => key.toLowerCase().startsWith(row.toLowerCase() + ':')).map((key) => ({ key, value: null }))
    : fields.map(({ name, value }) => ({ key: `${row}:${name.trim()}`, value }))
  const incomplete = !removePath && (path.split(':').some((part) => !part.trim())
    || fields.some(({ name }) => !name.trim() || name.includes(':')))

  return (
    <Modal opened onClose={onClose} title={removePath ? 'Remove list row' : 'Add list row'} size="lg">
      <Stack gap="sm">
        {removePath ? (
          <>
            <Text size="sm">Clear all overrides for this row in {scope}? Values from other sources will remain.</Text>
            {overrides.map(({ key }) => <Text key={key} size="sm" ff="monospace">{key}</Text>)}
          </>
        ) : (
          <>
            <TextInput label="List path" description="Enter the configuration path without the row number."
              placeholder="Review:Policy:QueueFilters" value={path} onChange={(e) => setPath(e.currentTarget.value)} />
            {path.trim() && <Text size="sm">New row in {scope}: {row}</Text>}
            {fields.map((field, index) => (
              <Group key={index} align="end" gap="xs">
                <TextInput flex={1} label={`Field ${index + 1}`} placeholder={['Name', 'Query'][index]}
                  value={field.name} onChange={(e) => setFields(fields.with(index, { ...field, name: e.currentTarget.value }))}
                  error={field.name.includes(':') && 'Enter just the field name.'} />
                <TextInput flex={2} label={`Value ${index + 1}`} value={field.value}
                  onChange={(e) => setFields(fields.with(index, { ...field, value: e.currentTarget.value }))} />
                <Button variant="subtle" size="xs" disabled={fields.length === 1} aria-label={`Remove field ${index + 1}`}
                  onClick={() => setFields(fields.filter((_, i) => i !== index))}>Remove</Button>
              </Group>
            ))}
            <Button size="xs" variant="light" disabled={fields.length >= 100}
              onClick={() => setFields([...fields, { name: '', value: '' }])}>Add field</Button>
          </>
        )}
        <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize minRows={2} />
        {save.error && <Alert color="red">{getApiErrorMessage(save.error, 'The row could not be saved.')}</Alert>}
        <Group justify="end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button color={removePath ? 'red' : undefined} loading={save.isPending} disabled={incomplete || !overrides.length}
            onClick={() => save.mutate({ scope, reason: reason.trim() || null, overrides }, { onSuccess: onClose })}>
            {removePath ? 'Remove row' : 'Create row'}
          </Button>
        </Group>
      </Stack>
    </Modal>
  )
}
