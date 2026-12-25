// @vitest-environment node

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '../../../api/client'
import { createFakeReviewApi, type FakeReviewApi } from './fakeReviewApi'
import { runIdFor } from './seed'
import type { WorkflowGraphDto, WorkflowNodeDto } from '../../../api/reviewEngine'
import { fakeWorkflowNodePolicy, validateWorkflowGraph } from './validateWorkflow'
import { DEFAULT_WORKFLOW } from './workflowSeed'

const RUN_612 = runIdFor(612)
const NOW = Date.parse('2026-11-22T12:00:00Z')

describe('fake review API state transitions', () => {
  let actor = 'asmith'
  let api: FakeReviewApi

  beforeEach(() => {
    vi.useFakeTimers()
    actor = 'asmith'
    api = createFakeReviewApi({ now: () => NOW, latencyMs: 0, syncDelayMs: 1000, progressStepMs: 1000, actor: () => actor, random: () => 0 })
  })

  afterEach(() => {
    api.dispose()
    vi.useRealTimers()
  })

  it('a batch response changes status at once and syncs Pending → Synced later, recomputing open counts', async () => {
    const { items } = await api.listFindings(RUN_612)
    const f1 = items.find((f) => f.key === 'F1')!
    const f5 = items.find((f) => f.key === 'F5')!
    const before = await api.getRun(RUN_612)

    await expect(api.respondToRun(RUN_612, [{ findingId: f5.id, action: 'Dismiss', reasonCategory: 'FixLater' }])).rejects.toMatchObject({ status: 422 })

    const changed: string[] = []
    api.subscribe((e) => changed.push(e.runId))
    const result = await api.respondToRun(RUN_612, [
      { findingId: f1.id, action: 'WillFix', text: 'Scoping by merchant id.' },
      { findingId: f5.id, action: 'Dismiss', reasonCategory: 'FixLater', scope: 'Instance' },
    ])
    expect(result.items.map((f) => [f.key, f.status, f.syncState])).toEqual([
      ['F1', 'WillFix', 'Pending'],
      ['F5', 'Dismissed', 'Pending'],
    ])
    const after = await api.getRun(RUN_612)
    expect(after.openFindings).toBe(before.openFindings - 1)
    expect(after.openBlockers).toBe(before.openBlockers)

    await vi.advanceTimersByTimeAsync(1000)
    const synced = (await api.listFindings(RUN_612)).items.filter((f) => f.key === 'F1' || f.key === 'F5')
    expect(synced.map((f) => f.syncState)).toEqual(['Synced', 'Synced'])
    expect(synced[0].events.at(-1)).toMatchObject({ action: 'WillFix', actorLogin: 'asmith', syncState: 'Synced' })
    expect(changed.filter((id) => id === RUN_612).length).toBeGreaterThanOrEqual(3)
  })

  it('another round moves the run to round + 1 with the steer stored; the author cannot decide', async () => {
    const run = await api.getRun(RUN_612)
    const gate = run.gates.find((g) => g.status !== 'Done')!
    const humansBefore = (await api.getKpis()).waitingOnHumans

    const refused = await api.decideGate(gate.id, { decision: 'Approve' }).catch((e: unknown) => e)
    expect(refused).toBeInstanceOf(ApiError)
    expect((refused as ApiError).status).toBe(409)

    actor = 'hmartin'
    const next = await api.decideGate(gate.id, { decision: 'AnotherRound', steerPrompt: 'Recheck F3 against UnitOfWorkMiddleware.' })
    expect(next).toMatchObject({ status: 'Running', stage: 'Intake', round: run.round + 1, botOnlyRounds: 0, waitingOn: 'Bot' })
    expect(next.gates.find((g) => g.id === gate.id)).toMatchObject({ status: 'Done', decision: 'AnotherRound', steerPrompt: 'Recheck F3 against UnitOfWorkMiddleware.' })
    expect(next.nodes.filter((n) => n.iteration === 4).map((n) => [n.nodeId, n.status])).toEqual([['intake', 'Running']])

    await vi.advanceTimersByTimeAsync(2000)
    const progressed = await api.getRun(RUN_612)
    expect(progressed.stage).toBe('Categorise')
    await expect(api.decideGate(gate.id, { decision: 'Close' })).rejects.toMatchObject({ status: 409 })
    expect((await api.getKpis()).waitingOnHumans).toBe(humansBefore - 1)
  })

  it('assign random excludes the author and passers; "not me" returns the item to the team queue', async () => {
    const mine = await api.getQueue('Mine', 'asmith')
    const assignedToMe = mine.items.find((i) => i.gate.assigneeLogin === 'asmith')!
    expect(assignedToMe.run.subject.prNumber).toBe(617)

    const passed = await api.passGate(assignedToMe.gate.id, 'Out / at capacity today')
    expect(passed).toMatchObject({ status: 'Unassigned', assigneeLogin: null, assigneeDisplayName: null })
    expect(passed.passes.map((p) => [p.login, p.reason])).toEqual([['asmith', 'Out / at capacity today']])
    expect((await api.getQueue('Mine', 'asmith')).items.some((i) => i.gate.id === passed.id)).toBe(false)
    expect((await api.getQueue('Teams', 'asmith')).items.some((i) => i.gate.id === passed.id)).toBe(true)

    const picked = await api.assignGate(passed.id)
    expect(picked.assigneeLogin).not.toBe('hmartin') // resolved author of #617
    expect(picked.assigneeLogin).not.toBe('asmith') // passed
    expect(picked.status).toBe('Assigned')
  })
})

