import { Anchor, Avatar, Badge, Box, Group, HoverCard, Stack, Text, Tooltip } from '@mantine/core'
import { useState, type MouseEvent, type ReactNode } from 'react'
import { TbRobot } from 'react-icons/tb'
import { Link } from 'react-router'
import { usePersonProfile } from '../../api/people'
import { avatarLabel, useResolvedPerson, type ResolvedPerson } from './useResolvedPerson'

/** small: inline in text; medium: a table cell; large: the profile page. */
export type UserAvatarSize = 'sm' | 'md' | 'lg'

const PIXELS: Record<UserAvatarSize, number> = { sm: 20, md: 26, lg: 72 }
const FONT: Record<UserAvatarSize, string> = { sm: '8px', md: '10px', lg: '24px' }

/** The coloured circle alone: the alias (or a robot for a service account without one). */
export function AvatarMark({ person, size }: { person: ResolvedPerson; size: UserAvatarSize }) {
  const showRobotOnly = person.isService && !person.hasOwnAlias
  const mark = (
    <Avatar
      component="span"
      size={PIXELS[size]}
      radius="xl"
      variant="filled"
      color={person.color}
      autoContrast
      data-avatar-color={person.color}
      data-testid="user-avatar-mark"
    >
      {showRobotOnly ? (
        <TbRobot size={Math.round(PIXELS[size] * 0.6)} aria-hidden />
      ) : (
        <Text component="span" fz={FONT[size]} fw={700} lh={1} aria-hidden>
          {person.alias}
        </Text>
      )}
    </Avatar>
  )
  if (!person.isService || showRobotOnly) return mark
  // A service account with its own alias keeps a small robot in the corner, so "RB" still reads as a bot.
  const badge = size === 'lg' ? 22 : 12
  return (
    <Box component="span" pos="relative" style={{ display: 'inline-flex' }}>
      {mark}
      <Box component="span" pos="absolute" bottom={-2} right={-2} w={badge} h={badge} bg="dark.6" c="white" data-testid="user-avatar-robot"
        style={{ borderRadius: '50%', display: 'inline-flex', alignItems: 'center', justifyContent: 'center' }}>
        <TbRobot size={Math.round(badge * 0.7)} aria-hidden />
      </Box>
    </Box>
  )
}

/** The hover card's body: the person's full details, read when the card opens. */
function PersonHoverDetails({ person }: { person: ResolvedPerson }) {
  const profile = usePersonProfile(person.login)
  const data = profile.data
  const role = data?.isService || person.isService ? 'Service account' : data?.isAdmin ? 'Admin' : data?.isOperator ? 'Operator' : 'Person'
  const profileUrl = `/people/${encodeURIComponent(person.login)}`
  return (
    <Stack gap={6} w={260} data-testid="user-avatar-card">
      <Group gap="sm" wrap="nowrap">
        <AvatarMark person={person} size="md" />
        <Box style={{ minWidth: 0 }}>
          <Text size="sm" fw={600} truncate>
            {data?.displayName ?? person.name}
          </Text>
          <Text size="xs" c="dimmed" truncate>
            @{person.login}
          </Text>
        </Box>
      </Group>
      <Group gap={4}>
        <Badge size="xs" variant="light" color={person.isService ? 'gray' : 'active'} tt="none">
          {role}
        </Badge>
        {(data?.teams ?? []).filter((t) => !t.includes('/')).map((t) => (
          <Badge key={t} size="xs" variant="outline" color="gray" tt="none">
            {t}
          </Badge>
        ))}
      </Group>
      {data?.email && (
        <Text size="xs" c="dimmed" truncate>
          {data.email}
        </Text>
      )}
      {data?.lastSeenAt && (
        <Text size="xs" c="dimmed">
          Last seen {new Date(data.lastSeenAt).toLocaleString()}
        </Text>
      )}
      {profile.isError && (
        <Text size="xs" c="dimmed">
          No profile on record.
        </Text>
      )}
      <Group gap="sm">
        <Anchor component={Link} to={profileUrl} size="xs">
          Open profile
        </Anchor>
        <Anchor component={Link} to={`/reviews?q=${encodeURIComponent(`author:${person.login}`)}`} size="xs">
          Their PRs
        </Anchor>
        <Anchor component={Link} to="/review-queue" size="xs">
          Review queue
        </Anchor>
      </Group>
    </Stack>
  )
}

