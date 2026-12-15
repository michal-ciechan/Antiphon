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
import { useState, type ReactNode } from 'react'
import { TbChevronDown, TbChevronRight, TbEyeOff, TbLayoutList, TbTrash } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { OwnerChips } from '../components/OwnerChips'
import { GateKindBadge, RunStatusBadge } from '../components/ReviewBadges'
import { invalidQueryMessage } from '../queue/queueFilters'
import type { QueueSectionDto, SectionView } from '../queue/queueSections'
import { PrRef } from '../components/PrRef'
import { useAssignGate } from '../useReview'
import { claimedBy, type RunSections } from './runSectionModel'
import { RunHealthBadge } from '../components/RunHealthBadge'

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
}

/**
 * GitHub #226, #281: the runs list in sections, in the configured order: the configured and own sections (GitHub #281), "Waiting for me",
 * one "Waiting for <team>" per team of the viewer's (with Pick up), "Waiting for anyone", and "Everything else" (the grid, collapsed by
 * default). A run is in the first section it matches, or every one that repeats; only runs no section took reach the built-in ones. Each
 * section shows its count, collapses, and can be hidden with its runs; the hidden ones are listed at the bottom to show again.
 */
export function RunSectionsView({
  builtIn,
  custom,
  view,
  login,
  rest,
}: {
  builtIn: RunSections
  custom: Map<string, ReviewRunSummaryDto[]>
  view: SectionView
  login: string
  /** The "Everything else" body: the runs grid (table or board) over `builtIn.rest`. */
  rest: ReactNode
}) {
  const blocks: SectionBlock[] = view.sections.flatMap((section): SectionBlock[] => {
    switch (section.builtIn) {
      case 'me':
        return [
          { key: 'me', title: section.name, count: builtIn.me.length, color: 'pink', testId: 'review-run-section-me',
            body: <SectionRows runs={builtIn.me} login={login} empty="Nothing waits on you." /> },
        ]
      case 'teams':
        return builtIn.teams.map((team) => ({
          key: `team:${team.team.toLowerCase()}`, title: `Waiting for ${team.team}`, count: team.runs.length, color: 'orange',
          testId: 'review-run-section-team', body: <SectionRows runs={team.runs} login={login} pickUp empty="" />,
        }))
      case 'anyone':
        return [
          { key: 'anyone', title: section.name, count: builtIn.anyone.length, color: 'yellow', testId: 'review-run-section-anyone',
            body: <SectionRows runs={builtIn.anyone} login={login} pickUp empty="No run waits on a person outside your teams." /> },
        ]
      case 'rest':
        return [
          { key: 'rest', title: section.name, count: builtIn.rest.length, color: 'gray', testId: 'review-run-section-rest', body: rest,
            hint: 'Waiting on the bot or an author, running, or finished' },
        ]
      default: {
        const runs = custom.get(section.key) ?? []
        return [
          { key: section.key, title: section.name, count: runs.length, color: 'blue', testId: 'review-run-section-custom',
            hint: section.query ?? undefined, queryHint: true, own: section.source === 'mine' ? section : undefined,
            body: <SectionRows runs={runs} login={login} pickUp empty="No run matches this section." /> },
        ]
      }
    }
  })
  return (
    <Stack gap="sm" data-testid="review-run-sections">
      <SectionBlocks blocks={blocks} view={view} />
    </Stack>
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
            onHide={() => view.setHidden(b.key, true, keys)} onDelete={b.own ? () => void view.removeSection(b.key) : undefined} />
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
}: {
  block: SectionBlock
  collapsed: boolean
  onCollapse: (collapsed: boolean) => void
  onHide: () => void
  onDelete?: () => void
}) {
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

function SectionRows({ runs, login, pickUp = false, empty }: { runs: ReviewRunSummaryDto[]; login: string; pickUp?: boolean; empty: string }) {
  const assign = useAssignGate()
  if (runs.length === 0)
    return empty ? (
      <Text size="xs" c="dimmed">
        {empty}
      </Text>
    ) : null
  return (
    <Table verticalSpacing={4} highlightOnHover>
      <Table.Tbody>
        {runs.map((run) => {
          const claimer = claimedBy(run)
          const gate = run.openGate
          return (
            <Table.Tr key={run.id} data-testid="review-run-section-row" data-run={run.id} style={claimer && pickUp ? { opacity: 0.7 } : undefined}>
              <Table.Td w={140}>
                <PrRef pr={run.subject} runId={run.id} status={run.status} size="sm" c="blue" />
              </Table.Td>
              <Table.Td>
                <Group gap={6} wrap="nowrap">
                  <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}`} size="sm" c="gray.1" lineClamp={1}>
                    {run.subject.title}
                  </Anchor>
                  <RunHealthBadge run={run} />
                </Group>
              </Table.Td>
              <Table.Td w={170}>{gate ? <GateKindBadge kind={gate.kind} title={gate.title} /> : <RunStatusBadge status={run.status} size="xs" />}</Table.Td>
              <Table.Td w={200}>
                <OwnerChips owners={run.subject.owners} max={2} />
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
                    <Tooltip label="Take this run: it moves to your Waiting for me, and the team sees who has it.">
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
  )
}
