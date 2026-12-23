import type { ComponentType } from 'react'
import {
  TbArrowsShuffle, TbBrain, TbChecklist, TbCircleCheck, TbEye, TbFlask, TbMessage, TbPencil, TbSearch, TbTerminal, TbTool, TbUser, TbUsers,
    TbWorld,
} from 'react-icons/tb'
import type { ReaderStep } from './readerModel'
import type { StepIcon } from './readerText'
import classes from './reader.module.css'

const ICONS: Record<StepIcon, ComponentType<{ size?: number; color?: string; className?: string }>> = {
  read: TbEye, search: TbSearch, edit: TbPencil, test: TbFlask, run: TbTerminal, web: TbWorld, helper: TbUsers, say: TbMessage,
    think: TbBrain, plan: TbChecklist,
  answer: TbCircleCheck, person: TbUser, tool: TbTool, attempt: TbArrowsShuffle,
}
const COLORS: Partial<Record<StepIcon, string>> = {
  read: 'teal', search: 'teal', web: 'teal', edit: 'violet', test: 'cyan', run: 'cyan', helper: 'grape', say: 'blue', answer: 'green',
    person: 'blue',
}

export function Glyph({ icon, bad = false, size = 14 }: { icon: StepIcon; bad?: boolean; size?: number }) {
  const Icon = ICONS[icon]
  const color = bad ? 'red' : COLORS[icon]
  return <Icon size={size} className={classes.icon} color={color ? `var(--mantine-color-${color}-4)` : 'var(--mantine-color-dimmed)'} />
}

export const StepGlyph = ({ step }: { step: ReaderStep }) => <Glyph icon={step.text.icon} bad={step.failed || step.text.bad} />
