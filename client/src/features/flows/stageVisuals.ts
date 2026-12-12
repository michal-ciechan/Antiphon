import { createElement, type ReactNode } from 'react'
import { TbCheck, TbCircleDashed, TbHandStop, TbPlayerPlayFilled, TbPlayerSkipForward, TbX } from 'react-icons/tb'
import type { FlowStageDto, FlowStageState } from '../../api/flows'

/** GitHub #237: how each stage state reads: its words, colour and icon. One table, so every surface draws the same strip. */
export const STAGE_STATE_META: Record<FlowStageState, { label: string; color: string; variant: 'filled' | 'light' | 'outline'; icon: ReactNode }> = {
  done: { label: 'Done', color: 'teal', variant: 'light', icon: createElement(TbCheck, { size: 11 }) },
  current: { label: 'In progress', color: 'blue', variant: 'filled', icon: createElement(TbPlayerPlayFilled, { size: 10 }) },
  waiting: { label: 'Waiting on a person', color: 'orange', variant: 'filled', icon: createElement(TbHandStop, { size: 11 }) },
  failed: { label: 'Failed', color: 'red', variant: 'filled', icon: createElement(TbX, { size: 11 }) },
  skipped: { label: 'Skipped', color: 'gray', variant: 'outline', icon: createElement(TbPlayerSkipForward, { size: 11 }) },
  'not-reached': { label: 'Not reached', color: 'gray', variant: 'outline', icon: createElement(TbCircleDashed, { size: 11 }) },
}

export function stageStateMeta(state: string) {
  return STAGE_STATE_META[state as FlowStageState] ?? STAGE_STATE_META['not-reached']
}

/** How a change got its flow, as words. */
export const FLOW_SOURCE_LABEL: Record<string, string> = {
  label: 'label',
  command: '/antiphon flow',
  card: 'card field',
  inherited: 'from the card',
  agent: 'intake agent',
  rules: 'match hints',
  default: 'default flow',
}

export function stageTooltip(stage: FlowStageDto): string {
  const parts = [`${stage.label}: ${stageStateMeta(stage.state).label}`]
  if (stage.advisory) parts.push('advisory, never blocks the merge')
  if (stage.waitingOn) parts.push(`waiting on ${stage.waitingOn}`)
  if (stage.detail) parts.push(stage.detail)
  return parts.join(' · ')
}
