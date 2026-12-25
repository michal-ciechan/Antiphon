import { Text } from '@mantine/core'
import type { ReactNode } from 'react'
import type { PersonRoom } from '../../../shared/people/peopleDisplay'
import { UserAvatar } from '../../../shared/people/UserAvatar'

/**
 * A person on the review pages. GitHub #289: the shared compact avatar (alias or icon on their colour; the full name on hover and as the
 * accessible name; a click opens their profile). `withName` keeps the name beside it where there is room. No login reads "Unassigned".
 * GitHub #329: `room` lets the viewer's people display choose the form (avatar, avatar and letters, full name) for the place.
 */
export function PersonChip({
  login,
  displayName,
  size = 'sm',
  note,
  withName = false,
  room,
}: {
  login: string | null
  displayName?: string | null
  size?: 'xs' | 'sm'
  note?: ReactNode
  withName?: boolean
  room?: PersonRoom
}) {
  if (!login)
    return (
      <Text size="xs" c="dimmed" fs="italic">
        Unassigned
      </Text>
    )
  return <UserAvatar login={login} displayName={displayName} size={size} withName={withName} note={note} room={room} />
}
