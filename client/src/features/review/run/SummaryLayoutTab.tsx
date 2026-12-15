import { useEffect, useState } from 'react'
import { useSearchParams } from 'react-router'
import { Alert, Anchor, Box, Button, Code, Group, SegmentedControl, Stack, Text, Textarea } from '@mantine/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Markdown from 'react-markdown'
import remarkGfm from 'remark-gfm'
import rehypeRaw from 'rehype-raw'
import { apiPost, apiPut, getApiErrorMessage } from '../../../api/client'
import { useReviewPreferences, type ReviewPreferences } from '../deck/deckApi'
import { STARTER_LAYOUT, SUMMARY_COMMENTS, SUMMARY_LAYOUTS_GUIDE_URL, type SummaryComment } from './summaryLayout'

/** The elements a previewed comment may render: what GitHub keeps of a review comment, no scripts, frames or forms. */
const ALLOWED = ['p', 'a', 'details', 'summary', 'ul', 'ol', 'li', 'strong', 'em', 'b', 'i', 'code', 'pre', 'span', 'br', 'hr', 'del', 's',
  'ins', 'sub', 'sup', 'kbd', 'mark', 'blockquote', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'table', 'thead', 'tbody', 'tr', 'th', 'td']

interface Preview {
  rendered: string
}

/**
 * GitHub #278 follow-up: the Summary tab. Renders this run's review summary, bot approval or gate round summary (`?comment=`) in a summary
 * layout, through `POST /api/review-runs/{id}/template-preview` (`summary-layout`). It opens on the viewer's own layout (their preference),
 * else a starting layout; saving a layout changes only what this preview shows, never what Antiphon posts (that is
 * `Review:Policy:SummaryLayout`, per layer).
 */
export function SummaryLayoutTab({ runId }: { runId: string }) {
  const [params, setParams] = useSearchParams()
  const comment: SummaryComment = SUMMARY_COMMENTS.find((c) => c === params.get('comment')) ?? 'publish'
  const prefs = useReviewPreferences()
  const client = useQueryClient()
  const [draft, setDraft] = useState<string | null>(null)
  const [view, setView] = useState<'rendered' | 'markdown'>('rendered')
  const saved = prefs.data?.summaryLayout ?? null
  const text = draft ?? saved ?? STARTER_LAYOUT

  const preview = useMutation({
    mutationFn: (request: { text: string; comment: SummaryComment }) =>
      apiPost<Preview>(`/review-runs/${encodeURIComponent(runId)}/template-preview`, { template: 'summary-layout', text: request.text, comment: request.comment }),
  })
  const save = useMutation({
    mutationFn: (layout: string | null) => apiPut<ReviewPreferences>('/review-preferences/summary-layout', { summaryLayout: layout }),
    onSuccess: (next) => {
      client.setQueryData(['reviewPreferences'], next)
      setDraft(null)
    },
  })

  const run = (layout: string) => preview.mutate({ text: layout, comment })
  // Open on the viewer's layout, and preview again when the comment changes.
  useEffect(() => {
    if (prefs.isSuccess || prefs.isError) run(text)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [prefs.isSuccess, prefs.isError, comment, runId])

  const setComment = (value: string) =>
    setParams(
      (p) => {
        if (value === 'publish') p.delete('comment')
        else p.set('comment', value)
        return p
      },
      { replace: true },
    )

  return (
    <Stack gap="sm" data-testid="summary-layout-tab">
      <Group justify="space-between" wrap="wrap">
        <SegmentedControl
          size="xs"
          value={comment}
          onChange={setComment}
          data={[
            { value: 'publish', label: 'Review summary' },
            { value: 'approval', label: 'Bot approval' },
            { value: 'gate', label: 'Gate round summary' },
          ]}
          data-testid="summary-layout-comment"
        />
        <Anchor href={SUMMARY_LAYOUTS_GUIDE_URL} target="_blank" rel="noreferrer" size="xs" c="dimmed">
          Placeholders, sections and example layouts
        </Anchor>
      </Group>
      <Text size="xs" c="dimmed">
        {saved ? 'Your own layout.' : 'No layout of your own yet: a starting layout.'} Saving it changes only this preview; what Antiphon posts
        follows Review:Policy:SummaryLayout (SummaryShape layout), set per layer.
      </Text>
      <Textarea
        value={text}
        onChange={(e) => setDraft(e.currentTarget.value)}
        autosize
        minRows={6}
        maxRows={20}
        styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)', fontSize: 12 } }}
        aria-label="Summary layout (YAML or JSON)"
        data-testid="summary-layout-text"
      />
      <Group gap="xs">
        <Button size="compact-sm" onClick={() => run(text)} loading={preview.isPending} data-testid="summary-layout-preview">
          Preview
        </Button>
        <Button size="compact-sm" variant="light" onClick={() => save.mutate(text)} loading={save.isPending} data-testid="summary-layout-save">
          Save as my layout
        </Button>
        {saved && (
          <Button size="compact-sm" variant="subtle" color="gray" onClick={() => save.mutate(null)} data-testid="summary-layout-clear">
            Clear my layout
          </Button>
        )}
        {draft !== null && (
          <Button size="compact-sm" variant="subtle" color="gray" onClick={() => setDraft(null)}>
            Discard changes
          </Button>
        )}
      </Group>
      {save.error && <Alert color="red">{getApiErrorMessage(save.error, 'The layout could not be saved.')}</Alert>}
      {preview.error && (
        <Alert color="red" data-testid="summary-layout-error">
          {getApiErrorMessage(preview.error, 'The layout could not be previewed.')}
        </Alert>
      )}
      {preview.data && !preview.error && (
        <Stack gap={6}>
          <SegmentedControl
            size="xs"
            w="fit-content"
            value={view}
            onChange={(v) => setView(v as 'rendered' | 'markdown')}
            data={[
              { value: 'rendered', label: 'Rendered' },
              { value: 'markdown', label: 'Markdown' },
            ]}
          />
          {view === 'rendered' ? (
            <Box p="sm" style={{ border: '1px solid var(--mantine-color-default-border)', borderRadius: 6 }} data-testid="summary-layout-rendered">
              <Markdown remarkPlugins={[remarkGfm]} rehypePlugins={[rehypeRaw]} allowedElements={ALLOWED} unwrapDisallowed>
                {preview.data.rendered}
              </Markdown>
            </Box>
          ) : (
            <Code block data-testid="summary-layout-markdown">
              {preview.data.rendered}
            </Code>
          )}
        </Stack>
      )}
    </Stack>
  )
}
