import { Group, Text, Tooltip } from '@mantine/core'
import { TbBrandGithub } from 'react-icons/tb'
import type { ReviewHostApprovalNote } from '../../../api/reviewEngine'
import { hostApprovalDecides, hostApprovalText } from './hostApproval'

/** GitHub #334: a person's approval on GitHub that a gate saw: it decided the gate, or is shown beside it. */
export function HostApprovalNote({ note }: { note: ReviewHostApprovalNote | null | undefined }) {
  if (!note) return null
  const decided = hostApprovalDecides(note)
  const color = note.dismissedAt ? 'warning.4' : decided ? 'success.4' : 'blue.3'
  return (
    <Tooltip label={note.reviewId ? `GitHub review ${note.reviewId}, submitted ${new Date(note.submittedAt).toLocaleString()}` : new Date(note.submittedAt).toLocaleString()}>
      <Group gap={4} wrap="nowrap" data-testid="review-gate-host-approval">
        <TbBrandGithub size={12} />
        <Text size="xs" c={color}>
          {hostApprovalText(note)}
        </Text>
      </Group>
    </Tooltip>
  )
}
