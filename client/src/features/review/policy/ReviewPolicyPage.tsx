import { Alert, Anchor, Badge, Button, Code, Group, NativeSelect, Paper, Stack, Table, Text, Textarea, TextInput, Title } from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import {
  isActivationHold,
  reviewPolicyApi,
  type ActivationHold,
  type PolicyBundleEdit,
  type PolicyLayer,
  type PolicyLayerWrite,
  type PolicyPreviewRequest,
} from '../../../api/reviewPolicy'
import { QueryErrorAlert, ReviewProblemText } from '../components/ReviewProblem'
import { currentReviewApiMode } from '../reviewApi'
import { reviewProblem } from '../reviewErrors'
import { PolicyValuesTable } from '../run/PolicyValuesTable'
import { showPolicyValue } from '../run/policySource'
import { parsePolicyObject } from './policyJson'
import { checkedPrUrl } from '../../../shared/prLinks'
import { PhoneTable } from '../../../shared/PhoneTable'

/** What the editor holds: a stored layer (scope and key fixed) or a new one. */
interface Draft {
  scope: string
  key: string
  text: string
  reason: string
  stored: boolean
}

const NEW_DRAFT: Draft = { scope: 'team', key: '', text: '{}', reason: '', stored: false }

const KEY_HELP: Record<string, string> = {
  org: 'The owner, e.g. acme.',
  team: 'org/team, e.g. acme/payments.',
  graph: 'A workflow name or workflow revision id.',
}

/** The last write's outcome, shown inline: a stored revision, a delete, the activation gate's hold, or the server's refusal. */
type Outcome =
  | { kind: 'saved'; layer: PolicyLayer }
  | { kind: 'deleted'; scope: string; key: string }
  | { kind: 'hold'; hold: ActivationHold }
  | { kind: 'error'; error: unknown }

const layersKey = ['reviewPolicyLayers'] as const

function BundlePrLink({ bundle }: { bundle?: PolicyBundleEdit | null }) {
  if (!bundle?.pullRequestUrl) return null
  const label = `${bundle.repo} PR #${bundle.pullRequestNumber ?? ''}`
  // CARD-2537: the bundle PR links only through a checked URL of the bundle repo; else the label is text.
  const href = checkedPrUrl(bundle.repo, bundle.pullRequestNumber, bundle.pullRequestUrl)
  if (!href)
    return (
      <Text span size="xs" data-testid="review-policy-bundle-pr">
        {label}
      </Text>
    )
  return (
    <Anchor
      href={href}
      target="_blank"
      rel="noreferrer"
      size="xs"
      data-testid="review-policy-bundle-pr"
      onClick={(e) => e.stopPropagation()}
    >
      {label}
    </Anchor>
  )
}

function OutcomeAlert({ outcome }: { outcome: Outcome }) {
  switch (outcome.kind) {
    case 'saved':
      return (
        <Alert color="green" p="xs" data-testid="review-policy-result">
          <Stack gap={2}>
            <Text size="sm">
              Saved revision {outcome.layer.revision} of {outcome.layer.scope} {outcome.layer.key}.
            </Text>
            {outcome.layer.bundle?.pullRequestUrl && (
              <Text size="xs">
                The bundle owns this layer; the write opened <BundlePrLink bundle={outcome.layer.bundle} />.
              </Text>
            )}
            {outcome.layer.bundle?.note && <Text size="xs">{outcome.layer.bundle.note}</Text>}
          </Stack>
        </Alert>
      )
    case 'deleted':
      return (
        <Alert color="green" p="xs" data-testid="review-policy-result">
          Deleted {outcome.scope} {outcome.key}.
        </Alert>
      )
    case 'hold':
      return (
        <Alert color="yellow" p="xs" title="Held for evaluation, not applied yet" data-testid="review-policy-hold">
          <Stack gap={2}>
            <Text size="sm">
              {outcome.hold.state}: {outcome.hold.reason ?? 'The activation eval gate queued the change.'}
            </Text>
            <Text size="xs" c="dimmed">
              Suite {outcome.hold.suite} · baseline {outcome.hold.baselineEvalId} · candidate {outcome.hold.candidateEvalId}
            </Text>
          </Stack>
        </Alert>
      )
    case 'error':
      return (
        <Alert color="red" p="xs" title="The change was refused" data-testid="review-policy-error">
          <ReviewProblemText problem={reviewProblem(outcome.error, 'The review API refused it.')} />
        </Alert>
      )
  }
}

