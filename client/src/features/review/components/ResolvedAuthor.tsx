import { Badge, Text, Tooltip } from '@mantine/core'
import type { ReviewSubjectDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { AUTHOR_UNKNOWN, isResolvedAuthor, resolvedAuthorDetails } from './authorResolutionText'

/**
 * GitHub #346: beside the author in the run header, how a service account's pull request was attributed: "(via [bot] · requested-by)"
 * when it resolved to a person, "author unknown" when no signal named anyone. The tooltip lists what each signal read.
 */
export function ResolvedAuthorNote({ subject: s }: { subject: ReviewSubjectDto }) {
  if (!isResolvedAuthor(s)) return null
  const label = resolvedAuthorDetails(s).join('\n')
  if (s.openedByLogin === s.authorLogin) {
    const unknown = s.authorResolvedBy === AUTHOR_UNKNOWN
    return (
      <Tooltip multiline w={360} withArrow label={label} style={{ whiteSpace: 'pre-line' }} disabled={label.length === 0}>
        <Badge size="xs" variant="light" color={unknown ? 'gray' : 'grape'} tt="none" data-testid="review-author-resolution">
          {unknown ? 'author unknown' : 'resolved author'}
        </Badge>
      </Tooltip>
    )
  }
  return (
    <Tooltip multiline w={360} withArrow label={label} style={{ whiteSpace: 'pre-line' }}>
      <Text size="xs" c="grape.3" data-testid="review-author-resolution">
        (via <UserAvatar login={s.openedByLogin} size="xs" room="wide" /> · {s.authorResolvedBy ?? 'resolved'})
      </Text>
    </Tooltip>
  )
}

/** GitHub #346: the queue's compact form: "via @bot · requested-by", or "author unknown", with the same tooltip. */
export function ResolvedAuthorTag({ subject: s }: { subject: ReviewSubjectDto }) {
  if (!isResolvedAuthor(s)) return null
  const openedByOther = s.openedByLogin !== s.authorLogin
  const unknown = s.authorResolvedBy === AUTHOR_UNKNOWN
  return (
    <Tooltip multiline w={320} label={resolvedAuthorDetails(s).join('\n') || 'Resolved author'} style={{ whiteSpace: 'pre-line' }}>
      <Text size="10px" c={unknown ? 'dimmed' : 'grape.4'} data-testid="review-author-resolution">
        {openedByOther ? `via @${s.openedByLogin} · ${s.authorResolvedBy ?? 'resolved'}` : unknown ? 'author unknown' : 'resolved author'}
      </Text>
    </Tooltip>
  )
}
