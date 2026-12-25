import { ActionIcon, Button, Checkbox, Group, Popover, Stack, Text } from '@mantine/core'
import { useState, type MouseEvent } from 'react'
import { TbDownload } from 'react-icons/tb'
import { ALL_REVIEW_DOWNLOAD_KINDS, REVIEW_DOWNLOAD_KINDS, reviewDownloadUrl, type ReviewDownloadKind, type ReviewDownloadTarget } from './reviewDownload'

const ALL: ReviewDownloadKind[] = [...ALL_REVIEW_DOWNLOAD_KINDS]
const STORAGE_KEY = 'antiphon.review.download.include'

function readChoice(): ReviewDownloadKind[] {
  try {
    const stored = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? 'null') as unknown
    if (Array.isArray(stored)) {
      const kinds = ALL.filter((kind) => stored.includes(kind))
      if (kinds.length > 0) return kinds
    }
  } catch {
    // an unreadable choice falls back to everything
  }
  return ALL
}

function saveChoice(kinds: ReviewDownloadKind[]) {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(kinds))
  } catch {
    // storage may be unavailable; the choice then lasts for this menu only
  }
}

/**
 * A download control for any part of a review run: a step, one agent's execution, a fan-out group, a workflow section, an
 * iteration or the whole run. It opens a picker of what to put in the zip (inputs, outputs, transcripts, trace, decisions
 * and logic); the last choice is remembered. Clicks inside never reach the node or row it sits on.
 */
export function ReviewDownloadMenu({
  runId,
  target,
  label,
  variant = 'icon',
  buttonText = 'Download',
  buttonSize = 'xs',
  defaultOpened = false,
  testId,
}: {
  runId: string
  target: ReviewDownloadTarget
  /** What is downloaded, as the picker and the accessible name say it: "reviewer · security", "the whole run". */
  label: string
  variant?: 'icon' | 'button'
  buttonText?: string
  buttonSize?: 'xs' | 'compact-xs'
  defaultOpened?: boolean
  testId?: string
}) {
  const [opened, setOpened] = useState(defaultOpened)
  const [include, setInclude] = useState<ReviewDownloadKind[]>(readChoice)
  const choose = (kinds: ReviewDownloadKind[]) => {
    setInclude(kinds)
    if (kinds.length > 0) saveChoice(kinds)
  }
  const toggle = (event: MouseEvent) => {
    event.stopPropagation()
    setOpened((open) => !open)
  }
  return (
    <Popover opened={opened} onChange={setOpened} position="bottom-end" withArrow shadow="md" width={320} trapFocus returnFocus>
      <Popover.Target>
        {variant === 'icon' ? (
          <ActionIcon
            variant="subtle"
            color="gray"
            size="sm"
            className="nodrag nopan"
            aria-label={`Download ${label}`}
            title={`Download ${label}`}
            aria-expanded={opened}
            onClick={toggle}
            data-testid={testId}
          >
            <TbDownload size={14} />
          </ActionIcon>
        ) : (
          <Button size={buttonSize} variant="default" leftSection={<TbDownload size={buttonSize === 'xs' ? 14 : 12} />} aria-label={`Download ${label}`} aria-expanded={opened}
            onClick={toggle} data-testid={testId}>
            {buttonText}
          </Button>
        )}
      </Popover.Target>
      <Popover.Dropdown onClick={(event) => event.stopPropagation()} className="nodrag nopan">
        <Stack gap={8} role="group" aria-label={`What to download for ${label}`}>
          <Text size="xs" fw={700}>Download {label}</Text>
          <Checkbox.Group value={include} onChange={(value) => choose(ALL.filter((kind) => value.includes(kind)))}>
            <Stack gap={6}>
              {REVIEW_DOWNLOAD_KINDS.map((kind) => (
                <Checkbox key={kind.value} size="xs" value={kind.value} label={kind.label} description={kind.description} />
              ))}
            </Stack>
          </Checkbox.Group>
          <Group justify="space-between" wrap="nowrap">
            <Button size="compact-xs" variant="subtle" color="gray" onClick={() => choose(include.length === ALL.length ? [] : ALL)}>
              {include.length === ALL.length ? 'Clear' : 'Select all'}
            </Button>
            {include.length > 0 ? (
              <Button size="compact-xs" component="a" href={reviewDownloadUrl(runId, target, include)} download
                leftSection={<TbDownload size={12} />} onClick={() => setOpened(false)} data-testid={testId ? `${testId}-zip` : undefined}>
                Download zip
              </Button>
            ) : (
              <Button size="compact-xs" disabled leftSection={<TbDownload size={12} />}>Download zip</Button>
            )}
          </Group>
          <Text size="10px" c="dimmed">
            One zip with a manifest.json. Parts the retention policy did not keep are listed there with the reason.
          </Text>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}
