import { Badge, Button, Group, Paper, Skeleton, Stack, Text, UnstyledButton } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { useEffect, useMemo, useState } from 'react'
import { TbDatabaseImport, TbFilterOff, TbPlus, TbX } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import type { GateKind, ReviewRunSummaryDto } from '../../api/reviewEngine'
import { useByoaPageContext } from '../byoa/byoaContext'
import { reviewRunsContribution } from '../byoa/pageContexts'
import { CostText } from './components/CostText'
import { FakeApiBanner } from './components/FakeApiBanner'
import { QueryErrorAlert } from './components/ReviewProblem'
import { useReviewLiveUpdates } from './reviewApi'
import { displayedRunStatus, GATE_KIND_META, RUN_STATUS_META, modelShort } from './reviewMeta'
import { FINISHED_STATUSES, IN_REVIEW_STATUSES, anyClientFilter, applyRunFilters, hasAllStatuses, toggleStatuses } from './runs/runFilters'
import { useShowFinished } from './runs/showFinished'
import { useRunsFiltersInUrl } from './runs/runsUrlState'
import { readUrlEnum } from '../../shared/useUrlState'
import { NewReviewModal } from './runs/NewReviewModal'
import { ReviewExtensionsModal } from './runs/ReviewExtensionsModal'
import { PublishDryRunsModal } from './runs/PublishDryRunsModal'
import { QueueFilterBar } from './queue/QueueFilterBar'
import { combineQueries, invalidQueryMessage, useQueueChips } from './queue/queueFilters'
import { savedKeysOf, sectionKeysOf, useSectionView } from './queue/queueSections'
import { RunsBoard } from './runs/RunsBoard'
import { RunsTable } from './runs/RunsTable'
import { RunSectionsView } from './runs/RunSections'
import { readSectionsPrefs, sectionRuns, storeSectionsPrefs } from './runs/runSectionModel'
import { RunLinesProvider } from './runs/RunLine'
import { RunsTop, type RunsLayout } from './runs/RunsTop'
import { SectionFilterChips } from './queue/SectionFilterChips'
import { useNow } from './useNow'
import { useReviewKpis, useReviewMe, useReviewRuns, useSeedReviewDemo } from './useReview'
import { useReviewUiStore, type RunsView } from './useReviewUiStore'
import { CapBanner } from './triggers/CapBanner'

function ActiveFilters({ shown, total }: { shown: number; total: number }) {
  const filters = useReviewUiStore((s) => s.runsFilters)
  const patch = useReviewUiStore((s) => s.patchRunsFilters)
  const clear = useReviewUiStore((s) => s.clearRunsFilters)
  const chips: { label: string; color: string; remove: () => void }[] = []
  let rest = filters.statuses
  if (hasAllStatuses(filters, IN_REVIEW_STATUSES)) {
    chips.push({ label: 'In review', color: 'active', remove: () => patch({ statuses: toggleStatuses(filters, IN_REVIEW_STATUSES) }) })
    rest = rest.filter((s) => !IN_REVIEW_STATUSES.includes(s))
  }
  for (const s of rest) chips.push({ label: RUN_STATUS_META[s].label, color: RUN_STATUS_META[s].color, remove: () => patch({ statuses: filters.statuses.filter((x) => x !== s) }) })
  if (filters.humans) chips.push({ label: 'Waiting on humans', color: 'pink', remove: () => patch({ humans: false }) })
  if (filters.deepRounds) chips.push({ label: 'Round 3+', color: 'gray', remove: () => patch({ deepRounds: false }) })
  for (const m of filters.models) chips.push({ label: `uses ${modelShort(m)}`, color: 'grape', remove: () => patch({ models: filters.models.filter((x) => x !== m) }) })
  return (
    <Group gap={6} mih={22}>
      <Text size="xs" fw={chips.length > 0 ? 600 : 400} c={chips.length > 0 ? undefined : 'dimmed'}>
        Showing {shown} of {total} runs
      </Text>
      {chips.length > 0 && (
        <Text size="xs" c="dimmed">
          · filtered by
        </Text>
      )}
      {chips.map((c) => (
        <Badge
          key={c.label}
          size="sm"
          color={c.color}
          variant="light"
          rightSection={
            <UnstyledButton onClick={c.remove} aria-label={`Remove ${c.label} filter`} style={{ display: 'flex' }}>
              <TbX size={11} />
            </UnstyledButton>
          }
        >
          {c.label}
        </Badge>
      ))}
      {anyClientFilter(filters) && (
        <UnstyledButton onClick={clear}>
          <Group gap={4}>
            <TbFilterOff size={13} color="var(--mantine-color-gray-5)" />
            <Text size="xs" c="gray.5" td="underline">
              Clear all
            </Text>
          </Group>
        </UnstyledButton>
      )}
    </Group>
  )
}

