import { act, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { createSeed, runIdFor } from '../review/fake/seed'
import { mergeByoaContext, useByoaContextStore, useByoaPageContext, useByoaSelection, type ByoaPageContribution } from './byoaContext'
import { isByoaShortcut } from './byoaShortcut'
import { findingSelection, reviewRunContribution } from './pageContexts'

/** GitHub #113: the page context provider API: pages and panels register while mounted and the drawer merges them. */

afterEach(() => {
  act(() => useByoaContextStore.setState({ page: null, selections: {} }))
})

const page: ByoaPageContribution = { area: 'boards', title: 'Board: Antiphon / main', route: '/boards/:id', ids: { boardId: 'b-1' } }

describe('byoa context provider', () => {
  it('a page contributes while mounted and is removed on unmount', () => {
    const hook = renderHook(({ c }) => useByoaPageContext(c), { initialProps: { c: page as ByoaPageContribution | null } })
    expect(useByoaContextStore.getState().page?.contribution.title).toBe('Board: Antiphon / main')

    hook.rerender({ c: { ...page, title: 'Board: Antiphon / other' } })
    expect(useByoaContextStore.getState().page?.contribution.title).toBe('Board: Antiphon / other')

    hook.rerender({ c: null })
    expect(useByoaContextStore.getState().page).toBeNull()

    hook.rerender({ c: page })
    hook.unmount()
    expect(useByoaContextStore.getState().page).toBeNull()
  })

  it('panels add selections that merge with the page, deduplicated by kind and id', () => {
    renderHook(() => useByoaPageContext({ ...page, selection: [{ kind: 'card', id: 'c-1', label: 'CARD-0001', fields: {} }] }))
    const first = renderHook(() => useByoaSelection({ items: [{ kind: 'card', id: 'c-1', label: 'CARD-0001 again', fields: {} }] }))
    renderHook(() =>
      useByoaSelection({ items: [{ kind: 'agent', id: 'a-1', label: 'builder', fields: {} }], links: [{ label: 'Agent', href: '/agents?agent=a-1' }] }),
    )

    const state = useByoaContextStore.getState()
    const merged = mergeByoaContext(state.page!.contribution, Object.values(state.selections), { pathname: '/boards/b-1', search: '?card=c-1' }, 'http://localhost:17203')
    expect(merged.selection.map((i) => `${i.kind}:${i.id}`)).toEqual(['card:c-1', 'agent:a-1'])
    expect(merged.links).toEqual([{ label: 'Agent', href: '/agents?agent=a-1' }])
    expect(merged.page.url).toBe('http://localhost:17203/boards/b-1?card=c-1')

    first.unmount()
    expect(Object.keys(useByoaContextStore.getState().selections)).toHaveLength(1)
  })

  it('the review run page contributes route, ids, the open gate, findings and links in the shared schema', () => {
    const now = Date.parse('2026-11-30T12:00:00Z')
    const seed = createSeed(now)
    const run = seed.runs.find((r) => r.gates.some((g) => g.status !== 'Done')) ?? seed.runs.find((r) => r.id === runIdFor(612))!
    const findings = seed.findings.filter((f) => f.runId === run.id)
    const contribution = reviewRunContribution(run, findings, 'workflow', [])

    expect(contribution.route).toBe('/reviews/:runId')
    expect(contribution.guide).toBe('reviews')
    expect(contribution.tab).toBe('workflow')
    expect(contribution.ids?.runId).toBe(run.id)
    expect(contribution.ids?.headSha).toBe(run.subject.headSha)
    expect(contribution.visible?.status).toBe(run.status)
    expect(contribution.items?.length).toBe(Math.min(findings.length, 50))
    expect(contribution.links?.[0]).toEqual({ label: 'This run', href: `/reviews/${run.id}` })
    expect(contribution.apiRoutes?.some((r) => r.path === `/api/review-runs/${run.id}/findings/dropped`)).toBe(true)
    // GitHub #167: the run page names its trace, artifacts zip and findings export.
    const paths = contribution.apiRoutes?.map((r) => r.path) ?? []
    expect(paths).toContain(`/api/review-runs/${run.id}/trace?format=otlp&sessions=true&content=true`)
    expect(paths).toContain(`/api/review-runs/${run.id}/artifacts.zip`)
    expect(paths).toContain(`/api/review-runs/${run.id}/findings/export`)

    if (findings[0]) {
      const selected = findingSelection(findings[0], run.id)
      expect(selected.items[0].fields.key).toBe(findings[0].key)
      expect(selected.items[0].link).toBe(`/reviews/${run.id}?finding=${encodeURIComponent(findings[0].key)}`)
    }
  })

  it('the shortcut is Alt+Shift+B, and not while typing', () => {
    const base = { altKey: true, shiftKey: true, ctrlKey: false, metaKey: false, code: 'KeyB', target: document.body }
    expect(isByoaShortcut(base)).toBe(true)
    expect(isByoaShortcut({ ...base, altKey: false })).toBe(false)
    expect(isByoaShortcut({ ...base, code: 'KeyN' })).toBe(false)
    expect(isByoaShortcut({ ...base, target: document.createElement('textarea') })).toBe(false)
  })
})
