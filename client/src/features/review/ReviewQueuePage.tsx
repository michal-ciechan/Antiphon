import { Anchor, Badge, Box, Button, Chip, Group, Loader, Paper, Skeleton, Stack, Table, Tabs, Text, TextInput, Tooltip } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { notifications } from '@mantine/notifications'
import { useEffect, useMemo, useState } from 'react'
import { TbArrowsShuffle, TbSearch } from 'react-icons/tb'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import type { GateKind, QueueItemDto, QueueScope, ReviewViewerDto } from '../../api/reviewEngine'
import { useByoaPageContext } from '../byoa/byoaContext'
import { reviewQueueContribution } from '../byoa/pageContexts'
import { GateReasonList } from './checks/GateReasons'
import { gateReasonsOf } from './checks/gateReasonsOf'
import { FakeApiBanner } from './components/FakeApiBanner'
import { GatePasses } from './components/GatePasses'
import { OwnerChips } from './components/OwnerChips'
import { PersonChip } from './components/PersonChip'
import { GateKindBadge, QueueStatusBadge } from './components/ReviewBadges'
import { QueryErrorAlert } from './components/ReviewProblem'
import { NotMeButton } from './queue/NotMeButton'
import { QueueFilterBar } from './queue/QueueFilterBar'
import { combineQueries, invalidQueryMessage, useQueueChips } from './queue/queueFilters'
import { placeInSections, useSectionView } from './queue/queueSections'
import { AddSectionButton, SectionBlocks, type SectionBlock } from './runs/RunSections'
import { useSetUrlParam } from '../../shared/useUrlState'
import { useReviewLiveUpdates } from './reviewApi'
import { GATE_KIND_META, SLA_META } from './reviewMeta'
import { fmtWorkingMinutes, personLabel, slaPressure } from './reviewFormat'
import { RunPrRef } from './components/RunPrRef'
import { useNow } from './useNow'
import { useAssignGate, usePassGate, useReviewMe, useReviewQueue } from './useReview'
import { useReviewUiStore } from './useReviewUiStore'
import { RunHealthBadge } from './components/RunHealthBadge'
import { UserAvatar } from '../../shared/people/UserAvatar'

const SCOPES: { value: QueueScope; label: string }[] = [
  { value: 'Mine', label: 'Mine' },
  { value: 'Teams', label: 'My teams' },
  { value: 'All', label: 'All' },
]

/** Age against the team's SLA, both in working time: the colour comes from `ageWorkingMinutes / slaWorkingMinutes`. */
function SlaCell({ item }: { item: QueueItemDto }) {
  const { ratio, state } = slaPressure(item.ageWorkingMinutes, item.slaWorkingMinutes, item.slaState)
  const m = SLA_META[state]
  const of = item.slaWorkingMinutes > 0 ? ` of ${fmtWorkingMinutes(item.slaWorkingMinutes)} SLA (${Math.round((ratio ?? 0) * 100)}%)` : ''
  // GitHub #287: one line; the pressure bar sits where the dot was instead of on a second line.
  return (
    <Tooltip label={`${fmtWorkingMinutes(item.ageWorkingMinutes)} in working time${of} · ${m.label}. Weekends and out-of-hours don't count.`}>
      <Group gap={6} wrap="nowrap" data-testid="review-queue-sla">
        {ratio !== null ? (
          <Box data-testid="review-queue-sla-bar" h={6} w={24} style={{ flexShrink: 0, borderRadius: 3, background: 'var(--mantine-color-dark-4)', overflow: 'hidden' }}>
            <Box h="100%" w={`${Math.min(100, ratio * 100)}%`} style={{ background: `var(--mantine-color-${m.color}-6)` }} />
          </Box>
        ) : (
          <Box w={8} h={8} style={{ flexShrink: 0, borderRadius: 4, background: `var(--mantine-color-${m.color}-6)` }} />
        )}
        <Text size="xs" ff="monospace" c={state === 'Ok' ? 'dimmed' : `${m.color}.4`} style={{ whiteSpace: 'nowrap' }}>
          {fmtWorkingMinutes(item.ageWorkingMinutes)}
          {item.slaWorkingMinutes > 0 && ` / ${fmtWorkingMinutes(item.slaWorkingMinutes)}`}
          {state === 'Breached' ? ' · breached' : state === 'Warn' ? ' · near' : ''}
        </Text>
      </Group>
    </Tooltip>
  )
}

