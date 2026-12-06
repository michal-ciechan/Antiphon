import { Alert, Button, Group, Loader, NativeSelect, Paper, SimpleGrid, Stack, Text, TextInput, Title } from '@mantine/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useState, type FormEvent } from 'react'
import { reviewTriggerApi, type TriggerRule, type TriggerRuleScope, type TriggerRuleSettings } from '../../../api/reviewEngine'
import { isLiveReview, triggerDate, triggerError, triggerQueries, triggerValue, useTriggerQuery, useTriggerRule } from './useTriggerPolicy'

interface RuleField {
  key: keyof TriggerRuleSettings
  label: string
  choices?: string[]
  type?: 'number' | 'boolean' | 'list'
}

const fields: RuleField[] = [
  { key: 'start', label: 'Start', choices: ['Auto', 'Label', 'Command', 'Off'] },
  { key: 'updates', label: 'Updates', choices: ['Auto', 'Command', 'Off'] },
  { key: 'updateDebounceSeconds', label: 'Update debounce (seconds)', type: 'number' },
  { key: 'includeDrafts', label: 'Include drafts', type: 'boolean' },
  { key: 'baseBranches', label: 'Base branches', type: 'list' },
  { key: 'skipLabels', label: 'Skip labels', type: 'list' },
  { key: 'optInLabel', label: 'Opt-in label' },
  { key: 'includePaths', label: 'Include paths', type: 'list' },
  { key: 'excludePaths', label: 'Exclude paths', type: 'list' },
  { key: 'pathMatch', label: 'Path match', choices: ['any', 'all'] },
  { key: 'baseMoved', label: 'Base moved', choices: ['Auto', 'Off'] },
  { key: 'commandsOnUnenrolledRepos', label: 'Commands on unenrolled repos', type: 'boolean' },
]

function toSetting(field: RuleField, value: string) {
  switch (field.type) {
    case 'list': return value.split(',').map((part) => part.trim()).filter(Boolean)
    case 'number': return Number(value)
    case 'boolean': return value === 'true'
    default: return value.trim()
  }
}

function RuleRevisions({ revisions }: { revisions: TriggerRule[] }) {
  return (
    <Stack gap="xs">
      <Title order={3}>Revisions</Title>
      {!revisions.length && <Text size="sm" c="dimmed">No recorded revisions.</Text>}
      {revisions.map((rule, index) => {
        const previous = revisions[index + 1]?.settings ?? {}
        const names = new Set([...Object.keys(previous), ...Object.keys(rule.settings)] as (keyof TriggerRuleSettings)[])
        const changes = [...names].filter((field) =>
          JSON.stringify(previous[field] ?? null) !== JSON.stringify(rule.settings[field] ?? null))
        return (
          <Paper key={rule.origin.revision} withBorder p="sm">
            <Text fw={600} size="sm">Revision {rule.origin.revision} · {rule.updatedBy} · {triggerDate(rule.updatedAt)}</Text>
            {rule.deleted ? <Text size="sm">Deleted rule</Text> : changes.length ? changes.map((field) => (
              <Text key={field} size="sm">
                {fields.find((item) => item.key === field)?.label ?? field} · {previous[field] == null ? 'Inherited' : triggerValue(previous[field])}
                {' → '}{rule.settings[field] == null ? 'Inherited' : triggerValue(rule.settings[field])}
              </Text>
            )) : <Text size="sm">No field changes</Text>}
          </Paper>
        )
      })}
    </Stack>
  )
}

export function TriggerRuleEditor({ scope, ruleKey }: { scope: TriggerRuleScope; ruleKey: string }) {
  const rule = useTriggerRule(scope, ruleKey)
  const inherited = useTriggerQuery(['inherited', scope, ruleKey], () => reviewTriggerApi.inherited(scope, ruleKey))
  const revisions = useTriggerQuery(['revisions', scope, ruleKey], () => reviewTriggerApi.revisions(scope, ruleKey))
  return (
    <Stack>
      {(rule.isLoading || inherited.isLoading) && <Loader size="sm" />}
      {(rule.error || inherited.error) && <Alert color="red">{triggerError(rule.error ?? inherited.error)}</Alert>}
      {rule.data !== undefined && inherited.data && (
        <RuleForm key={JSON.stringify([scope, ruleKey, rule.data?.origin.revision, rule.data?.settings])}
          scope={scope} ruleKey={ruleKey} rule={rule.data} inherited={inherited.data} />
      )}
      {revisions.error && <Alert color="red">{triggerError(revisions.error)}</Alert>}
      {revisions.data && <RuleRevisions revisions={revisions.data} />}
    </Stack>
  )
}

