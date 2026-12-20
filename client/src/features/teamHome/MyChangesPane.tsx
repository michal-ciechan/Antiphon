import { Anchor, Badge, Group, Paper, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { PrRef } from '../../shared/PrRef'
import { checkedPrUrl } from '../../shared/prLinks'
import { TbGitPullRequest, TbRobot, TbRoute } from 'react-icons/tb'
import { Link } from 'react-router'
import { useMyChanges, type MyChangeDto } from '../../api/changes'
import { changePageLink } from '../../api/flows'
import { StageStrip } from '../flows/StageStrip'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'
import { SendToFixButton } from './SendToFixButton'
import { builtByParts, fixSummary, RUNNING_TASK_STATES, stageLabel, taskLink, waitingOnMeta } from './changeVisuals'

/**
 * GitHub #236: My changes. PRs I authored and PRs my agents built, with stage, who each waits on, open findings, failed checks
 * and "Send agent to fix". Waiting on me comes first.
 */
export function MyChangesPane({ now }: { now: number }) {
  const changes = useMyChanges()
  const items = changes.data?.items ?? []
  return (
    <Stack gap="sm" data-testid="my-changes-pane">
      <Group gap={6}>
        <TbGitPullRequest size={18} />
        <Text fw={700} size="lg">
          My changes
        </Text>
        {items.length > 0 && (
          <Badge size="sm" variant="light" color="gray">
            {items.length}
          </Badge>
        )}
      </Group>
      <Paper withBorder radius="md" p="xs">
        {changes.isLoading ? (
          <Stack gap={6}>
            <Skeleton h={18} />
            <Skeleton h={18} />
          </Stack>
        ) : changes.error ? (
          <Text size="sm" c="red">
            Could not load your changes.
          </Text>
        ) : items.length === 0 ? (
          <Text size="sm" c="dimmed">
            No open changes: nothing you authored or your agents built is in review.
          </Text>
        ) : (
          <Stack gap={8}>
            {items.map((item) => (
              <MyChangeRow key={`${item.repo}#${item.prNumber ?? item.runId}`} item={item} now={now} />
            ))}
          </Stack>
        )}
      </Paper>
    </Stack>
  )
}

export function MyChangeRow({ item, now }: { item: MyChangeDto; now: number }) {
  const waiting = waitingOnMeta(item.waitingOn)
  const fixRunning = !!item.latestFix?.agentTaskStatus && RUNNING_TASK_STATES.has(item.latestFix.agentTaskStatus)
  // CARD-2537: the title links the PR only through a checked URL.
  const prHref = checkedPrUrl(item.repo, item.prNumber, item.url)
  const title = item.runId ? (
    <Anchor component={Link} to={`/reviews/${item.runId}`} size="sm" fw={600} lineClamp={2}>
      {item.title}
    </Anchor>
  ) : prHref ? (
    <Anchor href={prHref} target="_blank" rel="noreferrer" size="sm" fw={600} lineClamp={2}>
      {item.title}
    </Anchor>
  ) : (
    <Text size="sm" fw={600} lineClamp={2}>
      {item.title}
    </Text>
  )
  return (
    <Stack gap={2} data-testid="my-change-row" style={{ borderBottom: '1px solid var(--mantine-color-default-border)', paddingBottom: 6 }}>
      <Group gap={6} wrap="nowrap" align="baseline" style={{ minWidth: 0 }}>
        <span style={{ flexShrink: 0 }}>
          <PrRef repo={item.repo} number={item.prNumber} url={item.url} runId={item.runId} />
        </span>
        {title}
        {item.prNumber && (
          <Tooltip label="Open the change page">
            <Anchor component={Link} to={changePageLink({ repo: item.repo, pr: item.prNumber })} c="dimmed" aria-label="Open the change page" style={{ flexShrink: 0 }}>
              <TbRoute size={13} />
            </Anchor>
          </Tooltip>
        )}
      </Group>
      {item.strip && <StageStrip strip={item.strip} compact />}
      <Group gap={6} wrap="wrap">
        <Tooltip label={item.waitingOnDetail ?? waiting.label} disabled={!item.waitingOnDetail}>
          <Badge size="xs" variant="light" color={waiting.color}>
            {waiting.label}
          </Badge>
        </Tooltip>
        {item.stage && (
          <Badge size="xs" variant="outline" color="gray" tt="none">
            {stageLabel(item.stage)}
          </Badge>
        )}
        {item.openFindings > 0 && (
          <Badge size="xs" variant="light" color={item.openBlockers > 0 ? 'red' : 'orange'}>
            {item.openFindings} open{item.openBlockers > 0 ? ` · ${item.openBlockers} blocker${item.openBlockers === 1 ? '' : 's'}` : ''}
          </Badge>
        )}
        {item.failedChecks.length > 0 && (
          <Tooltip label={item.failedChecks.join(', ')}>
            <Badge size="xs" variant="light" color="red">
              {item.failedChecks.length} failed check{item.failedChecks.length === 1 ? '' : 's'}
            </Badge>
          </Tooltip>
        )}
        {item.pendingChecks > 0 && (
          <Badge size="xs" variant="light" color="yellow">
            {item.pendingChecks} running
          </Badge>
        )}
        {item.builtBy && (
          <Group gap={3} wrap="nowrap">
            <TbRobot size={12} />
            {item.builtBy.taskId ? (
              <Anchor component={Link} to={taskLink(item.builtBy.taskId, item.builtBy.cardId)} size="xs" c="dimmed">
                {builtByParts(item.builtBy).join(' · ')}
              </Anchor>
            ) : (
              <Text size="xs" c="dimmed">
                {builtByParts(item.builtBy).join(' · ')}
              </Text>
            )}
          </Group>
        )}
        <Text size="xs" c="dimmed">
          {formatRelativeAgo(item.updatedAt, now)}
        </Text>
        {item.runId && (item.canFix || fixRunning) && (
          <SendToFixButton runId={item.runId} disabledReason={fixRunning ? 'An agent is already fixing this change.' : null} />
        )}
      </Group>
      {item.latestFix && (
        <Text size="xs" c="dimmed" truncate>
          {fixSummary(item.latestFix)}
        </Text>
      )}
    </Stack>
  )
}