export interface UserAvatarProps {
  login: string | null | undefined
  /** A name the caller already has (a run's author display name); the directory's wins when it has one. */
  displayName?: string | null
  size?: UserAvatarSize
  /** Also print the name beside the avatar (headers, not table cells). */
  withName?: boolean
  /** Click opens the person's profile page (default). Off inside another control such as a menu button. */
  link?: boolean
  /** Hovering shows the full details (default). Off shows the full name as a plain tooltip. */
  hoverCard?: boolean
  note?: ReactNode
}

/**
 * GitHub #289 (CARD-2517): a person everywhere they appear: a compact coloured avatar with their short alias, the full name in
 * `aria-label` and on hover, and a link to `/people/<login>`.
 */
export function UserAvatar({ login, displayName, size = 'md', withName = false, link = true, hoverCard = true, note }: UserAvatarProps) {
  if (!login)
    return (
      <Text component="span" size="xs" c="dimmed" fs="italic">
        Unassigned
      </Text>
    )
  return (
    <KnownUserAvatar login={login} displayName={displayName} size={size} withName={withName} link={link} hoverCard={hoverCard} note={note} />
  )
}

/** The hover card is portalled, but React still bubbles its clicks through the avatar's owner, so they stop here as well. */
function stopClick(event: MouseEvent) {
  event.stopPropagation()
}

function KnownUserAvatar({ login, displayName, size, withName, link, hoverCard, note }: Required<Omit<UserAvatarProps, 'displayName' | 'note'>> & {
  login: string
  displayName?: string | null
  note?: ReactNode
}) {
  const person = useResolvedPerson(login, displayName)
  const [opened, setOpened] = useState(false)
  const label = avatarLabel(person)
  const body = (
    <Group component="span" gap={6} wrap="nowrap" style={{ minWidth: 0, display: 'inline-flex', verticalAlign: 'middle' }}>
      <AvatarMark person={person} size={size} />
      {withName && (
        <Text component="span" size={size === 'sm' ? 'xs' : 'sm'} truncate>
          {person.name}
        </Text>
      )}
    </Group>
  )
  const target = link ? (
    // Review 7e81278e D-2: an avatar often sits in a row or card that opens something else on click (the runs table and board);
    // the avatar opens the person only, so its click stops here.
    <Anchor component={Link} to={`/people/${encodeURIComponent(login)}`} aria-label={label} underline="never" c="inherit"
      data-testid="user-avatar" style={{ display: 'inline-flex', minWidth: 0 }} onClick={stopClick}>
      {body}
    </Anchor>
  ) : (
    <Box component="span" role="img" aria-label={label} data-testid="user-avatar" style={{ display: 'inline-flex', minWidth: 0 }}>
      {body}
    </Box>
  )
  const wrapped = hoverCard ? (
    <HoverCard openDelay={250} closeDelay={100} position="bottom-start" withArrow shadow="md" onOpen={() => setOpened(true)}
      onClose={() => setOpened(false)}>
      <HoverCard.Target>{target}</HoverCard.Target>
      <HoverCard.Dropdown onClick={stopClick}>{opened ? <PersonHoverDetails person={person} /> : null}</HoverCard.Dropdown>
    </HoverCard>
  ) : (
    <Tooltip label={label} withArrow openDelay={250}>
      {target}
    </Tooltip>
  )
  if (!note) return wrapped
  return (
    <Group component="span" gap={6} wrap="nowrap" style={{ minWidth: 0, display: 'inline-flex' }}>
      {wrapped}
      {note}
    </Group>
  )
}