/** No runs at all: start one, or (when the server seeds demo data) load the demo runs. */
function NoReviewsYet({ onNew }: { onNew: () => void }) {
  const seed = useSeedReviewDemo()
  const demoUnavailable = useReviewUiStore((s) => s.demoSeedUnavailable)
  return (
    <Paper withBorder radius="md" p="xl" data-testid="review-runs-empty">
      <Stack align="center" gap="xs">
        <Text fw={700} size="lg">
          No reviews yet
        </Text>
        <Text size="sm" c="dimmed" ta="center" maw={460}>
          Start a review of a GitHub pull request or a local commit range. Runs appear here as Antiphon works through them.
        </Text>
        <Group gap="xs" mt="xs">
          <Button size="xs" leftSection={<TbPlus size={14} />} onClick={onNew} data-testid="review-runs-empty-new">
            New review
          </Button>
          {!demoUnavailable && (
            <Button size="xs" variant="default" leftSection={<TbDatabaseImport size={14} />} loading={seed.isPending} onClick={() => seed.mutate()} data-testid="review-runs-load-demo">
              Load demo data
            </Button>
          )}
        </Group>
      </Stack>
    </Paper>
  )
}

function RunsSkeleton() {
  return (
    <Stack gap={6}>
      {[0, 1, 2, 3, 4].map((i) => (
        <Skeleton key={i} h={44} radius="sm" />
      ))}
    </Stack>
  )
}

