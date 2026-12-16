import { Anchor, Avatar, Group, HoverCard, Stack, Text } from '@mantine/core'
import type { ReactNode } from 'react'
import { Link } from 'react-router'
import { usePersonProfile } from '../../api/people'
import { personStatus, type AvatarLook } from './avatars'
import { usePersonLook } from './usePersonLook'

const SIZES = { xs: 18, sm: 22, md: 28, lg: 72 } as const

export type UserAvatarSize = keyof typeof SIZES

/**
 * The avatar disc alone: the person's picture, their icon on their colour, or their alias on their colour. GitHub #290: with the
 * instance's `IconWithAlias` style, a picture or icon carries the alias as a small badge (from 22 pixels up).
 */
export function AvatarDisc({ look, size, faded = false }: { look: AvatarLook; size: number; faded?: boolean }) {
  const style = faded ? { opacity: 0.55 } : undefined
  const disc =
    look.kind === 'upload' && look.imageUrl ? (
      <Avatar component="span" size={size} radius="xl" src={look.imageUrl} alt="" style={style} data-testid="user-avatar-disc"
        data-kind="upload" />
    ) : look.kind === 'icon' && look.imageUrl ? (
      <Avatar component="span" size={size} radius="xl" color={look.color} variant="light" style={style} data-testid="user-avatar-disc"
        data-kind="icon" data-icon={look.icon}>
        <img src={look.imageUrl} alt="" width={Math.round(size * 0.72)} height={Math.round(size * 0.72)} draggable={false} />
      </Avatar>
    ) : (
      <Avatar component="span" size={size} radius="xl" color={look.color} variant="filled" autoContrast style={style}
        data-testid="user-avatar-disc" data-kind="alias">
        <Text span fz={Math.max(8, Math.round(size * (look.alias.length > 2 ? 0.34 : 0.42)))} fw={700} lh={1}>
          {look.alias}
        </Text>
      </Avatar>
    )
  if (!look.badge || look.kind === 'alias' || size < 22) return disc
  const badge = Math.max(10, Math.round(size * 0.42))
  return (
    <span style={{ position: 'relative', display: 'inline-flex', flex: 'none' }}>
      {disc}
      <Text span fz={Math.max(7, Math.round(badge * 0.62))} fw={700} lh={`${badge}px`} data-testid="user-avatar-badge"
        bg={`var(--mantine-color-${look.color}-filled)`} c="white"
        style={{ position: 'absolute', right: -3, bottom: -3, minWidth: badge, height: badge, padding: '0 2px', borderRadius: badge, textAlign: 'center',
          boxShadow: '0 0 0 1px var(--mantine-color-body)' }}>
        {look.alias}
      </Text>
    </span>
  )
}

/**
 * GitHub #289: a person, as a compact avatar: their icon (a robot for a service account), picture (GitHub #290) or a short alias of up
 * to 3 characters, on a colour of their own. The full name is the accessible name and the hover card's title; hovering shows their
 * details, a click opens `/people/<login>` (without reaching a clickable row). `withName` adds the name beside it, for places with room.
 */
export function UserAvatar({
  login,
  displayName,
  size = 'sm',
  withName = false,
  link = true,
  faded = false,
  note,
}: {
  login: string
  displayName?: string | null
  size?: UserAvatarSize
  withName?: boolean
  link?: boolean
  faded?: boolean
  note?: ReactNode
}) {
  const look = usePersonLook(login, displayName)
  const full = look.displayName ? `${look.displayName} (@${login})` : `@${login}`
  const body = (
    <Group component="span" gap={6} wrap="nowrap" style={{ minWidth: 0, display: 'inline-flex', verticalAlign: 'middle' }}>
      <AvatarDisc look={look} size={SIZES[size]} faded={faded} />
      {withName && (
        <Text span size={size === 'xs' ? 'xs' : 'sm'} truncate>
          {look.displayName ?? `@${login}`}
        </Text>
      )}
      {note}
    </Group>
  )
  return (
    <HoverCard openDelay={300} closeDelay={100} shadow="md" position="bottom-start" width={290} withinPortal>
      <HoverCard.Target>
        {link ? (
          <Anchor component={Link} to={`/people/${encodeURIComponent(login)}`} aria-label={full} underline="never" c="inherit"
            data-testid="user-avatar" data-login={login} onClick={(e) => e.stopPropagation()} style={{ display: 'inline-flex', minWidth: 0 }}>
            {body}
          </Anchor>
        ) : (
          <span role="img" aria-label={full} data-testid="user-avatar" data-login={login} style={{ display: 'inline-flex', minWidth: 0 }}>
            {body}
          </span>
        )}
      </HoverCard.Target>
      {/* CARD-2517 D-2: the card is portalled, but React bubbles its clicks through the avatar's owner, so a link in it would also
          reach a clickable row (the runs table row, the board card); it stops here as the avatar link does. */}
      <HoverCard.Dropdown data-testid="user-avatar-card" onClick={(e) => e.stopPropagation()}>
        <PersonCard login={login} look={look} />
      </HoverCard.Dropdown>
    </HoverCard>
  )
}

function PersonCard({ login, look }: { login: string; look: AvatarLook }) {
  const profile = usePersonProfile(login)
  const p = profile.data
  const name = p?.displayName ?? look.displayName
  const localTime = p?.timeZone ? localTimeIn(p.timeZone) : null
  const status = p ? personStatus(p.reviewing.length, p.prsWaiting.length) : []
  return (
    <Stack gap={6}>
      <Group gap="sm" wrap="nowrap">
        <AvatarDisc look={look} size={40} />
        <Stack gap={0} style={{ minWidth: 0 }}>
          <Text fw={600} truncate>
            {name ?? login}
          </Text>
          <Text size="xs" c="dimmed">
            {`@${login} · ${p?.shortAlias ?? look.alias}${p?.isOperator ? ' · operator' : ''}`}
          </Text>
        </Stack>
      </Group>
      {p?.email && <Text size="xs">{p.email}</Text>}
      {p && p.teams.length > 0 && (
        <Text size="xs" c="dimmed">
          Teams: {p.teams.join(', ')}
        </Text>
      )}
      {localTime && (
        <Text size="xs" c="dimmed">
          Local time {localTime} ({p?.timeZone})
        </Text>
      )}
      {status.length > 0 && <Text size="xs">{status.join(' · ')}</Text>}
      {p && p.identities.length > 0 && (
        <Text size="xs" c="dimmed">
          {p.identities.map((i) => `${i.provider} ${i.handle}`).join(' · ')}
        </Text>
      )}
      <Group gap="sm">
        <Anchor component={Link} to={`/people/${encodeURIComponent(login)}`} size="xs">
          Open profile
        </Anchor>
        <Anchor component={Link} to={`/reviews?q=${encodeURIComponent(`author:${login}`)}`} size="xs">
          Their PRs
        </Anchor>
        <Anchor component={Link} to={`/people/${encodeURIComponent(login)}#queue`} size="xs">
          Their queue
        </Anchor>
      </Group>
    </Stack>
  )
}

function localTimeIn(timeZone: string): string | null {
  try {
    return new Intl.DateTimeFormat([], { hour: '2-digit', minute: '2-digit', timeZone }).format(new Date())
  } catch {
    return null
  }
}
