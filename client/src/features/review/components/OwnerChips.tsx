import { UserAvatar } from '../../../shared/people/UserAvatar'
import { Badge, Group, Text, Tooltip } from '@mantine/core'
import { TbUsers } from 'react-icons/tb'
import type { CodeOwnerDto } from '../../../api/reviewEngine'
import { isServiceLogin, ownerLabel, sameTeam } from '../reviewFormat'

/** A bot or service-account user owner (GitHub #287): it can't approve as a team. */
const isBotOwner = (owner: CodeOwnerDto) => owner.kind === 'User' && isServiceLogin(owner.name)

/** One code owner: a team chip, or (GitHub #289) a user's avatar. A bot owner is faded: it can't approve. */
export function OwnerChip({ owner, size = 'xs' }: { owner: CodeOwnerDto; size?: 'xs' | 'sm' }) {
  const team = owner.kind === 'Team'
  const bot = isBotOwner(owner)
  if (!team)
    return (
      <span data-testid="owner-chip-user" data-owner={owner.name} data-bot={bot || undefined} style={{ display: 'inline-flex' }}>
        <UserAvatar login={owner.name} size={size} faded={bot} />
      </span>
    )
  return (
    <Tooltip
      label={`Team ${owner.name} owns changed paths`}
      openDelay={300}
    >
      <Badge
        size={size}
        variant="outline"
        color="indigo"
        radius="sm"
        tt="none"
        leftSection={<TbUsers size={10} aria-label="team" />}
      >
        {ownerLabel(owner)}
      </Badge>
    </Tooltip>
  )
}

/** The team the gate waits on (GitHub #287): one filled chip, the only team label beside the owners. */
function GateTeamChip({ teamKey, size }: { teamKey: string; size: 'xs' | 'sm' }) {
  return (
    <Tooltip label={`The gate waits on team ${teamKey}`} openDelay={300}>
      <Badge size={size} variant="filled" color="indigo" radius="sm" tt="none" data-testid="owner-chip-gate-team" leftSection={<TbUsers size={10} aria-label="gate team" />}>
        {teamKey}
      </Badge>
    </Tooltip>
  )
}

/**
 * The code owners of the changed paths (`subject.owners`), or "none resolved". With `source` (GitHub #75), an
 * empty list says why; the run header shows the source beside the chips.
 *
 * With `gateTeam` (GitHub #287) the team the gate waits on leads as one highlighted chip and is not repeated among
 * the team owners that are the same team (CARD-2532: case, "@", whitespace, org/slug; a user owner always shows).
 * Bot owners follow the people and teams; with `max` they never take a visible slot (they go behind "+N"), and
 * without it they show faded. `max` counts the gate-team chip.
 */
export function OwnerChips({
  owners,
  size = 'xs',
  max,
  source,
  gateTeam,
}: {
  owners: CodeOwnerDto[]
  size?: 'xs' | 'sm'
  max?: number
  source?: string | null
  /** GitHub #287: the team the gate waits on, shown once as the highlighted chip */
  gateTeam?: string | null
}) {
  const others = gateTeam ? owners.filter((o) => !(o.kind === 'Team' && sameTeam(o.name, gateTeam))) : owners
  if (others.length === 0 && !gateTeam)
    return (
      <Text size="xs" c="dimmed">
        {source ? `none: ${source}` : 'none resolved'}
      </Text>
    )
  const people = others.filter((o) => !isBotOwner(o))
  const bots = others.filter(isBotOwner)
  const slots = max === undefined ? undefined : Math.max(0, max - (gateTeam ? 1 : 0))
  const shown = slots === undefined ? [...people, ...bots] : people.slice(0, slots)
  const hidden = slots === undefined ? [] : [...people.slice(slots), ...bots]
  const everyone = [...(gateTeam ? [gateTeam] : []), ...people.map(ownerLabel), ...bots.map((o) => `${ownerLabel(o)} (bot)`)]
  return (
    <Group gap={4} wrap="wrap">
      {gateTeam && <GateTeamChip teamKey={gateTeam} size={size} />}
      {shown.map((o) => (
        <OwnerChip key={`${o.kind}:${o.name}`} owner={o} size={size} />
      ))}
      {hidden.length > 0 && (
        <Tooltip label={`All owners: ${everyone.join(', ')}`}>
          <Text size="xs" c="dimmed" data-testid="owner-chips-more">
            +{hidden.length}
          </Text>
        </Tooltip>
      )}
    </Group>
  )
}
