import { Alert, Box, Button, Group, Text } from '@mantine/core'
import { TbCloudOff, TbInfoCircle, TbRefresh } from 'react-icons/tb'
import type { FindingEventDto, ReviewFindingDto } from '../../../../api/reviewEngine'
import { RenderedMarkdown } from '../../../../shared/RenderedMarkdown'
import { PersonChip } from '../../components/PersonChip'
import { SyncBadge } from '../../components/ReviewBadges'
import { isNoAccessNote, isPermissionIssue, SYNC_PERMISSION_FIX, syncIssueAttempts, syncIssueSummary } from '../../components/syncIssueText'
import { ACTION_META, REASON_META, SCOPE_META } from '../../reviewMeta'
import { fmtAgo } from '../../reviewFormat'
import { useRetryFindingSync } from '../../useReview'
import { ReplyIntentLine } from './ReplyIntentLine'
import { STOPPED_WORDS } from './retryWords'
import { ViaByoaMark } from '../../../byoa/ViaByoaMark'


export function EventRow({ e, now, finding }: { e: FindingEventDto; now: number; finding: ReviewFindingDto }) {
  const m = ACTION_META[e.action]
  const detail = [
    e.reasonCategory ? REASON_META[e.reasonCategory].label.toLowerCase() : null,
    e.scope && e.scope !== 'Instance' ? `scope: ${SCOPE_META[e.scope].label.toLowerCase()}` : null,
  ].filter(Boolean)
  return (
    <Box py={4} style={{ borderBottom: '1px solid var(--mantine-color-dark-5)' }}>
      <Group gap={6} wrap="nowrap" justify="space-between">
        <Group gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
          <PersonChip login={e.actorLogin} displayName={e.actorDisplayName} size="xs" room="wide" />
          <ViaByoaMark via={e.viaByoa} />
          {e.action !== 'Reply' && (
            <Text size="xs" c={`${m.color}.4`} fw={600} style={{ whiteSpace: 'nowrap' }}>
              {m.label}
              {detail.length > 0 && ` (${detail.join(', ')})`}
            </Text>
          )}
        </Group>
        <Group gap={6} wrap="nowrap">
          <SyncBadge state={e.syncState} issue={e.syncIssue} />
          <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
            {fmtAgo(e.createdAt, now)}
          </Text>
        </Group>
      </Group>
      {e.text && (
        <Box fz="xs" pl={24} style={{ overflowWrap: 'anywhere' }}>
          <RenderedMarkdown>{e.text}</RenderedMarkdown>
        </Box>
      )}
      {e.intent && <ReplyIntentLine runId={finding.runId} findingId={finding.id} event={e} />}
    </Box>
  )
}


/**
 * GitHub #363: a failed sync names the operation (reply not posted, or reply posted and the thread not
 * resolved), the reason, the kind and the last attempt, and what fixes a permission problem. "Retry now"
 * calls the finding's sync retry route; Refresh does not retry. A NoAccess skip on a synced finding is a quiet note.
 */
export function SyncIssueAlert({ finding: f }: { finding: ReviewFindingDto }) {
  const retry = useRetryFindingSync(f.runId)
  const issue = f.syncIssue ?? null
  const fix = issue && isPermissionIssue(issue) ? SYNC_PERMISSION_FIX : null
  const attempts = issue ? syncIssueAttempts(issue) : ''
  if (f.syncState !== 'Failed') {
    if (!issue || !isNoAccessNote(issue)) return null
    return (
      <Alert color="gray" variant="light" p={8} icon={<TbInfoCircle size={16} />} data-testid="review-finding-sync-note">
        <Text size="xs">{issue.message?.trim() || 'Reply posted; the thread was not resolved because the reviewer account has read access.'}</Text>
        <Text size="xs" mt={2}>
          {SYNC_PERMISSION_FIX}
        </Text>
      </Alert>
    )
  }
  return (
    <Alert
      color="warning"
      variant="light"
      p={8}
      icon={<TbCloudOff size={16} />}
      data-testid="review-finding-sync-failed"
      title={<Text size="xs" fw={700}>{issue?.operation === 'resolve' ? 'On the code host, but the thread is not resolved' : 'Saved in Antiphon, not yet on the code host'}</Text>}
    >
      <Text size="xs">
        {issue && issue.operation !== null
          ? syncIssueSummary(issue, 'The reply was not posted')
          : 'The last sync to the code host failed and no reason was recorded.'}
      </Text>
      {attempts && (
        <Text size="xs" c="dimmed" mt={2} data-testid="review-finding-sync-attempts">
          {attempts}
        </Text>
      )}
      {fix && (
        <Text size="xs" mt={2} fw={600}>
          {fix}
        </Text>
      )}
      <Text size="xs" mt={2}>
        {STOPPED_WORDS}
      </Text>
      <Button
        mt={6}
        size="compact-xs"
        variant="light"
        color="warning"
        leftSection={<TbRefresh size={12} />}
        loading={retry.isPending}
        onClick={() => retry.mutate(f.id)}
        data-testid="review-finding-sync-retry"
      >
        Retry now
      </Button>
    </Alert>
  )
}
