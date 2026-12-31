import { Alert, Button, Checkbox, Group, Loader, NativeSelect, Paper, SimpleGrid, Stack, Switch, Text, TextInput, Textarea, Title } from '@mantine/core'
import { TriggerPathEditor } from './TriggerPathEditor'
import { pathEntryDraft, pathEntrySettings, pathValidationError } from './triggerPaths'
import { TriggerRepoFileDetails } from './TriggerRepoFileDetails'
import { CapBanner } from './CapBanner'
import { requestSettings } from './requestSettings'
import { TeamReviewRequests } from './TeamReviewRequests'
import { TriggerLayerTable, type TriggerLayer } from './TriggerLayerTable'
import { fieldName, fields, perFileFields, requestFields, settingText, withoutAlias, type RuleField } from './triggerRuleFields'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useState, type FormEvent } from 'react'
import { reviewTriggerApi, type TriggerApplicability, type TriggerRule, type TriggerRuleScope, type TriggerRuleSettings } from '../../../api/reviewEngine'
import {
  isLiveReview, ruleOrigin, triggerDate, triggerError, triggerQueries, triggerSettingText, triggerValue, useTriggerQuery, useTriggerRule,
} from './useTriggerPolicy'

const teamApplicability = [
  { value: '', label: 'Layer team' },
  { value: 'authors', label: 'Layer team and authors' },
  { value: 'owners', label: 'Code owners' },
  { value: 'layer,owners', label: 'Layer team and code owners' },
  { value: 'authors,owners', label: 'Authors and code owners' },
  { value: 'layer,authors,owners', label: 'Layer team, authors and code owners' },
]

/** Which layers can still change what a rule sets. */
const layerHints: Record<TriggerRuleScope, string> = {
  instance: 'This is the widest layer. Organization, team, repo and personal rules can override it, unless a setting is locked.',
  org: 'Each layer overrides the ones to its left, unless one of them locks the setting. Team, repo and personal rules can still override this one.',
  team: 'Each layer overrides the ones to its left, unless one of them locks the setting. Repo and personal rules can still override this one.',
  repo: 'Each layer overrides the ones to its left, unless one of them locks the setting. The PR author’s personal rule can still override this one.',
  user: 'Your rule is the last layer. Organization, team and repo rules also apply, depending on the PR: Explain on Review repos shows them for one PR.',
}

/** Fields only the instance rule may set. */
const instanceOnly: (keyof TriggerRuleSettings)[] = ['commandsOnUnenrolledRepos', 'reviewRequestTeams', 'reviewRequestTeamsMembership']

function toSetting(field: RuleField, value: string) {
  switch (field.type) {
    case 'list': return value.split(',').map((part) => part.trim()).filter(Boolean)
    case 'number': return Number(value)
    case 'boolean': return value === 'true'
    default: return value.trim()
  }
}

