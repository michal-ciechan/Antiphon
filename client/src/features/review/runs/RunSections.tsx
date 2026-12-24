import { UserAvatar } from '../../../shared/people/UserAvatar'
import {
  ActionIcon,
  Anchor,
  Badge,
  Box,
  Button,
  Checkbox,
  Collapse,
  Group,
  Paper,
  Popover,
  Stack,
  Table,
  Text,
  TextInput,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { Fragment, useState, type ReactNode } from 'react'
import { TbChevronDown, TbChevronRight, TbEyeOff, TbLayoutList, TbTrash } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { OwnerChips } from '../components/OwnerChips'
import { GateKindBadge, RunStatusBadge } from '../components/ReviewBadges'
import { invalidQueryMessage } from '../queue/queueFilters'
import { splitIgnored, type IgnoredMode, type QueueSectionDto, type SectionView } from '../queue/queueSections'
import { IgnoreBackBadge, IgnoreButton, IgnoredModeControl, IgnoresChip } from '../components/RunIgnore'
import ignoreClasses from '../components/RunIgnore.module.css'
import { RunPrRef } from '../components/RunPrRef'
import { useAssignGate, useIgnoreKey, useIgnoreRun } from '../useReview'
import { claimedBy, evalGroups, unownedReason, type RunSections, type TeamSection } from './runSectionModel'
import { RunHealthBadge } from '../components/RunHealthBadge'
import { QueuePositionBadge } from '../components/QueuePositionBadge'
import { byQueuePosition } from '../components/queuePosition'
import { CostText } from '../components/CostText'
import { RunAuthor } from './RunAuthor'
import { RunLine } from './RunLine'
import { byMine, byNeed, LATE_MINUTES, partInMine, useRunLines, waitOf, type RunPart } from './runLineModel'
import classes from './RunSections.module.css'
import lineClasses from './RunLine.module.css'

/** One section on screen: its key (in the URL and the remembered choices), title, count and body. */
export interface SectionBlock {
  key: string
  title: string
  count: number
  color: string
  testId: string
  body: ReactNode
  hint?: string
  /** the hint is a query, shown in monospace */
  queryHint?: boolean
  /** the viewer's own section, which they can delete */
  own?: QueueSectionDto
  /** GitHub #344: how many of the section's runs the viewer ignores (left out of `count` and the body while the section hides them) */
  ignored?: number
  /** With the two-line rows: how many wait longer than 4 working hours. */
  late?: number
}

/**
 * GitHub #226, #281, #285, #361: the runs list in sections, in the configured order: the configured and own sections (GitHub #281), "Mine:
 * waiting for me", "Mine: waiting for approval", one "Waiting for <team>" per team of the viewer's (with Pick up), one per other team
 * (collapsed), "Unauthored or unowned" (no owner team or an unresolved author, each row saying how to fix it), then by state: "Awaiting fixes" (by author), "Running" (with the current step), "Queued", "Failed" (with the reason),
 * "Evals and dry runs" (by eval and variant, with their cost), "Everything else" (the grid) and "Finished". A run is in the first section
 * it matches, or every one that repeats; only runs no section took reach the built-in ones. Each section shows its count, collapses, and
 * can be hidden with its runs; the hidden ones are listed at the bottom to show again.
 */
export function RunSectionsView({
  builtIn,
  custom,
  view,
  login,
  rest,
  board = false,
}: {
  builtIn: RunSections
  custom: Map<string, ReviewRunSummaryDto[]>
  view: SectionView
  login: string
  /** The "Everything else" body: the runs grid (table or board) over `builtIn.rest` (GitHub #344: the runs the section shows). */
  rest: ReactNode | ((runs: ReviewRunSummaryDto[]) => ReactNode)
  /** `rest` is the board, which the two-line rows do not replace. */
  board?: boolean
}) {
  // GitHub #344: each section hides the viewer's ignored PRs, shows them dimmed, or lists only them (remembered per section).
  const lines = useRunLines()
  const late = (runs: ReviewRunSummaryDto[]) => (lines
    ? runs.filter((run) => waitOf(run, run.openGate ? lines.items.get(run.openGate.id) : undefined, lines.now).tone === 'late').length : 0)
  const part = (key: string, runs: ReviewRunSummaryDto[]) => splitIgnored(runs, (run) => run, view.ignoredMode(key))
  const teamBlocks = (teams: TeamSection[], prefix: string, color: string, testId: string, hint?: string) =>
    teams.map((team) => {
      const key = `${prefix}:${team.team.replace(/^@/, '').toLowerCase()}`
      const { shown, ignored } = part(key, team.runs)
      return {
        key, title: `Waiting for ${team.team}`, count: shown.length, ignored, color, testId,
        hint, body: <SectionRows runs={shown} login={login} pickUp split empty="" />, late: late(shown),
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
        return simple('me', 'pink', (runs) => <SectionRows runs={lines ? byMine(runs, login) : runs} login={login} partOf={(run) => partInMine(run, login)} empty="Nothing waits on you." />)
      case 'my-prs': {
        // GitHub #288: who each of the viewer's own PRs waits on.
        const { shown, ignored } = part('my-prs', builtIn.myPrs)
        return [
          {
            key: 'my-prs', title: section.name, count: shown.length, ignored, color: 'grape', testId: 'review-run-section-my-prs', late: late(shown),
            body: (
              <SectionRows runs={shown} login={login} split empty="None of your PRs waits on anyone."
                detail={(run) =>
                  run.openGate?.assigneeLogin ? (
                    <>
                      waiting on <UserAvatar login={run.openGate.assigneeLogin} displayName={run.openGate.assignee} size="xs" room="medium" />
                    </>
                  ) : (
                    `waiting on ${run.openGate?.teamKey ?? 'a reviewer'}`
                  )
                } />
            ),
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
          <SectionRows runs={runs} login={login} pickUp empty="No run waits on a person without an owner or a resolved author." detail={unownedReason} split
            partOf={() => 'unowned'} />
        ))
      case 'fixes':
        // GitHub #361: every row shows its author, so this section needs no detail of its own.
        return simple('fixes', 'violet', (runs) => <SectionRows runs={runs} login={login} empty="" />,
          'Waiting for the author to push or recheck, by author')
      case 'running':
        return simple('running', 'blue', (runs) => <SectionRows runs={runs} login={login} empty="" detail={currentStep} />)
      case 'queued':
        // GitHub #293: in the executor's order, each with what it waits for.
        return simple('queued', 'gray', (runs) => <SectionRows runs={byQueuePosition(runs)} login={login} empty="" detail={(run) => run.queue?.waiting ?? ''} />)
      case 'failed':
        return simple('failed', 'red', (runs) => <SectionRows runs={runs} login={login} empty="" detail={(run) => run.failureReason ?? 'no reason recorded'} />)
      case 'evals':
        return simple('evals', 'cyan', (runs) => <EvalRows runs={runs} login={login} />, 'By eval and variant; never in the live sections')
      case 'finished':
        return simple('finished', 'gray', (runs) => <SectionRows runs={runs} login={login} empty="" />, 'Merged, closed or skipped')
      case 'rest':
        return simple('rest', 'gray', (runs) => (lines && !board ? <SectionRows runs={runs} login={login} empty="" />
          : typeof rest === 'function' ? rest(runs) : rest), 'Waiting on the bot, for checks, or approved')
      default: {
        const { shown, ignored } = part(section.key, custom.get(section.key) ?? [])
        return [
          { key: section.key, title: section.name, count: shown.length, ignored, color: 'blue', testId: 'review-run-section-custom',
            hint: section.query ?? undefined, queryHint: true, own: section.source === 'mine' ? section : undefined,
            body: <SectionRows runs={shown} login={login} pickUp empty="No run matches this section." /> },
        ]
      }
    }
  })
  // GitHub #344: everything the viewer ignores, once, to un-ignore from one place.
  const mineIgnored = new Map<string, ReviewRunSummaryDto>()
  for (const run of [
    ...builtIn.me, ...builtIn.myPrs, ...builtIn.teams.flatMap((t) => t.runs), ...builtIn.otherTeams.flatMap((t) => t.runs), ...builtIn.anyone,
    ...builtIn.fixes, ...builtIn.running, ...builtIn.queued, ...builtIn.failed, ...builtIn.evals, ...builtIn.rest, ...builtIn.finished,
    ...[...custom.values()].flat(),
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
export function IgnoredByMe({ runs, login }: { runs: ReviewRunSummaryDto[]; login: string }) {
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

/**
 * The shown sections in order, then the hidden ones as one line of buttons that show them again. `allKeys` are every section on the page
 * when it shows them in more than one place (the URL value lists them all); `hiddenFrom` names the blocks whose hidden ones this place lists
 * (an empty list leaves the hidden line to another place).
 */
export function SectionBlocks({
  blocks,
  view,
  allKeys,
  hiddenFrom,
}: {
  blocks: SectionBlock[]
  view: SectionView
  allKeys?: string[]
  hiddenFrom?: SectionBlock[]
}) {
  const keys = allKeys ?? blocks.map((b) => b.key)
  const hidden = (hiddenFrom ?? blocks).filter((b) => view.isHidden(b.key))
  return (
    <>
      {blocks
        .filter((b) => !view.isHidden(b.key))
        .map((b) => (
          <SectionPaper key={b.key} block={b} collapsed={view.isCollapsed(b.key)} onCollapse={(closed) => view.setCollapsed(b.key, closed, keys)}
            onHide={() => view.setHidden(b.key, true, keys)} onDelete={b.own ? () => void view.removeSection(b.key) : undefined}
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
  onDelete,
  ignoredMode,
  onIgnoredMode,
}: {
  block: SectionBlock
  collapsed: boolean
  onCollapse: (collapsed: boolean) => void
  onHide: () => void
  onDelete?: () => void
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
            {block.own && (
              <Badge size="xs" variant="outline" color="gray" tt="none">
                yours
              </Badge>
            )}
            {block.hint && (
              <Text size="xs" c="dimmed" lineClamp={1} ff={block.queryHint ? 'monospace' : undefined}>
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
        {onDelete && (
          <Tooltip label="Delete your section">
            <ActionIcon size="sm" variant="subtle" color="red" onClick={onDelete} aria-label={`Delete ${block.title}`} data-testid="review-run-section-delete">
              <TbTrash size={14} />
            </ActionIcon>
          </Tooltip>
        )}
      </Group>
      <Collapse in={!collapsed}>
        <Box mt="xs">{block.body}</Box>
      </Collapse>
    </Paper>
  )
}

/**
 * GitHub #281: a section of the viewer's own: a name and a query (the search box's, to start with), whether it repeats (the runs also stay
 * in the next sections) and whether it starts collapsed. The server checks the query; an error shows under the form.
 */
export function AddSectionButton({ view, suggestedQuery }: { view: SectionView; suggestedQuery: string }) {
  const [opened, setOpened] = useState(false)
  const [name, setName] = useState('')
  const [query, setQuery] = useState('')
  const [repeat, setRepeat] = useState(false)
  const [collapsed, setCollapsed] = useState(false)
  const error = invalidQueryMessage(view.saveError)
  const open = () => {
    setQuery(suggestedQuery)
    setOpened(true)
  }
  const submit = async () => {
    try {
      await view.addSection({ name: name.trim(), query: query.trim(), repeat, collapsed })
      setOpened(false)
      setName('')
    } catch {
      // The error shows under the form.
    }
  }
  return (
    <Popover opened={opened} onChange={setOpened} position="bottom-end" withArrow shadow="md" width={340}>
      <Popover.Target>
        <Button size="compact-xs" variant="light" leftSection={<TbLayoutList size={12} />} onClick={() => (opened ? setOpened(false) : open())}
          data-testid="review-section-add">
          Add section
        </Button>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap={6}>
          <TextInput size="xs" label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} maxLength={60}
            data-testid="review-section-add-name" />
          <TextInput size="xs" label="Query" description="The review list query syntax, e.g. bot:true or repo:acme/*" value={query}
            onChange={(e) => setQuery(e.currentTarget.value)} ff="monospace" data-testid="review-section-add-query" />
          <Checkbox size="xs" label="Repeat: the runs also stay in the next sections" checked={repeat}
            onChange={(e) => setRepeat(e.currentTarget.checked)} data-testid="review-section-add-repeat" />
          <Checkbox size="xs" label="Start collapsed" checked={collapsed} onChange={(e) => setCollapsed(e.currentTarget.checked)} />
          {error && (
            <Text size="xs" c="red" data-testid="review-section-add-error">
              {error}
            </Text>
          )}
          <Group justify="flex-end">
            <Button size="compact-xs" onClick={() => void submit()} loading={view.saving} disabled={!name.trim() || !query.trim()}
              data-testid="review-section-add-submit">
              Add
            </Button>
          </Group>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * GitHub #361: the PR's person on every row: the resolved author (#346), and "via <bot>" when a service account opened it; hovering the
 * note shows how the author was resolved.
 */
function RowAuthor({ run }: { run: ReviewRunSummaryDto }) {
  return <RunAuthor run={run} />
}

/** GitHub #285: what a running run is doing: its live steps (node, and item for a fan-out), else its stage. */
function currentStep(run: ReviewRunSummaryDto): string {
  const steps = (run.activeExecutions ?? []).map((e) => (e.itemKey ? `${e.nodeId} (${e.itemKey})` : e.nodeId))
  return steps.length > 0 ? steps.join(', ') : run.stage.toLowerCase()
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
          <SectionRows runs={group.runs} login={login} empty=""
            detail={(run) => (run.eval ? `${run.eval.case}${run.eval.repeat > 1 ? ` #${run.eval.repeat}` : ''}` : (run.subject.authorLogin ?? ''))} />
        </Box>
      ))}
    </Stack>
  )
}

function SectionRows({
  runs: given,
  login,
  pickUp = false,
  empty,
  detail,
  split = false,
  partOf,
}: {
  runs: ReviewRunSummaryDto[]
  login: string
  pickUp?: boolean
  empty: string
  /** GitHub #285: one more cell, before the owners (the current step, the failure reason, the author or the eval case) */
  detail?: (run: ReviewRunSummaryDto) => ReactNode
  /** With the two-line rows: what nobody has taken first, apart from what somebody has. */
  split?: boolean
  partOf?: (run: ReviewRunSummaryDto) => RunPart
}) {
  const lines = useRunLines()
  const runs = lines && split ? byNeed(given) : given
  const assign = useAssignGate()
  const ignore = useIgnoreRun(login)
  const ignoreKey = useIgnoreKey(login)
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
    {lines ? (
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
    ) : (
    <Table verticalSpacing={4} highlightOnHover className={classes.stacked}>
      <Table.Tbody>
        {runs.map((run, index) => {
          const claimer = claimedBy(run)
          const gate = run.openGate
          // GitHub #344: an ignored row shown in this section is dimmed with its marker; one only others ignore gets a light tint.
          const rowClass = run.ignoredByMe ? ignoreClasses.ignoredRow : (run.ignoreCount ?? 0) > 0 ? ignoreClasses.othersIgnoredRow : undefined
          return (
            <Table.Tr key={run.id} data-testid="review-run-section-row" data-run={run.id} data-ignored={!!run.ignoredByMe} className={rowClass}
              tabIndex={0} onKeyDown={ignoreKey(run)} style={claimer && pickUp ? { opacity: 0.7 } : undefined}>
              <Table.Td w={28} pr={0}>
                <Checkbox size="xs" checked={selected.has(run.id)} aria-label={`Select ${run.subject.title}`} data-testid="review-run-select"
                  onChange={() => undefined}
                  onClick={(event) => pick(index, !selected.has(run.id), event.shiftKey)} />
              </Table.Td>
              <Table.Td w={140}>
                <RunPrRef run={run} size="sm" dimmed={false} />
              </Table.Td>
              <Table.Td className={classes.titleCell}>
                <Group gap={6} wrap="nowrap">
                  {run.ignoredByMe && (
                    <Tooltip label="You ignore this PR">
                      <Box component="span" style={{ display: 'inline-flex' }} data-testid="review-run-ignored-marker">
                        <TbEyeOff size={12} />
                      </Box>
                    </Tooltip>
                  )}
                  {/* GitHub #286: the title opens the run; the PR reference beside it opens the pull request. */}
                  <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}`} size="sm" c="gray.1" lineClamp={1}>
                    {run.subject.title}
                  </Anchor>
                  <RunHealthBadge run={run} />
                  <IgnoreBackBadge run={run} />
                  <IgnoresChip run={run} />
                  <IgnoreButton run={run} login={login} />
                </Group>
              </Table.Td>
              <Table.Td w={170}>
                <RowAuthor run={run} />
              </Table.Td>
              <Table.Td w={170}>
                {gate ? <GateKindBadge kind={gate.kind} title={gate.title} /> : (
                  <Group gap={4} wrap="nowrap"><RunStatusBadge status={run.status} size="xs" /><QueuePositionBadge run={run} /></Group>
                )}
              </Table.Td>
              {detail && (
                <Table.Td maw={320}>
                  <Text size="xs" c="dimmed" lineClamp={2} data-testid="review-run-section-detail">
                    {detail(run)}
                  </Text>
                </Table.Td>
              )}
              <Table.Td w={200}>
                <OwnerChips owners={run.subject.owners} max={2} gateTeam={gate?.teamKey ?? null} />
              </Table.Td>
              <Table.Td w={150} style={{ textAlign: 'right' }}>
                {claimer ? (
                  <Badge size="sm" variant="light" color={claimer.toLowerCase() === login.toLowerCase() ? 'teal' : 'gray'} tt="none"
                    data-testid="review-run-claimed">
                    {claimer.toLowerCase() === login.toLowerCase() ? 'claimed by you' : `claimed by ${claimer}`}
                  </Badge>
                ) : (
                  pickUp &&
                  gate && (
                    <Tooltip label="Take this run: it moves to your Mine: waiting for me, and the team sees who has it.">
                      <Button size="compact-xs" variant="light" loading={assign.isPending && assign.variables?.gateId === gate.id}
                        onClick={() => assign.mutate({ gateId: gate.id, login })} data-testid="review-run-pick-up">
                        Pick up
                      </Button>
                    </Tooltip>
                  )
                )}
              </Table.Td>
            </Table.Tr>
          )
        })}
      </Table.Tbody>
    </Table>
    )}
    </>
  )
}
