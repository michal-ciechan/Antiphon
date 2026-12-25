import { Anchor, Badge, Group, Paper, Stack, Text } from '@mantine/core'
import { TbRobot, TbRoute, TbTool } from 'react-icons/tb'
import { Link } from 'react-router'
import { useRunChange } from '../../api/changes'
import { changePageLink } from '../../api/flows'
import { StageStrip } from '../flows/StageStrip'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'
import { SendToFixButton } from './SendToFixButton'
import { builtByParts, fixSummary, taskLink } from './changeVisuals'

/**
 * GitHub #236: on a review run, the change behind it: the agent task and card that built the PR, the fixes sent (who started each,
 * or the repo rule and why) and "Send agent to fix". Hidden for a run with no link, no fixes and nothing to fix.
 */
export function RunChangePanel({ runId, now }: { runId: string; now: number }) {
  const change = useRunChange(runId)
  const data = change.data
  if (!data || data.prNumber === null) return null
  if (!data.builtBy && data.fixes.length === 0 && data.openFindings === 0 && !data.strip) return null
  const builtBy = data.builtBy
  return (
    <Paper withBorder radius="md" p={6} data-testid="run-change-panel">
      <Stack gap={4}>
        {data.strip && (
          <Group gap={6} wrap="nowrap" align="center">
            <StageStrip strip={data.strip} />
            <Anchor component={Link} to={changePageLink({ repo: data.repo, pr: data.prNumber })} size="xs" style={{ flexShrink: 0 }}>
              <Group gap={2} wrap="nowrap">
                <TbRoute size={12} />
                Change page
              </Group>
            </Anchor>
          </Group>
        )}
        <Group justify="space-between" wrap="wrap" gap="xs">
          <Group gap={6} wrap="wrap">
            <TbRobot size={14} />
            {builtBy ? (
              <>
                <Text size="xs">Built by</Text>
                {builtBy.taskId ? (
                  <Anchor component={Link} to={taskLink(builtBy.taskId, builtBy.cardId)} size="xs">
                    {builtByParts(builtBy).join(' · ')}
                  </Anchor>
                ) : builtBy.cardId && builtBy.boardId ? (
                  <Anchor component={Link} to={`/boards/${builtBy.boardId}?card=${builtBy.cardId}`} size="xs">
                    {builtByParts(builtBy).join(' · ')}
                  </Anchor>
                ) : (
                  <Text size="xs">{builtByParts(builtBy).join(' · ')}</Text>
                )}
              </>
            ) : (
              <Text size="xs" c="dimmed">
                Not built by an Antiphon agent
              </Text>
            )}
          </Group>
          <SendToFixButton runId={runId} disabledReason={data.canFix ? null : data.cannotFixReason} />
        </Group>
        {data.fixes.length > 0 && (
          <Stack gap={2} data-testid="run-change-fixes">
            {data.fixes
              .slice()
              .reverse()
              .map((fix) => (
                <Group key={fix.id} gap={6} wrap="nowrap">
                  <TbTool size={12} style={{ flexShrink: 0 }} />
                  <Text size="xs" truncate title={fix.reason}>
                    {fixSummary(fix)}
                  </Text>
                  {fix.automatic && (
                    <Badge size="xs" variant="light" color="cyan" title={fix.reason}>
                      rule
                    </Badge>
                  )}
                  {fix.agentTaskId && (
                    <Anchor component={Link} to={taskLink(fix.agentTaskId)} size="xs" style={{ flexShrink: 0 }}>
                      task
                    </Anchor>
                  )}
                  <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
                    {formatRelativeAgo(fix.createdAt, now)}
                  </Text>
                </Group>
              ))}
          </Stack>
        )}
      </Stack>
    </Paper>
  )
}
