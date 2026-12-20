import { Anchor, Badge, Group, HoverCard, Stack, Text, Tooltip, type MantineSize } from '@mantine/core'
import type { MouseEvent } from 'react'
import { TbExternalLink, TbListDetails } from 'react-icons/tb'
import { Link } from 'react-router'
import { checkedPrUrl, prLabel, type PrState } from './prLinks'

/** What the hover card shows about the pull request. */
export interface PrRefDetails {
  title?: string | null
  author?: string | null
  state?: PrState | null
  baseRef?: string | null
  headRef?: string | null
}

const STATE_COLOR: Record<PrState, string> = { open: 'green', draft: 'gray', merged: 'grape', closed: 'red' }

/**
 * GitHub #286: the one way the client shows a pull request reference. `repo#12` links to the pull request on the code host (a new tab;
 * middle- and Ctrl-click work as on any link) and does not trigger a click on the row around it, so the row still opens the run. With
 * `details`, hovering shows the title, author, state and branches; with `runId`, a small icon links to the Antiphon run. Without a `url`
 * (the code host is not known) the reference is text; a given URL is checked first (CARD-2537, checkedPrUrl). `full` shows
 * `owner/name#12` instead of `name#12`.
 */
export function PrRef({
  repo,
  number,
  url,
  runId,
  details,
  full = false,
  size = 'xs',
  dimmed = true,
}: {
  repo: string
  number: number | null | undefined
  url?: string | null
  runId?: string | null
  details?: PrRefDetails
  full?: boolean
  size?: MantineSize
  dimmed?: boolean
}) {
  const label = prLabel(repo, number, !full)
  // CARD-2537: the given URL only when it is https and names this repo's pull request (else github.com, or text).
  const href = checkedPrUrl(repo, number, url)
  const stop = (e: MouseEvent) => e.stopPropagation()
  const color = dimmed ? 'dimmed' : undefined
  const ref = href ? (
    <Anchor href={href} target="_blank" rel="noopener noreferrer" size={size} ff="monospace" c={color} onClick={stop}
      style={{ whiteSpace: 'nowrap' }} data-testid="pr-ref" data-pr={label}>
      {label}
    </Anchor>
  ) : (
    <Text span size={size} ff="monospace" c={color} style={{ whiteSpace: 'nowrap' }} data-testid="pr-ref" data-pr={label}>
      {label}
    </Text>
  )
  const body = (
    <Group component="span" gap={3} wrap="nowrap" display="inline-flex" style={{ verticalAlign: 'middle' }}>
      {ref}
      {runId && (
        <Tooltip label="Open the Antiphon run">
          <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}`} onClick={stop} c="dimmed" lh={1} display="inline-flex"
            aria-label={`Open the run for ${label}`} data-testid="pr-ref-run">
            <TbListDetails size={12} />
          </Anchor>
        </Tooltip>
      )}
    </Group>
  )
  if (!details) return body
  return (
    <HoverCard openDelay={300} closeDelay={100} position="bottom-start" shadow="md" withinPortal>
      <HoverCard.Target>
        <span style={{ display: 'inline-flex' }}>{body}</span>
      </HoverCard.Target>
      <HoverCard.Dropdown maw={380} data-testid="pr-ref-card">
        <Stack gap={4}>
          <Group gap={6} wrap="nowrap">
            <Text size="xs" ff="monospace">
              {prLabel(repo, number, false)}
            </Text>
            {details.state && (
              <Badge size="xs" variant="light" color={STATE_COLOR[details.state]}>
                {details.state}
              </Badge>
            )}
          </Group>
          {details.title && (
            <Text size="sm" fw={500}>
              {details.title}
            </Text>
          )}
          {details.author && (
            <Text size="xs" c="dimmed">
              by {details.author}
            </Text>
          )}
          {(details.baseRef || details.headRef) && (
            <Text size="xs" ff="monospace" c="dimmed">
              {details.baseRef ?? '?'} ← {details.headRef ?? '?'}
            </Text>
          )}
          {href && (
            <Anchor href={href} target="_blank" rel="noopener noreferrer" size="xs" onClick={stop}>
              Open on the code host <TbExternalLink size={10} />
            </Anchor>
          )}
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  )
}