function fieldText(key: keyof TriggerRuleSettings, settings: TriggerRuleSettings): string {
  if (settings[key] == null) return 'Inherited'
  if (key === 'lockedFields') return settings.lockedFields?.map(fieldName).join(', ') || 'None'
  return requestSettings.some((item) => item.key === key) ? settingText(key, settings) : triggerSettingText(key, settings)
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
            {rule.deleted ? <Text size="sm">Deleted rule</Text> : changes.length ? changes.map((field) => field !== 'paths' ? (
              <Text key={field} size="sm">
                {fieldName(field)} · {fieldText(field, previous)} → {fieldText(field, rule.settings)}
              </Text>
            ) : (
              <Text key={field} size="sm">
                {field === 'paths' ? 'Files and owners' : fields.find((item) => item.key === field)?.label ?? field} · {previous[field] == null ? 'Inherited' : (field === 'paths' ? JSON.stringify(previous.paths) : triggerValue(previous[field]))}
                {' → '}{rule.settings[field] == null ? 'Inherited' : (field === 'paths' ? JSON.stringify(rule.settings.paths) : triggerValue(rule.settings[field]))}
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
      {inherited.data?.repoFile && <TriggerRepoFileDetails file={inherited.data.repoFile} />}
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
  // The server refuses the request settings on a person's rule.
  const showRequests = scope !== 'user'
  const gridFields = fields.filter(({ key }) => (scope === 'instance' || !instanceOnly.includes(key))
    && (scope !== 'user' || (key !== 'skipAuthors' && key !== 'onlyAuthors')))
  const visibleFields = showRequests ? [...gridFields, ...requestFields] : gridFields
  const [draft, setDraft] = useState<Partial<Record<keyof TriggerRuleSettings, string | null>>>({})
  const [locks, setLocks] = useState(() => rule?.settings.lockedFields ?? [])
  const [appliesTo, setAppliesTo] = useState(() => {
    const saved = rule?.settings.appliesTo
    if (!Array.isArray(saved)) return saved ?? ''
    return (['layer', 'authors', 'owners'] as const)
      .filter((value) => saved.includes(value) && (value !== 'layer' || saved.includes('owners'))).join(',')
  })
  const [paths, setPaths] = useState(() => (rule?.settings.paths ?? []).map(pathEntryDraft))
  const [reason, setReason] = useState(rule?.settings.reason ?? '')
  const [topic, setTopic] = useState(rule?.settings.selector?.topic ?? '')
  const [propertyName, setPropertyName] = useState(rule?.settings.selector?.customProperty?.name ?? '')
  const [propertyValue, setPropertyValue] = useState(rule?.settings.selector?.customProperty?.value ?? '')
  const [layerTeam, setLayerTeam] = useState(rule?.settings.selector?.layerTeam ?? '')
  const [enroll, setEnroll] = useState(rule?.settings.enrollBySelector ?? false)
  const [ownerPosition, setOwnerPosition] = useState(rule?.settings.ownerPosition === 'first' ? 'first' : '')
  const [budget, setBudget] = useState(String(rule?.settings.maxRunsPerDay ?? ''))
  const [roundBudget, setRoundBudget] = useState(String(rule?.settings.maxRoundsPerDay ?? ''))
  const [spendBudget, setSpendBudget] = useState(String(rule?.settings.maxUsdPerDay ?? ''))
  // GitHub #303: cap warnings and who hears about the scope's cap notices.
  const [warnAt, setWarnAt] = useState((rule?.settings.notifyAtPercent ?? []).join(', '))
  const [warnAtUsd, setWarnAtUsd] = useState(String(rule?.settings.notifyAtUsd ?? ''))
  const [notifyChannel, setNotifyChannel] = useState(rule?.settings.notify?.channel ?? '')
  const [notifyUsers, setNotifyUsers] = useState((rule?.settings.notify?.users ?? []).join(', '))
  const canSelect = scope === 'org' || scope === 'team'
  const canEditPaths = canSelect || scope === 'repo'
  // GitHub #303 follow-up: the instance rule's warnings and targets are the defaults of every org, team and repo scope with a cap.
  const canNotify = canEditPaths || scope === 'instance'
  const hasSelector = !!(topic.trim() || (propertyName.trim() && propertyValue.trim()) || layerTeam.trim())
  const appliesToOwners = appliesTo.split(',').includes('owners')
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
  const pathError = canEditPaths ? pathValidationError(save.error, paths.map(pathEntrySettings)) : undefined

  const alias = rule?.settings.requireLabel?.trim()
  function fieldValue(key: RuleField['key']) {
    const pending = draft[key]
    if (pending !== undefined) return pending
    const raw = alias && key === 'start' ? 'Label' : alias && key === 'optInLabel' ? alias : rule?.settings[key]
    return raw == null ? null : Array.isArray(raw) ? raw.join(', ') : String(raw)
  }

  const hasValue = (field: RuleField) => {
    const value = fieldValue(field.key)
    return value !== null && (field.type === 'list' || value.trim() !== '')
  }
  const reasonRequired = scope === 'user' && (
    visibleFields.some((field) => inherited.locks?.[field.key] && hasValue(field))
    || /^A reason is required to override /i.test(save.error ? triggerError(save.error) : '')
  )
  const saveDisabled = disabled || (reasonRequired && !reason.trim())
    || (canSelect && (!!propertyName.trim() !== !!propertyValue.trim() || (enroll && !hasSelector)))

  function change(key: RuleField['key'], next: string | null) {
    if (save.error) save.reset()
    if (next === null) setLocks((previous) => previous.filter((field) => field !== key))
    setDraft((previous) => ({ ...previous, [key]: next }))
  }
  const setLock = (key: RuleField['key'], locked: boolean) =>
    setLocks((previous) => locked ? [...previous, key] : previous.filter((item) => item !== key))
  /** The lock another rule holds on a field. */
  const lockFrom = (key: RuleField['key']) => {
    const origin = inherited.locks?.[key]
    return origin?.scope.toLowerCase() === scope ? undefined : origin
  }

  /** The other layers with this rule, as it is in the form now, in its place, and what counts: the rules of ReviewTriggerResolver.Decide. */
  function byLayer() {
    const settings: TriggerRuleSettings = {}
    for (const field of visibleFields)
      if (hasValue(field)) Object.assign(settings, { [field.key]: toSetting(field, fieldValue(field.key)!) })
    const others = (inherited.contributions ?? []).map(withoutAlias)
    const file = others.find((layer) => layer.origin.source === 'repo-file')
    const origin = { ...(rule?.origin ?? { scope, key: ruleKey, source: 'database' }) }
    origin.displayName ??= file?.origin.displayName
    const own: TriggerLayer = { origin, settings, current: true }
    const layers: TriggerLayer[] = [...others.filter((layer) => layer !== file), own, ...(file ? [file] : [])]
    const ownedFilesOnly = scope === 'team' && appliesTo === 'owners'
    const decide = (key: RuleField['key']) => {
      const above = lockFrom(key)
      const sets = settings[key] != null && (!ownedFilesOnly || perFileFields.includes(key))
      // A value of this rule also replaces a lock the server configuration holds in the same scope.
      const lock = above ?? (sets ? (locks.includes(key) ? origin : undefined) : inherited.locks?.[key])
      const winner = file?.settings[key] != null && !lock ? file
        : sets && (!above || (scope === 'user' && !!reason.trim())) ? own : undefined
      return { winner: winner?.origin ?? inherited.provenance[key], lock, from: winner?.settings ?? inherited.effective }
    }
    const rows = [...fields, ...requestFields].filter(({ key }) => layers.some((layer) => layer.settings[key] != null)).map(({ key }) => {
      const { from, ...decided } = decide(key)
      return { key, ...decided, result: settingText(key, from) }
    })
    const names = perFileFields.map(fieldName).join(', ')
    const notes = [
      ownedFilesOnly && `This rule applies only to files the team owns, so only these count: ${names}.`,
      (paths.length > 0 || others.some((layer) => layer.settings.paths?.length))
        && `Files and owners entries can change these for some files: ${names}. Explain on Review repos shows the result for one PR.`,
    ].filter((note) => note !== false)
    return { layers, rows, notes, decide }
  }
  const { decide, ...layerTable } = byLayer()

  function submit(event: FormEvent) {
    event.preventDefault()
    if (saveDisabled) return
    const settings = { ...rule?.settings }
    if (alias && (draft.start !== undefined || draft.optInLabel !== undefined)) {
      delete settings.requireLabel
      settings.start = 'Label'
      settings.optInLabel = alias
    }
    for (const field of visibleFields) {
      if (draft[field.key] === undefined) continue
      const value = fieldValue(field.key)
      if (value === null || (field.type !== 'list' && value.trim() === '')) delete settings[field.key]
      else Object.assign(settings, { [field.key]: toSetting(field, value) })
    }
    const lockedFields = [
      ...visibleFields.filter((field) => locks.includes(field.key) && hasValue(field)).map(({ key }) => key),
      // A lock on a field this form does not show (GitHub #397) stays as it was saved.
      ...locks.filter((key) => !fields.some((field) => field.key === key) && !visibleFields.some((field) => field.key === key)
        && settings[key] != null),
    ]
    if (lockedFields.length) settings.lockedFields = lockedFields
    else delete settings.lockedFields
    if ((scope === 'team' || scope === 'user') && appliesTo)
      settings.appliesTo = appliesTo === 'authors' ? 'authors' : appliesTo.split(',') as TriggerApplicability[]
    else delete settings.appliesTo
    if ((scope === 'team' || scope === 'user') && appliesToOwners && ownerPosition === 'first') settings.ownerPosition = 'first'
    else delete settings.ownerPosition
    if (canEditPaths && paths.length) settings.paths = paths.map(pathEntrySettings)
    else if (canEditPaths) delete settings.paths
    if (scope === 'user' && reason.trim()) settings.reason = reason.trim()
    else delete settings.reason
    if (canSelect) {
      if (hasSelector) settings.selector = {
        topic: topic.trim() || undefined,
        customProperty: propertyName.trim() ? { name: propertyName.trim(), value: propertyValue } : undefined,
        layerTeam: layerTeam.trim().replace(/^@/, '') || undefined,
      }
      else delete settings.selector
    }
    if (scope === 'org') settings.enrollBySelector = enroll
    if (canEditPaths && budget !== '') settings.maxRunsPerDay = Number(budget)
    else delete settings.maxRunsPerDay
    if (canEditPaths && roundBudget !== '') settings.maxRoundsPerDay = Number(roundBudget)
    else delete settings.maxRoundsPerDay
    if (canEditPaths && spendBudget !== '') settings.maxUsdPerDay = Number(spendBudget)
    else delete settings.maxUsdPerDay
    const percents = canNotify ? splitList(warnAt).map(Number) : []
    if (percents.length > 0) settings.notifyAtPercent = percents
    else delete settings.notifyAtPercent
    if (canNotify && warnAtUsd !== '') settings.notifyAtUsd = Number(warnAtUsd)
    else delete settings.notifyAtUsd
    const users = canNotify ? splitList(notifyUsers).map((user) => user.replace(/^@/, '')) : []
    if (canNotify && (notifyChannel.trim() || users.length > 0))
      settings.notify = { channel: notifyChannel.trim() || undefined, users: users.length > 0 ? users : undefined }
    else delete settings.notify
    save.mutate(settings)
  }

  return (
    <Paper withBorder p="md" component="form" onSubmit={submit}>
      <Stack>
        {canEditPaths && <CapBanner filter={(notice) => notice.scope.toLowerCase() === scope && notice.key === ruleKey} />}
        <TriggerLayerTable {...layerTable} hint={layerHints[scope]} />
        {configured && <Alert>Configuration supplies this rule. Change it in the server configuration.</Alert>}
        {save.error && !pathError && <Alert color="red">{triggerError(save.error)}</Alert>}
        {save.isSuccess && <Text size="sm" role="status">Rule updated.</Text>}
        {scope === 'team' && (
          <NativeSelect label="Applies to"
            disabled={disabled} value={appliesTo}
            data={teamApplicability}
            onChange={(event) => setAppliesTo(event.currentTarget.value)} />
        )}
        {scope === 'user' && (
          <Switch label="Also apply to files I own" description="Applies when you are listed directly as a code owner."
            checked={appliesTo === 'owners'} disabled={disabled}
            onChange={(event) => setAppliesTo(event.currentTarget.checked ? 'owners' : '')} />
        )}
        {(scope === 'team' || scope === 'user') && appliesToOwners && (
          <NativeSelect label="Code owner position" disabled={disabled} value={ownerPosition}
            description="First applies only to files where this owner is listed first on the matching CODEOWNERS line."
            data={[{ value: '', label: 'Any listed owner' }, { value: 'first', label: 'First-listed (primary) owner' }]}
            onChange={(event) => setOwnerPosition(event.currentTarget.value)} />
        )}
        {canSelect && (
          <SimpleGrid cols={{ base: 1, sm: 2 }}>
            <TextInput label="Repository topic" value={topic} disabled={disabled}
              onChange={(event) => setTopic(event.currentTarget.value)} />
            <TextInput label="Custom property name" value={propertyName} disabled={disabled}
              onChange={(event) => setPropertyName(event.currentTarget.value)} />
            <TextInput label="Custom property value" value={propertyValue} disabled={disabled}
              onChange={(event) => setPropertyValue(event.currentTarget.value)} />
            <TextInput label="Layer team" placeholder="org/team" value={layerTeam} disabled={disabled}
              description="Repos whose layer team (CODEOWNERS catch-all first owner, or set on the repo) is this team."
              onChange={(event) => setLayerTeam(event.currentTarget.value)} />
            {scope === 'org' && <Checkbox label="Enroll repositories by selector" checked={enroll} disabled={disabled}
              onChange={(event) => setEnroll(event.currentTarget.checked)} />}
          </SimpleGrid>
        )}
        {canEditPaths && (
          <SimpleGrid cols={{ base: 1, sm: 3 }}>
            <TextInput label="Maximum runs per day" type="number" min={0} max={2147483647}
              description={`${inherited.runsToday ?? rule?.runsToday ?? 0} automatic runs started today (UTC)`}
              value={budget} disabled={disabled} onChange={(event) => setBudget(event.currentTarget.value)} />
            <TextInput label="Maximum rounds per day" type="number" min={0} max={2147483647}
              description={`${inherited.roundsToday ?? rule?.roundsToday ?? 0} automatic rounds started today (UTC)`}
              value={roundBudget} disabled={disabled} onChange={(event) => setRoundBudget(event.currentTarget.value)} />
            <TextInput label="Maximum spend per day (USD)" type="number" min={0} step={0.01}
              description={`$${(inherited.spentTodayUsd ?? rule?.spentTodayUsd ?? 0).toFixed(2)} spent today (UTC)`}
              value={spendBudget} disabled={disabled} onChange={(event) => setSpendBudget(event.currentTarget.value)} />
          </SimpleGrid>
        )}
        {scope === 'instance' && (
          <Text size="xs" c="dimmed" data-testid="review-trigger-notify-defaults">
            Cap warnings set here are the defaults of every organization, team and repository rule with a daily cap that sets none of
            its own; the notify channel and people are the defaults of any that names none.
          </Text>
        )}
        {canNotify && (
          <SimpleGrid cols={{ base: 1, sm: 4 }}>
            <TextInput label="Warn at (% of each limit)" placeholder="80, 100" description="A warning once per day at each percentage"
              value={warnAt} disabled={disabled} onChange={(event) => setWarnAt(event.currentTarget.value)} />
            <TextInput label="Warn at spend (USD)" type="number" min={0} step={0.01} description="A warning once per day"
              value={warnAtUsd} disabled={disabled} onChange={(event) => setWarnAtUsd(event.currentTarget.value)} />
            <TextInput label="Notify channel" placeholder="slack:C0123" description="Cap notices go here (provider:conversationId)"
              value={notifyChannel} disabled={disabled} onChange={(event) => setNotifyChannel(event.currentTarget.value)} />
            <TextInput label="Notify people" placeholder="alice, bob" description="Logins with linked chat accounts"
              value={notifyUsers} disabled={disabled} onChange={(event) => setNotifyUsers(event.currentTarget.value)} />
          </SimpleGrid>
        )}
        <SimpleGrid cols={{ base: 1, sm: 2 }}>
          {gridFields.map((field) => {
            const { key, label, type } = field
            const value = fieldValue(key)
            const lock = lockFrom(key)
            const fieldDisabled = disabled || (!!lock && scope !== 'user')
            const origin = inherited.provenance[key]
            const description = lock
              ? `Locked by ${ruleOrigin(lock)} · ${triggerValue(inherited.effective[key])}`
              : value === null
                ? `Inherited: ${triggerValue(inherited.effective[key])}${origin ? ` from ${origin.scope} ${origin.displayName ?? origin.key} (${origin.source})` : ''}`
                : 'Set by this rule'
            const onChange = (next: string | null) => change(key, next)
            const choices = type === 'boolean' ? [{ value: 'true', label: 'Yes' }, { value: 'false', label: 'No' }] : field.choices ?? []
            return (
              <Stack key={key} gap="xs">
                <Group align="flex-end" wrap="nowrap" gap="xs">
                  {choices.length ? (
                    <NativeSelect flex={1} label={label} description={description} disabled={fieldDisabled}
                      data={[{ value: '', label: 'Inherit' }, ...choices]} value={value ?? ''}
                      onChange={(event) => onChange(event.currentTarget.value || null)} />
                  ) : (
                    <TextInput flex={1} label={label} description={description} disabled={fieldDisabled} value={value ?? ''}
                      type={type === 'number' ? 'number' : 'text'} min={type === 'number' ? 0 : undefined}
                      placeholder={type === 'list' ? 'Comma-separated values' : undefined}
                      onChange={(event) => onChange(event.currentTarget.value)} />
                  )}
                  <Button variant="subtle" size="xs" aria-label={`Clear ${label}`} disabled={disabled || value === null}
                    onClick={() => onChange(null)}>Clear</Button>
                </Group>
                {scope !== 'user' && (
                  <Checkbox size="xs" label={`Lock ${label}`} checked={locks.includes(key) && hasValue(field)}
                    disabled={disabled || !hasValue(field) || (!!lock && !locks.includes(key))}
                    onChange={(event) => setLock(key, event.currentTarget.checked)} />
                )}
              </Stack>
            )
          })}
        </SimpleGrid>
        {showRequests && (
          <TeamReviewRequests scope={scope} disabled={disabled} inherited={inherited} locks={locks}
            teams={splitList(fieldValue('reviewRequestTeams') ?? (inherited.effective.reviewRequestTeams ?? []).join(', '))}
            own={{ reviewRequests: fieldValue('reviewRequests'), reviewRequestSource: fieldValue('reviewRequestSource') }}
            lockedBy={{ reviewRequests: lockFrom('reviewRequests'), reviewRequestSource: lockFrom('reviewRequestSource') }}
            decided={{ reviewRequests: decide('reviewRequests'), reviewRequestSource: decide('reviewRequestSource'), start: decide('start') }}
            onChange={change} onLock={setLock} />
        )}
        {canEditPaths && <TriggerPathEditor entries={paths} disabled={disabled} error={pathError} onChange={(entries) => {
          if (save.error) save.reset()
          setPaths(entries)
        }} />}
        {scope === 'user' && (
          <Textarea label="Override reason" description="Required when your settings override a locked field."
            required={reasonRequired} disabled={disabled} value={reason}
            onChange={(event) => setReason(event.currentTarget.value)} />
        )}
        <Group>
          <Button type="submit" disabled={saveDisabled} loading={save.isPending}>Save rule</Button>
          {rule && !configured && <Button color="red" variant="light" disabled={disabled} onClick={() => save.mutate(null)}>Delete rule</Button>}
        </Group>
      </Stack>
    </Paper>
  )
}

/** GitHub #303: a comma or space separated list, blanks dropped. */
function splitList(text: string): string[] {
  return text.split(/[\s,]+/).map((item) => item.trim()).filter((item) => item.length > 0)
}
