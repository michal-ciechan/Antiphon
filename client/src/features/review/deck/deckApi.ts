import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { prLabel } from '../../../shared/prLinks'
import { ApiError, apiGet, apiPost, apiPut } from '../../../api/client'
import { reviewEngineKeys } from '../../../api/reviewEngine'

/** GitHub #217: a prose field and where its claim comes from. */
/** GitHub #316: `check` marks a selected check no finding answers (a question for the author, not a defect). */
export type DeckLabel = 'verified' | 'documented' | 'inferred' | 'missing' | 'check'
export interface DeckText {
  text: string
  label: DeckLabel
}
export interface DeckRef {
  path: string
  line: number
  inDiff: boolean
  /** GitHub #219: in a deck over several pull requests, the repo the path is in (one of the story's `prs`). */
  repo?: string | null
}
export interface DeckChip {
  label: string
  tone: 'ok' | 'info' | 'warn' | 'risk'
}
export interface DeckPr {
  host: string
  repo: string
  number?: number | null
  title: string
  baseSha: string
  headSha: string
  author?: string | null
  url?: string | null
  focusFile?: string | null
  chips: DeckChip[]
}
export type DeckNodeState = 'added' | 'changed' | 'removed' | 'same'
export interface DeckFlowNode {
  id: string
  label: string
  state: DeckNodeState
  hunks: string[]
  ref?: DeckRef | null
  symbol?: string | null
  provenance: string
}
export interface DeckFlowEdge {
  from: string
  to: string
  state: DeckNodeState
}
export interface DeckTotals {
  files: number
  productionAdded: number
  productionRemoved: number
  testAdded: number
  testRemoved: number
}
export interface DeckTestRow {
  layer: 'unit' | 'integration' | 'manual' | 'post-release'
  status: 'in-pr' | 'documented' | 'inferred' | 'missing'
  name: string
  detail?: string | null
  ref?: DeckRef | null
}
export type DeckBlock =
  | { type: 'summary'; headline: DeckText; why: DeckText; points: DeckText[]; totals: DeckTotals; risk: { level: 'low' | 'medium' | 'high'; reason: DeckText } }
  | { type: 'files'; paths: string[] }
  | { type: 'flow'; id: string; title: string; nodes: DeckFlowNode[]; edges: DeckFlowEdge[] }
  /** GitHub #318: `from` is the first new-side line shown; the lines above it are folded behind a "show" control. */
  | { type: 'hunk'; hunk: string; note?: DeckText | null; from?: number | null }
  | { type: 'question'; level: string; body: DeckText; ask: string; refs: DeckRef[]; source: string; checkId?: string | null }
  | { type: 'tests'; rows: DeckTestRow[] }
  | { type: 'plan'; steps: DeckText[] }
  | { type: 'card'; title: string; body: DeckText }
  | { type: 'prs'; title?: string | null; rows: DeckPrRow[] }
  /** GitHub #315: a screenshot from the PR body (a file of the PR's repository), shown through the deck's image route. */
  | { type: 'image'; id: string; src: string; alt: string; caption: string; pair?: 'before' | 'after' | null }
/** GitHub #219: one pull request of a deck over several, at the head SHA the deck pinned, with its risk badge and test status. */
export interface DeckPrRow {
  repo: string
  number?: number | null
  title: string
  headSha?: string | null
  url?: string | null
  area?: string | null
  risk: 'low' | 'medium' | 'high' | 'unknown'
  tests: string
  testsTone: 'ok' | 'info' | 'warn' | 'risk'
  step?: string | null
  runId?: string | null
}
/**
 * GitHub #311: one file of the `deck.diff` a deck call saw: in full, as hunk headers only, summarised (generated files and snapshots),
 * or with no diff text.
 */
