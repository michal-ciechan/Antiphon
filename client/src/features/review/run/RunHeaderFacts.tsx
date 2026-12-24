import { Anchor, Box, Group, Text, Tooltip } from '@mantine/core'
import { TbAlertTriangle } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { RenderedMarkdown } from '../../../shared/RenderedMarkdown'

/**
 * GitHub #178: the config hash the run recorded and one hash per kind (the layer stamp's, GitHub #177), with the workflow graph and
 * policy hashes; a run with no layer bundle shows its graph and policy hashes alone. Links to the Effective config tab.
 */
export function ConfigHashes({ run }: { run: ReviewRunDetailDto }) {
  const stamp = run.configBundles
  const kinds: [string, string][] = [
    ...Object.entries(stamp?.kinds ?? {}),
    ...(run.workflowHash ? [['graph', run.workflowHash] as [string, string]] : []),
    ...(run.policyHash ? [['policy-stamp', run.policyHash] as [string, string]] : []),
  ]
  if (!stamp?.configHash && kinds.length === 0) return null
  const label = kinds.map(([kind, hash]) => `${kind} ${hash.slice(0, 12)}`).join('\n')
  return (
    <Box data-testid="review-run-config-hash">
      <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
        Config
      </Text>
      <Tooltip multiline w={320} withArrow label={label} style={{ whiteSpace: 'pre-line' }}>
        <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=config`} size="xs" ff="monospace">
          {stamp?.configHash ? stamp.configHash.slice(0, 12) : 'instance only'}
        </Anchor>
      </Tooltip>
      <Group gap={2} wrap="wrap" maw={240}>
        {kinds.map(([kind, hash]) => (
          <Text key={kind} size="10px" c="dimmed" ff="monospace">
            {kind} {hash.slice(0, 6)}
          </Text>
        ))}
      </Group>
    </Box>
  )
}

/**
 * GitHub #233: the cost footer as the PR bodies lay it out: the headline line, then a collapsed block with one bullet per round
 * (newest first, each reviewer group's prefix hit and the calls to look at under it) and the run totals. Nothing for a run without it.
 */
export function RunCostFooter({ run }: { run: ReviewRunDetailDto }) {
  const footer = run.costFooter
  if (!footer) return null
  const items = [...footer.rounds, ...(footer.earlierRounds ? [footer.earlierRounds] : []), footer.totals]
  return (
    <Box fz="xs" data-testid="review-run-cost-footer" style={{ lineHeight: 1.4 }}>
      <RenderedMarkdown>{footer.headline}</RenderedMarkdown>
      <details data-testid="review-run-cost-details">
        <summary style={{ cursor: 'pointer' }}>Cost and cache details</summary>
        <RenderedMarkdown>{items.map((item) => `- ${item}`).join('\n')}</RenderedMarkdown>
      </details>
    </Box>
  )
}

/**
 * GitHub #201: the reviewer calls' agent turns and tool calls, with the largest call and each call called out (capped, or at or over
 * Review:Policy:CostTurnsWarnAt turns) linked to its transcript page. Nothing when no reviewer call counted them.
 */
export function ReviewerActivity({ run }: { run: ReviewRunDetailDto }) {
  const activity = run.reviewerActivity
  if (!activity) return null
  const largest = activity.reviewers.reduce<(typeof activity.reviewers)[number] | null>((max, c) => (max === null || c.turns > max.turns ? c : max), null)
  const tools = Object.entries(activity.tools).map(([name, count]) => `${name} ${count}`).join(', ')
  const label = [
    `${activity.calls} reviewer calls, ${activity.turns} turns, ${activity.toolCalls} tool calls${tools ? ` (${tools})` : ''}`,
    ...(largest ? [`max ${largest.turns} turns: ${largest.group} (iteration ${largest.iteration})`] : []),
    `called out at ${activity.turnsWarnAt > 0 ? `${activity.turnsWarnAt} turns` : 'a cap only'} (Review:Policy:CostTurnsWarnAt)`,
  ].join('\n')
  const flagged = activity.reviewers.filter((c) => c.flagged)
  return (
    <Box maw={260} data-testid="review-run-reviewer-activity">
      <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
        Reviewers
      </Text>
      <Tooltip multiline w={360} withArrow label={label} style={{ whiteSpace: 'pre-line' }}>
        <Text size="xs" ff="monospace">
          {`${activity.turns} turns · ${activity.toolCalls} tools`}
        </Text>
      </Tooltip>
      {flagged.map((c) => (
        <Group key={c.executionId} gap={4} wrap="nowrap" data-testid={`review-run-reviewer-flagged-${c.executionId}`}>
          <TbAlertTriangle size={12} color="var(--mantine-color-orange-5)" />
          <Anchor component={Link} to={c.transcriptUrl} size="xs" target="_blank" rel="noreferrer"
            title={c.cap ? `capped: ${c.cap.reason}` : `${c.turns} turns, at or over ${activity.turnsWarnAt}`}>
            {`${c.group} ${c.turns} turns`}
            {c.fileReads != null ? `, ${c.fileReads} reads` : ''}
            {c.readsOutsidePack != null ? ` (${c.readsOutsidePack} not in pack)` : ''}
            {c.cap ? ', capped' : ''}
          </Anchor>
        </Group>
      ))}
    </Box>
  )
}

