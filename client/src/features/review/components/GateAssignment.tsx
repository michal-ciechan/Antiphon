import { Group } from '@mantine/core'
import type { QueueItemStatus } from '../../../api/reviewEngine'
import type { PersonRoom } from '../../../shared/people/peopleDisplay'
import { PersonChip } from './PersonChip'
import { QueueStatusBadge } from './ReviewBadges'
import { gateStatusAddsInfo } from '../reviewFormat'

/**
 * GitHub #287: who a gate is assigned to, said once. The person chip already reads "Unassigned" or names the assignee, so the
 * status badge shows only when it says more than that (in progress, done, or a status that disagrees with the assignment).
 */
export function GateAssignment({ login, displayName, status, room = 'medium' }: {
  login: string | null
  displayName: string | null
  status: QueueItemStatus
  room?: PersonRoom
}) {
  return (
    <Group gap={4} wrap="wrap" data-testid="gate-assignment">
      <PersonChip login={login} displayName={displayName} size="xs" room={room} />
      {gateStatusAddsInfo(status, login) && <QueueStatusBadge status={status} />}
    </Group>
  )
}