export interface DeckDiffFile {
  path: string
  state: 'full' | 'headers' | 'summarised' | 'noText'
}
export interface DeckSlide {
  kicker: string
  title: string
  layout: 'single' | 'two' | 'two-even'
  columns: DeckBlock[][]
  /** GitHub #311: this slide's call saw another selection than the deck's (`DeckStory.diffCoverage`). */
  diffCoverage?: DeckDiffFile[] | null
}
export interface DeckPromptPart {
  part: string
  file: string
  layer: string
  layerKind: string
  hash: string
  patched: boolean
}
export interface DeckPromptStamp {
  version: string
  parts: DeckPromptPart[]
}
export interface DeckStory {
  version: number
  pr: DeckPr
  slides: DeckSlide[]
  /** GitHub #219: the deck kind (absent for a reviewer deck) and, for a deck over several pull requests, each one at its pinned head. */
  kind?: string | null
  prs?: DeckPr[] | null
  /** GitHub #220: the prompt version and the layer that supplied the style and the slide text. */
  prompts?: DeckPromptStamp | null
  /** GitHub #218 (reopened): 0-based slides of an outline-first deck not written yet; each is written the first time it is opened. */
  pending?: number[] | null
  /** GitHub #311: the files of the whole-deck (or outline) call's `deck.diff`; a slide's own selection overrides it. */
  diffCoverage?: DeckDiffFile[] | null
}
export interface DeckFile {
  path: string
  oldPath?: string | null
  status: string
  additions: number
  deletions: number
  anchor: string
  kind: string
  repo?: string | null
}
export interface DeckLine {
  kind: 'add' | 'del' | 'ctx'
  old?: number | null
  new?: number | null
  text: string
}
export interface DeckHunk {
  id: string
  path: string
  header: string
  oldStart: number
  oldLines: number
  newStart: number
  newLines: number
  lines: DeckLine[]
  repo?: string | null
}
export interface DeckHunks {
  version: number
  headSha: string
  files: DeckFile[]
  hunks: DeckHunk[]
}
export interface DeckSummary {
  id: string
  runId: string
  repo: string
  prNumber?: number | null
  headSha: string
  iteration: number
  kind: string
  title: string
  focusFile?: string | null
  source: 'node' | 'on-demand' | 'lazy' | 'auto'
  createdBy?: string | null
  slides: number
  model?: string | null
  costUsd: number
  createdAt: string
  currentRun: boolean
  standalonePath: string
  downloadPath: string
  /** GitHub #218: the prompt version, the call's tokens, the regenerations' cost, the total, and whether it describes an older head or prompt. */
  promptVersion?: string
  inputTokens?: number
  outputTokens?: number
  regenerationCostUsd?: number
  totalCostUsd?: number
  stale?: boolean
  staleReason?: string | null
  /** GitHub #218 follow-up: the deck this one updated (an earlier head), its head, and `incremental` or `rebuild` (null for a first deck). */
  previousDeckId?: string | null
  previousHeadSha?: string | null
  updateMode?: 'incremental' | 'rebuild' | null
  /** GitHub #219: the kind's label, and for a deck over several pull requests each one's pinned head, its head now and whether it moved. */
  kindLabel?: string | null
  members?: DeckMember[] | null
}
export interface DeckMember {
  /** GitHub #286: the pull request on the code host */
  url?: string | null
  repo: string
  prNumber: number
  title: string
  runId?: string | null
  headSha: string
  currentHeadSha?: string | null
  moved: boolean
}
/** GitHub #219: one deck kind on the run page: its outline, setting, state, ready deck and lazy-open URL (per-PR kinds). */
export interface DeckKindState {
  kind: string
  label: string
  scope: 'pr' | 'multi' | 'finding'
  outline: string[]
  description: string
  state: DeckState
  currentDeckId?: string | null
  generation: DeckGeneration
  promptVersion: string
  openPath?: string | null
}
export interface DeckMultiRequest {
  kind: 'linked' | 'release-range'
  prs?: string[]
  discover?: boolean | null
  fromRef?: string | null
  toRef?: string | null
  rebuild?: boolean
}
/** GitHub #218 follow-up: what an incremental update did to one slide (`slide` is -1 for a removed one). */
export type DeckSlideChangeStatus = 'unchanged' | 'updated' | 'added' | 'removed'
export interface DeckSlideChange {
  slide: number
  id: string
  kicker: string
  title: string
  status: DeckSlideChangeStatus
  note: string
  carriedFrom?: string | null
}
export interface DeckCallUsage {
  name: string
  model?: string | null
  inputTokens: number
  outputTokens: number
  costUsd: number
  inputChars: number
}
/** GitHub #218 follow-up: how an updated (or rebuilt) deck was made: the interdiff, the split against the budget, each call and the per-slide changes. */
export interface DeckUpdate {
  mode: 'incremental' | 'rebuild'
  previousDeckId?: string | null
  previousHeadSha?: string | null
  interdiff?: 'interdiff' | 'full-diff' | null
  interdiffNote?: string | null
  interdiffFiles: string[]
  budgetChars: number
  inputChars: number
  split: 'single' | 'named-inputs' | 'multi-call'
  calls: DeckCallUsage[]
  changes: DeckSlideChange[]
}
/** GitHub #218: when decks are generated (`lazy`, `auto` or `never`), who set it, and the policy's value before the viewer's own preference. */
export type DeckGenerationMode = 'never' | 'lazy' | 'auto'
export interface DeckGeneration {
  mode: DeckGenerationMode
  source: string
  set: boolean
  policyMode: DeckGenerationMode
  policySource: string
  userPreference?: DeckGenerationMode | null
}
export type DeckState = 'ready' | 'stale' | 'none' | 'disabled'
export interface DeckList {
  runId: string
  deckNode?: string | null
  decks: DeckSummary[]
  generation?: DeckGeneration | null
  headSha?: string | null
  promptVersion?: string | null
  state?: DeckState
  currentDeckId?: string | null
  estimatedCostUsd?: number | null
  /** GitHub #218 follow-up: `deck.incremental` (a new deck updates the previous one) and its input budget. */
  incremental?: boolean
  budgetChars?: number
  /** GitHub #219: every deck kind with its own state. */
  kinds?: DeckKindState[] | null
  /** GitHub #218 (reopened): `deck.perSlide` (outline first, each slide written on open) and `deck.prefetchNext` (also write the next one). */
  perSlide?: boolean
  prefetchNext?: boolean
}
/** GitHub #218: one version of a regenerated slide (version 1 is the deck's own). */
export interface DeckSlideVersion {
  slide: number
  version: number
  kicker: string
  title: string
  content: DeckSlide
  source: 'deck' | 'regenerate'
  model?: string | null
  inputTokens: number
  outputTokens: number
  costUsd: number
  createdBy?: string | null
  createdAt: string
  problems: string[]
}
export interface DeckDetail {
  deck: DeckSummary
  story: DeckStory
  hunks: DeckHunks
  problems: string[]
  slideVersions?: DeckSlideVersion[] | null
  update?: DeckUpdate | null
}
export interface DeckOpen {
  deck: DeckSummary
  cached: boolean
  modelCalls: number
  /** GitHub #218 (reopened): 1-based slides not written yet. */
  pendingSlides?: number[]
}
/** GitHub #218 (reopened): one slide opened: the deck after it, and whether writing it took a call. */
export interface DeckSlideOpened {
  deck: DeckDetail
  slide: number
  cached: boolean
  modelCalls: number
}
export interface DeckSlideRegenerated {
  deck: DeckDetail
  version: DeckSlideVersion
}
export interface ReviewPreferences {
  login: string
  deckGeneration?: 'never' | 'lazy' | null
  updatedAt?: string | null
  /** GitHub #278 follow-up: this viewer's own summary layout (YAML or JSON), used only by the run page's Summary preview. */
  summaryLayout?: string | null
  /** GitHub #329: how this viewer sees people (`avatar`, `letters`, `full`, `auto`); null follows the instance. */
  peopleDisplay?: 'avatar' | 'letters' | 'full' | 'auto' | null
}