/** /reviews: every review run, in groups by who must act (default), as one list or as a board, under the numbers and the filters. */
export function ReviewRunsPage() {
  useReviewLiveUpdates()
  const me = useReviewMe().data
  // GitHub #265: filters, search and view in the URL, in step with the store.
  useRunsFiltersInUrl()
  const now = useNow()
  const filters = useReviewUiStore((s) => s.runsFilters)
  const patch = useReviewUiStore((s) => s.patchRunsFilters)
  const view = useReviewUiStore((s) => s.runsView)
  const setView = useReviewUiStore((s) => s.setRunsView)
  const [q] = useDebouncedValue(filters.q, 250)
  const [intakeOpen, setIntakeOpen] = useState(false)
  const [extensionsOpen, setExtensionsOpen] = useState(false)
  const [bulkPublishOpen, setBulkPublishOpen] = useState(false)
  // GitHub #90: the gate filter lives in the URL (?gate=MergeGate), so a link opens the list already filtered.
  const [params, setParams] = useSearchParams()
  const gateParam = params.get('gate')
  const gate = gateParam && Object.prototype.hasOwnProperty.call(GATE_KIND_META, gateParam) ? (gateParam as GateKind) : null
  const setGate = (next: GateKind | null) =>
    setParams(
      (current) => {
        const updated = new URLSearchParams(current)
        if (next) updated.set('gate', next)
        else updated.delete('gate')
        return updated
      },
      { replace: true },
    )

  // GitHub #165: the eval label filters live in the URL too (?eval=&suite=&case=&variant=), so the eval list links here filtered.
  const evalParam = params.get('eval') || undefined
  const suiteParam = params.get('suite') || undefined
  const caseParam = params.get('case') || undefined
  const variantParam = params.get('variant') || undefined
  const evalFilter = { eval: evalParam, suite: suiteParam, evalCase: caseParam, variant: variantParam }
  const evalFiltered = !!(evalFilter.eval || evalFilter.suite || evalFilter.evalCase || evalFilter.variant)
  const setParam = (key: string, value: string | null) =>
    setParams(
      (current) => {
        const updated = new URLSearchParams(current)
        if (value) updated.set(key, value)
        else updated.delete(key)
        return updated
      },
      { replace: true },
    )

  // GitHub #116: finished runs are left out on the server unless the viewer shows them (URL, then local storage).
  // GitHub #165: an eval filter shows finished runs too: eval case runs are dry runs that end closed.
  const [showFinished, setShowFinished] = useShowFinished()
  const active = showFinished || evalFiltered ? undefined : true
  const all = useReviewRuns({ active })
  // GitHub #280: the named filter chips and the search box are one review list query, read by the server.
  const queueChips = useQueueChips()
  const serverQuery = combineQueries([queueChips.query, q])
  const searched = useReviewRuns({ q: serverQuery || undefined, repo: filters.repo ?? undefined, gate: gate ?? undefined, active, ...evalFilter })
  const invalidQuery = invalidQueryMessage(searched.error)
  const kpis = useReviewKpis()
  const toggleFinished = (show: boolean) => {
    // Hiding finished runs drops a Merged or Closed status chip, which would otherwise match nothing.
    if (!show && filters.statuses.some((s) => FINISHED_STATUSES.includes(s))) patch({ statuses: filters.statuses.filter((s) => !FINISHED_STATUSES.includes(s)) })
    setShowFinished(show)
  }

  const allRuns: ReviewRunSummaryDto[] = useMemo(() => all.data?.items ?? [], [all.data])
  const base = useMemo(() => searched.data?.items ?? [], [searched.data])
  const rows = useMemo(() => applyRunFilters(base, filters), [base, filters])
  const repos = useMemo(() => [...new Set(allRuns.map((r) => r.subject.repo))].sort(), [allRuns])
  // GitHub #165: the eval suites and variants seen on the loaded runs, with the filter's own value kept selectable.
  const evalSuites = [...new Set([...allRuns.flatMap((r) => (r.eval ? [r.eval.suite] : [])), ...(suiteParam ? [suiteParam] : [])])].sort()
  const evalVariants = [...new Set([...allRuns.flatMap((r) => (r.eval?.variant ? [r.eval.variant] : [])), ...(variantParam ? [variantParam] : [])])].sort()
  const showEvalFilters = evalFiltered || evalSuites.length > 0
  const counts = useMemo(() => {
    const c = new Map<string, number>()
    for (const r of base) {
      const status = displayedRunStatus(r)
      c.set(status, (c.get(status) ?? 0) + 1)
    }
    return c
  }, [base])

  const error = all.error ?? (invalidQuery ? null : searched.error)
  const allFinishedHidden = all.data?.finishedHidden ?? 0
  const empty = !!all.data && allRuns.length === 0 && allFinishedHidden === 0
  const retry = () => {
    void all.refetch()
    void searched.refetch()
    void kpis.refetch()
  }
  // GitHub #113: the filters and the visible runs, for the header's BYOA drawer.
  useByoaPageContext(
    reviewRunsContribution({
      filters: {
        statuses: filters.statuses,
        waitingOnHumans: filters.humans,
        deepRounds: filters.deepRounds,
        models: filters.models,
        repo: filters.repo,
        q: filters.q || null,
        gate,
      },
      rows,
      total: allRuns.length,
      showFinished,
      view,
      errors: error ? [getApiErrorMessage(error, 'The runs could not be loaded.')] : [],
    }),
  )

  const evalLabel = (evalFilter.eval || evalFilter.evalCase) && (
    <Badge size="sm" variant="light" color="grape" rightSection={
      <UnstyledButton aria-label="Remove eval filter" style={{ display: 'flex' }} onClick={() =>
        setParams((current) => {
          const updated = new URLSearchParams(current)
          updated.delete('eval')
          updated.delete('case')
          return updated
        }, { replace: true })}>
        <TbX size={11} />
      </UnstyledButton>
    }>
      {[evalFilter.eval && `eval ${evalFilter.eval}`, evalFilter.evalCase && `case ${evalFilter.evalCase}`].filter(Boolean).join(' · ')}
    </Badge>
  )
  const filterBar = (
    <QueueFilterBar
      chips={queueChips.chips}
      onToggle={queueChips.toggle}
      onRemove={queueChips.removeFilter}
      search={filters.q}
      onSave={queueChips.saveFilter}
      saving={queueChips.saving}
      saveError={queueChips.saveError}
      qualifiers={queueChips.qualifiers}
      invalid={invalidQuery}
      extra={<SectionFilterChips runs={rows} />}
    />
  )
  // GitHub #265: `group=flat` or `group=sections` in the URL beats the choice kept for this person in this browser.
  const group = readUrlEnum(params, 'group', ['flat', 'sections', ''] as const, '')
  const flat = group ? group === 'flat' : !!me && readSectionsPrefs(me.login).flat
  const setLayout = (next: RunsLayout) => {
    setView(next === 'board' ? 'board' : 'table')
    if (next === 'board') return
    if (me) storeSectionsPrefs(me.login, { flat: next === 'list' })
    setParam('group', next === 'list' ? 'flat' : 'sections')
  }

  return (
    <Stack gap="xs" p="md">
      <FakeApiBanner />
      <NewReviewModal opened={intakeOpen} onClose={() => setIntakeOpen(false)} />
      {extensionsOpen && <ReviewExtensionsModal onClose={() => setExtensionsOpen(false)} />}
      <PublishDryRunsModal opened={bulkPublishOpen} onClose={() => setBulkPublishOpen(false)} repos={repos} repo={filters.repo} />
      {/* GitHub #303: a reached automatic-review cap (or a warning), its reset time and the PRs it skipped. */}
      <CapBanner />
      <RunsTop
        // While the list for a new toggle loads, the previous list is a placeholder: its count and "finished hidden" are
        // not this view's, so the line waits for the answer instead of saying "reviews" over the hidden count (GitHub #116).
        summary={all.data && !all.isPlaceholderData
          ? [`${allRuns.length} ${active ? 'active' : 'reviews'}`, allFinishedHidden > 0 && `${allFinishedHidden} finished hidden`, 'live']
            .filter(Boolean).join(' · ')
          : null}
        kpis={kpis.data}
        kpiError={kpis.error && !kpis.data
          ? <QueryErrorAlert title="Could not load the numbers" error={kpis.error} onRetry={() => void kpis.refetch()}
            retrying={kpis.isFetching} />
          : null}
        runs={allRuns}
        counts={counts}
        now={now}
        layout={view === 'board' ? 'board' : flat ? 'list' : 'groups'}
        onLayout={setLayout}
        search={{ busy: searched.isFetching && !!filters.q, invalid: !!invalidQuery }}
        showFinished={showFinished}
        onShowFinished={toggleFinished}
        finished={searched.data?.finished}
        repos={repos}
        gate={gate}
        onGate={setGate}
        extraFilters={showEvalFilters ? [
          { label: 'Eval suite', placeholder: 'Any eval suite', data: evalSuites, value: evalFilter.suite ?? null,
            onChange: (v) => setParam('suite', v) },
          { label: 'Eval variant', placeholder: 'Any variant', data: evalVariants, value: evalFilter.variant ?? null,
            onChange: (v) => setParam('variant', v) },
        ] : []}
        evalLabel={evalLabel}
        chips={filterBar}
        mayStats={!!me?.maySaveInstanceWorkflow}
        onNew={() => setIntakeOpen(true)}
        onExtensions={() => setExtensionsOpen(true)}
        onPublish={() => setBulkPublishOpen(true)}
      />

      {error && <QueryErrorAlert title="Could not load review runs" error={error} onRetry={retry} retrying={all.isFetching || searched.isFetching} />}

      {all.isLoading ? (
        <>
          <Skeleton h={96} radius="md" />
          <RunsSkeleton />
        </>
      ) : empty ? (
        <NoReviewsYet onNew={() => setIntakeOpen(true)} />
      ) : all.data ? (
        <RunsList rows={rows} total={base.length} view={view} flat={flat} now={now} />
      ) : null}
    </Stack>
  )
}