function LayerList({ layers, selected, onSelect }: { layers: PolicyLayer[]; selected: Draft; onSelect: (layer: PolicyLayer) => void }) {
  if (layers.length === 0) return <Text size="sm" c="dimmed">No stored layers yet.</Text>
  return (
    <PhoneTable phone={{ rows: ['fit', 'grow', { as: 'fit', label: 'r' }, 'fit', 'line', 'fit'] }}
      striped highlightOnHover withTableBorder fz="xs">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Scope</Table.Th>
          <Table.Th>Key</Table.Th>
          <Table.Th>Revision</Table.Th>
          <Table.Th>Updated by</Table.Th>
          <Table.Th>Reason</Table.Th>
          <Table.Th>Bundle</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {layers.map((layer) => {
          const active = selected.stored && selected.scope === layer.scope && selected.key === layer.key
          return (
            <Table.Tr
              key={`${layer.scope}:${layer.key}`}
              data-testid={`review-policy-layer-${layer.scope}-${layer.key}`}
              onClick={() => onSelect(layer)}
              style={{ cursor: 'pointer' }}
              bg={active ? 'var(--mantine-primary-color-light)' : undefined}
            >
              <Table.Td>{layer.scope}</Table.Td>
              <Table.Td>
                <Code>{layer.key}</Code>
                {layer.deleted && (
                  <Badge size="xs" color="red" variant="light" ml={4}>
                    deleted
                  </Badge>
                )}
              </Table.Td>
              <Table.Td>{layer.revision}</Table.Td>
              <Table.Td>{layer.updatedBy}</Table.Td>
              <Table.Td>{layer.reason ?? ''}</Table.Td>
              <Table.Td>
                <BundlePrLink bundle={layer.bundle} />
              </Table.Td>
            </Table.Tr>
          )
        })}
      </Table.Tbody>
    </PhoneTable>
  )
}

