import { ActionIcon, Alert, Badge, Box, Button, Group, Modal, Paper, Popover, SegmentedControl, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { RunPrRef } from '../../components/RunPrRef'
import { useMediaQuery } from '@mantine/hooks'
import { Background, Controls, MarkerType, ReactFlow, type Edge, type EdgeTypes, type Node, type NodeTypes, type ReactFlowInstance } from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import { useEffect, useMemo, useRef, useState } from 'react'
import { TbArrowsMaximize, TbArrowsMinimize, TbChevronDown, TbChevronRight, TbInfoCircle, TbMaximize, TbMinimize, TbShieldCheck } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../../api/client'
import type { NodeExecutionDto, NodeKind, NodeStatus, ReviewRunDetailDto, WorkflowDiagnosticDto, WorkflowEdgeDto, WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { useSuggestion } from '../../../../shared/suggestions'
import { useByoaSelection } from '../../../byoa/byoaContext'
import { workflowNodeSelection } from '../../../byoa/pageContexts'
import { QueryErrorAlert } from '../../components/ReviewProblem'
import { SectionLabel } from '../../components/SectionLabel'
import { shaRange, triggerLabel } from '../../reviewFormat'
import { useReviewWorkflow, useReviewWorkflowPolicy, useValidateWorkflow } from '../../useReview'
import { useReviewUiStore } from '../../useReviewUiStore'
import { graphExecution } from './executionOutput'
import { FloatingWindow } from './FloatingWindow'
import { useDocumentFullscreen } from './useDocumentFullscreen'
import { NodeSidePanel, ValidationPanel } from './NodeSidePanel'
import { ReviewDownloadMenu } from '../download/ReviewDownloadMenu'
import { backEdgeTaken, edgeTakenIn, execsIn, fanOutStatus, groupByItem, iterationInfo, iterationsOf, rollupStatus, workflowStatusMeta } from './overlay'
import { NODE_H, NODE_W, layoutWorkflow, parseNodeId, sectionNodeId, type LaidEdge } from './workflowLayout'
import { diagnosticCounts } from './workflowDiagnostics'
import { WorkflowDraftComparison } from './WorkflowDraftComparison'
import { WorkflowNodeDraftFields } from './WorkflowNodeDraftFields'
import { WorkflowRevisions } from './WorkflowRevisions'
import { WorkflowRouteFields } from './WorkflowRouteFields'
import { draftDirty, topologyKey, withBackEdges } from './workflowDraft'
import { WorkflowTopologyControls } from './WorkflowTopologyControls'
import { layoutWorkflowNext, type RoutedEdge } from './graphLayoutNext'
import { GraphToolbarNext } from './GraphToolbarNext'
import { RoutedEdgeView, type RoutedFlowEdge } from './RoutedEdge'
import { LaneEdgeView, SectionNodeView, StepNodeView, type LaneEdge, type SectionNode, type StepNode } from './WorkflowNodes'

const nodeTypes: NodeTypes = { step: StepNodeView, section: SectionNodeView }
const edgeTypes: EdgeTypes = { lane: LaneEdgeView, routed: RoutedEdgeView }

const EDGE_GREY = '#4a4d53'
/** Suggestion `run-graph`: lighter lines, and one colour for every way back. */
const LINE_COLOR = '#6b6e76'
const LOOP_COLOR = '#d19a4a'
/** the path the run took in the shown iteration */
const EDGE_TAKEN = '#4dabf7'
const BACK_COLOR: Partial<Record<NodeKind, string>> = { Wait: '#ffa92e', Gate: '#f06595' }

function edgeColor(e: LaidEdge, graph: WorkflowGraphDto, taken: boolean): string {
  if (taken) return EDGE_TAKEN
  if (e.isBackEdge) return BACK_COLOR[graph.nodes.find((n) => n.id === e.members[0].from)?.kind ?? 'Code'] ?? '#909296'
  return EDGE_GREY
}

const LEGEND_STATES: [NodeStatus, NodeKind?][] = [
  ['Succeeded'], ['Running'], ['Waiting', 'Gate'], ['Waiting', 'Wait'],
  ['Failed'], ['FailedContinued'], ['Pending'], ['NotReached'],
]

function WorkflowLegend({ hint }: { hint: string }) {
  return (
    <Stack gap={6}>
      <SectionLabel>Legend</SectionLabel>
      {LEGEND_STATES.map(([status, kind]) => {
        const { hex, label } = workflowStatusMeta(status, kind)
        return (
          <Group key={label} gap={6}>
            <Box w={14} h={10} style={{ borderRadius: 2, border: `2px ${status === 'NotReached' || status === 'Pending' ? 'dashed' : 'solid'} ${hex}` }} />
            <Text size="xs">{label}</Text>
          </Group>
        )
      })}
      <Group gap={6}>
        <Box w={18} h={3} style={{ background: EDGE_TAKEN, borderRadius: 2 }} />
        <Text size="xs">edge taken in this iteration (from each step's outcome)</Text>
      </Group>
      <Group gap={6}>
        <Badge size="xs" variant="outline" color="orange" tt="none">
          ↺ 1/20
        </Badge>
        <Text size="xs">back edge: times taken / iteration limit</Text>
      </Group>
      <Text size="xs" c="dimmed">
        {hint}
      </Text>
    </Stack>
  )
}

/** `?graph=fullscreen` opens the graph full screen; it is a deep link, and Back leaves it. */
const FULLSCREEN_PARAM = 'graph'
const DRAFT_VALIDATION_DELAY_MS = 350

/** A diagnostic edge's key: an edge of the validated graph is matched to the shown graph by endpoints and label. */
const edgeKey = (edge: Pick<WorkflowEdgeDto, 'from' | 'to' | 'label'>) => `${edge.from}\n${edge.to}\n${edge.label ?? ''}`

/**
 * The run overlaid on its workflow graph: status colours, fan-out items by `itemKey`, the edges the
 * run took (from each execution's `outcome`) highlighted, and iteration counts on back edges.
 * Fullscreen shows the same graph filling the window, with step details in a floating window.
 */
function WorkflowGraph({ run, graph, now, draftKey }: { run: ReviewRunDetailDto; graph: WorkflowGraphDto; now: number; draftKey: string }) {
  // Waiting for approval (src/stories/suggestions): a closer layout, lines that go round the steps, and the whole width for the graph.
  const closer = useSuggestion('run-graph')
  const phone = useMediaQuery('(max-width: 640px)', false)
  const iterations = useMemo(() => iterationsOf(run), [run])
  const latest = iterations[iterations.length - 1] ?? 1
  const [picked, setPicked] = useState<number | null>(null)
  const iteration = picked ?? latest
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const stored = useReviewUiStore((s) => s.sectionCollapse[graph.name])
  const setCollapsed = useReviewUiStore((s) => s.setSectionCollapsed)
  const setAllCollapsed = useReviewUiStore((s) => s.setAllSectionsCollapsed)
  const draft = useReviewUiStore((s) => s.workflowDrafts[draftKey])
  const setDraft = useReviewUiStore((s) => s.setWorkflowDraft)
  const [comparingDraft, setComparingDraft] = useState(false)
  const [revisionsOpen, setRevisionsOpen] = useState(false)
  /** a saved revision compared with the draft, by step id (GH-62 S3) */
  const [revisionCompare, setRevisionCompare] = useState<WorkflowGraphDto | null>(null)
  const validate = useValidateWorkflow()
  const { mutate: validateGraph } = validate
  const candidate = draft?.graph ?? graph
  const edited = draft !== undefined && draft.graph !== draft.base
  const dirty = useMemo(() => draftDirty(draft), [draft])
  // D-12: the canvas shows the draft graph or the pinned run; the draft by default once its topology differs
  const [viewChoice, setViewChoice] = useState<'draft' | 'pinned' | null>(null)
  const topologyChanged = useMemo(() => !!draft && topologyKey(draft.base) !== topologyKey(draft.graph), [draft])
  const view = draft ? (viewChoice ?? (topologyChanged ? 'draft' : 'pinned')) : 'pinned'
  const draftView = view === 'draft'
  const shownGraph = useMemo(() => (draftView ? withBackEdges(candidate) : graph), [draftView, candidate, graph])
  const validationTimer = useRef<number | null>(null)
  const currentValidation = validate.variables === candidate
  const validationResult = currentValidation ? validate.data : undefined
  const validationError = currentValidation ? validate.error : null

  useEffect(() => {
    if (!edited) return
    const timer = window.setTimeout(() => {
      validationTimer.current = null
      validateGraph(candidate)
    }, DRAFT_VALIDATION_DELAY_MS)
    validationTimer.current = timer
    return () => {
      window.clearTimeout(timer)
      if (validationTimer.current === timer) validationTimer.current = null
    }
  }, [candidate, edited, validateGraph])

  useEffect(() => {
    if (!dirty) return
    function confirmLeaving(event: BeforeUnloadEvent) {
      event.preventDefault()
      event.returnValue = true
    }
    window.addEventListener('beforeunload', confirmLeaving)
    return () => window.removeEventListener('beforeunload', confirmLeaving)
  }, [dirty])

  function validateNow() {
    if (validationTimer.current !== null) {
      window.clearTimeout(validationTimer.current)
      validationTimer.current = null
    }
    validateGraph(candidate)
  }

  function changeDraftNode(updated: WorkflowNodeDto) {
    if (!draft) return
    // Each edit has a distinct graph object; validation results belong to that object.
    const nodes = draft.graph.nodes.map((node) => (node.id === updated.id ? updated : node))
    setDraft(draftKey, { ...draft, graph: { ...draft.graph, nodes } })
  }

  /** A topology edit: show the draft canvas, with the step to select (and its section) open. */
  function changeDraftTopology(next: WorkflowGraphDto, select: string | null) {
    if (!draft) return
    setDraft(draftKey, { ...draft, graph: next })
    setViewChoice('draft')
    setSelectedId(select)
    const home = select === null ? undefined : next.sections.find((section) => section.nodeIds.includes(select))
    if (home && (stored?.[home.id] ?? home.collapsed)) setCollapsed(graph.name, home.id, false)
  }

  function discardDraft() {
    if (dirty && !window.confirm('Discard your workflow draft?')) return
    setComparingDraft(false)
    setRevisionCompare(null)
    setViewChoice(null)
    setDraft(draftKey)
    validate.reset()
  }

  function openRevisionAsDraft(revision: WorkflowGraphDto): string | null {
    if (dirty && !window.confirm('Replace your workflow draft with this revision?')) return null
    setRevisionCompare(null)
    validate.reset()
    setViewChoice(null)
    setDraft(draftKey, { base: graph, graph: revision })
    return null
  }

  function compareRevision(revision: WorkflowGraphDto): string | null {
    setComparingDraft(false)
    setRevisionCompare(revision)
    return null
  }

  const policy = useReviewWorkflowPolicy(run.id, run.workflowRevisionId)
  const [inlineFlow, setInlineFlow] = useState<ReactFlowInstance | null>(null)
  const [fullscreenFlow, setFullscreenFlow] = useState<ReactFlowInstance | null>(null)
  const inspectorHeading = useRef<HTMLHeadingElement>(null)
  const [diagnosticFocus, setDiagnosticFocus] = useState<{ target: string; endpoints: string[] } | null>(null)
  const knownNodes = useMemo(() => new Set(candidate.nodes.map((node) => node.id)), [candidate.nodes])
  const { nodeDiagnostics, edgeDiagnostics } = useMemo(() => {
    const nodeDiagnostics = new Map<string, WorkflowDiagnosticDto[]>()
    const edgeDiagnostics = new Map<string, WorkflowDiagnosticDto[]>()
    for (const diagnostic of validationResult?.diagnostics ?? []) {
      for (const id of new Set(diagnostic.nodeIds)) {
        const items = nodeDiagnostics.get(id) ?? []
        items.push(diagnostic)
        nodeDiagnostics.set(id, items)
      }
      const edge = diagnostic.edge
      if (edge) {
        // the validated graph is the candidate (D-16): its indexed edge, else every edge with those endpoints
        const indexed = edge.index === undefined ? undefined : candidate.edges[edge.index]
        const matches = indexed && indexed.from === edge.from && indexed.to === edge.to
          ? [indexed]
          : candidate.edges.filter((other) => other.from === edge.from && other.to === edge.to)
        for (const key of new Set(matches.map(edgeKey))) {
          const items = edgeDiagnostics.get(key) ?? []
          items.push(diagnostic)
          edgeDiagnostics.set(key, items)
        }
      }
    }
    return { nodeDiagnostics, edgeDiagnostics }
  }, [candidate.edges, validationResult])
  const wide = useMediaQuery('(min-width: 1100px)', true)
  const [params, setParams] = useSearchParams()
  const fullscreen = params.get(FULLSCREEN_PARAM) === 'fullscreen'
  const browser = useDocumentFullscreen()
  const openFullscreen = () => {
    setParams((p) => {
      p.set(FULLSCREEN_PARAM, 'fullscreen')
      return p
    })
    browser.enter()
  }
  const closeFullscreen = () => {
    browser.exit()
    setParams(
      (p) => {
        p.delete(FULLSCREEN_PARAM)
        return p
      },
      { replace: true },
    )
  }

  // the workflow's default (`collapsed`) until the viewer toggles a section
  const collapsed = useMemo(() => {
    const set = new Set<string>()
    for (const s of shownGraph.sections) if (stored?.[s.id] ?? s.collapsed) set.add(s.id)
    return set
  }, [shownGraph.sections, stored])
  const collapseKey = [...collapsed].sort().join(',')
  const execs = useMemo(() => (draftView ? new Map<string, NodeExecutionDto[]>() : execsIn(run, iteration)), [draftView, run, iteration])

  // Fan-out steps (executions with an itemKey) can be shown as one node per agent.
  const [expandedSteps, setExpandedSteps] = useState<ReadonlySet<string>>(() => new Set())
  const agentsByStep = useMemo(() => {
    const m = new Map<string, string[]>()
    for (const n of draftView ? [] : run.nodes) {
      if (!n.itemKey) continue
      const items = m.get(n.nodeId) ?? []
      if (!items.includes(n.itemKey)) items.push(n.itemKey)
      m.set(n.nodeId, items)
    }
    return m
  }, [draftView, run.nodes])
  const expandedItems = useMemo(() => {
    const m = new Map<string, string[]>()
    for (const id of expandedSteps) {
      // the agents of the shown iteration; a step that did not run in it shows every agent it ever had
      const shownNow = groupByItem(execs.get(id) ?? []).map((g) => g.itemKey).filter((k): k is string => !!k)
      const items = shownNow.length > 0 ? shownNow : (agentsByStep.get(id) ?? [])
      if (items.length > 0) m.set(id, items)
    }
    return m
  }, [expandedSteps, execs, agentsByStep])
  const expandKey = [...expandedItems].map(([k, v]) => `${k}:${v.join('+')}`).sort().join(',')
  const toggleExpand = (stepId: string) =>
    setExpandedSteps((prev) => {
      const next = new Set(prev)
      if (next.has(stepId)) next.delete(stepId)
      else next.add(stepId)
      return next
    })
  const fanSteps = [...agentsByStep.keys()]

  const layout = useMemo(
    () => (closer ? layoutWorkflowNext(shownGraph, collapsed, expandedItems, phone ? 2 : undefined) : layoutWorkflow(shownGraph, collapsed,
      expandedItems)),
    [closer, phone, shownGraph, collapsed, expandedItems],
  )

  function focusDiagnostic(diagnostic: WorkflowDiagnosticDto, target: string) {
    const endpoints = [...new Set([target, ...(diagnostic.edge ? [diagnostic.edge.from, diagnostic.edge.to] : [])])]
    // a step that only the draft has is on the draft canvas
    const focusGraph = shownGraph.nodes.some((node) => node.id === target) ? shownGraph : candidate
    if (focusGraph !== shownGraph) setViewChoice('draft')
    for (const section of focusGraph.sections) {
      if (collapsed.has(section.id) && section.nodeIds.some((id) => endpoints.includes(id)))
        setCollapsed(graph.name, section.id, false)
    }
    setSelectedId(layout.nodes.find((node) => node.stepId === target)?.id ?? target)
    setDiagnosticFocus({ target, endpoints })
  }

  const activeFlow = fullscreen ? fullscreenFlow : inlineFlow
  useEffect(() => {
    if (!diagnosticFocus || !selectedId || parseNodeId(selectedId).stepId !== diagnosticFocus.target) return
    const nodes = layout.nodes
      .filter((node) => diagnosticFocus.endpoints.includes(node.stepId))
      .map((node) => ({ id: node.id }))
    const frame = requestAnimationFrame(() => {
      inspectorHeading.current?.focus()
      if (nodes.length > 0) void activeFlow?.fitView({ nodes, maxZoom: 1.3, padding: 0.3 })
      setDiagnosticFocus(null)
    })
    return () => cancelAnimationFrame(frame)
  }, [activeFlow, diagnosticFocus, layout.nodes, selectedId])

  const flowNodes = useMemo(() => {
    const out: Node[] = []
    const childrenOf = (def: WorkflowNodeDto) => def.kind === 'FanOut'
      ? (execs.get(typeof def.params.node === 'string' ? def.params.node : 'reviewer') ?? []).filter((e) => e.itemKey)
      : []
    const defs = new Map(shownGraph.nodes.map((def) => [def.id, def]))
    for (const s of layout.sections) {
      const section: SectionNode = {
        id: sectionNodeId(s.id),
        type: 'section',
        position: { x: s.x, y: s.y },
        width: s.width,
        height: s.height,
        draggable: false,
        selectable: false,
        zIndex: s.collapsed ? 1 : -1,
        style: { pointerEvents: s.collapsed ? 'all' : 'none' },
        data: {
          title: s.title,
          collapsed: s.collapsed,
          dir: s.dir,
          members: s.nodeIds.map((id) => {
            const def = defs.get(id)
            const status = rollupStatus(execs.get(id))
            return { id, kind: def?.kind, status: def ? fanOutStatus(status, childrenOf(def)) : status }
          }),
          diagnostics: [...new Set(s.nodeIds.flatMap((id) => nodeDiagnostics.get(id) ?? []))],
          // A section is a group of steps: its download takes every execution of every member step.
          download: !draftView && run.nodes.some((n) => s.nodeIds.includes(n.nodeId)) ? { runId: run.id, nodes: s.nodeIds } : null,
          onToggle: () => setCollapsed(graph.name, s.id, !s.collapsed),
        },
      }
      out.push(section)
    }
    for (const n of layout.nodes) {
      const stepExecs = execs.get(n.stepId) ?? []
      const mine = n.item ? stepExecs.filter((x) => x.itemKey === n.item) : stepExecs
      const agents = agentsByStep.get(n.stepId) ?? []
      const children = childrenOf(n.def)
      const step: StepNode = {
        id: n.id,
        type: 'step',
        position: { x: n.x, y: n.y },
        width: NODE_W,
        height: NODE_H,
        draggable: false,
        data: {
          def: n.def,
          diagnostics: nodeDiagnostics.get(n.stepId) ?? [],
          status: fanOutStatus(rollupStatus(mine), children),
          execs: mine.map(graphExecution),
          items: n.item ? [] : groupByItem(n.def.kind === 'FanOut' ? children : mine).filter((g) => g.itemKey !== null)
            .map(({ itemKey, execs, status }) => ({ ...execs.find((e) => e.status === status)!, itemKey, status })),
          now,
          iterationsRun: draftView ? 0 : new Set(run.nodes.filter((x) => x.nodeId === n.stepId && (!n.item || x.itemKey === n.item)).map((x) => x.iteration)).size,
          dir: n.dir,
          selected: false,
          item: n.item,
          expandable: agents.length > 0,
          expanded: expandedSteps.has(n.stepId),
          agentCount: agents.length,
          onToggleExpand: agents.length > 0 ? () => toggleExpand(n.stepId) : undefined,
          clear: closer,
        },
      }
      out.push(step)
    }
    return out
  }, [layout, execs, draftView, run.id, run.nodes, graph.name, setCollapsed, agentsByStep, expandedSteps, nodeDiagnostics,
    shownGraph.nodes, now, closer])

  const selectedNodes = useMemo(() => selectedId === null ? flowNodes : flowNodes.map((node) =>
    node.id === selectedId ? { ...node, data: { ...node.data, selected: true } } : node
  ), [flowNodes, selectedId])

  const flowEdges = useMemo(() => {
    // an edge animates while its visible target runs; for an agent node, only that agent's executions count
    const targetRunning = (target: string) => {
      const t = parseNodeId(target)
      return (execs.get(t.stepId) ?? []).some((x) => (!t.item || x.itemKey === t.item) && x.status === 'Running')
    }
    const out: Edge[] = []
    for (const e of layout.edges) {
      const taken = !draftView && e.members.some((m) => edgeTakenIn(run, execs, m))
      const diagnostics = diagnosticCounts([...new Set(e.members.flatMap((edge) => edgeDiagnostics.get(edgeKey(edge)) ?? []))])
      const color = diagnostics.label ? (diagnostics.errors ? '#ff8787' : '#ffd43b') : edgeColor(e, shownGraph, taken)
      const marker = { type: MarkerType.ArrowClosed, color, width: 14, height: 14 }
      const backLabel = e.isBackEdge
        ? `↺ ${draftView ? '' : `${e.members.reduce((s, m) => s + backEdgeTaken(run, m), 0)}/`}${e.maxIterations ?? '∞'}${e.label ? ` ${e.label}` : ''}`
        : null
      const label = [backLabel ?? e.label, diagnostics.label].filter(Boolean).join(' · ')
      if (closer) {
        const { points, labelAt } = e as RoutedEdge
        const line = taken || diagnostics.label ? color : e.isBackEdge ? LOOP_COLOR : LINE_COLOR
        const routed: RoutedFlowEdge = {
          id: e.id, type: 'routed', source: e.source, target: e.target, sourceHandle: e.sourceHandle, targetHandle: e.targetHandle,
          markerEnd: { ...marker, color: line },
          animated: taken && !e.isBackEdge && targetRunning(e.target),
          zIndex: taken ? 1 : 0,
          style: { stroke: line, strokeWidth: diagnostics.label ? 2.6 : taken ? 2.2 : 1.3,
            strokeDasharray: e.isBackEdge ? '5 4' : undefined },
          data: { points, labelAt, label, color: taken || diagnostics.label ? color : e.isBackEdge ? LOOP_COLOR : '#a6a7ab',
            strong: taken },
        }
        out.push(routed)
        continue
      }
      if (e.lane) {
        const lane: LaneEdge = {
          id: e.id,
          type: 'lane',
          source: e.source,
          target: e.target,
          sourceHandle: e.sourceHandle,
          targetHandle: e.targetHandle,
          markerEnd: marker,
          style: { stroke: color, strokeWidth: diagnostics.label ? 2.6 : taken ? 2 : 1.4, strokeDasharray: '5 4' },
          data: { laneX: e.lane.x, dropY: e.lane.dropY, label, color },
        }
        out.push(lane)
        continue
      }
      out.push({
        id: e.id,
        type: 'smoothstep',
        source: e.source,
        target: e.target,
        sourceHandle: e.sourceHandle,
        targetHandle: e.targetHandle,
        markerEnd: marker,
        animated: taken && !e.isBackEdge && targetRunning(e.target),
        style: { stroke: color, strokeWidth: diagnostics.label ? 2.6 : taken ? 2.2 : e.isBackEdge ? 1.4 : 1.1, strokeDasharray: e.isBackEdge ? '5 4' : undefined },
        label: label || undefined,
        labelStyle: { fill: diagnostics.label || e.isBackEdge || taken ? color : '#909296', fontSize: 10, fontWeight: taken ? 700 : 400 },
        labelBgStyle: { fill: '#1a1b1e' },
        labelBgPadding: [4, 2],
        labelBgBorderRadius: 4,
      })
    }
    return out
  }, [layout, execs, draftView, shownGraph, run, edgeDiagnostics, closer])
  const shown = iterationInfo(run, iteration)

  // a selected agent node shows its step's description with only that agent's executions
  const selection = selectedId ? parseNodeId(selectedId) : null
  const selectedDef = selection ? shownGraph.nodes.find((n) => n.id === selection.stepId) : undefined
  const pinnedDef = selection ? graph.nodes.find((n) => n.id === selection.stepId) : undefined
  const policyMatchesGraph = policy.data?.runId === run.id && policy.data.revisionId === run.workflowRevisionId && policy.data.hash === graph.hash
  const selectedPolicy = policyMatchesGraph ? policy.data?.nodes.find((node) => node.nodeId === selectedDef?.id) : undefined
  const draftNode = draft?.graph.nodes.find((node) => node.id === selectedDef?.id)
  const selectedTitle = selection ? (selection.item ? `${selection.stepId} · ${selection.item}` : selection.stepId) : ''
  const selectedExecs = (draftView ? [] : run.nodes)
    .filter((n) => selection && n.nodeId === selection.stepId && (!selection.item || n.itemKey === selection.item))
    .sort((a, b) => a.iteration - b.iteration || Date.parse(a.startedAt ?? '') - Date.parse(b.startedAt ?? ''))
  // GitHub #113: the selected node and its latest execution go into the BYOA drawer's context.
  useByoaSelection(selection ? workflowNodeSelection(run.id, selection.stepId, selection.item, selectedExecs) : null)

  const inspector = (isFullscreen: boolean) => selectedDef && (
    <NodeSidePanel
      def={pinnedDef ?? selectedDef}
      runId={run.id}
      execs={selectedExecs}
      iteration={iteration}
      now={now}
      policy={selectedPolicy}
      policyPending={policy.isPending}
      policyUnavailable={policy.isError || (!policy.isPending && !policyMatchesGraph)}
      draftFields={draftNode && (
        <>
          <WorkflowNodeDraftFields
            key={draftNode.id}
            node={draftNode}
            graph={candidate}
            policy={selectedPolicy}
            diagnostics={validationResult?.diagnostics}
            onChange={changeDraftNode}
          />
          <WorkflowRouteFields key={'routes:' + draftNode.id} graph={candidate} nodeId={draftNode.id} onChange={(next) => changeDraftTopology(next, draftNode.id)} />
          <WorkflowTopologyControls key={'topology:' + draftNode.id} graph={candidate} nodeId={draftNode.id} onChange={changeDraftTopology} />
        </>
      )}
      headingRef={fullscreen === isFullscreen ? inspectorHeading : undefined}
    />
  )

  // A phone starts at the section the review is in, at a size that can be read; the rest is a drag away.
  const busySection = phone
    ? layout.sections.find((s) => s.nodeIds.some((id) => ['Running', 'Waiting', 'Failed'].includes(rollupStatus(execs.get(id)))))
      : undefined
  const closeFit = {
    padding: 0.02,
    ...(busySection && !busySection.collapsed
      ? { nodes: layout.nodes.filter((n) => n.sectionId === busySection.id).map((n) => ({ id: n.id })), minZoom: 0.55 } : {}),
  }
  const detailsOpen = !!selectedDef || !!validationResult || !!validationError
  useEffect(() => {
    if (!closer || phone || !inlineFlow) return
    // the canvas gives up or gets back the details' width
    const timer = window.setTimeout(() => void inlineFlow.fitView({ padding: 0.02 }), 150)
    return () => window.clearTimeout(timer)
  }, [closer, phone, inlineFlow, detailsOpen])

  // One canvas definition, rendered inline and (when open) in the fullscreen view.
  const canvas = (variant: 'inline' | 'fullscreen') => (
    <ReactFlow
      key={`${variant}:${view}:${collapseKey}|${expandKey}`}
      nodes={selectedNodes}
      edges={flowEdges}
      nodeTypes={nodeTypes}
      edgeTypes={edgeTypes}
      onInit={variant === 'inline' ? setInlineFlow : setFullscreenFlow}
      fitView
      fitViewOptions={closer ? closeFit : { padding: variant === 'fullscreen' ? 0.04 : 0.06 }}
      minZoom={0.2}
      maxZoom={variant === 'fullscreen' ? 2.4 : 1.6}
      nodesDraggable={false}
      nodesConnectable={false}
      proOptions={{ hideAttribution: true }}
      colorMode="dark"
      onNodeClick={(_, n) => {
        if (n.type !== 'step') return
        setDiagnosticFocus(null)
        setSelectedId(n.id)
      }}
      onPaneClick={() => {
        setDiagnosticFocus(null)
        setSelectedId(null)
      }}
    >
      <Background gap={24} size={1} color="#2c2e33" />
      <Controls showInteractive={false} />
    </ReactFlow>
  )


  const toolbar = (isFullscreen: boolean) => (
    <GraphToolbarNext
      runId={run.id}
      iterations={iterations.map((i) => ({ iteration: i, info: iterationInfo(run, i) }))}
      iteration={iteration}
      onIteration={setPicked}
      hasSteps={run.nodes.some((n) => n.iteration === iteration)}
      draft={draft ? {
        view, dirty, onView: setViewChoice, onDiscard: discardDraft, comparing: comparingDraft,
        onCompare: () => {
          setRevisionCompare(null)
          setComparingDraft((open) => !open)
        },
      } : null}
      sections={layout.sections}
      onSection={(id, fold) => setCollapsed(graph.name, id, fold)}
      onAllSections={(fold) => setAllCollapsed(graph.name, graph.sections.map((s) => s.id), fold)}
      agents={fanSteps.length > 0 ? expandedSteps.size > 0 : null}
      onAgents={() => setExpandedSteps(expandedSteps.size > 0 ? new Set() : new Set(fanSteps))}
      edit={{
        onEdit: () => {
          validate.reset()
          setDraft(draftKey, { base: graph, graph })
        },
        onValidate: validateNow, validating: currentValidation && validate.isPending, revisionsOpen,
          onRevisions: () => setRevisionsOpen((open) => !open),
      }}
      name={`${graph.name} · ${graph.hash.replace(/^sha256:/, '').slice(0, 12)}`}
      legend={<WorkflowLegend
        hint={draft ? 'Select a step to edit it.' : 'Click a step to see what it did. Click a section title to fold or open it.'} />}
      onFullscreen={isFullscreen ? undefined : openFullscreen}
    />
  )

  const controls = (
    <>
      <Group gap={6} wrap="wrap">
          <Text size="xs" c="dimmed">
            Sections
          </Text>
          {layout.sections.map((s) => (
            <Button
              key={s.id}
              size="compact-xs"
              variant={s.collapsed ? 'default' : 'light'}
              leftSection={s.collapsed ? <TbChevronRight size={12} /> : <TbChevronDown size={12} />}
              onClick={() => setCollapsed(graph.name, s.id, !s.collapsed)}
            >
              {s.title}
            </Button>
          ))}
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setAllCollapsed(graph.name, graph.sections.map((s) => s.id), false)}>
            Expand all
          </Button>
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setAllCollapsed(graph.name, graph.sections.map((s) => s.id), true)}>
            Collapse all
          </Button>
          {fanSteps.length > 0 && (
            <Tooltip label={`Show each agent of ${fanSteps.join(', ')} as its own node (or click "agents" on a step)`}>
              <Button
                size="compact-xs"
                variant={expandedSteps.size > 0 ? 'light' : 'subtle'}
                color="grape"
                data-testid="review-graph-toggle-agents"
                onClick={() => setExpandedSteps(expandedSteps.size > 0 ? new Set() : new Set(fanSteps))}
              >
                {expandedSteps.size > 0 ? 'Fold agents' : 'Show agents'}
              </Button>
            </Tooltip>
          )}
        </Group>
        <Group gap={6} wrap="wrap">
          {draft && (
            <SegmentedControl
              size="xs"
              aria-label="Canvas view"
              value={view}
              onChange={(value) => setViewChoice(value === 'draft' ? 'draft' : 'pinned')}
              data={[{ value: 'draft', label: 'Draft' }, { value: 'pinned', label: 'Pinned run' }]}
            />
          )}
          {!draftView && iterations.length > 1 && (
            <>
              <Text size="xs" c="dimmed">
                Iteration
              </Text>
              <SegmentedControl
                size="xs"
                value={String(iteration)}
                onChange={(v) => setPicked(Number(v))}
                data={iterations.map((i) => ({ value: String(i), label: `it${i}` }))}
              />
            </>
          )}
          {!draftView && shown && (
            <Text size="xs" c="dimmed">
              R{shown.round} · {triggerLabel(shown.trigger)} ·{' '}
              <Text span size="xs" ff="monospace">
                {shaRange(shown.baseSha, shown.headSha)}
              </Text>
            </Text>
          )}
          {!draftView && run.nodes.some((n) => n.iteration === iteration) && (
            <ReviewDownloadMenu runId={run.id} target={{ iteration }} label={`iteration ${iteration}`} variant="button" buttonSize="compact-xs"
              buttonText={`Download it${iteration}`} testId="review-workflow-download-iteration" />
          )}
          <Tooltip label="Check this workflow against the server’s registered steps and graph rules">
            <Button size="compact-xs" variant="light" color="teal" leftSection={<TbShieldCheck size={12} />} loading={currentValidation && validate.isPending} onClick={validateNow}>
              Validate
            </Button>
          </Tooltip>
          {draft ? (
            <>
              <Button size="compact-xs" variant="default" aria-expanded={comparingDraft} onClick={() => {
                setRevisionCompare(null)
                setComparingDraft((open) => !open)
              }}>
                Compare with pinned workflow
              </Button>
              <Button size="compact-xs" variant="default" onClick={discardDraft}>Discard draft</Button>
            </>
          ) : (
            <Button size="compact-xs" variant="default" onClick={() => {
              validate.reset()
              setDraft(draftKey, { base: graph, graph })
            }}>Edit workflow</Button>
          )}
          <Button size="compact-xs" variant="default" aria-expanded={revisionsOpen} onClick={() => setRevisionsOpen((open) => !open)}>
            Revisions
          </Button>
          <Text size="xs" ff="monospace" c="dimmed" title={graph.hash}>
            {graph.name} · {graph.hash.replace(/^sha256:/, '').slice(0, 12)}
          </Text>
          {draft && (
            <Text size="xs" c="dimmed">
              {dirty ? 'Unsaved draft in this browser tab' : 'Local draft preview'} · {draftView ? 'Graph shows the draft' : 'Graph shows pinned execution'}
            </Text>
          )}
        </Group>
    </>
  )

  const validationBody = (
    <>
      {validationResult && <ValidationPanel result={validationResult} nodeIds={knownNodes} onFocus={focusDiagnostic} />}
      {validationError && (
        <Alert color="danger" variant="light" p={6}>
          <Text size="xs">{getApiErrorMessage(validationError, 'Validation failed.')}</Text>
        </Alert>
      )}
    </>
  )
  const comparison = revisionCompare
    ? <WorkflowDraftComparison base={revisionCompare} draft={candidate} baseLabel="Saved revision" baseColumn="Saved" />
    : draft && comparingDraft && <WorkflowDraftComparison base={draft.base} draft={draft.graph} />
  const revisionsPanel = revisionsOpen && (
    <WorkflowRevisions
      repositoryKey={run.subject.repositoryKey ?? null}
      runId={run.id}
      pendingRevisionId={run.pendingWorkflowRevisionId ?? null}
      draft={draft?.graph ?? null}
      nodeIds={knownNodes}
      onFocus={focusDiagnostic}
      onOpen={openRevisionAsDraft}
      onCompare={compareRevision}
    />
  )

  return (
    <Stack gap="xs">
      <Group justify="space-between" wrap="wrap" gap="xs">
        {closer ? toolbar(false) : <>{controls}
        <Tooltip label="Open the graph full screen; click a step to see its details in a floating window">
          <Button size="compact-xs" variant="default" leftSection={<TbArrowsMaximize size={12} />} onClick={openFullscreen} data-testid="review-workflow-fullscreen-open">
            Fullscreen
          </Button>
        </Tooltip></>}
      </Group>
      {!fullscreen && revisionsPanel && (
        <Paper withBorder p="sm" mah={420} style={{ overflowY: 'auto' }} aria-label="Workflow revisions" component="section">
          {revisionsPanel}
        </Paper>
      )}
      {!fullscreen && comparison && (
        <Paper withBorder p="sm" mah={320} style={{ overflowY: 'auto' }}>
          {revisionCompare && (
            <Button size="compact-xs" variant="subtle" color="gray" mb={4} onClick={() => setRevisionCompare(null)}>Close comparison</Button>
          )}
          {comparison}
        </Paper>
      )}
      <Box style={{ display: 'grid', gridTemplateColumns: wide && (!closer || detailsOpen) ? 'minmax(0, 1fr) 360px' : 'minmax(0, 1fr)',
        gap: 12, alignItems: 'start' }}>
        <Paper withBorder radius="md" h={closer ? undefined : wide ? 680 : 520}
          style={{ overflow: 'hidden', ...(closer ? { height: phone ? '70dvh' : 'min(56vw, 820px, 88dvh)', minHeight: 420 } : {}) }}>
          {canvas('inline')}
        </Paper>
        {(!closer || detailsOpen) && <Stack gap="sm">
          {validationBody}
          {(!closer || selectedDef) && <Paper withBorder radius="md" p="sm">
            {selectedDef ? inspector(false) : (
              <WorkflowLegend hint={draft ? 'Select a step to edit its draft configuration.' : 'Click a step for its description, parameters and every execution. Click a collapsed section to expand it.'} />
            )}
          </Paper>}
        </Stack>}
      </Box>

      <Modal
        opened={fullscreen}
        onClose={closeFullscreen}
        fullScreen
        withCloseButton={false}
        padding={0}
        radius={0}
        transitionProps={{ transition: 'fade', duration: 120 }}
        styles={{ body: { height: '100dvh', padding: 0 } }}
      >
        <Box data-testid="review-workflow-fullscreen" style={{ height: '100dvh', display: 'flex', flexDirection: 'column', background: '#141517' }}>
          <Group justify="space-between" wrap="wrap" gap="xs" px="sm" py={6} style={{ borderBottom: '1px solid var(--mantine-color-dark-4)' }}>
            <Group gap="sm" wrap="wrap" style={{ minWidth: 0 }}>
              <Text size="sm" fw={600}>
                <RunPrRef run={run} full size="sm" dimmed={false} /> · workflow
              </Text>
              {!closer && controls}
            </Group>
            {closer && toolbar(true)}
            <Group gap={6} wrap="nowrap" style={{ marginLeft: 'auto' }}>
              {!closer && <Popover position="bottom-end" withArrow shadow="md" width={320}>
                <Popover.Target>
                  <Button size="compact-xs" variant="subtle" color="gray" leftSection={<TbInfoCircle size={12} />}>
                    Legend
                  </Button>
                </Popover.Target>
                <Popover.Dropdown>
                  <WorkflowLegend hint="Click a step to open its details in a floating window; drag the window by its title bar." />
                </Popover.Dropdown>
              </Popover>}
              <Tooltip label={browser.active ? 'Leave browser fullscreen (keeps this view)' : 'Browser fullscreen (hides the browser chrome)'}>
                <ActionIcon variant="subtle" color="gray" onClick={browser.active ? browser.exit : browser.enter} aria-label="Toggle browser fullscreen">
                  {browser.active ? <TbArrowsMinimize size={16} /> : <TbMaximize size={16} />}
                </ActionIcon>
              </Tooltip>
              <Button size="compact-xs" variant="light" leftSection={<TbMinimize size={12} />} onClick={closeFullscreen}
                data-testid="review-workflow-fullscreen-exit"
                data-autofocus={closer || undefined}>
                Exit fullscreen
              </Button>
            </Group>
          </Group>
          <Box style={{ flex: 1, minHeight: 0, position: 'relative' }}>
            {fullscreen && canvas('fullscreen')}
            {fullscreen && comparison && (
              <FloatingWindow key="comparison" title="Draft comparison" anchor="top-left" width={460} onClose={() => {
                setComparingDraft(false)
                setRevisionCompare(null)
              }}>
                {comparison}
              </FloatingWindow>
            )}
            {fullscreen && revisionsPanel && (
              <FloatingWindow key="revisions" title="Revisions" anchor="bottom-left" width={420} onClose={() => setRevisionsOpen(false)}>
                {revisionsPanel}
              </FloatingWindow>
            )}
            {selectedDef && (
              <FloatingWindow
                key="node"
                title={selectedTitle}
                badge={
                  <Badge size="xs" variant="light" color="gray" tt="none">
                    {selectedDef.kind}
                  </Badge>
                }
                onClose={() => setSelectedId(null)}
                testId="review-workflow-node-window"
              >
                {inspector(true)}
              </FloatingWindow>
            )}
            {(validationResult || validationError) && (
              <FloatingWindow key="validation" title="Validation" anchor="bottom-left" width={420} onClose={() => validate.reset()}>
                {validationBody}
              </FloatingWindow>
            )}
          </Box>
        </Box>
      </Modal>
    </Stack>
  )
}

/**
 * The Workflow tab: the graph the run snapshotted (`workflowRevisionId`, fetched by revision), or
 * the default workflow for a run without one.
 */
export function WorkflowTab({ run, now }: { run: ReviewRunDetailDto; now: number }) {
  const workflow = useReviewWorkflow(run.workflowRevisionId)
  if (workflow.isLoading) return <Skeleton h={520} radius="md" />
  if (!workflow.data)
    return (
      <QueryErrorAlert
        title="Could not load the workflow"
        error={workflow.error}
        fallback={run.workflowRevisionId ? `The review API did not return workflow revision ${run.workflowRevisionId}.` : 'The review API did not return the default workflow.'}
        onRetry={() => void workflow.refetch()}
        retrying={workflow.isFetching}
      />
    )
  const draftKey = run.id + ':' + (run.workflowRevisionId ?? workflow.data.hash)
  return <WorkflowGraph key={draftKey} draftKey={draftKey} run={run} graph={workflow.data} now={now} />
}
