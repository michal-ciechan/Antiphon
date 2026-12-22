import { Group, Text, Tooltip } from '@mantine/core'
import { TbRobot, TbUserQuestion } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { AUTHOR_UNKNOWN, isResolvedAuthor, resolvedAuthorDetails } from '../components/authorResolutionText'

/**
 * Suggestion `initials`: the author, then one small icon when a bot opened the pull request for them (or when nobody could be named).
 * The words that used to be drawn over the initials are in the icon's tooltip.
 */
export function RunAuthor({ run }: { run: ReviewRunSummaryDto }) {
  const s = { ...run.subject, openedByLogin: run.subject.openedByLogin ?? run.subject.authorLogin }
  const unknown = s.authorResolvedBy === AUTHOR_UNKNOWN
  const Icon = unknown ? TbUserQuestion : TbRobot
  const label = unknown ? 'Author unknown' : `Opened by @${s.openedByLogin} for @${s.authorLogin}`
  return (
    <Group gap={5} wrap="nowrap" style={{ minWidth: 0 }} data-testid="review-run-author">
      <UserAvatar login={s.authorLogin} displayName={s.authorDisplayName} size="xs" variant="letters" />
      {isResolvedAuthor(s) && (
        <Tooltip multiline w={320} label={[label, ...resolvedAuthorDetails(s)].join('\n')} style={{ whiteSpace: 'pre-line' }}>
          <Text span c={unknown ? 'yellow.5' : 'grape.4'} style={{ display: 'inline-flex', flexShrink: 0 }} role="img" aria-label={label}
            tabIndex={0}
            data-testid="review-run-author-via">
            <Icon size={14} />
          </Text>
        </Tooltip>
      )}
    </Group>
  )
}
