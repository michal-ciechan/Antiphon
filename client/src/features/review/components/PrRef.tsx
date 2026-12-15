import { Anchor, Badge, Group, HoverCard, Stack, Text } from '@mantine/core'
import type { MouseEvent } from 'react'
import { TbExternalLink } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunStatus } from '../../../api/reviewEngine'
import { prStateOf, prRefText, prUrlOf, type PrRefTarget, type PrState } from './prLinks'

const STATE_COLOR: Record<PrState, string> = { open: 'teal', draft: 'gray', merged: 'grape', closed: 'red' }

/**
 * GitHub #286: one `repo#number` reference. A link to the PR on the code host in a new tab, with a hover card (title, author, state,
 * base/head, and the Antiphon run when one is named). A click on it never reaches the row it sits in, so the row still opens the run.
 */
export function PrRef({
  pr,
  runId,
  status,
  full = false,
  size = 'xs',
  c = 'dimmed',
}: {
  pr: PrRefTarget
  runId?: string | null
  status?: ReviewRunStatus | null
  full?: boolean
  size?: 'xs' | 'sm'
  c?: string
}) {
  const text = prRefText(pr, full)
  const url = prUrlOf(pr)
  if (!url)
    return (
      <Text span size={size} ff="monospace" c={c} style={{ whiteSpace: 'nowrap' }} data-testid="pr-ref">
        {text}
      </Text>
    )
  const stop = (e: MouseEvent) => e.stopPropagation()
  const state = prStateOf(status, pr.isDraft)
  return (
    <HoverCard openDelay={300} closeDelay={150} withArrow shadow="md" position="bottom-start" withinPortal>
      <HoverCard.Target>
        <Anchor
          href={url}
          target="_blank"
          rel="noopener noreferrer"
          size={size}
          ff="monospace"
          c={c}
          underline="hover"
          style={{ whiteSpace: 'nowrap' }}
          onClick={stop}
          onAuxClick={stop}
          data-testid="pr-ref"
        >
          {text}
        </Anchor>
      </HoverCard.Target>
      <HoverCard.Dropdown maw={360} onClick={stop}>
        <Stack gap={4} data-testid="pr-ref-card">
          {pr.title && (
            <Text size="sm" fw={600} lh={1.3}>
              {pr.title}
            </Text>
          )}
          <Group gap={6} wrap="wrap">
            {pr.prNumber !== null && (
              <Badge size="xs" variant="light" color={STATE_COLOR[state]} data-testid="pr-ref-state">
                {state}
              </Badge>
            )}
            {pr.authorLogin && (
              <Text size="xs" c="dimmed">
                @{pr.authorLogin}
              </Text>
            )}
          </Group>
          {pr.baseRef && pr.headRef && (
            <Text size="xs" ff="monospace" c="dimmed">
              {pr.baseRef} ← {pr.headRef}
            </Text>
          )}
          <Group gap={10} wrap="wrap">
            <Anchor href={url} target="_blank" rel="noopener noreferrer" size="xs">
              <Group gap={2} wrap="nowrap">
                {pr.prNumber !== null ? 'Open the pull request' : 'Open the compare view'} <TbExternalLink size={11} />
              </Group>
            </Anchor>
            {runId && (
              <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}`} size="xs">
                Open the review run
              </Anchor>
            )}
          </Group>
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  )
}
