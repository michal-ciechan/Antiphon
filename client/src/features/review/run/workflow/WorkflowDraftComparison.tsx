import { Box, Paper, SimpleGrid, Stack, Text } from '@mantine/core'
import type { WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'

interface FieldChange {
  field: string
  before: string | undefined
  after: string | undefined
}

function changedFields(original: WorkflowNodeDto, node: WorkflowNodeDto): FieldChange[] {
  const fields: FieldChange[] = []
  if (original.description !== node.description)
    fields.push({ field: 'Description', before: original.description ?? undefined, after: node.description ?? undefined })

  const keys = [...new Set([...Object.keys(original.params), ...Object.keys(node.params)])].sort()
  for (const field of keys) {
    const before = JSON.stringify(original.params[field])
    const after = JSON.stringify(node.params[field])
    if (before !== after) fields.push({ field, before, after })
  }
  return fields
}

export function WorkflowDraftComparison({ base, draft, baseLabel = 'Pinned workflow', baseColumn = 'Pinned' }: {
  base: WorkflowGraphDto
  draft: WorkflowGraphDto
  /** what `base` is: the pinned workflow, or a saved revision (GH-62 S2) */
  baseLabel?: string
  baseColumn?: string
}) {
  // The node editor indexes the base and draft in pinned node order.
  const changes = draft.nodes.flatMap((node, index) => {
    const original = base.nodes[index]
    return node === original ? [] : changedFields(original, node).map((change) => ({ ...change, nodeId: node.id }))
  })
  const shortHash = base.hash.replace(/^sha256:/, '').slice(0, 12)
  const wrap = { overflowWrap: 'anywhere', whiteSpace: 'pre-wrap' } as const

  return (
    <Stack component="section" aria-label="Draft comparison" gap="xs">
      <Box component="details">
        <Text component="summary" size="sm" fw={600} style={{ cursor: 'pointer' }}>
          {baseLabel} · {base.name} · {shortHash}
        </Text>
        {base.revisionId && <Text size="xs" ff="monospace" style={wrap}>Revision ID {base.revisionId}</Text>}
        <Text size="xs" ff="monospace" style={wrap}>Hash {base.hash}</Text>
      </Box>
      {changes.length === 0 && <Text size="sm" c="dimmed">No changes from the {baseLabel.toLowerCase()}.</Text>}
      {changes.map(({ nodeId, field, before, after }) => {
        const heading = `${nodeId} · ${field}`
        return (
          <Paper key={heading} role="group" aria-label={heading} withBorder p="xs">
            <Text size="sm" fw={600} style={wrap}>{heading}</Text>
            <SimpleGrid cols={{ base: 1, xs: 2 }} spacing="xs" mt={4}>
              {[{ label: baseColumn, value: before }, { label: 'Draft', value: after }].map(({ label, value }) => (
                <Box key={label}>
                  <Text size="xs" c="dimmed">{label}</Text>
                  <Text size="sm" style={wrap}>{value ?? 'Unset'}</Text>
                </Box>
              ))}
            </SimpleGrid>
          </Paper>
        )
      })}
    </Stack>
  )
}
