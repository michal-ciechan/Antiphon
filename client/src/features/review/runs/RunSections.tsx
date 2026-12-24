import { ActionIcon, Badge, Box, Button, Collapse, Group, Paper, Stack, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { Fragment, useState, type ReactNode } from 'react'
import { TbChevronDown, TbChevronRight, TbEyeOff } from 'react-icons/tb'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { splitIgnored, type IgnoredMode, type SectionView } from '../queue/queueSections'
import { IgnoredModeControl } from '../components/RunIgnore'
import { useIgnoreRun } from '../useReview'
import { claimedBy, evalGroups, type RunSections, type TeamSection } from './runSectionModel'
import { byQueuePosition } from '../components/queuePosition'
import { CostText } from '../components/CostText'
import { RunLine } from './RunLine'
import { byMine, byNeed, LATE_MINUTES, partInMine, useRunLines, waitOf, type RunPart } from './runLineModel'
import lineClasses from './RunLine.module.css'

/** One section on screen: its key (in the URL and the remembered choices), title, count and body. */
interface SectionBlock {
  key: string
  title: string
  count: number
  color: string
  testId: string
  body: ReactNode
  hint?: string
  /** GitHub #344: how many of the section's runs the viewer ignores (left out of `count` and the body while the section hides them) */
  ignored?: number
  /** How many wait longer than 4 working hours. */
  late?: number
}

/**
 * GitHub #226, #281, #285, #361: the runs list in sections, in the configured order: "Mine: waiting for me", "Mine: waiting for
 * approval", one "Waiting for <team>" per team of the viewer's, one per other team (collapsed), "Unauthored or unowned" (no owner team or
 * an unresolved author, each row saying how to fix it), then by state: "Awaiting fixes", "Running", "Queued", "Failed" (each row says the
 * step or the reason), "Evals and dry runs" (by eval and variant, with their cost), "Everything else" and "Finished". A run is in one
 * section only; the configured and own sections (GitHub #281) are filters above the list, not sections in it. Each section shows its
 * count and how many are late, collapses, and can be hidden with its runs; the hidden ones are listed at the bottom to show again.
 * The waiting times come from a RunLinesProvider around it.
 */
export function RunSectionsView({
  builtIn,
  view,
  login,
  rest,
}: {
  builtIn: RunSections
  view: SectionView
  login: string
  /** Draws "Everything else" another way (the board); without it, rows like every other section. */
  rest?: (runs: ReviewRunSummaryDto[]) => ReactNode
}) {
  // GitHub #344: each section hides the viewer's ignored PRs, shows them dimmed, or lists only them (remembered per section).
  const lines = useRunLines()
  const late = (runs: ReviewRunSummaryDto[]) =>
    runs.filter((run) => waitOf(run, run.openGate ? lines.items.get(run.openGate.id) : undefined, lines.now).tone === 'late').length
  const part = (key: string, runs: ReviewRunSummaryDto[]) => splitIgnored(runs, (run) => run, view.ignoredMode(key))
  const teamBlocks = (teams: TeamSection[], prefix: string, color: string, testId: string, hint?: string) =>
    teams.map((team) => {
      const key = `${prefix}:${team.team.replace(/^@/, '').toLowerCase()}`
      const { shown, ignored } = part(key, team.runs)
      return {
        key, title: `Waiting for ${team.team}`, count: shown.length, ignored, color, testId,
        hint, body: <SectionRows runs={shown} login={login} split empty="" />, late: late(shown),
      }
    })
  const simple = (key: Exclude<keyof RunSections, 'teams' | 'otherTeams'>, color: string, body: (runs: ReviewRunSummaryDto[]) => ReactNode,
    hint?: string): SectionBlock[] => {
    const { shown, ignored } = part(key, builtIn[key])
    return [
      { key, title: view.sections.find((s) => s.builtIn === key)?.name ?? key, count: shown.length, ignored, color,
        testId: `review-run-section-${key}`, body: body(shown), hint, late: late(shown) },
    ]
  }
  const blocks: SectionBlock[] = view.sections.flatMap((section): SectionBlock[] => {
    switch (section.builtIn) {
      case 'me':
        return simple('me', 'pink', (runs) => <SectionRows runs={byMine(runs, login)} login={login} partOf={(run) => partInMine(run, login)} empty="Nothing waits on you." />)
      case 'my-prs': {
        // GitHub #288: who each of the viewer's own PRs waits on.
        const { shown, ignored } = part('my-prs', builtIn.myPrs)
        return [
          {
            key: 'my-prs', title: section.name, count: shown.length, ignored, color: 'grape', testId: 'review-run-section-my-prs', late: late(shown),
            body: <SectionRows runs={shown} login={login} split empty="None of your PRs waits on anyone." />,
          },
        ]
      }
      case 'teams':
        return teamBlocks(builtIn.teams, 'team', 'orange', 'review-run-section-team')
      case 'other-teams':
        return teamBlocks(builtIn.otherTeams, 'other-team', 'grape', 'review-run-section-other-team', 'an owner team you are not in')
      case 'anyone':
        // GitHub #361: each row says what is missing (the author, the owner team) and how to fix it.
        return simple('anyone', 'yellow', (runs) => (
          <SectionRows runs={runs} login={login} empty="No run waits on a person without an owner or a resolved author." split
            partOf={() => 'unowned'} />
        ))
      case 'fixes':
        return simple('fixes', 'violet', (runs) => <SectionRows runs={runs} login={login} empty="" />,
          'Waiting for the author to push or recheck, by author')
      case 'running':
        return simple('running', 'blue', (runs) => <SectionRows runs={runs} login={login} empty="" />)
      case 'queued':
        // GitHub #293: in the executor's order, each with what it waits for.
        return simple('queued', 'gray', (runs) => <SectionRows runs={byQueuePosition(runs)} login={login} empty="" />)
      case 'failed':
        return simple('failed', 'red', (runs) => <SectionRows runs={runs} login={login} empty="" />)
      case 'evals':
        return simple('evals', 'cyan', (runs) => <EvalRows runs={runs} login={login} />, 'By eval and variant; never in the live sections')
      case 'finished':
        return simple('finished', 'gray', (runs) => <SectionRows runs={runs} login={login} empty="" />, 'Merged, closed or skipped')
      case 'rest':
        return simple('rest', 'gray', (runs) => (rest ? rest(runs) : <SectionRows runs={runs} login={login} empty="" />), 'Waiting on the bot, for checks, or approved')
      default:
        return []
    }
  })
  // GitHub #344: everything the viewer ignores, once, to un-ignore from one place.
  const mineIgnored = new Map<string, ReviewRunSummaryDto>()
  for (const run of [
    ...builtIn.me, ...builtIn.myPrs, ...builtIn.teams.flatMap((t) => t.runs), ...builtIn.otherTeams.flatMap((t) => t.runs), ...builtIn.anyone,
    ...builtIn.fixes, ...builtIn.running, ...builtIn.queued, ...builtIn.failed, ...builtIn.evals, ...builtIn.rest, ...builtIn.finished,
  ])
    if (run.ignoredByMe) mineIgnored.set(run.id, run)
  return (
    <Stack gap="sm" data-testid="review-run-sections">
      <SectionBlocks blocks={blocks} view={view} />
      <IgnoredByMe runs={[...mineIgnored.values()]} login={login} />
    </Stack>
  )
}

/** GitHub #344: "Ignored by me (N)" at the bottom of the sections; it expands to the ignored PRs, each with Un-ignore. */
function IgnoredByMe({ runs, login }: { runs: ReviewRunSummaryDto[]; login: string }) {
  const [opened, setOpened] = useState(false)
  if (runs.length === 0) return null
  return (
    <Box data-testid="review-ignored-by-me">
      <UnstyledButton onClick={() => setOpened(!opened)} aria-expanded={opened} data-testid="review-ignored-by-me-toggle">
        <Group gap={6}>
          {opened ? <TbChevronDown size={12} /> : <TbChevronRight size={12} />}
          <Text size="xs" c="dimmed">
            Ignored by me ({runs.length})
          </Text>
        </Group>
      </UnstyledButton>
      <Collapse in={opened}>
        <Box mt={4}>
          <SectionRows runs={runs} login={login} empty="" />
        </Box>
      </Collapse>
    </Box>
  )
}

/** The shown sections in order, then the hidden ones as one line of buttons that show them again. */
function SectionBlocks({ blocks, view }: { blocks: SectionBlock[]; view: SectionView }) {
  const keys = blocks.map((b) => b.key)
  const hidden = blocks.filter((b) => view.isHidden(b.key))
  return (
    <>
      {blocks
        .filter((b) => !view.isHidden(b.key))
        .map((b) => (
          <SectionPaper key={b.key} block={b} collapsed={view.isCollapsed(b.key)} onCollapse={(closed) => view.setCollapsed(b.key, closed, keys)}
            onHide={() => view.setHidden(b.key, true, keys)}
            ignoredMode={view.ignoredMode(b.key)} onIgnoredMode={(mode) => view.setIgnoredMode(b.key, mode)} />
        ))}
      {hidden.length > 0 && (
        <Group gap={6} data-testid="review-sections-hidden">
          <Text size="xs" c="dimmed">
            Hidden:
          </Text>
          {hidden.map((b) => (
            <Tooltip key={b.key} label="Show this section again">
              <Button size="compact-xs" variant="subtle" color="gray" onClick={() => view.setHidden(b.key, false, keys)}
                data-testid="review-sections-show" data-key={b.key}>
                {b.title} · {b.count}
              </Button>
            </Tooltip>
          ))}
        </Group>
      )}
    </>
  )
}

function SectionPaper({
  block,
  collapsed,
  onCollapse,
  onHide,
  ignoredMode,
  onIgnoredMode,
}: {
  block: SectionBlock
  collapsed: boolean
  onCollapse: (collapsed: boolean) => void
  onHide: () => void
  ignoredMode: IgnoredMode
  onIgnoredMode: (mode: IgnoredMode) => void
}) {
  const ignored = block.ignored ?? 0
  return (
    <Paper withBorder radius="md" p="xs" data-testid={block.testId} data-key={block.key}>
      <Group gap="xs" wrap="nowrap">
        <UnstyledButton onClick={() => onCollapse(!collapsed)} style={{ flex: 1 }} aria-expanded={!collapsed}>
          <Group gap="xs" wrap="nowrap">
            {collapsed ? <TbChevronRight size={14} /> : <TbChevronDown size={14} />}
            <Text fw={600} size="sm">
              {block.title}
            </Text>
            <Badge size="sm" variant="light" color={block.color} data-testid="review-run-section-count">
              {block.count}
            </Badge>
            {/* GitHub #344: the viewer's ignored PRs this section leaves out. */}
            {ignoredMode === 'hide' && ignored > 0 && (
              <Text size="xs" c="dimmed" data-testid="review-run-section-ignored">
                (+{ignored} ignored)
              </Text>
            )}
            {(block.late ?? 0) > 0 && (
              <Tooltip label={`${block.late} waiting longer than ${LATE_MINUTES / 60} working hours`}>
                <Text size="xs" c="danger.4" style={{ whiteSpace: 'nowrap' }} data-testid="review-run-section-late">{block.late} late</Text>
              </Tooltip>
            )}
            {block.hint && (
              <Text size="xs" c="dimmed" lineClamp={1}>
                {block.hint}
              </Text>
            )}
          </Group>
        </UnstyledButton>
        {(ignored > 0 || ignoredMode !== 'hide') && <IgnoredModeControl mode={ignoredMode} onChange={onIgnoredMode} title={block.title} />}
        <Tooltip label="Hide this section and its runs">
          <ActionIcon size="sm" variant="subtle" color="gray" onClick={onHide} aria-label={`Hide ${block.title}`} data-testid="review-run-section-hide">
            <TbEyeOff size={14} />
          </ActionIcon>
        </Tooltip>
      </Group>
      <Collapse in={!collapsed}>
        <Box mt="xs">{block.body}</Box>
      </Collapse>
    </Paper>
  )
}

/** GitHub #285: the eval and dry runs by eval (suite) and variant, each with its count and total cost. */
function EvalRows({ runs, login }: { runs: ReviewRunSummaryDto[]; login: string }) {
  if (runs.length === 0) return null
  return (
    <Stack gap="xs">
      {evalGroups(runs).map((group) => (
        <Box key={group.key} data-testid="review-run-eval-group" data-key={group.key}>
          <Group gap="xs">
            <Text size="xs" fw={600}>
              {group.title}
            </Text>
            <Text size="xs" c="dimmed">
              {group.runs.length} {group.runs.length === 1 ? 'run' : 'runs'} ·
            </Text>
            <CostText usd={group.costUsd} dimmed />
          </Group>
          <SectionRows runs={group.runs} login={login} empty="" />
        </Box>
      ))}
    </Stack>
  )
}

function SectionRows({
  runs: given,
  login,
  empty,
  split = false,
  partOf,
}: {
  runs: ReviewRunSummaryDto[]
  login: string
  empty: string
  /** What nobody has taken first, apart from what somebody has. */
  split?: boolean
  partOf?: (run: ReviewRunSummaryDto) => RunPart
}) {
  const lines = useRunLines()
  const runs = split ? byNeed(given) : given
  const ignore = useIgnoreRun(login)
  // GitHub #344: rows picked for a bulk Ignore or Un-ignore (a checkbox each; shift-click picks the rows between).
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [anchor, setAnchor] = useState<number | null>(null)
  const picked = runs.filter((run) => selected.has(run.id))
  const both = split && runs.some((run) => claimedBy(run)) && runs.some((run) => !claimedBy(run))
  if (runs.length === 0)
    return empty ? (
      <Text size="xs" c="dimmed">
        {empty}
      </Text>
    ) : null
  const pick = (index: number, on: boolean, range: boolean) => {
    const next = new Set(selected)
    const [from, to] = range && anchor !== null ? [Math.min(anchor, index), Math.max(anchor, index)] : [index, index]
    for (let i = from; i <= to; i++) {
      if (on) next.add(runs[i].id)
      else next.delete(runs[i].id)
    }
    setSelected(next)
    setAnchor(index)
  }
  const bulk = (on: boolean) => {
    for (const run of picked) if (!!run.ignoredByMe !== on) ignore.mutate({ runId: run.id, ignore: on })
    setSelected(new Set())
  }
  return (
    <>
      {picked.length > 0 && (
        <Group gap="xs" mb={4} data-testid="review-run-bulk">
          <Text size="xs">{picked.length} selected</Text>
          <Button size="compact-xs" variant="light" onClick={() => bulk(true)} data-testid="review-run-bulk-ignore">
            Ignore
          </Button>
          <Button size="compact-xs" variant="light" color="gray" onClick={() => bulk(false)} data-testid="review-run-bulk-unignore">
            Un-ignore
          </Button>
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setSelected(new Set())}>
            Clear
          </Button>
        </Group>
      )}
      <Box className={lineClasses.root}>
        {runs.map((run, index) => {
          const taken = !!claimedBy(run)
          const starts = index === 0 || taken !== !!claimedBy(runs[index - 1])
          return (
            <Fragment key={run.id}>
              {both && starts && (
                <Text size="xs" c="dimmed" className={lineClasses.split}>{taken ? 'Taken' : 'Nobody has taken these'}</Text>
              )}
              <RunLine run={run} part={partOf?.(run) ?? null} item={run.openGate ? lines.items.get(run.openGate.id) : undefined} login={login}
                now={lines.now} picked={selected.has(run.id)} onPick={(shift) => pick(index, !selected.has(run.id), shift)} />
            </Fragment>
          )
        })}
      </Box>
    </>
  )
}
