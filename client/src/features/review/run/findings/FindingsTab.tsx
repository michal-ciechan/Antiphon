import { Badge, Box, Button, Group, Paper, Stack, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { notifications } from '@mantine/notifications'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { ReviewFindingDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { useSetUrlParam } from '../../../../shared/useUrlState'
import { useByoaSelection } from '../../../byoa/byoaContext'
import { findingSelection } from '../../../byoa/pageContexts'
import { BlastPanel } from '../../components/Blast'
import { SectionLabel } from '../../components/SectionLabel'
import { personLabel } from '../../reviewFormat'
import { useRespondToFindings } from '../../useReview'
import { GatePanel } from '../GatePanel'
import { lastDecidedGate, openGate } from '../gateRules'
import { toResponses, type Draft, type Drafts } from './drafts'
import { DroppedFindings } from './DroppedFindings'
import { FindingDetail } from './FindingDetail'
import { FindingList } from './FindingList'
import { ShadowFindings } from './ShadowFindings'
import { groupFindings } from './findingGroups'
import { FIX_BUCKETS, fixBucket, fixCounts, type FixBucket } from './fixStatus'
import { SubmitBar } from './SubmitBar'
import { FindingsTabNext } from './FindingsTabNext'
import { useSuggestion } from '../../../../shared/suggestions'

type FindingsTabProps = Parameters<typeof FindingsTabToday>[0]

export function FindingsTab(props: FindingsTabProps) {
  const grouped = useSuggestion('findings-groups')
  const inList = useSuggestion('decide-in-list')
  return grouped || inList ? <FindingsTabNext {...props} /> : <FindingsTabToday {...props} />
}

/**
 * The PR review split view (design §11.2): findings list, the selected finding with its composer,
 * and a rail with the gate panel (the open gate, else the last decided one) and blast radius.
 * Drafts collect across findings and post together. The viewer comes from `GET /api/review-me`.
 * `initialFindingKey` (the page's `?finding=`) selects that finding and scrolls it into view once; an unknown key
 * keeps the default selection. GitHub #265: selecting a finding writes its key back to `?finding=` (replacing the history
 * entry), so a reload or a copied link shows the same finding; it never scrolls again.
 */
function FindingsTabToday({
  run,
  findings,
  viewer,
  now,
  initialFindingKey = null,
}: {
  run: ReviewRunDetailDto
  findings: ReviewFindingDto[]
  viewer: ReviewViewerDto
  now: number
  initialFindingKey?: string | null
}) {
  const [drafts, setDrafts] = useState<Drafts>({})
  // the finding the address linked when the tab opened: scrolled to once, not again when a selection rewrites `?finding=`
  const [linked] = useState(() => findings.find((f) => f.key === initialFindingKey) ?? null)
  const [selectedId, setSelectedId] = useState<string | null>(linked?.id ?? null)
  const listRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!linked) return
    const testId = `review-finding-${linked.key}`
    const items = listRef.current?.querySelectorAll<HTMLElement>('[data-testid^="review-finding-"]') ?? []
    Array.from(items).find((el) => el.dataset.testid === testId)?.scrollIntoView({ block: 'center' })
  }, [linked])
  const setUrlParam = useSetUrlParam()
  const select = useCallback(
    (id: string) => {
      setSelectedId(id)
      const key = findings.find((f) => f.id === id)?.key
      if (key) setUrlParam('finding', key)
    },
    [findings, setUrlParam],
  )
  const wide = useMediaQuery('(min-width: 1200px)', true)
  const respond = useRespondToFindings(run.id)
  // A local review (commit range, no pull request) has nowhere to post: replies stay in Antiphon.
  const hostless = run.subject.host === 'Local'
  // GitHub #320: what the fix checks say over all findings, each count a filter of the list.
  const [fixFilter, setFixFilter] = useState<FixBucket | null>(null)
  const checked = findings.some((f) => f.fixCheck)
  const counts = useMemo(() => fixCounts(findings), [findings])
  const shown = useMemo(() => (fixFilter ? findings.filter((f) => fixBucket(f) === fixFilter) : findings), [findings, fixFilter])
  const groups = useMemo(() => groupFindings(shown, hostless), [shown, hostless])
  const selected = findings.find((f) => f.id === selectedId) ?? groups[0]?.items[0]
  // GitHub #113: the selected finding goes into the BYOA drawer's context.
  useByoaSelection(selected ? findingSelection(selected, run.id) : null)
  const gate = openGate(run) ?? lastDecidedGate(run)
  const isAuthor = viewer.login === run.subject.authorLogin
  const viewerName = personLabel(viewer.login, viewer.displayName)
  const setDraft = useCallback((id: string, d: Draft | undefined) => setDrafts((prev) => ({ ...prev, [id]: d })), [])
  const hostLabel = run.subject.host === 'GitHub' ? 'GitHub' : 'the code host'

  const submit = () => {
    const responses = toResponses(drafts)
    respond.mutate(responses, {
      onSuccess: (result) => {
        setDrafts({})
        const replies = `${result.items.length} ${result.items.length === 1 ? 'reply' : 'replies'}`
        notifications.show({
          color: 'success',
          title: hostless ? `Saved ${replies}` : `Posted ${replies}`,
          message: hostless
            ? 'Kept in Antiphon: this review has no pull request to post to.'
            : `Saved in Antiphon; syncing to ${hostLabel} as one review signed by ${viewerName}.`,
        })
      },
    })
  }

  return (
    <Stack gap="sm">
      {checked && (
        <Group gap={6} wrap="wrap" data-testid="review-fix-counts">
          <Text size="xs" c="dimmed">
            Fix check:
          </Text>
          {FIX_BUCKETS.map(({ bucket, label, color }) => (
            <Button
              key={bucket}
              size="compact-xs"
              color={color}
              variant={fixFilter === bucket ? 'filled' : 'light'}
              disabled={counts[bucket] === 0 && fixFilter !== bucket}
              onClick={() => setFixFilter((current) => (current === bucket ? null : bucket))}
              data-testid={`review-fix-filter-${bucket}`}
            >
              {label} {counts[bucket]}
            </Button>
          ))}
          {fixFilter && (
            <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setFixFilter(null)}>
              Show all
            </Button>
          )}
        </Group>
      )}
      <Box
        style={{
          display: 'grid',
          gridTemplateColumns: wide ? 'minmax(260px, 320px) minmax(0, 1fr) minmax(260px, 300px)' : 'minmax(0, 1fr)',
          gap: 12,
          alignItems: 'start',
        }}
      >
        <Box ref={listRef}>
          <FindingList groups={groups} selectedId={selected?.id ?? null} drafts={drafts} onSelect={select} host={run.subject.host} />
        </Box>
        <Paper withBorder radius="md" p="sm">
          {selected ? (
            <FindingDetail
              finding={selected}
              subject={run.subject}
              draft={drafts[selected.id]}
              onDraft={(d) => setDraft(selected.id, d)}
              actorName={viewerName}
              isAuthor={isAuthor}
              now={now}
            />
          ) : (
            <Text size="sm" c="dimmed">
              No findings yet. They appear here after the round publishes.
            </Text>
          )}
        </Paper>
        <Stack gap="sm">
          {gate ? (
            <GatePanel key={gate.id} run={run} gate={gate} findings={findings} viewer={viewer} now={now} />
          ) : (
            <Paper withBorder p="xs" radius="md">
              <SectionLabel>Gate</SectionLabel>
              <Text size="xs" c="dimmed">
                No gate is open on this run.
              </Text>
            </Paper>
          )}
          <Paper withBorder p="xs" radius="md">
            <SectionLabel>Blast radius</SectionLabel>
            {run.blastRadius ? (
              <BlastPanel blast={run.blastRadius} />
            ) : (
              <Text size="xs" c="dimmed">
                Not categorised yet.
              </Text>
            )}
            {run.categories.length > 0 && (
              <Group gap={4} mt={6}>
                {run.categories.map((c) => (
                  <Badge key={c} size="xs" variant="light" color="gray" tt="none">
                    {c}
                  </Badge>
                ))}
              </Group>
            )}
          </Paper>
        </Stack>
      </Box>
      <DroppedFindings runId={run.id} />
      <ShadowFindings run={run} />
      <SubmitBar
        drafts={drafts}
        findings={findings}
        actorName={viewerName}
        hostLabel={hostLabel}
        hostless={hostless}
        submitting={respond.isPending}
        onSubmit={submit}
        onDiscard={() => setDrafts({})}
      />
    </Stack>
  )
}
