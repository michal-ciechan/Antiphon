import { Badge, Group, Text, Tooltip } from '@mantine/core'
import { TbAlertTriangle, TbEye } from 'react-icons/tb'
import type { FlowStageDto, FlowStripDto } from '../../api/flows'
import { FLOW_SOURCE_LABEL, stageStateMeta, stageTooltip } from './stageVisuals'

/**
 * GitHub #237: a change's stage strip: each stage of its flow as done, current, waiting on a person, failed, skipped (its `when`
 * did not match) or not reached. The same component on the team home, the change page, the review run and the card. `compact`
 * drops the flow line and shortens labels for list rows.
 */
export function StageStrip({ strip, compact = false }: { strip: FlowStripDto; compact?: boolean }) {
  return (
    <Group gap={4} wrap="wrap" data-testid="stage-strip" data-flow={strip.flow} data-current={strip.current ?? ''}>
      {!compact && (
        <Tooltip
          multiline
          w={320}
          label={`Flow ${strip.flow} (${strip.layer}, revision ${strip.revision}), picked by ${FLOW_SOURCE_LABEL[strip.source] ?? strip.source}: ${strip.reason}`}
        >
          <Badge size="sm" variant="dot" color={strip.unsure ? 'yellow' : 'gray'} tt="none" data-testid="stage-strip-flow">
            {strip.flow}
            {strip.unsure ? ' (unsure)' : ''}
          </Badge>
        </Tooltip>
      )}
      <Group gap={2} wrap="wrap" role="list" aria-label={`Flow ${strip.flow} stages`}>
        {strip.stages.map((stage, i) => (
          <Group key={stage.id} gap={2} wrap="nowrap" role="listitem" aria-label={stageTooltip(stage)}>
            {i > 0 && (
              <Text size="xs" c="dimmed" aria-hidden>
                ›
              </Text>
            )}
            <StageChip stage={stage} compact={compact} />
          </Group>
        ))}
      </Group>
      {!compact && strip.problems.length > 0 && (
        <Tooltip multiline w={360} label={strip.problems.join('\n')}>
          <Badge size="xs" color="red" variant="light" leftSection={<TbAlertTriangle size={10} />} data-testid="stage-strip-problems">
            {strip.problems.length} flow file problem{strip.problems.length === 1 ? '' : 's'}
          </Badge>
        </Tooltip>
      )}
    </Group>
  )
}

function StageChip({ stage, compact }: { stage: FlowStageDto; compact: boolean }) {
  const meta = stageStateMeta(stage.state)
  const muted = stage.state === 'skipped' || stage.state === 'not-reached'
  return (
    <Tooltip multiline w={300} label={stageTooltip(stage)}>
      <Badge
        size={compact ? 'xs' : 'sm'}
        variant={meta.variant}
        color={meta.color}
        tt="none"
        leftSection={meta.icon}
        rightSection={stage.advisory ? <TbEye size={10} aria-label="advisory" /> : undefined}
        data-testid={`stage-${stage.id}`}
        data-state={stage.state}
        style={{
          opacity: muted ? 0.6 : 1,
          textDecoration: stage.state === 'skipped' ? 'line-through' : undefined,
          fontStyle: stage.advisory ? 'italic' : undefined,
          maxWidth: compact ? 110 : 180,
        }}
      >
        {stage.label}
      </Badge>
    </Tooltip>
  )
}
