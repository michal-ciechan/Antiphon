import { Alert, Button, Group, Paper, SegmentedControl, Stack, Text, TextInput, Textarea, Title } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { useState, type FormEvent } from 'react'
import { ApiError, getApiErrorMessage } from '../../../../api/client'
import {
  EMPTY_REVISION_ID,
  reviewEngineKeys,
  WORKFLOW_REVISION_NAME_MAX,
  WORKFLOW_REVISION_NOTE_MAX,
  type WorkflowDiagnosticDto,
  type WorkflowGraphDto,
  type WorkflowRevisionSummaryDto,
  type WorkflowSaveRefusalDto,
  type WorkflowScope,
} from '../../../../api/reviewEngine'
import { SectionLabel } from '../../components/SectionLabel'
import { reviewApi } from '../../reviewApi'
import { useReviewMe, useSaveWorkflowRevision, useWorkflowRevisions, WORKFLOW_REVISION_PAGE_SIZE } from '../../useReview'
import { ValidationPanel } from './NodeSidePanel'

function refusalOf(error: unknown): WorkflowSaveRefusalDto | null {
  if (!(error instanceof ApiError) || error.status !== 422) return null
  const body = error.body as Partial<WorkflowSaveRefusalDto> | null
  return body?.error === 'workflow_invalid' && body.validation ? (body as WorkflowSaveRefusalDto) : null
}

const isConflict = (error: unknown) => error instanceof ApiError && error.status === 409

function saveErrorMessage(error: unknown): string {
  if (error instanceof ApiError && error.status === 404)
    return 'The repository is not one you can save workflows for (not found or outside your access).'
  const message = getApiErrorMessage(error, 'Saving the workflow failed.')
  return error instanceof ApiError && error.status === 403 ? 'You cannot save here: ' + message : message
}

const shortHash = (hash: string) => hash.replace(/^sha256:/, '').slice(0, 12)

/**
 * GH-62 S2: save the local draft as a new revision of this repository or of every repository, and
 * browse the saved revisions of that scope (newest first) to open one as the draft or compare it.
 * A save never changes a run's pin; only fresh intake picks the newest revision.
 */
