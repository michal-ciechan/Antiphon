import { Anchor, Badge, Group, Text } from '@mantine/core'
import { TbGitPullRequest } from 'react-icons/tb'
import { Link } from 'react-router'
import { useChangeLinks } from '../../api/changes'
import { stageLabel } from './changeVisuals'

/** GitHub #236: the PRs an agent task or card built, each with its review run's stage. Nothing while there are none. */
export function ChangeLinksLine({ taskId, cardId }: { taskId?: string | null; cardId?: string | null }) {
  const links = useChangeLinks({ taskId, cardId })
  const items = links.data ?? []
  if (items.length === 0) return null
  return (
    <Group gap={6} wrap="wrap" data-testid="change-links">
      <TbGitPullRequest size={14} />
      {items.map((link) => (
        <Group key={`${link.repo}#${link.prNumber}`} gap={4} wrap="nowrap">
          {link.url ? (
            <Anchor href={link.url} target="_blank" rel="noreferrer" size="xs">
              {link.repo}#{link.prNumber}
            </Anchor>
          ) : (
            <Text size="xs">
              {link.repo}#{link.prNumber}
            </Text>
          )}
          {link.runId ? (
            <Anchor component={Link} to={`/reviews/${link.runId}`} size="xs">
              <Badge size="xs" variant="light" color="blue" style={{ cursor: 'pointer' }}>
                review: {stageLabel(link.stage ?? link.status ?? '')}
              </Badge>
            </Anchor>
          ) : (
            <Badge size="xs" variant="light" color="gray">
              no review yet
            </Badge>
          )}
        </Group>
      ))}
    </Group>
  )
}
