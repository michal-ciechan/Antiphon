import { Badge, Button, Checkbox, Group, Paper, SegmentedControl, SimpleGrid, Stack, Text, Title } from '@mantine/core'
import type { TriggerRuleOrigin, TriggerRuleScope, TriggerRuleSettings } from '../../../api/reviewEngine'
import { RequestOutcomeLine } from './RequestOutcomeLine'
import { requestSettings, type RequestKey } from './requestSettings'
import { ruleOrigin } from './useTriggerPolicy'

interface TeamReviewRequestsProps {
  scope: TriggerRuleScope
  /** Teams from the instance rule whose requests count at all. */
  teams: string[]
  /** What this rule sets; null inherits. */
  own: Record<RequestKey, string | null>
  inherited: { effective: TriggerRuleSettings; provenance: Partial<Record<keyof TriggerRuleSettings, TriggerRuleOrigin>> }
  /** Locks held by a less specific rule. */
  lockedBy: Partial<Record<keyof TriggerRuleSettings, TriggerRuleOrigin>>
  locks: (keyof TriggerRuleSettings)[]
  /** What counts for each setting after every layer, and the rule it is from. */
  decided: Record<RequestKey | 'start', { winner?: TriggerRuleOrigin; from: TriggerRuleSettings }>
  disabled: boolean
  onChange: (key: RequestKey, value: string | null) => void
  onLock: (key: RequestKey, locked: boolean) => void
}

/** What a review request to a team does here: the two settings side by side, and the outcome in words. */
export function TeamReviewRequests({ scope, teams, own, inherited, lockedBy, locks, decided, disabled, onChange, onLock }: TeamReviewRequestsProps) {
  const [allIgnored, githubIgnored] = requestSettings.map(({ key, ignore }) => decided[key].from[key] === ignore)
  const startOff = decided.start.from.start === 'Off'
  const accepts = teams.length > 0 && !startOff
  const outcome = (ignored: boolean) => !teams.length ? 'Ignored, because no team counts yet'
    : ignored ? 'Ignored, without a reply'
    : startOff ? 'Ignored, because Start is Off' : 'Accepted'
  return (
    <Paper withBorder p="sm" component="section" aria-labelledby="team-review-requests">
      <Stack gap="sm">
        <div>
          <Title order={3} size="h5" id="team-review-requests">Team review requests</Title>
          <Group gap={6}>
            <Text size="xs" c="dimmed">
              {teams.length ? `Applies to review requests for ${teams.length > 1 ? 'these teams' : 'this team'}:` : 'No team counts yet. Name the teams on the instance rule first.'}
            </Text>
            {teams.map((team) => <Badge key={team} size="sm" variant="light" tt="none">{team}</Badge>)}
          </Group>
        </div>
        <SimpleGrid cols={{ base: 1, sm: 2 }}>
          {requestSettings.map((setting) => {
            const { key, label, hint, accept, ignore } = setting
            const lock = lockedBy[key]
            const origin = inherited.provenance[key]
            const from = inherited.effective[key] === ignore ? 'Ignore' : 'Accept'
            const noEffect = key === 'reviewRequestSource' && allIgnored
            return (
              <Stack key={key} gap={6}>
                <div>
                  <Text size="sm" fw={500}>{label}</Text>
                  <Text size="xs" c="dimmed">{noEffect ? 'No effect while all team requests are ignored.' : hint}</Text>
                </div>
                <SegmentedControl fullWidth size="xs" aria-label={label} disabled={disabled || !!lock}
                  value={(lock ? null : own[key]) ?? ''} onChange={(value) => onChange(key, value || null)}
                  data={[{ value: '', label: `Inherit (${from})` }, { value: accept, label: 'Accept' }, { value: ignore, label: 'Ignore' }]} />
                <Group justify="space-between" align="flex-start" wrap="nowrap" gap="xs">
                  <Text size="xs" c="dimmed">
                    {lock ? `Locked by ${ruleOrigin(lock)}` : decided[key].winner?.source === 'repo-file' ? 'The repo file decides this' : own[key] !== null ? 'Set by this rule' : `Inherited from ${origin ? ruleOrigin(origin) : 'the default'}`}
                  </Text>
                  {lock && own[key] !== null && (
                    <Button variant="subtle" size="compact-xs" aria-label={`Clear ${label}`} disabled={disabled} onClick={() => onChange(key, null)}>Clear</Button>
                  )}
                  <Checkbox size="xs" label="Lock" aria-label={`Lock ${label}`} checked={locks.includes(key) && own[key] !== null}
                    disabled={disabled || own[key] === null || (!!lock && !locks.includes(key))}
                    onChange={(event) => onLock(key, event.currentTarget.checked)} />
                </Group>
              </Stack>
            )
          })}
        </SimpleGrid>
        <Stack gap={4} role="status" aria-label="What happens">
          <RequestOutcomeLine ok={accepts && !allIgnored} who="A person asks the team">{outcome(allIgnored)}</RequestOutcomeLine>
          <RequestOutcomeLine ok={accepts && !allIgnored && !githubIgnored} who="GitHub asks the team from CODEOWNERS">
            {outcome(allIgnored || githubIgnored)}
          </RequestOutcomeLine>
          <RequestOutcomeLine who="Someone asks the bot by name">Not changed by these settings</RequestOutcomeLine>
        </Stack>
        {scope === 'repo' && (
          <Text size="xs" c="dimmed">To take this repo out of a team’s automatic reviews, unenroll it and ignore all team requests here.</Text>
        )}
      </Stack>
    </Paper>
  )
}
