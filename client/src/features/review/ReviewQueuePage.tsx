import { Anchor, Badge, Box, Button, Chip, Group, Loader, Paper, Skeleton, Stack, Table, Tabs, Text, TextInput, Tooltip } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { notifications } from '@mantine/notifications'
import { useEffect, useMemo, useState } from 'react'
import { TbArrowsShuffle, TbBellRinging, TbSearch } from 'react-icons/tb'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import type { GateKind, QueueItemDto, QueueScope, ReviewViewerDto } from '../../api/reviewEngine'
import { useByoaPageContext } from '../byoa/byoaContext'
import { reviewQueueContribution } from '../byoa/pageContexts'
import { GateReasonList } from './checks/GateReasons'
import { gateReasonsOf } from './checks/gateReasonsOf'
import { HostApprovalNote } from './run/HostApprovalNote'
import { FakeApiBanner } from './components/FakeApiBanner'
import { GatePasses } from './components/GatePasses'
import { OwnerChips } from './components/OwnerChips'
import { PersonChip } from './components/PersonChip'
import { ResolvedAuthorTag } from './components/ResolvedAuthor'
import { GateKindBadge } from './components/ReviewBadges'
import { QueryErrorAlert } from './components/ReviewProblem'
import { NotMeButton } from './queue/NotMeButton'
import { QueueFilterBar } from './queue/QueueFilterBar'
import { combineQueries, invalidQueryMessage, useQueueChips } from './queue/queueFilters'
import { placeInSections, splitIgnored, useSectionView } from './queue/queueSections'
import { AddSectionButton, IgnoredByMe, SectionBlocks, type SectionBlock } from './runs/RunSections'
import { IgnoreBackBadge, IgnoreButton, IgnoredModeControl, IgnoresChip } from './components/RunIgnore'
import ignoreClasses from './components/RunIgnore.module.css'
import { useSuggestion } from '../../shared/suggestions'
import { NeedsYouPage } from '../teamHome/NeedsYouList'
import { useSetUrlParam } from '../../shared/useUrlState'
import { useReviewLiveUpdates } from './reviewApi'
import { GATE_KIND_META, SLA_META } from './reviewMeta'
import { fmtWorkingShort, personLabel, sameTeam, slaPressure, slaTooltip } from './reviewFormat'
import { GateAssignment } from './components/GateAssignment'
import { RunPrRef } from './components/RunPrRef'
import { useNow } from './useNow'
import { PendingRoundTimer } from './run/PendingRoundTimer'
import { openHumanGate } from './run/runPause'
import { useAssignGate, useGateDecision, useIgnoreKey, useNudgeGate, usePassGate, useReviewMe, useReviewQueue } from './useReview'
import { useReviewUiStore } from './useReviewUiStore'
import { RunHealthBadge } from './components/RunHealthBadge'
import { PausedBadge } from './triggers/RunTriggerDetails'
import { QueuePauseAction, ReviewLatestButton } from './run/RunPauseControls'
import { CheckFixesButton } from './run/CheckFixesModal'

const SCOPES: { value: QueueScope; label: string }[] = [
  { value: 'Mine', label: 'Mine' },
  { value: 'Teams', label: 'My teams' },
  // GitHub #288: the viewer's own PRs waiting on others, out of Mine and My teams.
  { value: 'MyPrs', label: 'My PRs' },
  { value: 'All', label: 'All' },
]

/**
 * Age against the team's SLA, both in working time: the colour comes from `ageWorkingMinutes / slaWorkingMinutes`.
 * GitHub #287: two short lines so the column stays narrow: "● 21h / 8h", then the pressure bar with a "breached" tag when it is.
 */
