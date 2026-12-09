import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost, apiPut } from '../../../api/client'

/** GitHub #217: a prose field and where its claim comes from. */
export type DeckLabel = 'verified' | 'documented' | 'inferred' | 'missing'
export interface DeckText {
  text: string
  label: DeckLabel
}
export interface DeckRef {
  path: string
  line: number
  inDiff: boolean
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
  | { type: 'hunk'; hunk: string; note?: DeckText | null }
  | { type: 'question'; level: string; body: DeckText; ask: string; refs: DeckRef[]; source: string; checkId?: string | null }
  | { type: 'tests'; rows: DeckTestRow[] }
  | { type: 'plan'; steps: DeckText[] }
  | { type: 'card'; title: string; body: DeckText }
export interface DeckSlide {
  kicker: string
  title: string
  layout: 'single' | 'two' | 'two-even'
  columns: DeckBlock[][]
}
export interface DeckStory {
  version: number
  pr: DeckPr
  slides: DeckSlide[]
}
export interface DeckFile {
  path: string
  oldPath?: string | null
  status: string
  additions: number
  deletions: number
  anchor: string
  kind: string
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
}
export interface DeckOpen {
  deck: DeckSummary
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
}

const enc = encodeURIComponent

export const deckKeys = {
  list: (runId: string) => ['reviewDecks', runId] as const,
  deck: (runId: string, deckId: string) => ['reviewDecks', runId, deckId] as const,
}

export const deckApi = {
  list: (runId: string) => apiGet<DeckList>(`/review-runs/${enc(runId)}/decks`),
  get: (runId: string, deckId: string) => apiGet<DeckDetail>(`/review-runs/${enc(runId)}/decks/${enc(deckId)}`),
  generate: (runId: string, focus?: string) => apiPost<DeckSummary>(`/review-runs/${enc(runId)}/decks`, { focus: focus ?? null }),
  open: (runId: string) => apiPost<DeckOpen>(`/review-runs/${enc(runId)}/decks/open`, {}),
  regenerateSlide: (runId: string, deckId: string, slide: number) =>
    apiPost<DeckSlideRegenerated>(`/review-runs/${enc(runId)}/decks/${enc(deckId)}/slides/${slide}/regenerate`, {}),
  preferences: () => apiGet<ReviewPreferences>('/review-preferences'),
  setPreferences: (deckGeneration: 'never' | 'lazy' | null) => apiPut<ReviewPreferences>('/review-preferences', { deckGeneration }),
}

/** GitHub #218: opens the deck lazily: the cached deck at the run's head and prompt version, else the one generation call. */
export function useOpenDeck(runId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: () => deckApi.open(runId),
    onSuccess: () => void client.invalidateQueries({ queryKey: deckKeys.list(runId) }),
  })
}

/** GitHub #218: regenerates one slide (1-based); the deck's other slides stay and the earlier versions are kept. */
export function useRegenerateSlide(runId: string, deckId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (slide: number) => deckApi.regenerateSlide(runId, deckId, slide),
    onSuccess: (result) => {
      client.setQueryData(deckKeys.deck(runId, deckId), result.deck)
      void client.invalidateQueries({ queryKey: deckKeys.list(runId), exact: true })
    },
  })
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
      void client.invalidateQueries({ queryKey: ['reviewDecks'] })
    },
  })
}

/** GitHub #218: a deck's cost line: model, tokens and USD (the regenerations' cost and the total when a slide was regenerated). */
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

export function useDeckList(runId: string) {
  return useQuery({ queryKey: deckKeys.list(runId), queryFn: () => deckApi.list(runId), enabled: !!runId })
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
    mutationFn: (focus?: string) => deckApi.generate(runId, focus),
    onSuccess: () => void client.invalidateQueries({ queryKey: deckKeys.list(runId) }),
  })
}

/** The browser URL of a deck's single-file download (a plain link, so the browser saves it). */
export function deckDownloadUrl(deck: DeckSummary): string {
  return deck.downloadPath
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

/** A deck's label in the deck picker: its head, source and focus file. */
export function deckOptionLabel(deck: DeckSummary): string {
  const head = deck.headSha.slice(0, 7)
  const run = deck.currentRun ? '' : ' (another run)'
  return `${head} · ${deck.source}${deck.focusFile ? ` · ${deck.focusFile}` : ''} · ${new Date(deck.createdAt).toLocaleString()}${run}`
}

/** The focus anchor the run page was opened with (`#diff-<sha256>` or `?focus=`), passed on to on-demand generation. */
export function focusFromLocation(hash: string, search: URLSearchParams): string | undefined {
  const fromQuery = search.get('focus')
  if (fromQuery) return fromQuery
  return hash.startsWith('#diff-') ? hash.slice(1) : undefined
}
