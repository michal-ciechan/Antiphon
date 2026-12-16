import { Alert, Anchor, Badge, Button, Checkbox, Group, Loader, Paper, SegmentedControl, Select, Skeleton, Stack, Text, TextInput, Tooltip } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import { useEffect, useRef, useState } from 'react'
import { TbDownload, TbExternalLink, TbPresentation, TbRefresh, TbStack2 } from 'react-icons/tb'
import { Link, useLocation, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { DeckView } from './DeckView'
import {
  deckCostLabel,
  deckDownloadUrl,
  deckInputsPending,
  deckOptionLabel,
  deckStandaloneUrl,
  focusFromLocation,
  movedMembers,
  parsePrList,
  useDeckList,
  useGenerateDeck,
  useMultiDeck,
  useOpenDeck,
  useReviewPreferences,
  useSetReviewPreferences,
  type DeckList,
  type DeckSummary,
} from './deckApi'

/** GitHub #218: who set the deck setting, in words. */
function generationLine(list: DeckList): string | null {
  const g = list.generation
  if (!g) return null
  const by = g.source === 'user' ? 'your preference' : g.source === 'default' ? 'the default' : `the ${g.source} policy`
  return `Deck generation: ${g.mode} (${by})`
}

/**
 * GitHub #219: decks over several pull requests from this run's page: a linked change (the PRs named here and, with discovery, the PRs
 * its body cross-links and the review runs sharing its ticket key) and a release over a ref range (every PR merged between two refs).
 */
function MultiDeckForms({ runId, onMade }: { runId: string; onMade: (deck: DeckSummary) => void }) {
  const multi = useMultiDeck(runId)
  const [prs, setPrs] = useState('')
  const [discover, setDiscover] = useState(true)
  const [fromRef, setFromRef] = useState('')
  const [toRef, setToRef] = useState('')
  const pending = multi.isPending
  return (
    <Paper withBorder radius="md" p="sm" data-testid="deck-multi">
      <Stack gap="xs">
        <Text size="sm" fw={600}>
          Decks over several pull requests
        </Text>
        <Group gap="xs" align="end" wrap="wrap">
          <TextInput
            size="xs"
            w={320}
            label="Linked change: other pull requests"
            placeholder="owner/name#12, https://…/pull/34, #7"
            value={prs}
            onChange={(e) => setPrs(e.currentTarget.value)}
            data-testid="deck-linked-prs"
          />
          <Checkbox
            size="xs"
            label="Also find them by ticket key and cross-links"
            checked={discover}
            onChange={(e) => setDiscover(e.currentTarget.checked)}
            data-testid="deck-linked-discover"
          />
          <Button
            size="compact-sm"
            variant="light"
            leftSection={<TbStack2 size={14} />}
            loading={pending && multi.variables?.kind === 'linked'}
            disabled={pending}
            onClick={() => multi.mutate({ kind: 'linked', prs: parsePrList(prs), discover }, { onSuccess: (r) => onMade(r.deck) })}
            data-testid="deck-linked-generate"
          >
            Linked change deck
          </Button>
        </Group>
        <Group gap="xs" align="end" wrap="wrap">
          <TextInput size="xs" w={150} label="Release: from ref" placeholder="v1.2.0" value={fromRef} onChange={(e) => setFromRef(e.currentTarget.value)}
            data-testid="deck-range-from" />
          <TextInput size="xs" w={150} label="to ref" placeholder="v1.3.0" value={toRef} onChange={(e) => setToRef(e.currentTarget.value)}
            data-testid="deck-range-to" />
          <Button
            size="compact-sm"
            variant="light"
            leftSection={<TbStack2 size={14} />}
            loading={pending && multi.variables?.kind === 'release-range'}
            disabled={pending || !fromRef.trim() || !toRef.trim()}
            onClick={() => multi.mutate({ kind: 'release-range', fromRef: fromRef.trim(), toRef: toRef.trim() }, { onSuccess: (r) => onMade(r.deck) })}
            data-testid="deck-range-generate"
          >
            Release deck
          </Button>
        </Group>
        {multi.data && (
          <Text size="xs" c="dimmed" data-testid="deck-multi-result">
            {multi.data.cached ? 'From cache: the same pull requests at the same heads, no model call.' : `${multi.data.modelCalls} model call.`}
          </Text>
        )}
        {multi.error && (
          <Alert color="red" title="The deck was not made">
            {getApiErrorMessage(multi.error, 'The deck model gave no usable answer.')}
          </Alert>
        )}
      </Stack>
    </Paper>
  )
}

/**
 * GitHub #217: the run page's Deck tab; GitHub #221: the deck renders with the client's React, Mantine, xyflow and highlight.js stack. It lists this run's PR explainer decks and every readable deck of the same PR, shows the chosen
 * one inline (the slide is in the URL, `#/3`), links to its standalone page and its single-file download, and generates a deck on demand.
 * GitHub #218: the deck is lazy by default: opening this tab serves the deck cached for the run's head SHA and prompt version, or starts its
 * one generation call (a placeholder shows until it arrives). A deck of an older head stays readable, labelled stale with its SHA. With
 * `deck.generation: never` (a policy layer, or the viewer's own preference) the tab offers no generation and no download.
 * GitHub #219: a kind picker (reviewer deck, release deck, summary card: each lazy, with its own deck and URL), and decks over several
 * pull requests (a linked change, a release over a ref range) whose members show their pinned heads and which of them moved.
 */
export function DeckTab({ runId, iteration = 0 }: { runId: string; iteration?: number }) {
  // A poll can also advance the run while an older list request is still in flight.
  const list = useDeckList(runId, iteration)
  const [params] = useSearchParams()
  const kind = params.get('kind') ?? 'reviewer'
  // Navigation gets a fresh attempt and releases the old mutation observers. A late completion
  // may refresh its run's list, but its per-call callback can no longer select a deck here.
  const selection = JSON.stringify([runId, iteration, list.data?.headSha, kind, params.get('deck')])
  return <DeckSelection key={selection} runId={runId} kind={kind} list={list} />
}

function DeckSelection({ runId, kind, list }: { runId: string; kind: string; list: ReturnType<typeof useDeckList> }) {
  const generate = useGenerateDeck(runId)
  const open = useOpenDeck(runId)
  const prefs = useReviewPreferences()
  const setPrefs = useSetReviewPreferences()
  const [params, setParams] = useSearchParams()
  const location = useLocation()
  const decks = list.data?.decks ?? []
  const kinds = list.data?.kinds ?? []
  const perPr = kinds.filter((k) => k.scope === 'pr')
  const kindState = kinds.find((k) => k.kind === kind)
  const state = kind === 'reviewer' || !kindState ? (list.data?.state ?? 'none') : kindState.state
  const disabled = list.data?.state === 'disabled' || state === 'disabled'
  const currentId = kind === 'reviewer' || !kindState ? list.data?.currentDeckId : kindState.currentDeckId
  const ofKind = decks.filter((d) => (d.kind ?? 'reviewer') === kind)
  const historical = decks.find((d) => d.id === params.get('deck'))
  const chosen = historical ?? (!list.isFetching && state === 'ready' ? ofKind.find((d) => d.id === currentId) : null)
  const showHistory = decks.length > 1 || (decks.length === 1 && !chosen)

  const choose = (id: string | null) =>
    setParams(
      (p) => {
        if (id) p.set('deck', id)
        else p.delete('deck')
        return p
      },
      { replace: true },
    )

  const chooseKind = (next: string) =>
    setParams(
      (p) => {
        if (next === 'reviewer') p.delete('kind')
        else p.set('kind', next)
        p.delete('deck')
        return p
      },
      { replace: true },
    )

  // GitHub #218: the first open of the tab generates the deck when none exists at the run's head and prompt version (lazy, one call).
  // GitHub #219: per kind: the first time a kind is shown its deck is opened lazily (served from the cache, else one call).
  const kindArg = kind === 'reviewer' ? undefined : kind
  const openCurrent = () => {
    generate.reset()
    // The refreshed list owns current selection. Only an explicit choice pins a historical ID in the URL.
    open.mutate(kindArg)
  }
  const started = useRef(false)
  useEffect(() => {
    if (list.isFetching || list.error) return
    if (!list.data || disabled || historical || state === 'ready') {
      started.current = false
      return
    }
    if (started.current) return
    started.current = true
    openCurrent()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [list.data, list.isFetching, list.error, disabled, historical, state])

  if (list.isLoading || (list.isFetching && !historical && state === 'ready'))
    return <Skeleton h={360} radius="md" data-testid="deck-tab-loading" />
  if (list.error)
    return (
      <Alert color="red" title="Could not load the decks">
        {getApiErrorMessage(list.error, 'The deck list could not be read.')}
      </Alert>
    )

  const preference = (
    <Select
      size="xs"
      w={200}
      aria-label="My deck preference"
      value={prefs.data?.deckGeneration ?? 'policy'}
      onChange={(v) => setPrefs.mutate(v === 'never' ? 'never' : v === 'lazy' ? 'lazy' : null)}
      data={[
        { value: 'policy', label: 'Decks: follow the policy' },
        { value: 'lazy', label: 'Decks: on open (lazy)' },
        { value: 'never', label: 'Decks: off for me' },
      ]}
      data-testid="deck-preference"
    />
  )

  const kindPicker =
    perPr.length > 1 ? (
      <Tooltip label={kindState ? `${kindState.description} Slides: ${kindState.outline.join(', ')}.` : ''} disabled={!kindState}>
        <SegmentedControl
          size="xs"
          aria-label="Deck kind"
          value={kind}
          onChange={chooseKind}
          data={perPr.map((k) => ({ value: k.kind, label: k.label }))}
          data-testid="deck-kind"
        />
      </Tooltip>
    ) : null

  if (disabled)
    return (
      <Stack gap="sm" data-testid="deck-tab">
        {kindPicker}
        <Alert color="gray" title="PR explainer decks are off" data-testid="deck-disabled">
          {list.data?.generation?.source === 'user'
            ? 'You turned decks off for yourself. Choose another preference to see them again.'
            : `deck.generation is never (set by the ${(kindState?.generation ?? list.data?.generation)?.source ?? 'policy'} layer), so no deck is generated, opened or downloaded for this run.`}
        </Alert>
        <Group>{preference}</Group>
      </Stack>
    )

  const estimate = list.data?.estimatedCostUsd
  const incremental = list.data?.incremental ?? true
  const generating = open.isPending || generate.isPending
  const openError = state === 'ready' ? null : open.error
  const error = openError ?? generate.error
  const waiting = deckInputsPending(error)
  const generateCurrent = (rebuild = false) => {
    open.reset()
    generate.mutate({ focus: focusFromLocation(location.hash, params), rebuild, kind: kindArg }, { onSuccess: () => choose(null) })
  }
  const moved = chosen ? movedMembers(chosen) : []

  return (
    <Stack gap="sm" data-testid="deck-tab">
      {kindPicker}
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap="xs" wrap="wrap">
          {showHistory && (
            <Select
              size="xs"
              aria-label="Deck"
              w={420}
              value={chosen?.id ?? null}
              onChange={choose}
              data={decks.map((d) => ({ value: d.id, label: deckOptionLabel(d) }))}
              data-testid="deck-picker"
            />
          )}
          {chosen && (
            <>
              <Button
                size="compact-sm"
                variant="light"
                component={Link}
                to={deckStandaloneUrl(chosen)}
                target="_blank"
                leftSection={<TbExternalLink size={14} />}
                data-testid="deck-open-standalone"
              >
                Open standalone
              </Button>
              <Button
                size="compact-sm"
                variant="default"
                component="a"
                href={deckDownloadUrl(chosen)}
                download
                leftSection={<TbDownload size={14} />}
                data-testid="deck-download"
              >
                Download HTML
              </Button>
              <Badge variant="light" color="gray" tt="none" data-testid="deck-cost">
                {chosen.slides} slides · {deckCostLabel(chosen)}
              </Badge>
              {open.data?.deck.id === chosen.id && open.data.cached && (
                <Badge variant="light" color="teal" tt="none" data-testid="deck-cached">
                  from cache · no model call
                </Badge>
              )}
              {chosen.stale && (
                <Tooltip label={chosen.staleReason ?? 'Stale'}>
                  <Badge variant="light" color="orange" tt="none" data-testid="deck-stale">
                    stale · {moved.length > 0 ? `${moved.length} pull request${moved.length === 1 ? '' : 's'} moved` : chosen.headSha.slice(0, 7)}
                  </Badge>
                </Tooltip>
              )}
            </>
          )}
        </Group>
        <Group gap="xs">
          {preference}
          <Tooltip
            label={
              (estimate != null ? `About $${estimate.toFixed(4)} (this repo's recent decks).` : 'One model call.') +
              (incremental && ofKind.length > 0 ? ' Updates the newest deck of an earlier head: unchanged slides are carried over.' : '')
            }
          >
            <Button
              size="compact-sm"
              leftSection={<TbPresentation size={14} />}
              loading={generate.isPending && !generate.variables?.rebuild}
              disabled={open.isPending || generate.isPending}
              onClick={() => generateCurrent()}
              data-testid="deck-generate"
            >
              {state === 'ready' ? 'Generate again' : state === 'stale' && incremental ? 'Update deck' : 'Generate deck'}
            </Button>
          </Tooltip>
          {ofKind.length > 0 && (
            <Tooltip label="Ignores the previous deck: one model call writes every slide from the latest pack and the whole diff.">
              <Button
                size="compact-sm"
                variant="default"
                leftSection={<TbRefresh size={14} />}
                loading={generate.isPending && !!generate.variables?.rebuild}
                disabled={open.isPending || generate.isPending}
                onClick={() => generateCurrent(true)}
                data-testid="deck-rebuild"
              >
                Rebuild from scratch
              </Button>
            </Tooltip>
          )}
        </Group>
      </Group>
      {list.data && (
        <Text size="xs" c="dimmed" data-testid="deck-state">
          {generationLine(list.data)} · {state === 'ready' ? 'deck ready' : state === 'stale' ? ofKind[0]?.staleReason ?? 'stale' : 'never generated'}
          {chosen ? ` · total so far $${(chosen.totalCostUsd ?? chosen.costUsd).toFixed(4)}` : ''}
        </Text>
      )}
      {chosen?.members && chosen.members.length > 0 && (
        <Group gap={6} wrap="wrap" data-testid="deck-members">
          <Text size="xs" c="dimmed">
            Pinned:
          </Text>
          {chosen.members.map((m) => (
            <Badge key={`${m.repo}#${m.prNumber}`} size="sm" variant="light" color={m.moved ? 'orange' : 'gray'} tt="none" data-testid="deck-member">
              <PrRef repo={m.repo} number={m.prNumber} url={m.url} full dimmed={false} /> @ {m.headSha ? m.headSha.slice(0, 7) : 'no review run'}
              {m.moved && m.currentHeadSha ? ` → ${m.currentHeadSha.slice(0, 7)}` : ''}
            </Badge>
          ))}
        </Group>
      )}
      {error && (
        <Alert color={waiting ? 'blue' : 'red'} title={waiting ? 'Waiting for review results' : 'The deck was not generated'}>
          {getApiErrorMessage(error, 'The deck model gave no usable answer.')}
          {waiting && openError && (
            <Button size="compact-sm" ml="xs" onClick={openCurrent}>Retry opening deck</Button>
          )}
        </Alert>
      )}
      {showHistory && (
        <Group gap={6} wrap="wrap" data-testid="deck-links">
          {decks.map((d) => (
            <Anchor key={d.id} component={Link} to={deckStandaloneUrl(d)} target="_blank" size="xs">
              {d.kind && d.kind !== 'reviewer' ? `${d.kindLabel ?? d.kind} ` : ''}
              {d.headSha.slice(0, 7)} {d.focusFile ?? ''}
              {d.stale ? ' (stale)' : ''}
            </Anchor>
          ))}
        </Group>
      )}
      {generating && (
        <Stack gap={6} data-testid="deck-generating">
          <Group gap="xs">
            <Loader size="xs" />
            <Text size="sm" c="dimmed">
              {incremental && ofKind.length > 0 && !generate.variables?.rebuild
                ? 'Updating the deck from the previous head: the interdiff and the previous deck go to the model; unchanged slides are carried over.'
                : `Generating the deck: one model call${estimate != null ? `, about $${estimate.toFixed(4)}` : ''}. Every slide arrives together.`}
            </Text>
          </Group>
          <Skeleton h={320} radius="md" />
        </Stack>
      )}
      {!generating && (chosen || !waiting) &&
        (chosen ? (
          <DeckView runId={chosen.runId} deckId={chosen.id} minHeight={560} />
        ) : (
          <Text size="sm" c="dimmed" data-testid="deck-empty">
            No deck for this pull request yet.{' '}
            {list.data?.deckNode ? `The workflow's ${list.data.deckNode} node writes one after verify.` : 'Opening this tab generates one.'}
          </Text>
        ))}
      {kinds.some((k) => k.scope === 'multi' && k.state !== 'disabled') && <MultiDeckForms runId={runId} onMade={(deck) => choose(deck.id)} />}
    </Stack>
  )
}