const enc = encodeURIComponent

export const deckKeys = {
  // Run mutations and ReviewRunChanged invalidate this prefix, including same-head rounds.
  list: (runId: string) => [...reviewEngineKeys.run(runId), 'reviewDecks'] as const,
  deck: (runId: string, deckId: string) => ['reviewDecks', runId, deckId] as const,
}

export const deckApi = {
  list: (runId: string) => apiGet<DeckList>(`/review-runs/${enc(runId)}/decks`),
  get: (runId: string, deckId: string) => apiGet<DeckDetail>(`/review-runs/${enc(runId)}/decks/${enc(deckId)}`),
  generate: (runId: string, focus?: string, rebuild = false, kind?: string) =>
    apiPost<DeckSummary>(`/review-runs/${enc(runId)}/decks`, { focus: focus ?? null, rebuild, ...(kind && kind !== 'reviewer' ? { kind } : {}) }),
  open: (runId: string, kind?: string, finding?: string) =>
    apiPost<DeckOpen>(`/review-runs/${enc(runId)}/decks/open${openQuery(kind, finding)}`, {}),
  multi: (runId: string, request: DeckMultiRequest) => apiPost<DeckOpen>(`/review-runs/${enc(runId)}/decks/multi`, request),
  regenerateSlide: (runId: string, deckId: string, slide: number) =>
    apiPost<DeckSlideRegenerated>(`/review-runs/${enc(runId)}/decks/${enc(deckId)}/slides/${slide}/regenerate`, {}),
  openSlide: (runId: string, deckId: string, slide: number) =>
    apiPost<DeckSlideOpened>(`/review-runs/${enc(runId)}/decks/${enc(deckId)}/slides/${slide}/open`, {}),
  preferences: () => apiGet<ReviewPreferences>('/review-preferences'),
  setPreferences: (deckGeneration: 'never' | 'lazy' | null) => apiPut<ReviewPreferences>('/review-preferences', { deckGeneration }),
}