export function WorkflowRevisions({ repositoryKey, runId, pendingRevisionId, draft, nodeIds, onFocus, onOpen, onCompare }: {
  repositoryKey: string | null
  /** GH-62 S4: the run a next-round save is for */
  runId?: string | null
  /** GH-62 S4: a revision already saved for this run's next round */
  pendingRevisionId?: string | null
  /** the local draft graph, or null while there is no draft */
  draft: WorkflowGraphDto | null
  nodeIds: ReadonlySet<string>
  onFocus: (diagnostic: WorkflowDiagnosticDto, target: string) => void
  /** returns why the revision cannot be used, or null */
  onOpen: (graph: WorkflowGraphDto) => string | null
  onCompare: (graph: WorkflowGraphDto) => string | null
}) {
  // GH-62 D-5: the server says whether this viewer may save for every repository.
  const instanceAllowed = useReviewMe().data?.maySaveInstanceWorkflow !== false
  const [scope, setScope] = useState<WorkflowScope>(repositoryKey ? 'Repository' : 'Instance')
  const [page, setPage] = useState(1)
  const [name, setName] = useState('')
  const [note, setNote] = useState('')
  const [loading, setLoading] = useState<string | null>(null)
  const [itemError, setItemError] = useState<string | null>(null)
  const key = scope === 'Repository' ? repositoryKey : null
  const listed = scope === 'Instance' || key !== null
  const revisions = useWorkflowRevisions(scope, key, page, listed)
  // The save's concurrency base: the scope's newest revision when this draft was first seen there.
  const newest = useWorkflowRevisions(scope, key, 1, listed)
  const [base, setBase] = useState<string | undefined>()
  if (draft && base === undefined && newest.data && !newest.isPlaceholderData)
    setBase(newest.data.items[0]?.id ?? EMPTY_REVISION_ID)
  const save = useSaveWorkflowRevision()
  const queryClient = useQueryClient()
  const refusal = refusalOf(save.error)
  const pages = Math.max(1, Math.ceil((revisions.data?.total ?? 0) / WORKFLOW_REVISION_PAGE_SIZE))
  const canSave = !!draft && !!name.trim() && !!note.trim()
    && (scope === 'Instance' ? instanceAllowed : scope === 'NextRound' ? !!runId : key !== null)

  function changeScope(value: string) {
    setScope(value as WorkflowScope)
    setPage(1)
    setBase(undefined)
    save.reset()
  }

  function submit(event: FormEvent | null, force = false) {
    event?.preventDefault()
    if (!draft || !canSave) return
    save.mutate(
      {
        scope, ...(key ? { repositoryKey: key } : {}), ...(scope === 'NextRound' && runId ? { runId } : {}),
        name: name.trim(), note: note.trim(), graph: draft,
        ...(base && scope !== 'NextRound' ? { baseRevisionId: base } : {}), ...(force ? { force } : {}),
      },
      { onSuccess: (saved) => setBase(saved.id) },
    )
  }

  async function use(summary: WorkflowRevisionSummaryDto, action: (graph: WorkflowGraphDto) => string | null) {
    setLoading(summary.id)
    setItemError(null)
    try {
      const graph = await queryClient.fetchQuery({
        queryKey: reviewEngineKeys.workflowRevision(summary.id),
        queryFn: () => reviewApi().getWorkflowRevision(summary.id),
        staleTime: Infinity,
      })
      setItemError(action(graph))
    } catch (error) {
      setItemError(getApiErrorMessage(error, 'Could not load revision ' + summary.id + '.'))
    } finally {
      setLoading(null)
    }
  }

  return (
    <Stack gap="xs">
      <SegmentedControl
        size="xs"
        value={scope}
        onChange={changeScope}
        data={[
          { value: 'Repository', label: 'This repository', disabled: !repositoryKey },
          { value: 'Instance', label: 'All repositories', disabled: !instanceAllowed },
          { value: 'NextRound', label: "This run's next round", disabled: !runId },
        ]}
      />
      {scope === 'NextRound' && (
        <Text size="xs" c="dimmed" data-testid="workflow-next-round-note">
          Saved for this run only: it becomes the run's workflow when its next round starts (a push or a requested round). New runs keep the
          repository or instance workflow.
          {pendingRevisionId ? ` A revision is already queued (${pendingRevisionId}); saving replaces it.` : ''}
        </Text>
      )}
      {!instanceAllowed && (
        <Text size="xs" c="dimmed">Only logins on the operator allow-list (Review:WorkflowEditors) save for all repositories.</Text>
      )}
      {!repositoryKey && (
        <Text size="xs" c="dimmed">This run does not carry its repository identity, so only the all-repositories workflow is available.</Text>
      )}

      {draft ? (
        <Stack component="form" gap={6} onSubmit={submit}>
          <TextInput size="xs" label="Revision name" required maxLength={WORKFLOW_REVISION_NAME_MAX} value={name} onChange={(e) => setName(e.currentTarget.value)} />
          <Textarea size="xs" label="Revision note" required autosize minRows={2} maxLength={WORKFLOW_REVISION_NOTE_MAX} value={note} onChange={(e) => setNote(e.currentTarget.value)} />
          <Group gap="xs">
            <Button type="submit" size="compact-xs" disabled={!canSave} loading={save.isPending}>Save revision</Button>
          </Group>
          {save.data && (
            <Paper role="status" withBorder p={6} bg="var(--mantine-color-teal-light)">
              <Text size="xs">
                Saved revision <Text span ff="monospace" size="xs">{save.data.id}</Text> ({save.data.name}). New runs use it; existing runs keep their pinned revision.
              </Text>
            </Paper>
          )}
          {refusal && <ValidationPanel result={refusal.validation} nodeIds={nodeIds} onFocus={onFocus} />}
          {save.error && !refusal && (
            <Alert color="danger" variant="light" p={6}>
              <Text size="xs">{saveErrorMessage(save.error)}</Text>
              {isConflict(save.error) && (
                <Button size="compact-xs" variant="default" mt={4} onClick={() => submit(null, true)}>Save anyway</Button>
              )}
            </Alert>
          )}
        </Stack>
      ) : (
        <Text size="xs" c="dimmed">Edit the workflow to save a revision.</Text>
      )}

      <SectionLabel>Saved revisions</SectionLabel>
      {revisions.error && (
        <Alert color="danger" variant="light" p={6}>
          <Text size="xs">{getApiErrorMessage(revisions.error, 'Could not list the saved revisions.')}</Text>
        </Alert>
      )}
      {itemError && (
        <Alert color="danger" variant="light" p={6}>
          <Text size="xs">{itemError}</Text>
        </Alert>
      )}
      {revisions.data?.items.length === 0 && <Text size="xs" c="dimmed">No saved revisions for this scope.</Text>}
      <Stack component="ul" aria-label="Saved revisions" gap={6} m={0} p={0} style={{ listStyle: 'none' }}>
        {revisions.data?.items.map((revision) => (
          <Paper component="li" key={revision.id} withBorder p={6}>
            <Title order={6}>{revision.name}</Title>
            {revision.note && <Text size="xs" style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{revision.note}</Text>}
            <Text size="xs" c="dimmed">
              {revision.authorLogin ?? 'unknown author'} · {new Date(revision.createdAt).toLocaleString()} ·{' '}
              <Text span size="xs" ff="monospace" title={revision.hash}>{shortHash(revision.hash)}</Text>
            </Text>
            <Group gap={6} mt={4}>
              <Button size="compact-xs" variant="light" loading={loading === revision.id} onClick={() => void use(revision, onOpen)}>Open as draft</Button>
              <Button size="compact-xs" variant="default" disabled={!draft} onClick={() => void use(revision, onCompare)}>Compare with draft</Button>
            </Group>
          </Paper>
        ))}
      </Stack>
      <Group gap="xs">
        <Button size="compact-xs" variant="default" disabled={page <= 1} onClick={() => setPage(page - 1)}>Previous</Button>
        <Text size="xs" c="dimmed">Page {page} of {pages}</Text>
        <Button size="compact-xs" variant="default" disabled={page >= pages} onClick={() => setPage(page + 1)}>Next</Button>
      </Group>
    </Stack>
  )
}