function QueueRow({ item, viewer, now }: { item: QueueItemDto; viewer: ReviewViewerDto; now: number }) {
  const navigate = useNavigate()
  const assign = useAssignGate()
  const pass = usePassGate()
  const { gate, run } = item
  const isAuthor = run.subject.authorLogin === viewer.login
  const mine = gate.assigneeLogin === viewer.login
  const inTeam = gate.teamKey !== null && viewer.teams.includes(gate.teamKey)
  const notMeAllowed = mine || (gate.assigneeLogin === null && inTeam)

  return (
    <Table.Tr data-testid={`review-queue-row-${run.id}`}>
      <Table.Td style={{ minWidth: 130 }}>
        <GateKindBadge kind={gate.kind} title={run.openGate?.id === gate.id ? run.openGate.title : null} />
      </Table.Td>
      <Table.Td maw={440}>
        <Anchor component={Link} to={`/reviews/${run.id}`} size="sm" fw={500} c="gray.1" truncate display="block">
          {run.subject.title}
        </Anchor>
        <Group gap={6} wrap="nowrap">
          <RunPrRef run={run} />
          <Text size="xs" ff="monospace" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
            · R{run.round}
          </Text>
          <RunHealthBadge run={run} />
        </Group>
        {gate.reasons.length > 0 && <GateReasonList reasons={gateReasonsOf(gate.reasons, gate.reasonDetails)} runId={run.id} color="pink.4" />}
        <GatePasses passes={gate.passes} now={now} note={false} />
      </Table.Td>
      <Table.Td data-testid="review-queue-owners">
        {/* GitHub #287: the gate team is one highlighted chip, not text plus a duplicate owner chip. */}
        {gate.teamKey === null && (
          <Text size="xs" fw={600}>
            —
          </Text>
        )}
        <OwnerChips owners={run.subject.owners} max={3} gateTeam={gate.teamKey} />
      </Table.Td>
      <Table.Td>
        <PersonChip login={run.subject.authorLogin} displayName={run.subject.authorDisplayName} size="xs" />
        {(run.subject.authorResolvedBy || run.subject.openedByLogin !== run.subject.authorLogin) && (
          <Tooltip
            multiline
            w={300}
            label={`${run.subject.openedByLogin !== run.subject.authorLogin ? `Opened by @${run.subject.openedByLogin}. ` : ''}Author resolved via ${run.subject.authorResolvedBy ?? 'an unknown rule'}.`}
          >
            <Text size="10px" c="grape.4">
              {run.subject.openedByLogin !== run.subject.authorLogin ? (
                <>
                  opened by <UserAvatar login={run.subject.openedByLogin} size="sm" link={false} hoverCard={false} />
                </>
              ) : (
                'resolved author'
              )}
            </Text>
          </Tooltip>
        )}
      </Table.Td>
      <Table.Td>
        <PersonChip login={gate.assigneeLogin} displayName={gate.assigneeDisplayName} size="xs" />
        {/* GitHub #287: an unassigned gate already reads "Unassigned"; the status badge would say it again. */}
        {!(gate.assigneeLogin === null && gate.status === 'Unassigned') && <QueueStatusBadge status={gate.status} />}
      </Table.Td>
      <Table.Td>
        <SlaCell item={item} />
      </Table.Td>
      <Table.Td>
        {/* Wraps: Open + Take + Not me + Assign random were wider than the column and ran under the scroll edge. */}
        <Group gap={4} wrap="wrap">
          <Button size="compact-xs" variant="light" onClick={() => navigate(`/reviews/${run.id}`)}>
            Open
          </Button>
          {!mine && (
            <Tooltip label={isAuthor ? "You're the author: you can't take your own gate." : 'Assign it to yourself'}>
              <Box>
                <Button
                  size="compact-xs"
                  variant="default"
                  disabled={isAuthor}
                  loading={assign.isPending && assign.variables?.login === viewer.login}
                  onClick={() => assign.mutate({ gateId: gate.id, login: viewer.login })}
                >
                  Take
                </Button>
              </Box>
            </Tooltip>
          )}
          <NotMeButton
            teamKey={gate.teamKey}
            disabled={!notMeAllowed}
            disabledReason={gate.assigneeLogin ? `Assigned to ${personLabel(gate.assigneeLogin, gate.assigneeDisplayName)}` : 'Not in your team'}
            loading={pass.isPending}
            onConfirm={(reason) =>
              pass.mutate(
                { gateId: gate.id, reason },
                {
                  onSuccess: () => notifications.show({ color: 'warning', title: `Returned to ${gate.teamKey ?? 'the team'}`, message: `"${reason}". You're excluded from the next pick.` }),
                },
              )
            }
          />
          <Tooltip multiline w={300} label="Random pick from the owning team, excluding the author and anyone who passed.">
            <Button
              size="compact-xs"
              variant="default"
              leftSection={<TbArrowsShuffle size={12} />}
              loading={assign.isPending && !assign.variables?.login}
              onClick={() =>
                assign.mutate(
                  { gateId: gate.id },
                  {
                    onSuccess: (g) =>
                      notifications.show({
                        color: 'active',
                        title: `Assigned to ${personLabel(g.assigneeLogin, g.assigneeDisplayName)}`,
                        message: `Random from ${g.teamKey ?? 'the team'}; excluded the author${g.passes.length ? ` and ${[...new Set(g.passes.map((p) => `@${p.login}`))].join(', ')}` : ''}.`,
                      }),
                  },
                )
              }
            >
              Assign random
            </Button>
          </Tooltip>
        </Group>
      </Table.Td>
    </Table.Tr>
  )
}