export function deckInputsPending(error: unknown): boolean {
  if (!(error instanceof ApiError) || error.status !== 409) return false
  const body = error.body
  return typeof body === 'object' && body !== null && 'code' in body &&
    (body.code === 'review_deck_inputs_pending' || body.code === 'review_deck_no_iteration')
}

/** GitHub #317: a finding deck's open names its finding (`kind=finding&finding=F3`); a per-PR kind is named alone. */
function openQuery(kind?: string, finding?: string): string {
  if (finding) return `?kind=finding&finding=${enc(finding)}`
  return kind && kind !== 'reviewer' ? `?kind=${enc(kind)}` : ''
}

/** GitHub #317: the standalone page that opens (or writes) the deck for one finding of a run. */
export function findingDeckUrl(runId: string, findingKey: string): string {
  return `/reviews/${encodeURIComponent(runId)}/decks/current?kind=finding&finding=${encodeURIComponent(findingKey)}`
}

/** What an open names: a per-PR kind (reviewer when none), or GitHub #317 a finding. */
export type DeckOpenRequest = string | undefined | { kind?: string; finding?: string }

/** GitHub #218: opens the deck lazily: the cached deck at the run's head and prompt version, else the one generation call. */
export function useOpenDeck(runId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (request?: DeckOpenRequest) =>
      typeof request === 'object' ? deckApi.open(runId, request.kind, request.finding) : deckApi.open(runId, request),
    onSuccess: () => void client.invalidateQueries({ queryKey: deckKeys.list(runId) }),
  })
}

/** GitHub #219: makes (or serves from the cache) a deck over several pull requests: a linked change or a release over a ref range. */
export function useMultiDeck(runId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (request: DeckMultiRequest) => deckApi.multi(runId, request),
    onSuccess: () => void client.invalidateQueries({ queryKey: deckKeys.list(runId) }),
  })
}

/** GitHub #219: the PR references a person typed (comma, space or newline separated: `owner/name#12`, a PR URL or `#12`). */
export function parsePrList(text: string): string[] {
  return text
    .split(/[\s,]+/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0)
}