/** The active filters, the groups, list or board, and the cost footer. */
function RunsList({ rows: filtered, total, view, flat, now }: {
  rows: ReviewRunSummaryDto[]
  /** How many runs the server listed, before the filters of this page. */
  total: number
  view: RunsView
  flat: boolean
  now: number
}) {
  const filters = useReviewUiStore((s) => s.runsFilters)
  const sectionView = useSectionView()
  const [urlParams] = useSearchParams()
  const saved = savedKeysOf(urlParams)
  const rows = saved.length === 0 ? filtered
    : filtered.filter((run) => saved.every((key) => sectionKeysOf(run, sectionView.custom).includes(key)))
  const cost = rows.reduce((sum, r) => sum + r.costUsd, 0)
  const costSplit = { actual: rows.reduce((sum, r) => sum + r.costActualUsd, 0), estimate: rows.reduce((sum, r) => sum + r.costEstimatedUsd, 0) }
  // GitHub #226: sections by who must act (the default), over the filtered rows; "List" shows them flat.
  const me = useReviewMe().data
  const sections = me ? sectionRuns(rows, { login: me.login, teams: me.teams ?? [] }) : null
  const forMe = sections?.me.length
  useEffect(() => {
    if (forMe === undefined) return
    const previous = document.title
    document.title = forMe > 0 ? `(${forMe}) Reviews · Antiphon` : 'Reviews · Antiphon'
    return () => {
      document.title = previous
    }
  }, [forMe])
  return (
    <>
      {(anyClientFilter(filters) || saved.length > 0) && <ActiveFilters shown={rows.length} total={total} />}

      {me && sections && !flat ? (
        <RunLinesProvider login={me.login} now={now}>
          <RunSectionsView builtIn={sections} login={me.login} view={sectionView}
            rest={view === 'board' ? (runs) => <RunsBoard runs={runs} now={now} /> : undefined} />
        </RunLinesProvider>
      ) : view === 'table' ? <RunsTable runs={rows} now={now} /> : <RunsBoard runs={rows} now={now} />}

      <Group justify="space-between" px={4}>
        <Text size="xs" c="dimmed">
          Cost in dollars: metered API calls are actual; seat models are an API-equivalent estimate (not billed). Hover a cost for the exact amount.
        </Text>
        <Text size="xs" ff="monospace">
          Σ <CostText usd={cost} split={costSplit} /> over {rows.length} shown
        </Text>
      </Group>
    </>
  )
}