function Revisions({ scope, layerKey }: { scope: string; layerKey: string }) {
  const [revision, setRevision] = useState<number | null>(null)
  const revisions = useQuery({
    queryKey: ['reviewPolicyRevisions', scope, layerKey],
    queryFn: () => reviewPolicyApi.revisions(scope, layerKey),
    retry: false,
  })
  const diff = useQuery({
    queryKey: ['reviewPolicyDiff', scope, layerKey, revision],
    queryFn: () => reviewPolicyApi.diff(scope, layerKey, undefined, revision ?? undefined),
    enabled: revision !== null,
    retry: false,
  })

  if (revisions.error) return <QueryErrorAlert title="Could not load the revisions" error={revisions.error} onRetry={() => revisions.refetch()} />
  if (!revisions.data) return <Text size="xs" c="dimmed">Loading the revisions…</Text>
  return (
    <Stack gap="xs">
      <Group gap={6} wrap="wrap">
        {revisions.data.map((r) => (
          <Button
            key={r.revision}
            size="compact-xs"
            variant={r.revision === revision ? 'filled' : 'light'}
            color={r.deleted ? 'red' : undefined}
            onClick={() => setRevision(r.revision)}
            data-testid={`review-policy-revision-${r.revision}`}
            title={`${r.updatedBy} · ${r.updatedAt}${r.reason ? ` · ${r.reason}` : ''}`}
          >
            r{r.revision}
            {r.deleted ? ' (deleted)' : ''}
          </Button>
        ))}
      </Group>
      {diff.error && <QueryErrorAlert title="Could not load the diff" error={diff.error} />}
      {revision !== null && diff.data && (
        diff.data.length === 0 ? (
          <Text size="xs" c="dimmed">Revision {revision} changed nothing.</Text>
        ) : (
          <Table withTableBorder fz="xs">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Setting</Table.Th>
                <Table.Th>Before</Table.Th>
                <Table.Th>After (r{revision})</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {diff.data.map((entry) => (
                <Table.Tr key={entry.path} data-testid={`review-policy-diff-${entry.path}`}>
                  <Table.Td>
                    <Code>{entry.path}</Code>
                  </Table.Td>
                  <Table.Td style={{ wordBreak: 'break-word' }}>{showPolicyValue(entry.before)}</Table.Td>
                  <Table.Td style={{ wordBreak: 'break-word' }}>{showPolicyValue(entry.after)}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )
      )}
    </Stack>
  )
}

function PreviewPanel() {
  const [repo, setRepo] = useState('')
  const [team, setTeam] = useState('')
  const [workflowName, setWorkflowName] = useState('')
  const [overridesText, setOverridesText] = useState('')
  const [overridesError, setOverridesError] = useState<string | null>(null)
  const preview = useMutation({ mutationFn: (request: PolicyPreviewRequest) => reviewPolicyApi.preview(request) })

  function run() {
    let policyOverrides: PolicyPreviewRequest['policyOverrides']
    if (overridesText.trim()) {
      const parsed = parsePolicyObject(overridesText)
      setOverridesError(parsed.error)
      if (parsed.error !== null) return
      policyOverrides = parsed.value
    } else {
      setOverridesError(null)
    }
    preview.mutate({
      repo: repo.trim(),
      ...(team.trim() ? { team: team.trim() } : {}),
      ...(workflowName.trim() ? { workflowName: workflowName.trim() } : {}),
      ...(policyOverrides ? { policyOverrides } : {}),
    })
  }

  return (
    <Stack gap="xs">
      <Group grow align="flex-start">
        <TextInput
          size="xs"
          label="Repository"
          placeholder="owner/name"
          required
          value={repo}
          onChange={(e) => setRepo(e.currentTarget.value)}
          data-testid="review-policy-preview-repo"
        />
        <TextInput size="xs" label="Team" placeholder="org/team" value={team} onChange={(e) => setTeam(e.currentTarget.value)} />
        <TextInput size="xs" label="Workflow name" value={workflowName} onChange={(e) => setWorkflowName(e.currentTarget.value)} />
      </Group>
      <Textarea
        size="xs"
        label="Run overrides (JSON)"
        placeholder='{"humanRequiredCategories":["auth"]}'
        autosize
        minRows={2}
        styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
        value={overridesText}
        onChange={(e) => setOverridesText(e.currentTarget.value)}
        error={overridesError}
        data-testid="review-policy-preview-overrides"
      />
      <Group>
        <Button size="xs" variant="light" onClick={run} disabled={!repo.trim()} loading={preview.isPending} data-testid="review-policy-preview-run">
          Preview
        </Button>
      </Group>
      {preview.error && (
        <Alert color="red" p="xs" title="The preview was refused">
          <ReviewProblemText problem={reviewProblem(preview.error, 'The review API refused the preview.')} />
        </Alert>
      )}
      {preview.data && (
        <Stack gap="xs" data-testid="review-policy-preview-result">
          <Text size="xs">
            <strong>Policy</strong> {preview.data.source} <Code>{preview.data.hash.slice(0, 12)}</Code>
          </Text>
          {preview.data.warnings.map((warning) => (
            <Alert key={warning} color="yellow" p="xs">
              {warning}
            </Alert>
          ))}
          <PolicyValuesTable values={preview.data.values} />
        </Stack>
      )}
    </Stack>
  )
}

/**
 * CARD-2450 (GitHub #160 residual): author the stored review policy layers. Lists the org, team and graph layers, edits one as JSON
 * (`PUT /api/review-policy/layers/{scope}/{key}` with a reason), deletes it, shows its revisions with the diff of a chosen one,
 * and previews the effective policy of a repo. The server decides who may write what (D-4): a refusal, an activation hold (202)
 * and a bundle pull request are each shown as what they are, never as a live save.
 */
export function ReviewPolicyPage() {
  const live = currentReviewApiMode() === 'http'
  const queryClient = useQueryClient()
  const layers = useQuery({ queryKey: layersKey, queryFn: () => reviewPolicyApi.layers(), enabled: live, retry: false })
  const [draft, setDraft] = useState<Draft>(NEW_DRAFT)
  const [jsonError, setJsonError] = useState<string | null>(null)
  const [outcome, setOutcome] = useState<Outcome | null>(null)

  const refresh = () => {
    void queryClient.invalidateQueries({ queryKey: layersKey })
    void queryClient.invalidateQueries({ queryKey: ['reviewPolicyRevisions'] })
  }
  const save = useMutation({
    mutationFn: ({ scope, key, write }: { scope: string; key: string; write: PolicyLayerWrite }) => reviewPolicyApi.writeLayer(scope, key, write),
    onSuccess: (result) => {
      if (isActivationHold(result)) {
        setOutcome({ kind: 'hold', hold: result })
      } else {
        setOutcome({ kind: 'saved', layer: result })
        setDraft((d) => ({ ...d, stored: true }))
      }
      refresh()
    },
    onError: (error) => setOutcome({ kind: 'error', error }),
  })
  const remove = useMutation({
    mutationFn: ({ scope, key, reason }: { scope: string; key: string; reason?: string }) => reviewPolicyApi.deleteLayer(scope, key, reason),
    onSuccess: (result, { scope, key }) => {
      setOutcome(isActivationHold(result) ? { kind: 'hold', hold: result } : { kind: 'deleted', scope, key })
      refresh()
    },
    onError: (error) => setOutcome({ kind: 'error', error }),
  })

  if (!live) return <Text size="sm" c="dimmed">Review policy layers are read and written through the live API.</Text>

  function edit(next: Draft) {
    setDraft(next)
    setJsonError(null)
    setOutcome(null)
  }

  function select(layer: PolicyLayer) {
    edit({ scope: layer.scope, key: layer.key, text: JSON.stringify(layer.policy ?? {}, null, 2), reason: '', stored: true })
  }

  function onSave() {
    const parsed = parsePolicyObject(draft.text)
    setJsonError(parsed.error)
    if (parsed.error !== null) return
    const reason = draft.reason.trim()
    save.mutate({ scope: draft.scope, key: draft.key.trim(), write: { policy: parsed.value, ...(reason ? { reason } : {}) } })
  }

  function onDelete() {
    const reason = draft.reason.trim()
    remove.mutate({ scope: draft.scope, key: draft.key, ...(reason ? { reason } : {}) })
  }

  return (
    <Stack gap="md" p="md" data-testid="review-policy-page">
      <Stack gap={2}>
        <Title order={3}>Review policy</Title>
        <Text size="sm" c="dimmed">
          Stored org, team and graph layers. A run merges them over the instance policy, then the repo file, the risk tier and the run's
          own overrides. The server checks every write against the instance guards and decides who may make it.
        </Text>
      </Stack>

      <Paper withBorder p="sm">
        <Group justify="space-between" mb="xs">
          <Text fw={600} size="sm">
            Stored layers
          </Text>
          <Button size="compact-xs" variant="light" onClick={() => edit(NEW_DRAFT)} data-testid="review-policy-new">
            New layer
          </Button>
        </Group>
        {layers.error ? (
          <QueryErrorAlert title="Could not load the policy layers" error={layers.error} onRetry={() => layers.refetch()} />
        ) : layers.data ? (
          <LayerList layers={layers.data} selected={draft} onSelect={select} />
        ) : (
          <Text size="xs" c="dimmed">Loading the policy layers…</Text>
        )}
      </Paper>

      <Paper withBorder p="sm">
        <Stack gap="xs">
          <Text fw={600} size="sm">
            {draft.stored ? `Edit ${draft.scope} ${draft.key}` : 'New layer'}
          </Text>
          <Group grow align="flex-start">
            <NativeSelect
              size="xs"
              label="Scope"
              data={['org', 'team', 'graph']}
              value={draft.scope}
              disabled={draft.stored}
              onChange={(e) => setDraft({ ...draft, scope: e.currentTarget.value })}
              data-testid="review-policy-scope"
            />
            <TextInput
              size="xs"
              label="Key"
              description={KEY_HELP[draft.scope]}
              required
              value={draft.key}
              disabled={draft.stored}
              onChange={(e) => setDraft({ ...draft, key: e.currentTarget.value })}
              data-testid="review-policy-key"
            />
          </Group>
          <Textarea
            size="xs"
            label="Policy (JSON)"
            description="The layer's whole policy, as the API takes it."
            autosize
            minRows={6}
            styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
            value={draft.text}
            onChange={(e) => setDraft({ ...draft, text: e.currentTarget.value })}
            error={jsonError}
            data-testid="review-policy-json"
          />
          <TextInput
            size="xs"
            label="Reason"
            placeholder="Why this changes (kept on the revision)"
            value={draft.reason}
            onChange={(e) => setDraft({ ...draft, reason: e.currentTarget.value })}
            data-testid="review-policy-reason"
          />
          <Group gap="xs">
            <Button size="xs" onClick={onSave} disabled={!draft.key.trim()} loading={save.isPending} data-testid="review-policy-save">
              Save
            </Button>
            {draft.stored && (
              <Button size="xs" color="red" variant="light" onClick={onDelete} loading={remove.isPending} data-testid="review-policy-delete">
                Delete
              </Button>
            )}
          </Group>
          {outcome && <OutcomeAlert outcome={outcome} />}
        </Stack>
      </Paper>

      {draft.stored && (
        <Paper withBorder p="sm">
          <Text fw={600} size="sm" mb="xs">
            Revisions of {draft.scope} {draft.key}
          </Text>
          <Revisions key={`${draft.scope}:${draft.key}`} scope={draft.scope} layerKey={draft.key} />
        </Paper>
      )}

      <Paper withBorder p="sm">
        <Text fw={600} size="sm" mb="xs">
          Preview
        </Text>
        <PreviewPanel />
      </Paper>
    </Stack>
  )
}