/** GitHub #281: the queue table, for the queue and for each of its sections. */
function QueueTable({
  items,
  viewer,
  now,
  loading,
  empty,
}: {
  items: QueueItemDto[]
  viewer: ReviewViewerDto
  now: number
  loading: boolean
  /** the line an empty table shows; null shows nothing */
  empty: string | null
}) {
  return (
      <Paper withBorder radius="md">
        <Table.ScrollContainer minWidth={1180} type="native">
          <Table verticalSpacing={6} fz="sm" highlightOnHover>
            <Table.Thead>
              <Table.Tr>
                <Table.Th w={140}>Kind</Table.Th>
                <Table.Th>Item</Table.Th>
                <Table.Th w={170}>Team · owners</Table.Th>
                <Table.Th w={150}>Author</Table.Th>
                <Table.Th w={150}>Assignee</Table.Th>
                <Table.Th w={170}>Age / SLA</Table.Th>
                <Table.Th w={330}>Actions</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {loading &&
                [0, 1, 2].map((i) => (
                  <Table.Tr key={i}>
                    <Table.Td colSpan={7}>
                      <Skeleton h={28} radius="sm" />
                    </Table.Td>
                  </Table.Tr>
                ))}
              {items.map((item) => (
                <QueueRow key={item.gate.id} item={item} viewer={viewer} now={now} />
              ))}
              {!loading && empty && items.length === 0 && (
                <Table.Tr>
                  <Table.Td colSpan={7}>
                    <Text size="sm" c="dimmed" ta="center" py="md">
                      {empty}
                    </Text>
                  </Table.Td>
                </Table.Tr>
              )}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Paper>
  )
}

