import type { IconType } from 'react-icons'
import {
  TbAsterisk, TbBrandOpenai, TbBrandX, TbBug, TbCircleCheck, TbCircleDashed, TbCircleMinus, TbCircleX, TbCode, TbDna, TbEyeCheck,
    TbFileText,
  TbFlask, TbGavel, TbGitCommit, TbGitMerge, TbHandStop, TbHelpCircle, TbHourglass, TbMap, TbPlayerPlay, TbRocket, TbSearch, TbShieldCheck,
    TbTerminal2,
  TbTestPipe, TbTool,
} from 'react-icons/tb'
import type { AgentTaskRole } from '../../../api/agentTasks'
import type { AgentKind } from '../../../api/boards'
import type { Job } from './cockpitModel'

export const KIND: Record<AgentKind, { name: string; icon: IconType; color: string }> = {
  ClaudeCode: { name: 'Claude Code', icon: TbAsterisk, color: 'orange.5' },
  Codex: { name: 'Codex', icon: TbBrandOpenai, color: 'teal.4' },
  Grok: { name: 'Grok', icon: TbBrandX, color: 'gray.3' },
  OpenCode: { name: 'OpenCode', icon: TbTerminal2, color: 'gray.5' },
  Raw: { name: 'Plain terminal', icon: TbTerminal2, color: 'gray.5' },
}

export const ROLE: Record<AgentTaskRole, { name: string; icon: IconType }> = {
  Investigate: { name: 'Investigate', icon: TbSearch }, Plan: { name: 'Plan', icon: TbMap },
    TestDesign: { name: 'Test design', icon: TbTestPipe },
  Code: { name: 'Code', icon: TbCode }, Mutation: { name: 'Mutation', icon: TbDna }, Review: { name: 'Review', icon: TbEyeCheck },
  Debug: { name: 'Debug', icon: TbBug }, Coverage: { name: 'Coverage', icon: TbShieldCheck }, Merge: { name: 'Merge', icon: TbGitMerge },
  Docs: { name: 'Docs', icon: TbFileText }, Commit: { name: 'Commit', icon: TbGitCommit }, Test: { name: 'Test', icon: TbFlask },
  Deploy: { name: 'Deploy', icon: TbRocket }, Check: { name: 'Check', icon: TbShieldCheck }, Distill: { name: 'Distill', icon: TbFileText },
  Diagnose: { name: 'Diagnose', icon: TbSearch }, Custom: { name: 'Other', icon: TbTool },
}

export interface StateLook {
  icon: IconType
  color: string
  says: string
  /** Something is moving right now. */
  spins?: boolean
}

/** One mark for a job's state, in place of the state, source and reason badges. */
export function stateLook({ item, agent, waits }: Job): StateLook {
  if (item.humanReason === 'Question') return { icon: TbHelpCircle, color: 'danger.4', says: 'Asked a question: needs your answer' }
  if (item.humanReason === 'Decision') return { icon: TbGavel, color: 'danger.4', says: 'Needs your decision' }
  if (item.humanReason === 'Gate') return { icon: TbHandStop, color: 'warning.4', says: 'Needs your decision to go on' }
  if (item.humanReason === 'Review' || item.group === 'Review') return { icon: TbEyeCheck, color: 'warning.4',
    says: 'Ready for your review' }
  if (item.group === 'Running') {
    return agent?.working ? { icon: TbPlayerPlay, color: 'active.4', says: 'Working now', spins: true } : {
      icon: TbPlayerPlay, color: 'active.4', says: 'Started, not typing right now',
    }
  }
  if (item.group === 'Next') return { icon: waits?.short === 'ready' ? TbCircleDashed : TbHourglass, color: 'gray.5',
    says: waits?.line ?? 'Not started' }
  if (item.state === 'Failed') return { icon: TbCircleX, color: 'danger.4', says: 'Failed' }
  if (item.state === 'Canceled') return { icon: TbCircleMinus, color: 'gray.6', says: 'Canceled' }
  return { icon: TbCircleCheck, color: 'success.4', says: 'Done' }
}
