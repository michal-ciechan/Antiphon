import { Box, Paper, SimpleGrid, Stack, Text } from '@mantine/core'
import type { WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { structuralDiff, type IndexedEdge } from './workflowDraft'

const routeText = ({ edge, index }: IndexedEdge) => `${edge.from} → ${edge.to}${edge.label ? ` [${edge.label}]` : ''} · #${index}`
const stepText = (node: WorkflowNodeDto) => `${node.id} · ${node.kind}${node.run ? ` · ${node.run}` : ''}`

function sectionTitle(graph: WorkflowGraphDto, id: string | null): string {
  return id === null ? 'No section' : (graph.sections.find((section) => section.id === id)?.title ?? id)
}

/** The draft against `base` by step id and route (GH-62 S3 D-14): topology lists, then field changes. */
export function WorkflowDraftComparison({ base, draft, baseLabel = 'Pinned workflow', baseColumn = 'Pinned' }: {
  base: WorkflowGraphDto
  draft: WorkflowGraphDto
  /** what `base` is: the pinned workflow, or a saved revision (GH-62 S2) */
  baseLabel?: string
  baseColumn?: string
}) {
  const diff = structuralDiff(base, draft)
  const lists = [
    { label: 'Steps added', items: diff.addedNodes.map(stepText) },
    { label: 'Steps removed', items: diff.removedNodes.map(stepText) },
    { label: 'Routes added', items: diff.addedEdges.map(routeText) },
    { label: 'Routes removed', items: diff.removedEdges.map(routeText) },
    { label: 'Section moves', items: diff.sectionMoves.map((move) => `${move.nodeId}: ${sectionTitle(base, move.before)} → ${sectionTitle(draft, move.after)}`) },
  ].filter((list) => list.items.length > 0)
  const changes = [
    ...diff.changedNodes.flatMap(({ id, fields }) => fields.map((change) => ({ ...change, heading: `${id} · ${change.field}` }))),
    ...diff.changedEdges.flatMap((route) => route.fields.map((change) => ({ ...change, heading: `${routeText(route)} · ${change.field}` }))),
  ]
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
      {lists.length === 0 && changes.length === 0 && <Text size="sm" c="dimmed">No changes from the {baseLabel.toLowerCase()}.</Text>}
      {lists.map(({ label, items }) => (
        <Box key={label}>
          <Text size="xs" fw={600}>{label}</Text>
          <Box component="ul" aria-label={label} m={0} pl="md">
            {items.map((item) => <Text component="li" key={item} size="sm" style={wrap}>{item}</Text>)}
          </Box>
        </Box>
      ))}
      {changes.map(({ heading, before, after }) => (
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
      ))}
    </Stack>
  )
}