function QueueBody({ viewer }: { viewer: ReviewViewerDto }) {
  const now = useNow()
  const scope = useReviewUiStore((s) => s.queueScope)
  const setScope = useReviewUiStore((s) => s.setQueueScope)
  const [kinds, setKinds] = useState<string[]>([])
  // GitHub #280: the search box (in the URL as ?q=) and the named filter chips are one review list query, read by the server.
  const [params] = useSearchParams()
  const setUrlParam = useSetUrlParam()
  const urlQ = params.get('q') ?? ''
  const [search, setSearch] = useState(urlQ)
  useEffect(() => setSearch(urlQ), [urlQ])
  const [debounced] = useDebouncedValue(search, 250)
  useEffect(() => {
    if (debounced !== urlQ) setUrlParam('q', debounced || null)
    // Only the typed text writes the URL; a URL change resets the box above.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [debounced])
  const queueChips = useQueueChips()
  const serverQuery = combineQueries([queueChips.query, urlQ]) || undefined
  const mine = useReviewQueue('Mine', viewer.login, serverQuery)
  const teams = useReviewQueue('Teams', viewer.login, serverQuery)
  const all = useReviewQueue('All', viewer.login, serverQuery)
  const current = scope === 'Mine' ? mine : scope === 'Teams' ? teams : all
  const invalidQuery = invalidQueryMessage(current.error)
  const counts: Record<QueueScope, number | undefined> = { Mine: mine.data?.total, Teams: teams.data?.total, All: all.data?.total }
  const rows = useMemo(() => (current.data?.items ?? []).filter((i) => kinds.length === 0 || kinds.includes(i.gate.kind)), [current.data, kinds])
  // GitHub #281: the configured and own sections take their items first (the first match, or every one that repeats), above or below the
  // queue by their order against everything else's; the queue table keeps the items no section took.
  const sectionView = useSectionView()
  const placement = useMemo(() => placeInSections(rows, (item) => item.run, sectionView.custom), [rows, sectionView.custom])
  const restOrder = sectionView.sections.find((s) => s.builtIn === 'rest')?.order ?? 100
  const blocks: SectionBlock[] = sectionView.custom.map((section) => {
    const items = placement.sections.get(section.key) ?? []
    return {
      key: section.key, title: section.name, count: items.length, color: 'blue', testId: 'review-queue-section', hint: section.query ?? undefined,
      queryHint: true, own: section.source === 'mine' ? section : undefined,
      body: <QueueTable items={items} viewer={viewer} now={now} loading={false} empty="No item matches this section." />,
    }
  })
  const before = blocks.filter((_, i) => sectionView.custom[i].order < restOrder)
  const after = blocks.filter((_, i) => sectionView.custom[i].order >= restOrder)
  const sectionKeys = blocks.map((b) => b.key)
  // GitHub #113: the tab, the gate-kind filter and the visible queue, for the header's BYOA drawer.
  useByoaPageContext(
    reviewQueueContribution({
      scope,
      kinds,
      viewerLogin: viewer.login,
      rows,
      counts,
      errors: current.error ? [getApiErrorMessage(current.error, 'The queue could not be loaded.')] : [],
    }),
  )

  return (
    <>
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <Box>
          <Text fw={700} size="lg">
            Review queue
          </Text>
          <Text size="xs" c="dimmed">
            {personLabel(viewer.login, viewer.displayName)} · {viewer.teams.length ? viewer.teams.join(', ') : 'no teams'} · ages in working time · sorted by SLA pressure
          </Text>
        </Box>
        <TextInput
          size="xs"
          w={280}
          placeholder="Search or filter: waiting:me -author:*[bot]"
          aria-label="Search the queue"
          leftSection={current.isFetching && urlQ ? <Loader size={10} /> : <TbSearch size={12} />}
          value={search}
          error={!!invalidQuery}
          onChange={(e) => setSearch(e.currentTarget.value)}
          data-testid="review-queue-search"
        />
        <Chip.Group multiple value={kinds} onChange={setKinds}>
          <Group gap={4}>
            {(Object.keys(GATE_KIND_META) as GateKind[]).map((k) => (
              <Chip key={k} value={k} size="xs" color={GATE_KIND_META[k].color} variant="light">
                {GATE_KIND_META[k].label}
              </Chip>
            ))}
          </Group>
        </Chip.Group>
      </Group>
      <QueueFilterBar
        chips={queueChips.chips}
        onToggle={queueChips.toggle}
        onRemove={queueChips.removeFilter}
        search={search}
        onSave={queueChips.saveFilter}
        saving={queueChips.saving}
        saveError={queueChips.saveError}
        qualifiers={queueChips.qualifiers}
        invalid={invalidQuery}
      />
      <Group justify="flex-end" mt={-4}>
        <AddSectionButton view={sectionView} suggestedQuery={urlQ} />
      </Group>
      <Tabs value={scope} onChange={(v) => v && setScope(v as QueueScope)}>
        <Tabs.List>
          {SCOPES.map((s) => (
            <Tabs.Tab key={s.value} value={s.value} rightSection={<Badge size="xs" variant={s.value === 'Mine' ? 'filled' : 'light'} color={s.value === 'Mine' ? 'active' : 'gray'}>{counts[s.value] ?? '·'}</Badge>}>
              {s.label}
            </Tabs.Tab>
          ))}
        </Tabs.List>
      </Tabs>
      {current.error && !invalidQuery && <QueryErrorAlert title="Could not load the queue" error={current.error} onRetry={() => void current.refetch()} retrying={current.isFetching} />}
      <SectionBlocks blocks={before} view={sectionView} allKeys={sectionKeys} hiddenFrom={[]} />
      <QueueTable items={placement.rest} viewer={viewer} now={now} loading={current.isLoading}
        empty={current.error ? null : scope === 'Mine' ? 'Nothing waiting on you.' : 'Nothing in this queue.'} />
      <SectionBlocks blocks={after} view={sectionView} allKeys={sectionKeys} hiddenFrom={blocks} />
      <Text size="xs" c="dimmed">
        "Mine" is what is assigned to you plus unassigned items from your teams that you haven't passed. "Take" is disabled on your own PRs. Passes and
        reassignments count as passes in stats, not as decisions.
      </Text>
    </>
  )
}

/** /review-queue — gates waiting on people: Mine / My teams / All, sorted by SLA pressure, for the `GET /api/review-me` viewer. */
export function ReviewQueuePage() {
  useReviewLiveUpdates()
  const me = useReviewMe()
  return (
    <Stack gap="sm" p="md">
      <FakeApiBanner />
      {me.isLoading ? (
        <Stack gap="sm">
          <Skeleton h={40} w={320} radius="sm" />
          <Skeleton h={32} radius="sm" />
          <Skeleton h={160} radius="md" />
        </Stack>
      ) : me.data ? (
        <QueueBody viewer={me.data} />
      ) : (
        <QueryErrorAlert
          title="Could not tell who you are"
          error={me.error}
          fallback="GET /api/review-me did not answer, so the queue cannot be scoped to you."
          onRetry={() => void me.refetch()}
          retrying={me.isFetching}
        />
      )}
    </Stack>
  )
}