/** GitHub #219: the members of a deck over several pull requests that moved since it pinned them, as `owner/name#12 abc1234 → def5678`. */
export function movedMembers(deck: DeckSummary): string[] {
  return (deck.members ?? [])
    .filter((m) => m.moved)
    .map((m) => `${prLabel(m.repo, m.prNumber, false)} ${m.headSha.slice(0, 7)} → ${(m.currentHeadSha ?? '').slice(0, 7)}`)
}

/** GitHub #218: regenerates one slide (1-based); the deck's other slides stay and the earlier versions are kept. */
export function useRegenerateSlide(runId: string, deckId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (slide: number) => deckApi.regenerateSlide(runId, deckId, slide),
    onSuccess: (result) => {
      client.setQueryData(deckKeys.deck(runId, deckId), result.deck)
      void client.invalidateQueries({ queryKey: deckKeys.list(runId) })
    },
  })
}

/** GitHub #218 (reopened): writes a pending slide (1-based) of an outline-first deck; a written slide is served with no call. */
export function useOpenSlide(runId: string, deckId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (slide: number) => deckApi.openSlide(runId, deckId, slide),
    onSuccess: (result) => {
      if (!result.cached) client.setQueryData(deckKeys.deck(runId, deckId), result.deck)
      void client.invalidateQueries({ queryKey: deckKeys.list(runId) })
    },
  })
}

/**
 * GitHub #218 (reopened): the 1-based slides to write when slide `index` (0-based) is shown: that slide when pending, and the next one
 * as well when `prefetchNext` is on and it is pending too.
 */
export function slidesToOpen(story: DeckStory, index: number, prefetchNext: boolean): number[] {
  const pending = new Set(story.pending ?? [])
  const out: number[] = []
  if (pending.has(index)) out.push(index + 1)
  if (prefetchNext && pending.has(index + 1)) out.push(index + 2)
  return out
}

export function useReviewPreferences() {
  return useQuery({ queryKey: ['reviewPreferences'], queryFn: deckApi.preferences })
}

export function useSetReviewPreferences() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (deckGeneration: 'never' | 'lazy' | null) => deckApi.setPreferences(deckGeneration),
    onSuccess: (prefs) => {
      client.setQueryData(['reviewPreferences'], prefs)
      void client.invalidateQueries({ predicate: ({ queryKey }) => queryKey[2] === 'reviewDecks' })
    },
  })
}

/** GitHub #218: a deck's cost line: model, tokens and USD (the regenerations' cost and the total when a slide was regenerated). */
/** GitHub #220: one line naming the prompt version and the layer of each part. Company is the org layer. Null when the deck records none. */
export function deckPromptLine(story: DeckStory): string | null {
  const parts = story.prompts?.parts
  if (!parts || parts.length === 0) return null
  const bits = parts.map((part) => {
    const kind = part.layerKind === 'org' ? 'company' : part.layerKind === 'system' ? 'built-in' : part.layerKind
    return `${part.part} from ${kind} (${part.layer})${part.patched ? ', patched' : ''}`
  })
  return `Deck prompt ${story.prompts?.version ?? ''}: ${bits.join('; ')}`.trim()
}

export function deckCostLabel(deck: DeckSummary): string {
  const tokens = (deck.inputTokens ?? 0) + (deck.outputTokens ?? 0)
  const regen = deck.regenerationCostUsd ?? 0
  const total = deck.totalCostUsd ?? deck.costUsd + regen
  const base = `${deck.model ?? 'model'} · ${tokens.toLocaleString()} tokens · $${deck.costUsd.toFixed(4)}`
  return regen > 0 ? `${base} + $${regen.toFixed(4)} regenerations = $${total.toFixed(4)}` : base
}

/** GitHub #218: the story with each slide shown at the version the viewer picked (slide index to version number). */
export function storyAtVersions(detail: DeckDetail, picked: Record<number, number>): DeckStory {
  const versions = detail.slideVersions ?? []
  return {
    ...detail.story,
    slides: detail.story.slides.map((slide, i) => {
      const want = picked[i]
      const found = want === undefined ? undefined : versions.find((v) => v.slide === i && v.version === want)
      return found ? found.content : slide
    }),
  }
}