function SlaCell({ item }: { item: QueueItemDto }) {
  const { ratio, state } = slaPressure(item.ageWorkingMinutes, item.slaWorkingMinutes, item.slaState)
  const m = SLA_META[state]
  return (
    <Tooltip multiline w={260} label={slaTooltip(item.ageWorkingMinutes, item.slaWorkingMinutes, state, ratio)}>
      <Stack gap={3} data-testid="review-queue-sla">
        <Group gap={5} wrap="nowrap">
          <Box w={8} h={8} style={{ flexShrink: 0, borderRadius: 4, background: `var(--mantine-color-${m.color}-6)` }} />
          <Text size="xs" ff="monospace" c={state === 'Ok' ? 'dimmed' : `${m.color}.4`} style={{ whiteSpace: 'nowrap' }} data-testid="review-queue-sla-text">
            {fmtWorkingShort(item.ageWorkingMinutes)}
            {item.slaWorkingMinutes > 0 && ` / ${fmtWorkingShort(item.slaWorkingMinutes)}`}
          </Text>
        </Group>
        {ratio !== null && (
          <Group gap={4} wrap="nowrap">
            <Box data-testid="review-queue-sla-bar" h={4} w={40} style={{ flexShrink: 0, borderRadius: 2, background: 'var(--mantine-color-dark-4)', overflow: 'hidden' }}>
              <Box h="100%" w={`${Math.min(100, ratio * 100)}%`} style={{ background: `var(--mantine-color-${m.color}-6)` }} />
            </Box>
            {state === 'Breached' && (
              <Badge size="xs" variant="light" color={m.color} radius="sm" px={4} data-testid="review-queue-sla-breached">
                breached
              </Badge>
            )}
          </Group>
        )}
      </Stack>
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
  // CARD-2631: the chip team rule (sameTeam), so a display name, padding or an org-qualified gate team still names the viewer's team.
  const teamKey = gate.teamKey
  const inTeam = teamKey !== null && viewer.teams.some((t) => sameTeam(t, teamKey))
  const notMeAllowed = mine || (gate.assigneeLogin === null && inTeam)
  const ignoreKey = useIgnoreKey(viewer.login)

  return (
    // GitHub #344: an ignored row shown here is dimmed; the I key on the focused row ignores or un-ignores it.
    <Table.Tr data-testid={`review-queue-row-${run.id}`} data-ignored={!!run.ignoredByMe} tabIndex={0} onKeyDown={ignoreKey(run)}
      className={run.ignoredByMe ? ignoreClasses.ignoredRow : (run.ignoreCount ?? 0) > 0 ? ignoreClasses.othersIgnoredRow : undefined}>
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
          {/* This row shows its own gate's note below. The run summary can name another gate. */}
          <RunHealthBadge run={run} showHostApproval={false} />
          {/* CARD-2540 (GitHub #297): automatic rounds on the PR are paused. */}
          <PausedBadge run={run} />
          <IgnoreBackBadge run={run} />
          <IgnoresChip run={run} />
          <IgnoreButton run={run} login={viewer.login} />
        </Group>
        {gate.reasons.length > 0 && <GateReasonList reasons={gateReasonsOf(gate.reasons, gate.reasonDetails)} runId={run.id} color="pink.4" />}
        <GatePasses passes={gate.passes} now={now} note={false} />
        <HostApprovalNote note={gate.hostApproval} />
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
        <PersonChip login={run.subject.authorLogin} displayName={run.subject.authorDisplayName} size="xs" room="medium" />
        <ResolvedAuthorTag subject={run.subject} />
      </Table.Td>
      <Table.Td>
        {/* GitHub #287: the assignment said once; the status badge only when it says more than the person chip. */}
        <GateAssignment login={gate.assigneeLogin} displayName={gate.assigneeDisplayName} status={gate.status} />
      </Table.Td>
      <Table.Td>
        <SlaCell item={item} />
      </Table.Td>
      <Table.Td>
        {/* GitHub #288: on the viewer's own PR the author's actions, never Take. */}
        {isAuthor ? (
          <AuthorActions item={item} viewer={viewer} />
        ) : (
        // Wraps: Open + Take + Not me + Assign random were wider than the column and ran under the scroll edge.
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
          {/* GitHub #297: pause or resume automatic rounds on the row's PR; GitHub #308: the pending round's timer; GitHub #310: new
              commits at the gate are reviewed by deciding it as Another round. */}
          <PendingRoundTimer run={run} gate={openHumanGate([gate])} size="compact-xs" />
          <ReviewLatestButton run={run} gate={openHumanGate([gate])} size="compact-xs" />
          <CheckFixesButton run={run} size="compact-xs" />
          <QueuePauseAction run={run} />
        </Group>
        )}
      </Table.Td>
    </Table.Tr>
  )
}

/**
 * GitHub #288: what the PR's author can do from the queue: open the run, nudge whoever the gate waits on, answer a dispute or an ask
 * addressed to them, and merge when the merge gate lets them.
 */
function AuthorActions({ item, viewer }: { item: QueueItemDto; viewer: ReviewViewerDto }) {
  const navigate = useNavigate()
  const nudge = useNudgeGate()
  const decide = useGateDecision(item.run.id)
  const { gate, run } = item
  const waitsOn = gate.assigneeLogin ? personLabel(gate.assigneeLogin, gate.assigneeDisplayName) : (gate.teamKey ?? 'the team')
  const addressed = (run.openGate?.addressedTo ?? []).some((login) => login.toLowerCase() === viewer.login.toLowerCase())
  const answer = gate.kind === 'DisputedFindings' || addressed
  const merge = gate.kind === 'MergeGate' && gate.viewerCanDecide && gate.allowedDecisions.includes('Approve')
  return (
    <Group gap={4} wrap="wrap" data-testid="review-queue-author-actions">
      <Button size="compact-xs" variant="light" onClick={() => navigate(`/reviews/${run.id}`)}>
        Open
      </Button>
      <Tooltip label={nudge.isSuccess ? `Nudged ${nudge.data.to}` : `Ping ${waitsOn} in chat (once per half hour)`}>
        <Button
          size="compact-xs"
          variant="default"
          leftSection={<TbBellRinging size={12} />}
          loading={nudge.isPending}
          disabled={nudge.isSuccess}
          onClick={() => nudge.mutate({ gateId: gate.id })}
        >
          Nudge reviewers
        </Button>
      </Tooltip>
      {answer && (
        <Button size="compact-xs" variant="default" component={Link} to={`/reviews/${run.id}`}>
          Answer
        </Button>
      )}
      {merge && (
        <Button size="compact-xs" color="success" loading={decide.isPending} onClick={() => decide.mutate({ gateId: gate.id, request: { decision: 'Approve' } })}>
          Merge
        </Button>
      )}
      <PendingRoundTimer run={run} gate={openHumanGate([gate])} size="compact-xs" />
      <ReviewLatestButton run={run} gate={openHumanGate([gate])} size="compact-xs" />
      <CheckFixesButton run={run} size="compact-xs" />
      <QueuePauseAction run={run} />
    </Group>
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
  const myPrs = useReviewQueue('MyPrs', viewer.login, serverQuery)
  const all = useReviewQueue('All', viewer.login, serverQuery)
  const current = scope === 'Mine' ? mine : scope === 'Teams' ? teams : scope === 'MyPrs' ? myPrs : all
  const invalidQuery = invalidQueryMessage(current.error)
  const counts: Record<QueueScope, number | undefined> = { Mine: mine.data?.total, Teams: teams.data?.total, MyPrs: myPrs.data?.total, All: all.data?.total }
  const rows = useMemo(() => (current.data?.items ?? []).filter((i) => kinds.length === 0 || kinds.includes(i.gate.kind)), [current.data, kinds])
  // GitHub #281: the configured and own sections take their items first (the first match, or every one that repeats), above or below the
  // queue by their order against everything else's; the queue table keeps the items no section took.
  const sectionView = useSectionView()
  const placement = useMemo(() => placeInSections(rows, (item) => item.run, sectionView.custom), [rows, sectionView.custom])
  const restOrder = sectionView.sections.find((s) => s.builtIn === 'rest')?.order ?? 100
  // GitHub #344: each section, and the queue table (key `queue`), hides the viewer's ignored PRs unless set to show them or only them.
  const blocks: SectionBlock[] = sectionView.custom.map((section) => {
    const { shown, ignored } = splitIgnored(placement.sections.get(section.key) ?? [], (item) => item.run, sectionView.ignoredMode(section.key))
    return {
      key: section.key, title: section.name, count: shown.length, ignored, color: 'blue', testId: 'review-queue-section', hint: section.query ?? undefined,
      queryHint: true, own: section.source === 'mine' ? section : undefined,
      body: <QueueTable items={shown} viewer={viewer} now={now} loading={false} empty="No item matches this section." />,
    }
  })
  const mainMode = sectionView.ignoredMode('queue')
  const main = splitIgnored(placement.rest, (item) => item.run, mainMode)
  const ignoredRuns = [...new Map(rows.filter((item) => item.run.ignoredByMe).map((item) => [item.run.id, item.run])).values()]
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
            {personLabel(viewer.login, viewer.displayName)} · {viewer.teams.length ? viewer.teams.join(', ') : "no teams (My teams lists every team's gates)"} · ages in working time · sorted by SLA pressure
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
      {(main.ignored > 0 || mainMode !== 'hide') && (
        <Group gap="xs" justify="flex-end" data-testid="review-queue-ignored">
          {mainMode === 'hide' && (
            <Text size="xs" c="dimmed">
              +{main.ignored} ignored
            </Text>
          )}
          <IgnoredModeControl mode={mainMode} onChange={(mode) => sectionView.setIgnoredMode('queue', mode)} title="the queue" />
        </Group>
      )}
      <QueueTable items={main.shown} viewer={viewer} now={now} loading={current.isLoading}
        empty={current.error ? null : scope === 'Mine' ? 'Nothing waiting on you.' : scope === 'MyPrs' ? 'None of your PRs waits on anyone.' : 'Nothing in this queue.'} />
      <SectionBlocks blocks={after} view={sectionView} allKeys={sectionKeys} hiddenFrom={blocks} />
      <IgnoredByMe runs={ignoredRuns} login={viewer.login} />
      <Text size="xs" c="dimmed">
        "Mine" is what is assigned to you plus unassigned items from your teams that you haven't passed. "Take" is disabled on your own PRs. Passes and
        reassignments count as passes in stats, not as decisions.
      </Text>
    </>
  )
}

/** /review-queue — gates waiting on people: Mine / My teams / All, sorted by SLA pressure, for the `GET /api/review-me` viewer. */
export function ReviewQueuePage() {
  return useSuggestion('needs-you-links') ? <QueueInNeedsYou /> : <ReviewQueuePageToday />
}

function QueueInNeedsYou() {
  useReviewLiveUpdates()
  return (
    <Box p="md">
      <NeedsYouPage category="reviews" now={useNow()}>
        <Anchor component={Link} to="/reviews" size="sm">Every review, with filters and who has each</Anchor>
      </NeedsYouPage>
    </Box>
  )
}

function ReviewQueuePageToday() {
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
