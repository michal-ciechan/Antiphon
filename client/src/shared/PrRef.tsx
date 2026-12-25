import { Anchor, Badge, Group, Popover, Stack, Text, Tooltip, type MantineSize } from '@mantine/core'
import { useTimeout } from '@mantine/hooks'
import { useEffect, useId, useRef, useState, type FocusEvent, type MouseEvent } from 'react'
import { TbExternalLink, TbListDetails } from 'react-icons/tb'
import { Link } from 'react-router'
import { checkedPrUrl, prLabel, type PrState } from './prLinks'

/** What the details panel shows about the pull request. */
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
 * `details`, hovering or focusing the PR shows the title, author, state and branches. With `runId`, a small icon links to the Antiphon run. Without a `url`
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
  const panelId = useId()
  const summaryId = useId()
  const link = useRef<HTMLAnchorElement>(null)
  const panel = useRef<HTMLDivElement>(null)
  const [opened, setOpened] = useState(false)
  const [hovered, setHovered] = useState(false)
  const { start: queueOpen, clear: cancelOpen } = useTimeout(() => setOpened(true), 300)
  const { start: queueClose, clear: cancelClose } = useTimeout(() => setOpened(false), 100)

  // The optional run icon is part of the hover target, but only the PR and its panel own focus.
  const inside = (node: Element | null) => node && (node === link.current || panel.current?.contains(node))
  const focusEvents = {
    onFocus() {
      cancelOpen()
      cancelClose()
      setOpened(true)
    },
    onBlur(event: FocusEvent) {
      if (!hovered && !inside(event.relatedTarget)) setOpened(false)
    },
  }
  const hoverEvents = {
    onMouseEnter() {
      setHovered(true)
      cancelClose()
      if (!opened) queueOpen()
    },
    onMouseLeave() {
      setHovered(false)
      cancelOpen()
      if (!inside(document.activeElement)) queueClose()
    },
  }

  // Escape also works during the hover delay, when focus can be elsewhere.
  useEffect(() => {
    if (!opened && !hovered) return
    function dismiss(event: KeyboardEvent) {
      if (event.key !== 'Escape') return
      if (panel.current?.contains(document.activeElement)) link.current?.focus()
      cancelOpen()
      cancelClose()
      setHovered(false)
      setOpened(false)
    }
    document.addEventListener('keydown', dismiss)
    return () => document.removeEventListener('keydown', dismiss)
  }, [opened, hovered, cancelOpen, cancelClose])

  const ref = href ? (
    <Anchor ref={link} href={href} target="_blank" rel="noopener noreferrer" size={size} ff="monospace" c={color} onClick={stop}
      {...(details && focusEvents)} aria-expanded={details && opened}
      aria-controls={details && opened ? panelId : undefined} aria-describedby={details && opened ? summaryId : undefined}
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
    <Popover opened={opened} withRoles={false} closeOnEscape={false} position="bottom-start" shadow="md" withinPortal transitionProps={{ duration: 0 }}>
      <Popover.Target>
        <span style={{ display: 'inline-flex' }} {...hoverEvents}>{body}</span>
      </Popover.Target>
      <Popover.Dropdown ref={panel} id={panelId} maw={380} data-testid="pr-ref-card" {...hoverEvents} {...focusEvents}>
        <Stack gap={4} id={summaryId}>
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
        </Stack>
        {href && (
          <Anchor href={href} target="_blank" rel="noopener noreferrer" size="xs" display="inline-block" mt={4} onClick={stop}>
            Open on the code host <TbExternalLink size={10} />
          </Anchor>
        )}
      </Popover.Dropdown>
    </Popover>
  )
}