export function useDeckList(runId: string, iteration?: number) {
  return useQuery({ queryKey: [...deckKeys.list(runId), iteration], queryFn: () => deckApi.list(runId), enabled: !!runId })
}

export function useDeck(runId: string, deckId: string | null) {
  return useQuery({
    queryKey: deckKeys.deck(runId, deckId ?? ''),
    queryFn: () => deckApi.get(runId, deckId!),
    enabled: !!runId && !!deckId,
  })
}

export function useGenerateDeck(runId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (args?: { focus?: string; rebuild?: boolean; kind?: string }) =>
      deckApi.generate(runId, args?.focus, args?.rebuild ?? false, args?.kind),
    onSuccess: () => void client.invalidateQueries({ queryKey: deckKeys.list(runId) }),
  })
}

/** GitHub #218 follow-up: a slide's change badge in an updated deck: its label and colour, or null when the deck was not an update. */
export function slideChangeBadge(change: DeckSlideChange | undefined): { label: string; color: string } | null {
  if (!change) return null
  if (change.status === 'unchanged') return { label: 'unchanged', color: 'gray' }
  if (change.status === 'added') return { label: 'new', color: 'teal' }
  if (change.status === 'updated') return { label: 'updated', color: 'blue' }
  return null
}

/** GitHub #218 follow-up: the change of slide `index` (0-based) in an updated deck. */
export function slideChange(detail: DeckDetail, index: number): DeckSlideChange | undefined {
  return detail.update?.changes.find((c) => c.slide === index)
}

/** The browser URL of a deck's single-file download (a plain link, so the browser saves it). */
export function deckDownloadUrl(deck: DeckSummary): string {
  return deck.downloadPath
}

/** GitHub #315: a deck screenshot, read by the server through the code host (`GET .../decks/{deckId}/images/{id}`). */
export function deckImageUrl(deck: Pick<DeckSummary, 'runId' | 'id'>, imageId: string): string {
  return `/api/review-runs/${encodeURIComponent(deck.runId)}/decks/${encodeURIComponent(deck.id)}/images/${encodeURIComponent(imageId)}`
}

/** The standalone page of a deck, optionally at one slide (1-based): `/reviews/{run}/decks/{deck}#/3`. */
export function deckStandaloneUrl(deck: DeckSummary, slide?: number): string {
  return slide ? `${deck.standalonePath}#/${slide}` : deck.standalonePath
}

/** The 1-based slide a `#/3` hash names, or undefined. */
export function slideFromHash(hash: string): number | undefined {
  const match = /^#\/(\d+)/.exec(hash)
  const n = match ? Number(match[1]) : NaN
  return Number.isInteger(n) && n >= 1 ? n : undefined
}

/** The 0-based slide a hash shows, clamped to the deck: `#/3` in a four-slide deck is 2, and an empty hash is slide 1. */
export function deckSlideIndex(hash: string, count: number): number {
  return Math.min(count - 1, (slideFromHash(hash) ?? 1) - 1)
}

/** A deck's label in the deck picker: its head, source and focus file. */
export function deckOptionLabel(deck: DeckSummary): string {
  const head = deck.headSha.slice(0, 7)
  const run = deck.currentRun ? '' : ' (another run)'
  const kind = deck.kind && deck.kind !== 'reviewer' ? `${deck.kindLabel ?? deck.kind} · ` : ''
  return `${kind}${head} · ${deck.source}${deck.focusFile ? ` · ${deck.focusFile}` : ''} · ${new Date(deck.createdAt).toLocaleString()}${run}`
}

/** The focus anchor the run page was opened with (`#diff-<sha256>` or `?focus=`), passed on to on-demand generation. */
export function focusFromLocation(hash: string, search: URLSearchParams): string | undefined {
  const fromQuery = search.get('focus')
  if (fromQuery) return fromQuery
  return hash.startsWith('#diff-') ? hash.slice(1) : undefined
}