/** GH-63 S3: the guide's compose-summary graph (verify -> compose-summary -> publish). */
function composeSummaryGraph(prompt: Partial<WorkflowNodeDto['params']> = {}): WorkflowGraphDto {
  const compose: WorkflowNodeDto = {
    id: 'compose-summary',
    kind: 'Prompt',
    run: null,
    description: 'Write a short overview of this change and its risk.',
    params: {
      inputs: ['collate', 'verify', 'categorise', 'select'],
      context: ['diff', 'findings'],
      chain: 'completions-cheap',
      onFailure: 'continue',
      timeout: 60,
      outputSchema: { summary: 'string' },
      prompt: 'Summarise {{context.diff}} and {{context.findings}} using {{input.verify}} and {{input.categorise}}.',
      ...prompt,
    },
  }
  return {
    ...DEFAULT_WORKFLOW,
    sections: DEFAULT_WORKFLOW.sections.map((section) => section.id === 'review'
      ? { ...section, nodeIds: section.nodeIds.flatMap((id) => (id === 'publish' ? ['compose-summary', id] : [id])) }
      : section),
    nodes: [
      ...DEFAULT_WORKFLOW.nodes.map((node) => node.id === 'publish'
        ? { ...node, params: { ...node.params, inputs: ['collate', 'verify', 'compose-summary'], summaryTemplate: '{{defaultBody}}\n\n{{composedText}}' } }
        : node),
      compose,
    ],
    edges: DEFAULT_WORKFLOW.edges.flatMap((edge) => edge.from === 'verify' && edge.to === 'publish'
      ? [{ ...edge, to: 'compose-summary' }, { ...edge, from: 'compose-summary' }]
      : [edge]),
  }
}

describe('GH-63 S3 fake workflow validation', () => {
  it('C2110 S3 validates the shared Prompt graph and rejects an unknown field', () => {
    const valid = validateWorkflowGraph(composeSummaryGraph())
    expect(valid.diagnostics.filter((d) => d.severity === 'Error')).toEqual([])
    expect(valid.valid).toBe(true)
    expect(fakeWorkflowNodePolicy(composeSummaryGraph().nodes.find((node) => node.id === 'compose-summary')!)).toMatchObject({
      onFailure: { value: 'continue', source: 'WorkflowRevision' },
      chain: { value: 'completions-cheap', source: 'WorkflowRevision' },
    })

    const invalid = validateWorkflowGraph(composeSummaryGraph({
      temperature: 0.2,
      timeout: 601,
      prompt: 'Summarise {{input.nope}}.',
    }))
    expect(invalid.valid).toBe(false)
    const errors = invalid.diagnostics.filter((d) => d.severity === 'Error')
      .map((d) => ({ code: d.code, field: d.field, nodeIds: d.nodeIds }))
    expect(errors).toEqual(expect.arrayContaining([
      { code: 'invalid-parameter', field: 'temperature', nodeIds: ['compose-summary'] },
      { code: 'invalid-parameter', field: 'timeout', nodeIds: ['compose-summary'] },
      { code: 'invalid-parameter', field: 'prompt', nodeIds: ['compose-summary'] },
    ]))
    expect(errors).toHaveLength(3)
  })
})

describe('GH-62 S4 fake next-round save', () => {
  it('records the revision as the run\'s pending one and refuses a save without a run or for a finished run', async () => {
    const api = createFakeReviewApi({ now: () => NOW, latencyMs: 0, actor: () => 'asmith', random: () => 0 })
    try {
      const save = { scope: 'NextRound' as const, name: 'next-round', note: 'Try a tweak on this run.', graph: DEFAULT_WORKFLOW }
      const saved = await api.saveWorkflowRevision({ ...save, runId: RUN_612 })
      const run = await api.getRun(RUN_612)
      expect(run.pendingWorkflowRevisionId).toBe(saved.id)
      expect(run.workflowRevisionId).not.toBe(saved.id)

      await expect(api.saveWorkflowRevision(save)).rejects.toMatchObject({ status: 422 })
      await api.closeRun(RUN_612, { reason: 'done' })
      await expect(api.saveWorkflowRevision({ ...save, runId: RUN_612 })).rejects.toMatchObject({ status: 409 })
    } finally {
      api.dispose()
    }
  })
})