function RuleForm({ scope, ruleKey, rule, inherited }: {
  scope: TriggerRuleScope
  ruleKey: string
  rule: TriggerRule | null
  inherited: Awaited<ReturnType<typeof reviewTriggerApi.inherited>>
}) {
  const visibleFields = fields.filter(({ key }) => scope === 'instance' || key !== 'commandsOnUnenrolledRepos')
  const [draft, setDraft] = useState<Partial<Record<keyof TriggerRuleSettings, string | null>>>({})
  const client = useQueryClient()
  const configured = rule?.origin.source === 'configuration'
  const save = useMutation({
    mutationFn: async (settings: TriggerRuleSettings | null) => {
      if (settings === null) await reviewTriggerApi.delete(scope, ruleKey)
      else await reviewTriggerApi.save(scope, ruleKey, settings)
    },
    onSuccess: async () => {
      await client.invalidateQueries({ queryKey: triggerQueries })
      setDraft({})
    },
  })
  const disabled = configured || !isLiveReview() || save.isPending

  function submit(event: FormEvent) {
    event.preventDefault()
    if (disabled) return
    const settings = { ...rule?.settings }
    for (const field of visibleFields) {
      const value = draft[field.key]
      if (value === undefined) continue
      if (value === null || (field.type !== 'list' && value.trim() === '')) delete settings[field.key]
      else Object.assign(settings, { [field.key]: toSetting(field, value) })
    }
    save.mutate(settings)
  }

  return (
    <Paper withBorder p="md" component="form" onSubmit={submit}>
      <Stack>
        {configured && <Alert>Configuration supplies this rule. Change it in the server configuration.</Alert>}
        {save.error && <Alert color="red">{triggerError(save.error)}</Alert>}
        {save.isSuccess && <Text size="sm" role="status">Rule updated.</Text>}
        <SimpleGrid cols={{ base: 1, sm: 2 }}>
          {visibleFields.map((field) => {
            const { key, label, type } = field
            const alias = rule?.settings.requireLabel?.trim()
            const raw = alias && key === 'start' ? 'Label' : alias && key === 'optInLabel' ? alias : rule?.settings[key]
            const value = draft[key] !== undefined ? draft[key] : raw == null ? null : Array.isArray(raw) ? raw.join(', ') : String(raw)
            const origin = inherited.provenance[key]
            const description = value === null
              ? `Inherited: ${triggerValue(inherited.effective[key])}${origin ? ` from ${origin.scope} ${origin.displayName ?? origin.key} (${origin.source})` : ''}`
              : 'Set by this rule'
            const onChange = (next: string | null) => setDraft((previous) => ({ ...previous, [key]: next }))
            const choices = type === 'boolean' ? [{ value: 'true', label: 'Yes' }, { value: 'false', label: 'No' }] : field.choices ?? []
            return (
              <Group key={key} align="flex-end" wrap="nowrap" gap="xs">
                {choices.length ? (
                  <NativeSelect flex={1} label={label} description={description} disabled={disabled}
                    data={[{ value: '', label: 'Inherit' }, ...choices]} value={value ?? ''}
                    onChange={(event) => onChange(event.currentTarget.value || null)} />
                ) : (
                  <TextInput flex={1} label={label} description={description} disabled={disabled} value={value ?? ''}
                    type={type === 'number' ? 'number' : 'text'} min={type === 'number' ? 0 : undefined}
                    placeholder={type === 'list' ? 'Comma-separated values' : undefined}
                    onChange={(event) => onChange(event.currentTarget.value)} />
                )}
                <Button variant="subtle" size="xs" aria-label={`Clear ${label}`} disabled={disabled || value === null}
                  onClick={() => onChange(null)}>Clear</Button>
              </Group>
            )
          })}
        </SimpleGrid>
        <Group>
          <Button type="submit" disabled={disabled} loading={save.isPending}>Save rule</Button>
          {rule && !configured && <Button color="red" variant="light" disabled={disabled} onClick={() => save.mutate(null)}>Delete rule</Button>}
        </Group>
      </Stack>
    </Paper>
  )
}
