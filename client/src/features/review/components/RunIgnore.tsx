import { ActionIcon, Badge, Button, Group, Popover, SegmentedControl, Stack, Text, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbEye, TbEyeOff } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import type { IgnoredMode } from '../queue/queueSections'
import { fmtAgo } from '../reviewFormat'
import { useNow } from '../useNow'
import { useIgnoreRun, useReviewMe } from '../useReview'
import classes from './RunIgnore.module.css'

/**
 * GitHub #344: Ignore (or Un-ignore) the run's pull request for the signed-in person only: it leaves their sections (every run and round of
 * that pull request) and stays visible to everyone else. On a row it is an icon shown on hover or focus; `withLabel` makes it a button.
 */
export function IgnoreButton({ run, login, withLabel = false }: { run: ReviewRunSummaryDto; login: string; withLabel?: boolean }) {
  const ignore = useIgnoreRun(login)
  const ignored = !!run.ignoredByMe
  const label = ignored ? 'Un-ignore' : 'Ignore'
  const tip = ignored
    ? 'Stop ignoring this PR: it comes back to your sections.'
    : 'Ignore this PR: it leaves your sections, for you only (others still see it). Key: I on a focused row.'
  const toggle = () => ignore.mutate({ runId: run.id, ignore: !ignored })
  if (withLabel)
    return (
      <Tooltip label={tip} multiline w={280}>
        <Button size="compact-sm" variant="light" color="gray" leftSection={ignored ? <TbEye size={14} /> : <TbEyeOff size={14} />}
          loading={ignore.isPending} onClick={toggle} data-testid="review-run-ignore" data-ignored={ignored}>
          {label}
        </Button>
      </Tooltip>
    )
  return (
    <Tooltip label={tip} multiline w={280}>
      <ActionIcon size="sm" variant="subtle" color="gray" className={classes.rowAction} data-ignored={ignored} aria-label={`${label} ${run.subject.title}`}
        onClick={toggle} data-testid="review-run-ignore">
        {ignored ? <TbEye size={14} /> : <TbEyeOff size={14} />}
      </ActionIcon>
    </Tooltip>
  )
}

/**
 * GitHub #344: a small muted "N ignores" chip (nothing when no one ignores the pull request); hovering or focusing it lists who ignored it
 * and when.
 */
export function IgnoresChip({ run }: { run: ReviewRunSummaryDto }) {
  const [opened, setOpened] = useState(false)
  const now = useNow()
  const count = run.ignoreCount ?? 0
  if (count === 0) return null
  return (
    <Popover opened={opened} position="bottom-start" withArrow shadow="md">
      <Popover.Target>
        <Badge size="xs" variant="outline" color="gray" tt="none" tabIndex={0} style={{ cursor: 'default' }}
          onMouseEnter={() => setOpened(true)} onMouseLeave={() => setOpened(false)} onFocus={() => setOpened(true)} onBlur={() => setOpened(false)}
          aria-label={`${count} ${count === 1 ? 'person ignores' : 'people ignore'} this PR`} data-testid="review-run-ignores">
          {count} {count === 1 ? 'ignore' : 'ignores'}
        </Badge>
      </Popover.Target>
      <Popover.Dropdown data-testid="review-run-ignores-list">
        <Stack gap={4}>
          <Text size="xs" fw={600}>
            Ignored by
          </Text>
          {(run.ignoredBy ?? []).map((person) => (
            <Group key={person.login} gap={6} wrap="nowrap">
              <UserAvatar login={person.login} displayName={person.displayName} size="xs" withName link={false} />
              <Text size="xs" c="dimmed">
                {fmtAgo(person.at, now)}
              </Text>
            </Group>
          ))}
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/** GitHub #344: the viewer's ignore no longer holds (Review:Queue:IgnoreUntil), and why: "back: you were assigned". */
export function IgnoreBackBadge({ run }: { run: ReviewRunSummaryDto }) {
  if (!run.ignoreBack) return null
  return (
    <Tooltip label="You ignored this PR; it came back to your sections. Ignore it again to hide it.">
      <Badge size="xs" variant="light" color="yellow" tt="none" data-testid="review-run-ignore-back">
        back: {run.ignoreBack}
      </Badge>
    </Tooltip>
  )
}

/** GitHub #344: a section's view of the viewer's ignored PRs: hide them (the default), show them dimmed, or list only them. */
export function IgnoredModeControl({ mode, onChange, title }: { mode: IgnoredMode; onChange: (mode: IgnoredMode) => void; title: string }) {
  return (
    <SegmentedControl size="xs" value={mode} onChange={(value) => onChange(value as IgnoredMode)} aria-label={`Ignored PRs in ${title}`}
      data-testid="review-section-ignored-mode"
      data={[
        { value: 'hide', label: 'Hide ignored' },
        { value: 'show', label: 'Show ignored' },
        { value: 'only', label: 'Only ignored' },
      ]} />
  )
}

/** GitHub #344: the run page header's Ignore / Un-ignore, with who else ignores the PR and why the viewer's ignore came back. */
export function RunIgnoreControls({ run }: { run: ReviewRunSummaryDto }) {
  const login = useReviewMe().data?.login
  if (!login) return null
  return (
    <Group gap={6} wrap="nowrap" data-testid="review-run-ignore-controls">
      <IgnoreBackBadge run={run} />
      <IgnoresChip run={run} />
      <IgnoreButton run={run} login={login} withLabel />
    </Group>
  )
}
